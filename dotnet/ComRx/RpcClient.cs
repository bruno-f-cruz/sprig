using System;
using System.Collections.Generic;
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
    /// ZeroMQ client for one protocol: DEALER for requests and notifications, SUB for events.
    /// All socket I/O runs on one NetMQ poller thread. Requests run concurrently, matched to replies by id.
    /// Generated code derives one class per protocol (e.g. <c>BehaviorProtocolClient</c>).
    /// </summary>
    public abstract class RpcClient : IEndpoint, IDisposable
    {
        readonly DealerSocket dealer = new DealerSocket();
        readonly SubscriberSocket sub = new SubscriberSocket();
        readonly NetMQQueue<NetMQMessage> outgoing = new NetMQQueue<NetMQMessage>();
        readonly NetMQPoller poller;
        readonly Subject<RawMessage> events = new Subject<RawMessage>();
        readonly HashSet<string> retainLast;
        readonly Dictionary<string, RawMessage> latest = new Dictionary<string, RawMessage>();
        readonly Dictionary<string, IObserver<RawMessage>> pending = new Dictionary<string, IObserver<RawMessage>>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly object gate = new object();
        readonly object eventsGate = new object();
        long nextId;
        int disposed;

        protected RpcClient(ProtocolInfo protocol, string name, string rpcAddress, string eventsAddress, TimeSpan timeout)
        {
            Protocol = protocol;
            Name = string.IsNullOrEmpty(name) ? protocol.Name : name;
            Timeout = timeout;
            retainLast = new HashSet<string>(protocol.Channels.Where(c => c.RetainLast).Select(c => c.Name));
            dealer.Options.Linger = TimeSpan.Zero;
            dealer.Connect(rpcAddress);
            sub.Options.Linger = TimeSpan.Zero;
            sub.Connect(eventsAddress);
            sub.SubscribeToAnyTopic();
            dealer.ReceiveReady += (s, e) => OnReply(e.Socket.ReceiveFrameString(Encoding.UTF8));
            sub.ReceiveReady += (s, e) => OnEvent(e.Socket.ReceiveMultipartMessage());
            outgoing.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) dealer.SendMultipartMessage(m); };
            poller = new NetMQPoller { dealer, sub, outgoing };
            poller.RunAsync($"comrx client {Name}", true); // background: an undisposed client never keeps the process alive
        }

        /// <summary>The name this client signs its messages with.</summary>
        public string Name { get; }

        public ProtocolInfo Protocol { get; }

        public TimeSpan Timeout { get; }

        /// <summary>
        /// Events on <paramref name="channel"/>, or on every channel if it is null. A retained channel starts with
        /// its latest value, so subscribing late still gives the current state.
        /// </summary>
        public IObservable<RawMessage> Events(string channel)
        {
            return Observable.Create<RawMessage>(observer =>
            {
                if (IsDisposed)
                {
                    observer.OnError(Disposed());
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

        /// <summary>Sends one request; emits the reply, or fails with <see cref="RpcException"/>.</summary>
        public IObservable<RawMessage> Request(string operation, object payload)
        {
            return Observable.Create<RawMessage>(observer =>
            {
                if (IsDisposed)
                {
                    observer.OnError(Disposed());
                    return Disposable.Empty;
                }
                var id = $"{Name}-{Interlocked.Increment(ref nextId)}";
                lock (gate) pending[id] = observer;
                var body = Wire.Envelope(MessageKind.Request, operation, Name, payload);
                body["id"] = id;
                Send(body);
                var timer = new Timer(_ =>
                {
                    if (Take(id) != null) observer.OnError(new RpcException(operation, ErrorCode.Timeout, $"no reply within {Timeout.TotalSeconds:0.###} s", null));
                }, null, Timeout > TimeSpan.Zero ? Timeout : System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
                return Disposable.Create(() => { timer.Dispose(); Take(id); });
            });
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
            Send(body);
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

        void Send(JObject body)
        {
            var message = new NetMQMessage();
            message.Append(body.ToString(Formatting.None), Encoding.UTF8);
            outgoing.Enqueue(message);
        }

        void OnReply(string text)
        {
            RawMessage reply;
            try { reply = new RawMessage(Wire.Parse(text)); }
            catch (JsonException) { return; }
            var observer = reply.Id == null ? null : Take(reply.Id);
            if (observer == null) return;
            if (reply.Kind == MessageKind.Error)
            {
                var error = (JObject)reply.Payload;
                observer.OnError(new RpcException(reply.Name, (string)error["code"], (string)error["message"], error["data"]));
                return;
            }
            observer.OnNext(reply);
            observer.OnCompleted();
        }

        void OnEvent(NetMQMessage frames)
        {
            RawMessage message;
            try { message = new RawMessage(Wire.Parse(frames.Last.ConvertToString(Encoding.UTF8))); }
            catch (JsonException) { return; }
            lock (eventsGate)
            {
                if (retainLast.Contains(message.Name))
                {
                    // The server re-sends retained values to each new subscriber; skip the ones already seen.
                    if (latest.TryGetValue(message.Name, out var last) && last.Seq == message.Seq && last.Source == message.Source) return;
                    latest[message.Name] = message;
                }
                events.OnNext(message);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            // Disposing from the poller's own thread would wait on itself forever: finish on another thread.
            if (poller.CanExecuteTaskInline) System.Threading.Tasks.Task.Run(() => Close());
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
