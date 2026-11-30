using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetMQ;
using NetMQ.Sockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig
{
    /// <summary>
    /// ZeroMQ server for one protocol. Requests and notifications arrive on a ROUTER socket;
    /// events leave on an XPUB socket so retained values can be re-sent when a client subscribes.
    /// All socket I/O runs on one NetMQ poller thread; other threads hand it messages through queues.
    /// Every request gets exactly one response: a reply, an error, a timeout, method_not_found, expired,
    /// or server_stopped. Without user code it also announces <c>lifecycle</c> started/stopping and re-sends
    /// the heartbeat status every <see cref="HeartbeatPeriod"/>.
    /// Generated code derives one class per protocol (e.g. <c>FipProtocolServer</c>).
    /// </summary>
    public abstract class RpcServer : IEndpoint, IDisposable
    {
        /// <summary>How long closing may take to deliver the last messages (server_stopped, lifecycle stopping).</summary>
        static readonly TimeSpan FlushTime = TimeSpan.FromMilliseconds(500);

        readonly RouterSocket router = new RouterSocket();
        readonly XPublisherSocket xpub = new XPublisherSocket();
        readonly NetMQQueue<NetMQMessage> rpcOut = new NetMQQueue<NetMQMessage>();
        readonly NetMQQueue<NetMQMessage> eventsOut = new NetMQQueue<NetMQMessage>();
        readonly NetMQPoller poller;
        readonly JObject manifest;
        readonly Subject<IMessage> messages = new Subject<IMessage>();
        readonly HashSet<string> operations = new HashSet<string>();
        readonly HashSet<string> inbound = new HashSet<string>();
        readonly HashSet<string> outbound = new HashSet<string>();
        readonly HashSet<string> retainLast = new HashSet<string>();
        readonly HashSet<string> claimed = new HashSet<string>();
        readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly Dictionary<string, NetMQMessage> retained = new Dictionary<string, NetMQMessage>();
        readonly Timer unclaimedCheck;
        readonly Timer heartbeat;
        readonly bool managed;
        readonly SchemaValidator validator;
        readonly Dictionary<string, string> requestTypes = new Dictionary<string, string>();
        readonly Dictionary<string, string> payloadTypes = new Dictionary<string, string>();
        readonly Dictionary<string, DateTimeOffset> lastSeen = new Dictionary<string, DateTimeOffset>();
        readonly object gate = new object();
        Heartbeat status = new Heartbeat();

        /// <summary>Every message sent ("out") or received ("in"), for recorders.</summary>
        internal event Action<string, JObject, DateTimeOffset> Tap;

        /// <summary>The latest event of each retained channel, as on the wire (a recorder starts from them).</summary>
        internal List<JObject> RetainedEvents()
        {
            lock (gate) return retained.Values.Select(m => Wire.Parse(m.Last.ConvertToString(Encoding.UTF8))).ToList();
        }

        void Tapped(string direction, JObject message, DateTimeOffset at)
        {
            try { Tap?.Invoke(direction, message, at); }
            catch (Exception e) { Trace.TraceError($"{Name}: recorder failed: {e.Message}"); }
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

        protected RpcServer(ProtocolInfo protocol, string name, string rpcAddress, string eventsAddress, TimeSpan timeout, TimeSpan heartbeatPeriod)
        {
            Protocol = protocol;
            Name = string.IsNullOrEmpty(name) ? protocol.Name : name;
            Timeout = timeout;
            HeartbeatPeriod = heartbeatPeriod;
            Instance = Guid.NewGuid().ToString("N").Substring(0, 12);
            manifest = Wire.Parse(protocol.ManifestJson);
            manifest["bound"] = new JObject { ["zmq.rpc"] = rpcAddress, ["zmq.events"] = eventsAddress };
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

            xpub.Options.XPubVerbose = true;
            // No linger while running: closing flushes explicitly, then releases the ports.
            router.Options.Linger = TimeSpan.Zero;
            xpub.Options.Linger = TimeSpan.Zero;
            try
            {
                Bind(router, rpcAddress);
                Bind(xpub, eventsAddress);
            }
            catch
            {
                router.Dispose();
                xpub.Dispose();
                rpcOut.Dispose();
                eventsOut.Dispose();
                throw;
            }
            router.ReceiveReady += (s, e) => OnMessage(e.Socket.ReceiveMultipartMessage());
            xpub.ReceiveReady += (s, e) => OnSubscription(e.Socket.ReceiveFrameBytes());
            rpcOut.ReceiveReady += (s, e) => Drain(rpcOut, router);
            eventsOut.ReceiveReady += (s, e) => Drain(eventsOut, xpub);
            poller = new NetMQPoller { router, xpub, rpcOut, eventsOut };
            poller.RunAsync($"sprig server {Name}", true); // background: an undisposed server never keeps the process alive
            unclaimedCheck = new Timer(_ => ReportUnclaimed(), null, TimeSpan.FromSeconds(1), System.Threading.Timeout.InfiniteTimeSpan);

            if (managed)
            {
                eventsOut.Enqueue(Event(ManagedChannels.Lifecycle, LifecycleOf(LifecycleState.Started)));
                eventsOut.Enqueue(Event(ManagedChannels.Heartbeat, status));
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
                        $"'{operation}' is already parsed from this server. Each operation can have only one Parse per server, so that one Reply answers it.");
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

        static void Bind(NetMQSocket socket, string address)
        {
            try { socket.Bind(address); }
            catch (NetMQException e)
            {
                throw new InvalidOperationException(
                    $"Cannot bind {address}: {e.Message}. Another server may be using it, or a previous run's server was not disposed (keep the server in a ResourceSubject, which disposes it when the workflow stops).", e);
            }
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
            eventsOut.Enqueue(Event(channel, payload));
        }

        void Beat()
        {
            try { eventsOut.Enqueue(Event(ManagedChannels.Heartbeat, status)); }
            catch (Exception e) when (e is ObjectDisposedException || e is NetMQException) { } // stopping
        }

        Lifecycle LifecycleOf(LifecycleState state) =>
            new Lifecycle { State = state, Instance = Instance, HeartbeatPeriodS = Math.Max(0, HeartbeatPeriod.TotalSeconds) };

        NetMQMessage Event(string channel, object payload)
        {
            lock (gate)
            {
                seq.TryGetValue(channel, out var n);
                seq[channel] = ++n;
                var evt = Wire.Envelope(MessageKind.Event, channel, Name, payload);
                evt["seq"] = n;
                Tapped("out", evt, DateTimeOffset.UtcNow);
                var message = new NetMQMessage();
                message.Append(channel, Encoding.UTF8);
                message.Append(evt.ToString(Formatting.None), Encoding.UTF8);
                if (retainLast.Contains(channel)) retained[channel] = message;
                return message;
            }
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
            var key = Key(request.Identity, request.Id);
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
            rpcOut.Enqueue(Response(request.Identity, request.Id, request.Name, kind, payload));
            return true;
        }

        void OnMessage(NetMQMessage frames)
        {
            var identity = frames[0].ToByteArray();
            RawMessage message;
            try { message = new RawMessage(Wire.Parse(frames.Last.ConvertToString(Encoding.UTF8))); }
            catch (Exception e) when (e is JsonException || e is FormatException || e is InvalidCastException)
            {
                Trace.TraceWarning($"{Name}: dropped unreadable message: {e.Message}");
                return;
            }
            message.Server = this;
            message.Identity = identity;
            if (!string.IsNullOrEmpty(message.Source)) lock (gate) lastSeen[message.Source] = message.ReceivedAt;
            if (message.Kind == MessageKind.Notification && message.Name == ManagedChannels.Alive) return; // a sign of life, nothing more
            Tapped("in", message.Body, message.ReceivedAt);

            if (message.Kind == MessageKind.Notification)
            {
                if (!inbound.Contains(message.Name))
                    Trace.TraceWarning($"{Name}: dropped notification on '{message.Name}', which is not a client-to-server channel");
                else if (validator.Validate(message.Payload, payloadTypes[message.Name]) is var problems && problems.Count > 0)
                    Trace.TraceWarning($"{Name}: dropped invalid '{message.Name}' notification: {string.Join("; ", problems)}");
                else messages.OnNext(message);
                return;
            }
            if (message.Kind != MessageKind.Request) return;

            if (message.Name == "describe")
            {
                rpcOut.Enqueue(Response(identity, message.Id, message.Name, MessageKind.Reply, Describe()));
                return;
            }
            JObject refusal = null;
            var age = DateTimeOffset.UtcNow - message.Timestamp;
            lock (gate)
            {
                if (!operations.Contains(message.Name))
                    refusal = Error(ErrorCode.MethodNotFound, $"no operation '{message.Name}'");
                else if (!claimed.Contains(message.Name))
                    refusal = Error(ErrorCode.MethodNotFound, $"'{message.Name}' is not handled by the running workflow");
                else if (Timeout > TimeSpan.Zero && message.Timestamp != DateTimeOffset.MinValue && age > Timeout)
                    // Queued while the server was unreachable; the caller has given up, so do not act on it.
                    refusal = Error(ErrorCode.Expired, $"request is {age.TotalSeconds:0.0} s old; timeout is {Timeout.TotalSeconds:0.###} s");
                else if (validator.Validate(message.Payload, requestTypes[message.Name]) is var problems && problems.Count > 0)
                    refusal = Error(ErrorCode.InvalidParams, $"{message.Name}({requestTypes[message.Name]}): {string.Join("; ", problems)}");
                else
                {
                    var key = Key(identity, message.Id);
                    var timer = new Timer(_ =>
                    {
                        try { Fail(message, ErrorCode.Timeout, $"no reply within {Timeout.TotalSeconds:0.###} s", null); }
                        catch (ObjectDisposedException) { } // the server stopped while this request waited
                    }, null, Timeout > TimeSpan.Zero ? Timeout : System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
                    pending[key] = new Pending(message, timer);
                }
            }
            if (refusal != null)
            {
                rpcOut.Enqueue(Response(identity, message.Id, message.Name, MessageKind.Error, refusal));
                return;
            }
            messages.OnNext(message);
        }

        JObject Describe()
        {
            var copy = (JObject)manifest.DeepClone();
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
                Trace.TraceWarning($"{Name}: no Parse for {string.Join(", ", unclaimed)}; callers get method_not_found");
        }

        void OnSubscription(byte[] frame)
        {
            if (frame.Length == 0 || frame[0] != 1) return;
            var topic = Encoding.UTF8.GetString(frame, 1, frame.Length - 1);
            lock (gate)
            {
                foreach (var pair in retained)
                    if (pair.Key.StartsWith(topic, StringComparison.Ordinal)) eventsOut.Enqueue(Copy(pair.Value));
            }
        }

        NetMQMessage Response(byte[] identity, string id, string name, MessageKind kind, object payload)
        {
            var body = Wire.Envelope(kind, name, Name, payload);
            body["id"] = id;
            Tapped("out", body, DateTimeOffset.UtcNow);
            var message = new NetMQMessage();
            message.Append(identity);
            message.Append(body.ToString(Formatting.None), Encoding.UTF8);
            return message;
        }

        static void Drain(NetMQQueue<NetMQMessage> queue, NetMQSocket socket)
        {
            while (queue.TryDequeue(out var m, TimeSpan.Zero)) socket.SendMultipartMessage(m);
        }

        static string Key(byte[] identity, string id) => Convert.ToBase64String(identity) + "/" + id;

        static NetMQMessage Copy(NetMQMessage message)
        {
            var copy = new NetMQMessage();
            foreach (var frame in message) copy.Append(frame.ToByteArray());
            return copy;
        }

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
            // Disposing from the poller's own thread (an error raised while handling a message) would wait on
            // itself forever and keep the ports bound: finish on another thread.
            if (poller.CanExecuteTaskInline) Task.Run(() => Close(waiting));
            else Close(waiting);
        }

        void Close(List<RawMessage> waiting)
        {
            // On the poller thread, which owns the sockets: send what is queued, answer every request still waiting
            // (exactly one response each), and announce the stop.
            var farewell = new Task(() =>
            {
                Drain(rpcOut, router);
                Drain(eventsOut, xpub);
                foreach (var request in waiting)
                    router.SendMultipartMessage(Response(request.Identity, request.Id, request.Name, MessageKind.Error,
                        Error(ErrorCode.ServerStopped, "the server stopped before answering")));
                if (managed) xpub.SendMultipartMessage(Event(ManagedChannels.Lifecycle, LifecycleOf(LifecycleState.Stopping)));
            });
            try
            {
                farewell.Start(poller);
                farewell.Wait(TimeSpan.FromSeconds(1));
            }
            catch (Exception e) { Trace.TraceWarning($"{Name}: could not send the stop messages: {e.Message}"); }

            poller.Stop();
            poller.Dispose();
            router.Options.Linger = FlushTime; // deliver the farewell, then release the ports
            xpub.Options.Linger = FlushTime;
            router.Dispose();
            xpub.Dispose();
            rpcOut.Dispose();
            eventsOut.Dispose();
            messages.OnCompleted();
        }
    }
}
