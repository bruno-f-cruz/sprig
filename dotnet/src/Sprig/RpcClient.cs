using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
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
    /// ZeroMQ client for one protocol: DEALER for requests and notifications, SUB for events.
    /// All socket I/O runs on one NetMQ poller thread. Requests run concurrently, matched to replies by id.
    /// Without user code it also: never queues messages for a server that is not connected and never sends a
    /// request whose caller has given up; watches the server's heartbeat and reports <c>lost</c> on the
    /// lifecycle channel when it stops (and the server's lifecycle again when it resumes).
    /// Generated code derives one class per protocol (e.g. <c>BehaviorProtocolClient</c>).
    /// </summary>
    public abstract class RpcClient : IEndpoint, IDisposable
    {
        /// <summary>Heartbeat periods without a heartbeat before the server is reported lost.</summary>
        public const int MissedHeartbeats = 3;

        readonly DealerSocket dealer = new DealerSocket();
        readonly SubscriberSocket sub = new SubscriberSocket();
        readonly NetMQQueue<Outgoing> outgoing = new NetMQQueue<Outgoing>();
        readonly Queue<Outgoing> backlog = new Queue<Outgoing>(); // poller thread only
        readonly NetMQPoller poller;
        readonly Subject<RawMessage> events = new Subject<RawMessage>();
        readonly HashSet<string> retainLast;
        readonly Dictionary<string, RawMessage> latest = new Dictionary<string, RawMessage>();
        readonly Dictionary<string, IObserver<RawMessage>> pending = new Dictionary<string, IObserver<RawMessage>>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly Dictionary<string, long> lastSeq = new Dictionary<string, long>();
        readonly Dictionary<string, long> dropped = new Dictionary<string, long>();
        DateTime nextAlive;

        /// <summary>Every message sent ("out") or received ("in"), for recorders.</summary>
        internal event Action<string, JObject> Tap;

        void Tapped(string direction, JObject message)
        {
            try { Tap?.Invoke(direction, message); }
            catch (Exception e) { Trace.TraceError($"{Name}: recorder failed: {e.Message}"); }
        }
        readonly Timer watchdog;
        readonly object gate = new object();
        readonly object eventsGate = new object();
        RawMessage serverLifecycle; // the server's own latest lifecycle message
        DateTime lastBeat;
        bool lost;
        bool waitingToSend;
        long nextId;
        int disposed;

        sealed class Outgoing
        {
            public Outgoing(NetMQMessage message, string requestId, DateTime queuedAt)
            {
                Message = message;
                RequestId = requestId;
                QueuedAt = queuedAt;
            }

            public NetMQMessage Message { get; }
            public string RequestId { get; }
            public DateTime QueuedAt { get; }
        }

        protected RpcClient(ProtocolInfo protocol, string name, string rpcAddress, string eventsAddress, TimeSpan timeout)
        {
            Protocol = protocol;
            Name = string.IsNullOrEmpty(name) ? protocol.Name : name;
            Timeout = timeout;
            retainLast = new HashSet<string>(protocol.Channels.Where(c => c.RetainLast).Select(c => c.Name));
            dealer.Options.Linger = TimeSpan.Zero;
            // Never queue for a server that is not connected: a request sent while the server is down would
            // otherwise be delivered when it comes back, after its caller timed out.
            dealer.Options.DelayAttachOnConnect = true;
            dealer.Connect(rpcAddress);
            this.rpcAddress = rpcAddress;
            this.eventsAddress = eventsAddress;
            sub.Options.Linger = TimeSpan.Zero;
            sub.Connect(eventsAddress);
            sub.SubscribeToAnyTopic();
            dealer.ReceiveReady += (s, e) => OnReply(e.Socket.ReceiveFrameString(Encoding.UTF8));
            sub.ReceiveReady += (s, e) => OnEvent(e.Socket.ReceiveMultipartMessage());
            outgoing.ReceiveReady += (s, e) =>
            {
                while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) backlog.Enqueue(m);
                Flush();
            };
            poller = new NetMQPoller { dealer, sub, outgoing };
            poller.RunAsync($"sprig client {Name}", true); // background: an undisposed client never keeps the process alive
            watchdog = new Timer(_ => CheckHeartbeat(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
            Verify();
        }

        /// <summary>The manifest the server sent when it was last checked (null until it answers).</summary>
        public JObject ServerManifest { get; private set; }

        /// <summary>Set when the server speaks another protocol or major version; every operation then fails with it.</summary>
        public Exception Fault { get; private set; }

        /// <summary>Asks the server to describe itself and checks the protocol name and major version.</summary>
        void Verify()
        {
            var id = $"{Name}-describe-{Interlocked.Increment(ref nextId)}";
            var body = Wire.Envelope(MessageKind.Request, ManagedChannels.Describe, Name, new JObject());
            body["id"] = id;
            lock (gate) pending[id] = Observer.Create<RawMessage>(OnDescribed);
            Send(body, id); // waits in the backlog until a server is connected
        }

        void OnDescribed(RawMessage reply)
        {
            var manifest = reply.Payload as JObject;
            if (reply.Kind != MessageKind.Reply || manifest == null) return;
            ServerManifest = manifest;
            FollowBoundEvents(manifest);
            var protocol = (string)manifest["protocol"];
            var version = (string)manifest["version"] ?? "0";
            int major;
            int.TryParse(version.Split('.')[0], out major);
            if (protocol == Protocol.Name && major == Protocol.Major) return;
            var fault = new InvalidOperationException(
                $"The server speaks {protocol} {version}; this client is {Protocol.Name} {Protocol.Version}. Regenerate the client from the server's spec.");
            Fault = fault;
            Trace.TraceError($"{Name}: {fault.Message}");
            lock (eventsGate) events.OnError(fault);
        }

        string rpcAddress;
        string eventsAddress;

        /// <summary>The address the events socket is connected to; follows the one the server reports binding.</summary>
        public string EventsAddress => eventsAddress;

        /// <summary>
        /// Spec section 10.1: the server's describe reply carries the addresses it bound. When its events address differs
        /// from the one this client was given, reconnect to it, so a client only needs the rpc address. Runs on the poller.
        /// </summary>
        void FollowBoundEvents(JObject manifest)
        {
            var bound = (string)manifest["bound"]?["zmq.events"];
            if (string.IsNullOrEmpty(bound)) return;
            var resolved = ResolveHost(bound, rpcAddress);
            if (resolved == eventsAddress) return;
            try
            {
                sub.Disconnect(eventsAddress);
                sub.Connect(resolved);
                eventsAddress = resolved;
            }
            catch (Exception e)
            {
                Trace.TraceWarning($"{Name}: could not follow the server's events address {resolved}: {e.Message}");
            }
        }

        /// <summary>A server binds tcp://*:p or tcp://0.0.0.0:p; a client reaches it on the host of its rpc address.</summary>
        internal static string ResolveHost(string bound, string rpcAddress)
        {
            var rpc = new Uri(rpcAddress);
            return bound.Replace("tcp://*:", $"tcp://{rpc.Host}:").Replace("tcp://0.0.0.0:", $"tcp://{rpc.Host}:");
        }

        /// <summary>The name this client signs its messages with.</summary>
        public string Name { get; }

        public ProtocolInfo Protocol { get; }

        public TimeSpan Timeout { get; }

        /// <summary>True while the server's heartbeat arrives; false once lost or stopping; null before it is first seen.</summary>
        public bool? IsAlive
        {
            get
            {
                lock (eventsGate)
                {
                    if (!latest.TryGetValue(ManagedChannels.Lifecycle, out var m)) return null;
                    return (string)((JObject)m.Payload)["State"] == "started";
                }
            }
        }

        /// <summary>
        /// Events on <paramref name="channel"/>, or on every channel if it is null. A retained channel starts with
        /// its latest value, so subscribing late still gives the current state; for <c>lifecycle</c> that includes
        /// <c>lost</c> reported by this client.
        /// </summary>
        public IObservable<RawMessage> Events(string channel)
        {
            return Observable.Create<RawMessage>(observer =>
            {
                if (IsDisposed || Fault != null)
                {
                    observer.OnError(Fault ?? Disposed());
                    return Disposable.Empty;
                }
                lock (eventsGate)
                {
                    foreach (var pair in latest)
                        if (channel == null || pair.Key == channel) observer.OnNext(pair.Value);
                    return events.Where(m => channel == null || m.Name == channel).Subscribe(observer);
                }
            });
        }

        /// <summary>
        /// Sends one request and emits exactly one <see cref="Exchange"/>: the reply, an error reply, or a timeout
        /// (an error the client reports). Errors are values here; it fails only if the client is disposed.
        /// </summary>
        public IObservable<Exchange> Send(string operation, object payload)
        {
            return Observable.Create<Exchange>(observer =>
            {
                if (IsDisposed || Fault != null)
                {
                    observer.OnError(Fault ?? Disposed());
                    return Disposable.Empty;
                }
                var id = $"{Name}-{Interlocked.Increment(ref nextId)}";
                var body = Wire.Envelope(MessageKind.Request, operation, Name, payload);
                body["id"] = id;
                var request = new RawMessage(body);
                Tapped("out", body);
                lock (gate)
                {
                    pending[id] = Observer.Create<RawMessage>(reply =>
                    {
                        observer.OnNext(new Exchange(request, reply, ErrorOf(reply)));
                        observer.OnCompleted();
                    });
                }
                Send(body, id);
                var timer = new Timer(_ =>
                {
                    if (Take(id) == null) return;
                    var error = new ErrorInfo(ErrorCode.Timeout, $"no reply within {Timeout.TotalSeconds:0.###} s", null);
                    var made = Wire.Envelope(MessageKind.Error, operation, Name, new JObject { ["code"] = error.Code, ["message"] = error.Message });
                    made["id"] = id;
                    observer.OnNext(new Exchange(request, new RawMessage(made), error));
                    observer.OnCompleted();
                }, null, Timeout > TimeSpan.Zero ? Timeout : System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
                return Disposable.Create(() => { timer.Dispose(); Take(id); });
            });
        }

        /// <summary>Sends one request; emits the reply, or fails with <see cref="RpcException"/> on an error.</summary>
        public IObservable<RawMessage> Request(string operation, object payload)
        {
            return Send(operation, payload).Select(x =>
            {
                if (x.Error != null) throw new RpcException(operation, x.Error.Code, x.Error.Message, x.Error.Data);
                return x.Reply;
            });
        }

        static ErrorInfo ErrorOf(RawMessage reply)
        {
            if (reply.Kind != MessageKind.Error) return null;
            var error = reply.Payload as JObject ?? new JObject();
            return new ErrorInfo((string)error["code"] ?? ErrorCode.InternalError, (string)error["message"] ?? "", error["data"]);
        }

        public void Publish(string channel, object payload)
        {
            if (IsDisposed) throw Disposed();
            long n;
            lock (gate)
            {
                seq.TryGetValue(channel, out n);
                seq[channel] = ++n;
            }
            var body = Wire.Envelope(MessageKind.Notification, channel, Name, payload);
            body["seq"] = n;
            Tapped("out", body);
            Send(body, null);
        }

        /// <summary>Events missed on <paramref name="channel"/> (gaps in the server's sequence numbers) since the client connected.</summary>
        public long Dropped(string channel)
        {
            lock (eventsGate) return dropped.TryGetValue(channel, out var n) ? n : 0;
        }

        /// <summary>True once the client is disposed. Using it after that throws <see cref="ObjectDisposedException"/>.</summary>
        public bool IsDisposed => Volatile.Read(ref disposed) == 1;

        ObjectDisposedException Disposed() =>
            new ObjectDisposedException(Name, $"Client '{Name}' has been disposed: its workflow stopped or its ResourceSubject released it.");

        IObserver<RawMessage> Take(string id)
        {
            lock (gate)
            {
                if (!pending.TryGetValue(id, out var observer)) return null;
                pending.Remove(id);
                return observer;
            }
        }

        bool IsPending(string id)
        {
            lock (gate) return pending.ContainsKey(id);
        }

        void Send(JObject body, string requestId)
        {
            var message = new NetMQMessage();
            message.Append(body.ToString(Formatting.None), Encoding.UTF8);
            outgoing.Enqueue(new Outgoing(message, requestId, DateTime.UtcNow));
        }

        /// <summary>
        /// Poller thread. Sends what the server can take now. A request whose caller gave up (timed out or
        /// unsubscribed) is dropped instead of sent; so is a notification older than the timeout.
        /// </summary>
        void Flush()
        {
            while (backlog.Count > 0)
            {
                var next = backlog.Peek();
                var stale = next.RequestId != null
                    ? !IsPending(next.RequestId)
                    : Timeout > TimeSpan.Zero && DateTime.UtcNow - next.QueuedAt > Timeout;
                if (stale)
                {
                    backlog.Dequeue();
                    continue;
                }
                if (!dealer.TrySendMultipartMessage(TimeSpan.Zero, next.Message)) break; // no server connected
                backlog.Dequeue();
            }
            // Poll for "can send" only while something waits: the socket is writable almost always.
            var wait = backlog.Count > 0;
            if (wait == waitingToSend) return;
            waitingToSend = wait;
            if (wait) dealer.SendReady += OnSendReady;
            else dealer.SendReady -= OnSendReady;
        }

        void OnSendReady(object sender, NetMQSocketEventArgs e) => Flush();

        void OnReply(string text)
        {
            RawMessage reply;
            try { reply = new RawMessage(Wire.Parse(text)); }
            catch (JsonException) { return; }
            if (reply.Name != ManagedChannels.Describe) Tapped("in", reply.Body);
            var observer = reply.Id == null ? null : Take(reply.Id);
            observer?.OnNext(reply); // the request decides what an error reply means
        }

        void OnEvent(NetMQMessage frames)
        {
            RawMessage message;
            try { message = new RawMessage(Wire.Parse(frames.Last.ConvertToString(Encoding.UTF8))); }
            catch (JsonException) { return; }
            lock (eventsGate)
            {
                if (message.Name == ManagedChannels.Lifecycle)
                {
                    // The server re-sends retained values to each new subscriber; skip the ones already seen.
                    if (serverLifecycle != null && serverLifecycle.Seq == message.Seq && serverLifecycle.Source == message.Source) return;
                    var restarted = serverLifecycle != null && (string)((JObject)serverLifecycle.Payload)["Instance"] != (string)((JObject)message.Payload)["Instance"];
                    serverLifecycle = message;
                    if (restarted) Verify(); // a restarted server may run another version
                    lastBeat = DateTime.UtcNow;
                    lost = false;
                }
                else if (message.Name == ManagedChannels.Heartbeat)
                {
                    lastBeat = DateTime.UtcNow;
                    if (lost && serverLifecycle != null)
                    {
                        lost = false;
                        Emit(serverLifecycle); // the same server instance is back
                    }
                }
                if (retainLast.Contains(message.Name))
                {
                    if (latest.TryGetValue(message.Name, out var last) && last.Seq == message.Seq && last.Source == message.Source) return;
                }
                CountGap(message);
                Tapped("in", message.Body);
                Emit(message);
            }
        }

        /// <summary>Under eventsGate. A gap in sequence numbers means missed events; a lower number, a restarted server.</summary>
        void CountGap(RawMessage message)
        {
            if (lastSeq.TryGetValue(message.Name, out var previous) && message.Seq > previous + 1)
            {
                dropped.TryGetValue(message.Name, out var n);
                dropped[message.Name] = n + message.Seq - previous - 1;
                Trace.TraceWarning($"{Name}: missed {message.Seq - previous - 1} '{message.Name}' event(s)");
            }
            lastSeq[message.Name] = message.Seq;
        }

        /// <summary>Under eventsGate.</summary>
        void Emit(RawMessage message)
        {
            if (retainLast.Contains(message.Name)) latest[message.Name] = message;
            events.OnNext(message);
        }

        /// <summary>Watchdog tick: tells the server this client is alive, once per server heartbeat period.</summary>
        void KeepAlive()
        {
            double period;
            lock (eventsGate)
            {
                if (serverLifecycle == null || IsDisposed) return;
                period = (double?)((JObject)serverLifecycle.Payload)["HeartbeatPeriodS"] ?? 0;
            }
            if (period <= 0 || DateTime.UtcNow < nextAlive) return;
            nextAlive = DateTime.UtcNow.AddSeconds(period);
            try { Send(Wire.Envelope(MessageKind.Notification, ManagedChannels.Alive, Name, new JObject()), null); }
            catch (Exception e) when (e is ObjectDisposedException || e is NetMQException) { } // stopping
        }

        void CheckHeartbeat()
        {
            KeepAlive();
            lock (eventsGate)
            {
                if (lost || serverLifecycle == null || IsDisposed) return;
                var payload = (JObject)serverLifecycle.Payload;
                var period = (double?)payload["HeartbeatPeriodS"] ?? 0;
                if ((string)payload["State"] != "started" || period <= 0) return; // stopping on purpose is not lost
                if (DateTime.UtcNow - lastBeat <= TimeSpan.FromSeconds(MissedHeartbeats * period)) return;
                lost = true;
                var body = Wire.Envelope(MessageKind.Event, ManagedChannels.Lifecycle, Name,
                    new Lifecycle { State = LifecycleState.Lost, Instance = (string)payload["Instance"] ?? "", HeartbeatPeriodS = period });
                body["seq"] = serverLifecycle.Seq;
                Emit(new RawMessage(body));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            watchdog.Dispose();
            // Disposing from the poller's own thread would wait on itself forever: finish on another thread.
            if (poller.CanExecuteTaskInline) Task.Run(() => Close());
            else Close();
        }

        void Close()
        {
            poller.Stop();
            poller.Dispose();
            dealer.Dispose();
            sub.Dispose();
            outgoing.Dispose();
            events.OnCompleted();
        }
    }
}
