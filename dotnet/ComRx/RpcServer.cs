using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using NetMQ;
using NetMQ.Sockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ComRx
{
    /// <summary>
    /// ZeroMQ server for one protocol. Requests and notifications arrive on a ROUTER socket;
    /// events leave on an XPUB socket so retained values can be re-sent when a client subscribes.
    /// All socket I/O runs on one NetMQ poller thread; other threads hand it messages through queues.
    /// Every request gets exactly one response: a reply, an error, a timeout, or method_not_found.
    /// Generated code derives one class per protocol (e.g. <c>FipProtocolServer</c>).
    /// </summary>
    public abstract class RpcServer : IEndpoint, IDisposable
    {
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
        readonly Dictionary<string, Timer> pending = new Dictionary<string, Timer>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly Dictionary<string, NetMQMessage> retained = new Dictionary<string, NetMQMessage>();
        readonly Timer unclaimedCheck;
        readonly object gate = new object();
        int disposed;

        protected RpcServer(ProtocolInfo protocol, string name, string rpcAddress, string eventsAddress, TimeSpan timeout)
        {
            Protocol = protocol;
            Name = string.IsNullOrEmpty(name) ? protocol.Name : name;
            Timeout = timeout;
            manifest = Wire.Parse(protocol.ManifestJson);
            manifest["endpoints"] = new JObject { ["zmq.rpc"] = rpcAddress, ["zmq.events"] = eventsAddress };
            foreach (var op in ((JObject)manifest["operations"]).Properties()) operations.Add(op.Name);
            foreach (var ch in ((JObject)manifest["channels"]).Properties())
            {
                if ((string)ch.Value["direction"] == "client_to_server") inbound.Add(ch.Name);
                else outbound.Add(ch.Name);
                if ((bool?)ch.Value["retain_last"] == true) retainLast.Add(ch.Name);
            }

            xpub.Options.XPubVerbose = true;
            // No linger: a stopped server releases its ports at once, even with clients connected.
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
            rpcOut.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) router.SendMultipartMessage(m); };
            eventsOut.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) xpub.SendMultipartMessage(m); };
            poller = new NetMQPoller { router, xpub, rpcOut, eventsOut };
            poller.RunAsync($"comrx server {Name}", true); // background: an undisposed server never keeps the process alive
            unclaimedCheck = new Timer(_ => ReportUnclaimed(), null, TimeSpan.FromSeconds(1), System.Threading.Timeout.InfiniteTimeSpan);
        }

        /// <summary>The name this server signs its messages with.</summary>
        public string Name { get; }

        public ProtocolInfo Protocol { get; }

        /// <summary>How long a request may wait for its reply before the caller gets a timeout error. Zero or less waits forever.</summary>
        public TimeSpan Timeout { get; }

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

        public void Publish(string channel, object payload)
        {
            ThrowIfDisposed();
            if (!outbound.Contains(channel))
                throw new InvalidOperationException($"'{channel}' is not a channel {Name} can publish to.");
            NetMQMessage message;
            lock (gate)
            {
                seq.TryGetValue(channel, out var n);
                seq[channel] = ++n;
                var evt = Wire.Envelope(MessageKind.Event, channel, Name, payload);
                evt["seq"] = n;
                message = new NetMQMessage();
                message.Append(channel, Encoding.UTF8);
                message.Append(evt.ToString(Formatting.None), Encoding.UTF8);
                if (retainLast.Contains(channel)) retained[channel] = message;
            }
            eventsOut.Enqueue(message);
        }

        internal bool Reply(RawMessage request, object result) => Respond(request, MessageKind.Reply, result);

        internal bool Fail(RawMessage request, string code, string message, object data)
        {
            var error = new JObject { ["code"] = code, ["message"] = message };
            if (data != null) error["data"] = JToken.FromObject(data, Wire.Serializer);
            return Respond(request, MessageKind.Error, error);
        }

        bool Respond(RawMessage request, MessageKind kind, object payload)
        {
            ThrowIfDisposed();
            var key = Key(request.Identity, request.Id);
            lock (gate)
            {
                if (!pending.TryGetValue(key, out var timer))
                {
                    Trace.TraceWarning($"{Name}: dropped a second response to '{request.Name}' #{request.Id}");
                    return false;
                }
                timer.Dispose();
                pending.Remove(key);
            }
            Send(request.Identity, request.Id, request.Name, kind, payload);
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

            if (message.Kind == MessageKind.Notification)
            {
                if (inbound.Contains(message.Name)) messages.OnNext(message);
                else Trace.TraceWarning($"{Name}: dropped notification on '{message.Name}', which is not a client-to-server channel");
                return;
            }
            if (message.Kind != MessageKind.Request) return;

            if (message.Name == "describe")
            {
                Send(identity, message.Id, message.Name, MessageKind.Reply, Describe());
                return;
            }
            string refusal = null;
            lock (gate)
            {
                if (!operations.Contains(message.Name)) refusal = $"no operation '{message.Name}'";
                else if (!claimed.Contains(message.Name)) refusal = $"'{message.Name}' is not handled by the running workflow";
                else
                {
                    var key = Key(identity, message.Id);
                    pending[key] = new Timer(_ =>
                    {
                        try { Fail(message, ErrorCode.Timeout, $"no reply within {Timeout.TotalSeconds:0.###} s", null); }
                        catch (ObjectDisposedException) { } // the server stopped while this request waited
                    },
                                             null, Timeout > TimeSpan.Zero ? Timeout : System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
                }
            }
            if (refusal != null)
            {
                var error = new JObject { ["code"] = ErrorCode.MethodNotFound, ["message"] = refusal };
                Send(identity, message.Id, message.Name, MessageKind.Error, error);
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

        void Send(byte[] identity, string id, string name, MessageKind kind, object payload)
        {
            var body = Wire.Envelope(kind, name, Name, payload);
            body["id"] = id;
            var message = new NetMQMessage();
            message.Append(identity);
            message.Append(body.ToString(Formatting.None), Encoding.UTF8);
            rpcOut.Enqueue(message);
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
            lock (gate)
            {
                foreach (var timer in pending.Values) timer.Dispose();
                pending.Clear();
            }
            // Disposing from the poller's own thread (an error raised while handling a message) would wait on
            // itself forever and keep the ports bound: finish on another thread.
            if (poller.CanExecuteTaskInline) System.Threading.Tasks.Task.Run(() => Close());
            else Close();
        }

        void Close()
        {
            poller.Stop();
            poller.Dispose();
            router.Dispose();
            xpub.Dispose();
            rpcOut.Dispose();
            eventsOut.Dispose();
            messages.OnCompleted();
        }
    }
}
