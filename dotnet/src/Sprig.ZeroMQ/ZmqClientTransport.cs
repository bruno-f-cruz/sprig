using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetMQ;
using NetMQ.Sockets;

namespace Sprig.ZeroMQ
{
    /// <summary>
    /// DEALER for requests and notifications, SUB for events. All socket I/O runs on one NetMQ poller thread.
    /// Never queues messages for a server that is not connected: they wait here, and a request whose caller gave up
    /// or a notification older than the client's timeout is dropped instead of sent late.
    /// </summary>
    public sealed class ZmqClientTransport : IClientTransport
    {
        readonly string rpcAddress;
        readonly DealerSocket dealer = new DealerSocket();
        readonly SubscriberSocket sub = new SubscriberSocket();
        readonly NetMQQueue<Outgoing> outgoing = new NetMQQueue<Outgoing>();
        readonly Queue<Outgoing> backlog = new Queue<Outgoing>(); // poller thread only
        NetMQPoller poller;
        IClientHost host;
        string eventsAddress;
        bool waitingToSend;
        readonly object sendGate = new object(); // orders enqueues against disposal, so no message reaches a disposed queue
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

        /// <summary>
        /// Connects to the server's <paramref name="rpcAddress"/>. Events come from <paramref name="eventsAddress"/>
        /// until the server reports the address it bound; without one, from that reported address only.
        /// </summary>
        public ZmqClientTransport(string rpcAddress, string eventsAddress = null)
        {
            this.rpcAddress = rpcAddress;
            this.eventsAddress = eventsAddress;
        }

        /// <summary>The address the rpc socket connects to.</summary>
        public string RpcAddress => rpcAddress;

        /// <summary>The address the events socket is connected to (null until known); follows the one the server reports binding.</summary>
        public string EventsAddress => eventsAddress;

        public void Start(IClientHost host)
        {
            this.host = host;
            dealer.Options.Linger = TimeSpan.Zero;
            // Never queue for a server that is not connected: a request sent while the server is down would
            // otherwise be delivered when it comes back, after its caller timed out.
            dealer.Options.DelayAttachOnConnect = true;
            dealer.Connect(rpcAddress);
            sub.Options.Linger = TimeSpan.Zero;
            if (eventsAddress != null) sub.Connect(eventsAddress);
            sub.SubscribeToAnyTopic();
            dealer.ReceiveReady += (s, e) => host.OnReply(e.Socket.ReceiveFrameString(Encoding.UTF8));
            sub.ReceiveReady += (s, e) => host.OnEvent(e.Socket.ReceiveMultipartMessage().Last.ConvertToString(Encoding.UTF8));
            outgoing.ReceiveReady += (s, e) =>
            {
                while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) backlog.Enqueue(m);
                Flush();
            };
            poller = new NetMQPoller { dealer, sub, outgoing };
            poller.RunAsync($"sprig client {rpcAddress}", true); // background: an undisposed client never keeps the process alive
        }

        /// <summary>Any thread. After disposal the message is dropped: nothing is left to send it.</summary>
        public void Send(string json, string requestId)
        {
            var message = new NetMQMessage();
            message.Append(json, Encoding.UTF8);
            lock (sendGate)
            {
                if (disposed == 1) return;
                outgoing.Enqueue(new Outgoing(message, requestId, DateTime.UtcNow));
            }
        }

        /// <summary>
        /// Spec section 10.1: the server's describe reply carries the addresses it bound. When its events address differs
        /// from the current one, connect to it, so a client only needs the rpc address. Runs on the poller.
        /// </summary>
        public void OnDescribed(IReadOnlyDictionary<string, string> bound)
        {
            if (!bound.TryGetValue("zmq.events", out var reported) || string.IsNullOrEmpty(reported)) return;
            var resolved = ResolveHost(reported, rpcAddress);
            if (resolved == eventsAddress) return;
            try
            {
                if (eventsAddress != null) sub.Disconnect(eventsAddress);
                sub.Connect(resolved);
                eventsAddress = resolved;
            }
            catch (Exception e)
            {
                Trace.TraceWarning($"sprig client {rpcAddress}: could not follow the server's events address {resolved}: {e.Message}");
            }
        }

        /// <summary>Nothing to do: NetMQ reconnects its sockets itself.</summary>
        public void OnLost() { }

        /// <summary>A server binds tcp://*:p or tcp://0.0.0.0:p; a client reaches it on the host of its rpc address.</summary>
        internal static string ResolveHost(string bound, string rpcAddress)
        {
            var rpc = new Uri(rpcAddress);
            return bound.Replace("tcp://*:", $"tcp://{rpc.Host}:").Replace("tcp://0.0.0.0:", $"tcp://{rpc.Host}:");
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
                    ? !host.IsPending(next.RequestId)
                    : host.Timeout > TimeSpan.Zero && DateTime.UtcNow - next.QueuedAt > host.Timeout;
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

        public void Dispose()
        {
            lock (sendGate)
            {
                if (disposed == 1) return;
                disposed = 1;
            }
            // Disposing from the poller's own thread would wait on itself forever: finish on another thread.
            if (poller != null && poller.CanExecuteTaskInline) Task.Run(() => Close());
            else Close();
        }

        void Close()
        {
            // Stop returns once the poller has finished the handler it is running, so no handler touches the
            // queue or sockets disposed below.
            if (poller != null)
            {
                poller.Stop();
                poller.Dispose();
            }
            dealer.Dispose();
            sub.Dispose();
            outgoing.Dispose();
        }
    }
}
