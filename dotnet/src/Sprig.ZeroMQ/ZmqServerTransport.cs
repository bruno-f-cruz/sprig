using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetMQ;
using NetMQ.Sockets;

namespace Sprig.ZeroMQ
{
    /// <summary>
    /// Requests and notifications arrive on a ROUTER socket; events leave on an XPUB socket so retained values can be
    /// re-sent when a client subscribes. All socket I/O runs on one NetMQ poller thread; other threads hand it
    /// messages through queues.
    /// </summary>
    public sealed class ZmqServerTransport : IServerTransport
    {
        readonly string rpcAddress;
        readonly string eventsAddress;
        readonly RouterSocket router = new RouterSocket();
        readonly XPublisherSocket xpub = new XPublisherSocket();
        readonly NetMQQueue<NetMQMessage> rpcOut = new NetMQQueue<NetMQMessage>();
        readonly NetMQQueue<NetMQMessage> eventsOut = new NetMQQueue<NetMQMessage>();
        readonly HashSet<string> channels = new HashSet<string>();
        NetMQPoller poller;
        IServerHost host;
        readonly object sendGate = new object(); // orders enqueues against closing, so no message reaches a disposed queue
        int closed;

        public ZmqServerTransport(string rpcAddress, string eventsAddress)
        {
            this.rpcAddress = rpcAddress;
            this.eventsAddress = eventsAddress;
            Bound = new Dictionary<string, string> { ["zmq.rpc"] = rpcAddress, ["zmq.events"] = eventsAddress };
        }

        public IReadOnlyDictionary<string, string> Bound { get; }

        public void Start(IServerHost host)
        {
            this.host = host;
            xpub.Options.XPubVerbose = true;
            // No linger while running: closing flushes explicitly, then releases the ports.
            router.Options.Linger = TimeSpan.Zero;
            xpub.Options.Linger = TimeSpan.Zero;
            Bind(router, rpcAddress);
            Bind(xpub, eventsAddress);
            router.ReceiveReady += (s, e) => OnMessage(e.Socket.ReceiveMultipartMessage());
            xpub.ReceiveReady += (s, e) => OnSubscription(e.Socket.ReceiveFrameBytes());
            rpcOut.ReceiveReady += (s, e) => Drain(rpcOut, router);
            eventsOut.ReceiveReady += (s, e) => Drain(eventsOut, xpub);
            poller = new NetMQPoller { router, xpub, rpcOut, eventsOut };
            poller.RunAsync($"sprig server {rpcAddress}", true); // background: an undisposed server never keeps the process alive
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

        public void SendReply(object peer, string json)
        {
            var message = new NetMQMessage();
            message.Append(Convert.FromBase64String((string)peer));
            message.Append(json, Encoding.UTF8);
            Enqueue(rpcOut, message);
        }

        public void SendEvent(string channel, string json)
        {
            lock (channels) channels.Add(channel);
            Enqueue(eventsOut, Event(channel, json));
        }

        static NetMQMessage Event(string channel, string json)
        {
            var message = new NetMQMessage();
            message.Append(channel, Encoding.UTF8);
            message.Append(json, Encoding.UTF8);
            return message;
        }

        /// <summary>
        /// Any thread. Once closed, nothing more can be sent, so the message is dropped: a reply raced with the
        /// stop (a handler already running on the poller, a request timing out) has nobody left to read it.
        /// </summary>
        void Enqueue(NetMQQueue<NetMQMessage> queue, NetMQMessage message)
        {
            lock (sendGate)
            {
                if (closed == 1) return;
                queue.Enqueue(message);
            }
        }

        /// <summary>Stops accepting messages; true for the first caller only.</summary>
        bool MarkClosed()
        {
            lock (sendGate)
            {
                if (closed == 1) return false;
                Volatile.Write(ref closed, 1);
                return true;
            }
        }

        void OnMessage(NetMQMessage frames)
        {
            if (Volatile.Read(ref closed) == 1) return; // arrived after the flush, while the poller stops: nothing can answer it
            host.OnRequest(Convert.ToBase64String(frames[0].ToByteArray()), frames.Last.ConvertToString(Encoding.UTF8));
        }

        void OnSubscription(byte[] frame)
        {
            if (frame.Length == 0 || frame[0] != 1) return;
            var topic = Encoding.UTF8.GetString(frame, 1, frame.Length - 1);
            List<string> matching;
            lock (channels) matching = channels.Where(c => c.StartsWith(topic, StringComparison.Ordinal)).ToList();
            foreach (var channel in matching)
            {
                var json = host.Retained(channel);
                if (json != null) Enqueue(eventsOut, Event(channel, json));
            }
        }

        static void Drain(NetMQQueue<NetMQMessage> queue, NetMQSocket socket)
        {
            while (queue.TryDequeue(out var m, TimeSpan.Zero)) socket.SendMultipartMessage(m);
        }

        public void Close(TimeSpan flush, Action farewell)
        {
            // Closing from the poller's own thread (an error raised while handling a message) would wait on
            // itself forever and keep the ports bound: finish on another thread.
            if (poller.CanExecuteTaskInline) Task.Run(() => CloseNow(flush, farewell));
            else CloseNow(flush, farewell);
        }

        void CloseNow(TimeSpan flush, Action farewell)
        {
            // On the poller thread, which owns the sockets: the farewell queues the last messages, then everything goes out.
            OnPoller(() =>
            {
                farewell();
                DrainAll();
            }, "could not send the stop messages");
            // Stay connected for the flush period: a client drops replies it has not read yet once the server
            // disconnects (DelayAttachOnConnect), so closing at once would lose the farewell. The poller keeps
            // running, so requests that arrive meanwhile are still read and answered (server_stopped).
            Thread.Sleep(flush);
            MarkClosed();
            // A reply enqueued just before MarkClosed may not have been sent by the queue's own handler yet.
            OnPoller(DrainAll, "could not send the last replies");
            // Stop returns once the poller has finished the handler it is running, so no handler touches the
            // queues or sockets disposed below.
            poller.Stop();
            poller.Dispose();
            router.Options.Linger = flush; // deliver the farewell, then release the ports
            xpub.Options.Linger = flush;
            router.Dispose();
            xpub.Dispose();
            rpcOut.Dispose();
            eventsOut.Dispose();
        }

        void DrainAll()
        {
            Drain(rpcOut, router);
            Drain(eventsOut, xpub);
        }

        void OnPoller(Action action, string failure)
        {
            var task = new Task(action);
            try
            {
                task.Start(poller);
                task.Wait(TimeSpan.FromSeconds(1));
            }
            catch (Exception e) { Trace.TraceWarning($"sprig server {rpcAddress}: {failure}: {e.Message}"); }
        }

        /// <summary>Releases the sockets without a farewell (a server that failed to start).</summary>
        public void Dispose()
        {
            if (!MarkClosed()) return;
            if (poller != null)
            {
                poller.Stop();
                poller.Dispose();
            }
            router.Dispose();
            xpub.Dispose();
            rpcOut.Dispose();
            eventsOut.Dispose();
        }
    }
}
