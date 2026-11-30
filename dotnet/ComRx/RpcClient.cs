using System;
using System.Collections.Generic;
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
    /// All socket I/O runs on one NetMQ poller thread.
    /// </summary>
    public sealed class RpcClient : IEndpoint, IDisposable
    {
        readonly DealerSocket dealer = new DealerSocket();
        readonly SubscriberSocket sub = new SubscriberSocket();
        readonly NetMQQueue<NetMQMessage> outgoing = new NetMQQueue<NetMQMessage>();
        readonly NetMQPoller poller;
        readonly Subject<IMessage> messages = new Subject<IMessage>();
        readonly Dictionary<string, IObserver<RawMessage>> pending = new Dictionary<string, IObserver<RawMessage>>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly object gate = new object();
        long nextId;

        public RpcClient(string name, string rpcAddress, string eventsAddress, TimeSpan timeout)
        {
            Name = name;
            Timeout = timeout;
            dealer.Options.Linger = TimeSpan.Zero;
            dealer.Connect(rpcAddress);
            sub.Options.Linger = TimeSpan.Zero;
            sub.Connect(eventsAddress);
            sub.SubscribeToAnyTopic();
            dealer.ReceiveReady += (s, e) => OnReply(e.Socket.ReceiveFrameString(Encoding.UTF8));
            sub.ReceiveReady += (s, e) => OnEvent(e.Socket.ReceiveMultipartMessage());
            outgoing.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) dealer.SendMultipartMessage(m); };
            poller = new NetMQPoller { dealer, sub, outgoing };
            poller.RunAsync();
        }

        public string Name { get; }
        public TimeSpan Timeout { get; }

        /// <summary>Every event from the server, untyped. <c>Parse</c> types them.</summary>
        public IObservable<IMessage> Messages => messages;

        /// <summary>Creates a client when subscribed, shares it, and disposes it with the last subscription.</summary>
        public static IObservable<IMessage> Connect(string name, string rpcAddress, string eventsAddress, TimeSpan timeout)
        {
            return Observable.Create<IMessage>(observer =>
            {
                var client = new RpcClient(name, rpcAddress, eventsAddress, timeout);
                Endpoints.Register(client);
                var subscription = client.messages.Subscribe(observer);
                return Disposable.Create(() =>
                {
                    subscription.Dispose();
                    Endpoints.Unregister(client);
                    client.Dispose();
                });
            }).Publish().RefCount();
        }

        /// <summary>Sends one request; emits the reply, or fails with <see cref="RpcException"/>.</summary>
        public IObservable<RawMessage> Request(string operation, object payload)
        {
            return Observable.Create<RawMessage>(observer =>
            {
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
            try { messages.OnNext(new RawMessage(Wire.Parse(frames.Last.ConvertToString(Encoding.UTF8)))); }
            catch (JsonException) { }
        }

        public void Dispose()
        {
            poller.Stop();
            poller.Dispose();
            dealer.Dispose();
            sub.Dispose();
            outgoing.Dispose();
            messages.OnCompleted();
        }
    }
}
