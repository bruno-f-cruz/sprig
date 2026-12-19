using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig
{
    /// <summary>
    /// Server for one protocol, over one or more transports. Requests are answered on the transport they came in on;
    /// events go out on all of them, and each transport re-sends retained values to clients that subscribe.
    /// Every request gets exactly one response: a reply, an error, a timeout, method_not_found,
    /// or server_stopped. Without user code it also announces <c>lifecycle</c> started/stopping and re-sends
    /// the heartbeat status every <see cref="HeartbeatPeriod"/>.
    /// Generated code derives one class per protocol (e.g. <c>FipProtocolServer</c>).
    /// </summary>
    public abstract class RpcServer : IEndpoint, IDisposable
    {
        /// <summary>How long closing may take to deliver the last messages (server_stopped, lifecycle stopping).</summary>
        static readonly TimeSpan FlushTime = TimeSpan.FromMilliseconds(500);

        readonly List<IServerTransport> transports;
        readonly JObject manifest;
        readonly Subject<IMessage> messages = new Subject<IMessage>();
        readonly HashSet<string> operations = new HashSet<string>();
        readonly HashSet<string> inbound = new HashSet<string>();
        readonly HashSet<string> outbound = new HashSet<string>();
        readonly HashSet<string> retainLast = new HashSet<string>();
        readonly HashSet<string> claimed = new HashSet<string>();
        readonly Dictionary<Tuple<IServerTransport, object, string>, Pending> pending = new Dictionary<Tuple<IServerTransport, object, string>, Pending>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly Dictionary<string, string> retained = new Dictionary<string, string>();
        readonly Timer unclaimedCheck;
        readonly Timer heartbeat;
        readonly bool managed;
        readonly SchemaValidator validator;
        readonly Dictionary<string, string> requestTypes = new Dictionary<string, string>();
        readonly Dictionary<string, string> payloadTypes = new Dictionary<string, string>();
        readonly Dictionary<string, DateTimeOffset> lastSeen = new Dictionary<string, DateTimeOffset>();
        readonly object gate = new object();
        readonly object delivery = new object(); // transports call in from several threads; subscribers see one message at a time
        Heartbeat status = new Heartbeat();

        /// <summary>
        /// Every message sent or received: direction <c>in</c>/<c>out</c>, the message as on the wire. Raised on
        /// transport threads, so handlers must return quickly and must not send through the server (an event is
        /// tapped under the server's lock); <c>_alive</c> is not tapped. An incoming message is
        /// tapped before it waits for delivery to subscribers, never while it holds that lock; a reply is tapped on
        /// the thread that sends it, which may be a subscriber's. A handler that throws is logged and skipped.
        /// </summary>
        public event Action<string, JObject> Tap;

        /// <summary>
        /// Hands <paramref name="start"/> the latest event of each retained channel, as on the wire, then adds
        /// <paramref name="handler"/> to <see cref="Tap"/>. Events are published under the same lock, so the handler
        /// gets every event after the snapshot, none twice, and none before <paramref name="start"/> returns.
        /// </summary>
        internal void TapFromRetained(Action<IEnumerable<JObject>> start, Action<string, JObject> handler)
        {
            lock (gate)
            {
                start(retained.Values.Select(Wire.Parse).ToList());
                Tap += handler;
            }
        }

        void Tapped(string direction, JObject message)
        {
            try { Tap?.Invoke(direction, message); }
            catch (Exception e) { Trace.TraceError($"{Name}: a Tap handler failed: {e.Message}"); }
        }
        int disposed;

        sealed class Pending
        {
            public Pending(RawMessage request, Timer timer)
            {
                Request = request;
                Timer = timer;
            }

            public RawMessage Request { get; }
            public Timer Timer { get; }
        }

        /// <summary>What one transport sees of the server: requests it receives are answered through it.</summary>
        sealed class Host : IServerHost
        {
            readonly RpcServer server;
            readonly IServerTransport transport;

            public Host(RpcServer server, IServerTransport transport)
            {
                this.server = server;
                this.transport = transport;
            }

            public void OnRequest(object peer, string json) => server.OnMessage(transport, peer, json);

            public string Retained(string channel)
            {
                lock (server.gate) return server.retained.TryGetValue(channel, out var json) ? json : null;
            }
        }

        protected RpcServer(ProtocolInfo protocol, string name, IEnumerable<IServerTransport> transports, TimeSpan timeout, TimeSpan heartbeatPeriod)
        {
            this.transports = transports.ToList();
            Protocol = protocol;
            Name = string.IsNullOrEmpty(name) ? protocol.Name : name;
            Timeout = timeout;
            HeartbeatPeriod = heartbeatPeriod;
            Instance = Guid.NewGuid().ToString("N").Substring(0, 12);
            manifest = Wire.Parse(protocol.ManifestJson);
            foreach (var op in ((JObject)manifest["operations"]).Properties())
            {
                operations.Add(op.Name);
                requestTypes[op.Name] = (string)op.Value["request"];
            }
            validator = new SchemaValidator(manifest["types"] as JObject);
            foreach (var ch in ((JObject)manifest["channels"]).Properties())
            {
                if ((string)ch.Value["direction"] == "client_to_server") inbound.Add(ch.Name);
                else outbound.Add(ch.Name);
                if ((bool?)ch.Value["retain_last"] == true) retainLast.Add(ch.Name);
                payloadTypes[ch.Name] = (string)ch.Value["payload"];
            }
            managed = outbound.Contains(ManagedChannels.Lifecycle) && outbound.Contains(ManagedChannels.Heartbeat);

            try
            {
                foreach (var transport in this.transports) transport.Start(new Host(this, transport));
            }
            catch
            {
                foreach (var transport in this.transports) transport.Dispose();
                throw;
            }
            unclaimedCheck = new Timer(_ => ReportUnclaimed(), null, TimeSpan.FromSeconds(1), System.Threading.Timeout.InfiniteTimeSpan);

            if (managed)
            {
                Broadcast(ManagedChannels.Lifecycle, LifecycleOf(LifecycleState.Started));
                Broadcast(ManagedChannels.Heartbeat, status);
                if (heartbeatPeriod > TimeSpan.Zero)
                    heartbeat = new Timer(_ => Beat(), null, heartbeatPeriod, heartbeatPeriod);
            }
        }

        /// <summary>The name this server signs its messages with.</summary>
        public string Name { get; }

        public ProtocolInfo Protocol { get; }

        /// <summary>How long a request may wait for its reply before the caller gets a timeout error. Zero or less waits forever.</summary>
        public TimeSpan Timeout { get; }

        /// <summary>How often the heartbeat status is re-sent. Zero or less: never.</summary>
        public TimeSpan HeartbeatPeriod { get; }

        /// <summary>Unique per server run; sent in every lifecycle message.</summary>
        public string Instance { get; }

        /// <summary>
        /// Clients heard from, and whether each is alive (heard within 3 heartbeat periods; clients send '_alive' when
        /// idle). Internal state: nothing is published.
        /// </summary>
        public IReadOnlyList<ClientInfo> Clients
        {
            get
            {
                var now = DateTimeOffset.UtcNow;
                var window = TimeSpan.FromTicks(HeartbeatPeriod.Ticks * 3);
                lock (gate) return lastSeen.Select(p => new ClientInfo(p.Key, p.Value, window <= TimeSpan.Zero || now - p.Value <= window)).ToList();
            }
        }

        /// <summary>Every incoming request of a claimed operation, and every notification, untyped.</summary>
        public IObservable<IMessage> Messages => messages;

        /// <summary>Operations nothing has claimed.</summary>
        public IReadOnlyCollection<string> Unclaimed
        {
            get { lock (gate) return operations.Where(op => !claimed.Contains(op)).ToList(); }
        }

        /// <summary>Makes the caller the only receiver of <paramref name="operation"/>'s requests until disposed.</summary>
        public IDisposable Claim(string operation)
        {
            ThrowIfDisposed();
            lock (gate)
            {
                if (!operations.Contains(operation))
                    throw new InvalidOperationException($"{Name} has no operation '{operation}'.");
                if (!claimed.Add(operation))
                    throw new InvalidOperationException(
                        $"'{operation}' is already parsed from this server. Each operation can have only one Subscribe per server, so that one Reply answers it.");
            }
            return Disposable.Create(() => { lock (gate) claimed.Remove(operation); });
        }

        /// <summary>True once the server is disposed. Using it after that throws <see cref="ObjectDisposedException"/>.</summary>
        public bool IsDisposed => Volatile.Read(ref disposed) == 1;

        void ThrowIfDisposed()
        {
            if (IsDisposed)
                throw new ObjectDisposedException(Name, $"Server '{Name}' has been disposed: its workflow stopped or its ResourceSubject released it.");
        }

        /// <summary>
        /// Publishes on a server-to-client channel. On <c>heartbeat</c>, also sets the status re-sent every period.
        /// <c>lifecycle</c> is published by the server itself.
        /// </summary>
        public void Publish(string channel, object payload)
        {
            ThrowIfDisposed();
            if (channel == ManagedChannels.Lifecycle)
                throw new InvalidOperationException("'lifecycle' is published by the server automatically.");
            if (!outbound.Contains(channel))
                throw new InvalidOperationException($"'{channel}' is not a channel {Name} can publish to.");
            if (channel == ManagedChannels.Heartbeat && payload is Heartbeat beat) status = beat;
            Broadcast(channel, payload);
        }

        void Beat()
        {
            try { Broadcast(ManagedChannels.Heartbeat, status); }
            catch (ObjectDisposedException) { } // stopping
        }

        void Broadcast(string channel, object payload)
        {
            var json = Event(channel, payload);
            foreach (var transport in transports) transport.SendEvent(channel, json);
        }

        Lifecycle LifecycleOf(LifecycleState state) =>
            new Lifecycle { State = state, Instance = Instance, HeartbeatPeriodS = Math.Max(0, HeartbeatPeriod.TotalSeconds) };

        string Event(string channel, object payload)
        {
            lock (gate)
            {
                seq.TryGetValue(channel, out var n);
                seq[channel] = ++n;
                var evt = Wire.Envelope(MessageKind.Event, channel, Name, payload);
                evt["seq"] = n;
                Tapped("out", evt);
                var json = evt.ToString(Formatting.None);
                if (retainLast.Contains(channel)) retained[channel] = json;
                return json;
            }
        }

        internal bool IsPending(RawMessage request)
        {
            lock (gate) return pending.ContainsKey(Key(request));
        }

        internal bool Reply(RawMessage request, object result) => Respond(request, MessageKind.Reply, result);

        internal bool Fail(RawMessage request, string code, string message, object data) =>
            Respond(request, MessageKind.Error, Error(code, message, data));

        static JObject Error(string code, string message, object data = null)
        {
            var error = new JObject { ["code"] = code, ["message"] = message };
            if (data != null) error["data"] = JToken.FromObject(data, Wire.Serializer);
            return error;
        }

        bool Respond(RawMessage request, MessageKind kind, object payload)
        {
            ThrowIfDisposed();
            var key = Key(request);
            lock (gate)
            {
                if (!pending.TryGetValue(key, out var entry))
                {
                    Trace.TraceWarning($"{Name}: dropped a second response to '{request.Name}' #{request.Id}");
                    return false;
                }
                entry.Timer.Dispose();
                pending.Remove(key);
            }
            request.Transport.SendReply(request.Peer, Response(request.Id, request.Name, kind, payload));
            return true;
        }

        void OnMessage(IServerTransport transport, object peer, string json)
        {
            RawMessage message;
            try { message = new RawMessage(Wire.Parse(json)); }
            catch (Exception e) when (e is JsonException || e is FormatException || e is InvalidCastException)
            {
                Trace.TraceWarning($"{Name}: dropped unreadable message: {e.Message}");
                return;
            }
            message.Server = this;
            message.Transport = transport;
            message.Peer = peer;
            if (IsDisposed)
            {
                // Arrived during the stop flush: requests still get their one response, notifications are dropped.
                if (message.Kind != MessageKind.Request) return;
                Tapped("in", message.Body);
                transport.SendReply(peer, Stopped(message.Id, message.Name));
                return;
            }
            if (!string.IsNullOrEmpty(message.Source)) lock (gate) lastSeen[message.Source] = DateTimeOffset.UtcNow;
            if (message.Kind == MessageKind.Notification && message.Name == ManagedChannels.Alive) return; // a sign of life, nothing more
            Tapped("in", message.Body);

            if (message.Kind == MessageKind.Notification)
            {
                if (!inbound.Contains(message.Name))
                    Trace.TraceWarning($"{Name}: dropped notification on '{message.Name}', which is not a client-to-server channel");
                else if (validator.Validate(message.Payload, payloadTypes[message.Name]) is var problems && problems.Count > 0)
                    Trace.TraceWarning($"{Name}: dropped invalid '{message.Name}' notification: {string.Join("; ", problems)}");
                else Deliver(message);
                return;
            }
            if (message.Kind != MessageKind.Request) return;

            if (message.Name == ManagedChannels.Describe)
            {
                transport.SendReply(peer, Response(message.Id, message.Name, MessageKind.Reply, Describe(transport)));
                return;
            }
            JObject refusal = null;
            lock (gate)
            {
                // Dispose sets the flag before it sweeps pending under this lock: a request that passed the first
                // check is either swept by Dispose or refused here, never left unanswered.
                if (IsDisposed)
                    refusal = Error(ErrorCode.ServerStopped, StoppedMessage);
                else if (!operations.Contains(message.Name))
                    refusal = Error(ErrorCode.MethodNotFound, $"no operation '{message.Name}'");
                else if (!claimed.Contains(message.Name))
                    refusal = Error(ErrorCode.MethodNotFound, $"'{message.Name}' is not handled by the running workflow");
                else if (validator.Validate(message.Payload, requestTypes[message.Name]) is var problems && problems.Count > 0)
                    refusal = Error(ErrorCode.InvalidParams, $"{message.Name}({requestTypes[message.Name]}): {string.Join("; ", problems)}");
                else
                {
                    var key = Key(message);
                    var timer = new Timer(_ =>
                    {
                        try
                        {
                            if (Fail(message, ErrorCode.Timeout, $"no reply within {Timeout.TotalSeconds:0.###} s", null)) message.Abandon();
                        }
                        catch (ObjectDisposedException) { } // the server stopped while this request waited
                    }, null, Timeout > TimeSpan.Zero ? Timeout : System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
                    pending[key] = new Pending(message, timer);
                }
            }
            if (refusal != null)
            {
                transport.SendReply(peer, Response(message.Id, message.Name, MessageKind.Error, refusal));
                return;
            }
            Deliver(message);
        }

        /// <summary>
        /// Rx subscribers (workflow operators) must never be called concurrently. Only this lock is held while they
        /// run, so a handler that replies at once (Respond takes <see cref="gate"/>) cannot deadlock with it.
        /// </summary>
        void Deliver(RawMessage message)
        {
            lock (delivery) messages.OnNext(message);
        }

        /// <summary>The manifest, with the "bound" entries of the transport the Describe request came in on.</summary>
        JObject Describe(IServerTransport transport)
        {
            var copy = (JObject)manifest.DeepClone();
            var bound = new JObject();
            foreach (var entry in transport.Bound) bound[entry.Key] = entry.Value;
            copy["bound"] = bound;
            lock (gate)
            {
                foreach (var op in ((JObject)copy["operations"]).Properties())
                    op.Value["handled"] = claimed.Contains(op.Name);
            }
            return copy;
        }

        void ReportUnclaimed()
        {
            var unclaimed = Unclaimed;
            if (unclaimed.Count > 0)
                Trace.TraceWarning($"{Name}: no Subscribe for {string.Join(", ", unclaimed)}; callers get method_not_found");
        }

        string Response(string id, string name, MessageKind kind, object payload)
        {
            var body = Wire.Envelope(kind, name, Name, payload);
            body["id"] = id;
            Tapped("out", body);
            return body.ToString(Formatting.None);
        }

        const string StoppedMessage = "the server stopped before answering";

        string Stopped(string id, string name) =>
            Response(id, name, MessageKind.Error, Error(ErrorCode.ServerStopped, StoppedMessage));

        static Tuple<IServerTransport, object, string> Key(RawMessage request) => Tuple.Create(request.Transport, request.Peer, request.Id);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            unclaimedCheck.Dispose();
            heartbeat?.Dispose();
            List<RawMessage> waiting;
            lock (gate)
            {
                waiting = pending.Values.Select(p => p.Request).ToList();
                foreach (var entry in pending.Values) entry.Timer.Dispose();
                pending.Clear();
            }
            foreach (var request in waiting) request.Abandon();
            // Every request still waiting gets exactly one response, then the stop is announced on every transport.
            var stopped = waiting.Select(request => new
            {
                request.Transport,
                request.Peer,
                Json = Stopped(request.Id, request.Name),
            }).ToList();
            var stopping = managed ? Event(ManagedChannels.Lifecycle, LifecycleOf(LifecycleState.Stopping)) : null;
            // Every transport says farewell and flushes at the same time, so a stop takes one flush, not one per transport.
            // Each close blocks for the flush, so it gets its own thread: on the thread pool the farewell waited for the
            // pool to grow (seconds on a busy 2-core machine) and the flush held a worker that late requests need.
            var closed = Task.WhenAll(transports.Select(transport => Task.Factory.StartNew(() =>
            {
                try
                {
                    transport.Close(FlushTime, () =>
                    {
                        foreach (var reply in stopped.Where(r => r.Transport == transport)) transport.SendReply(reply.Peer, reply.Json);
                        if (stopping != null) transport.SendEvent(ManagedChannels.Lifecycle, stopping);
                    });
                }
                catch (Exception e) { Trace.TraceError($"{Name}: closing a transport failed: {e}"); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).ContinueWith(_ => { lock (delivery) messages.OnCompleted(); }, TaskScheduler.Default);
            // Disposed by a subscriber (a workflow error while handling a message), possibly on a transport's I/O
            // thread that the close needs: finish in the background instead of waiting on itself.
            if (Monitor.IsEntered(delivery)) return;
            closed.Wait();
        }
    }
}
