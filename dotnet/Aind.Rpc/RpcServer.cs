using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using NetMQ;
using NetMQ.Sockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aind.Rpc
{
    /// <summary>
    /// ZeroMQ server for one protocol. Requests arrive on a ROUTER socket; events leave on an
    /// XPUB socket so retained values can be re-sent when a client subscribes.
    /// All socket I/O runs on one NetMQ poller thread; other threads hand it messages through queues.
    /// </summary>
    public sealed class RpcServer : IDisposable
    {
        internal static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

        readonly RouterSocket router = new RouterSocket();
        readonly XPublisherSocket xpub = new XPublisherSocket();
        readonly NetMQQueue<NetMQMessage> rpcOut = new NetMQQueue<NetMQMessage>();
        readonly NetMQQueue<NetMQMessage> eventsOut = new NetMQQueue<NetMQMessage>();
        readonly NetMQPoller poller;
        readonly JObject manifest;
        readonly Dictionary<string, Subject<RpcCallContext>> operations = new Dictionary<string, Subject<RpcCallContext>>();
        readonly Dictionary<string, Subject<JToken>> inbound = new Dictionary<string, Subject<JToken>>();
        readonly HashSet<string> outbound = new HashSet<string>();
        readonly HashSet<string> retainLast = new HashSet<string>();
        readonly Dictionary<string, long> seq = new Dictionary<string, long>();
        readonly Dictionary<string, NetMQMessage> retained = new Dictionary<string, NetMQMessage>();
        readonly object gate = new object();

        public RpcServer(string name, string manifestJson, string rpcAddress, string eventsAddress)
        {
            Name = name;
            manifest = JObject.Parse(manifestJson);
            manifest["endpoints"] = new JObject { ["zmq.rpc"] = rpcAddress, ["zmq.events"] = eventsAddress };
            foreach (var op in ((JObject)manifest["operations"]).Properties())
                operations[op.Name] = new Subject<RpcCallContext>();
            foreach (var ch in ((JObject)manifest["channels"]).Properties())
            {
                if ((string)ch.Value["direction"] == "client_to_server") inbound[ch.Name] = new Subject<JToken>();
                else outbound.Add(ch.Name);
                if ((bool?)ch.Value["retain_last"] == true) retainLast.Add(ch.Name);
            }

            router.Bind(rpcAddress);
            xpub.Options.XPubVerbose = true;
            xpub.Bind(eventsAddress);
            router.ReceiveReady += (s, e) => OnMessage(e.Socket.ReceiveMultipartMessage());
            xpub.ReceiveReady += (s, e) => OnSubscription(e.Socket.ReceiveFrameBytes());
            rpcOut.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) router.SendMultipartMessage(m); };
            eventsOut.ReceiveReady += (s, e) => { while (e.Queue.TryDequeue(out var m, TimeSpan.Zero)) xpub.SendMultipartMessage(m); };
            poller = new NetMQPoller { router, xpub, rpcOut, eventsOut };
            poller.RunAsync();
        }

        public string Name { get; }

        /// <summary>Creates a server when subscribed and disposes it when the subscription ends.</summary>
        public static IObservable<RpcServer> Serve(string name, string manifestJson, string rpcAddress, string eventsAddress)
        {
            return Observable.Create<RpcServer>(observer =>
            {
                var server = new RpcServer(name, manifestJson, rpcAddress, eventsAddress);
                RpcServerRegistry.Register(server);
                observer.OnNext(server);
                return Disposable.Create(() =>
                {
                    RpcServerRegistry.Unregister(server);
                    server.Dispose();
                });
            });
        }

        public IObservable<RpcCall<TRequest, TReply>> Requests<TRequest, TReply>(string operation)
        {
            return operations[operation]
                .Select(RpcCall<TRequest, TReply>.TryCreate)
                .Where(call => call != null);
        }

        public IObservable<T> Inbound<T>(string channel)
        {
            return inbound[channel].Select(token => token.ToObject<T>(Serializer));
        }

        public void Publish(string channel, object payload)
        {
            if (!outbound.Contains(channel)) throw new InvalidOperationException($"'{channel}' is not a server-to-client channel");
            NetMQMessage message;
            lock (gate)
            {
                seq.TryGetValue(channel, out var n);
                seq[channel] = ++n;
                var evt = new JObject
                {
                    ["channel"] = channel,
                    ["seq"] = n,
                    ["timestamp"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["payload"] = JToken.FromObject(payload, Serializer),
                };
                message = Frames(channel, evt);
                if (retainLast.Contains(channel)) retained[channel] = message;
            }
            eventsOut.Enqueue(message);
        }

        internal void Reply(RpcCallContext call, object result)
        {
            Send(call.Identity, new JObject { ["id"] = call.Id, ["result"] = JToken.FromObject(result, Serializer) });
        }

        internal void Fail(RpcCallContext call, string code, string message, object data)
        {
            var error = new JObject { ["code"] = code, ["message"] = message };
            if (data != null) error["data"] = JToken.FromObject(data, Serializer);
            Send(call.Identity, new JObject { ["id"] = call.Id, ["error"] = error });
        }

        void OnMessage(NetMQMessage message)
        {
            var identity = message[0].ToByteArray();
            JObject body;
            try { body = JObject.Parse(message.Last.ConvertToString(Encoding.UTF8)); }
            catch (JsonException) { return; }

            var notify = (string)body["notify"];
            if (notify != null)
            {
                if (inbound.TryGetValue(notify, out var subject)) subject.OnNext(body["payload"]);
                return;
            }

            var call = new RpcCallContext(this, identity, (string)body["id"], (string)body["method"], body["params"] ?? new JObject());
            if (call.Method == "describe")
                Send(identity, new JObject { ["id"] = call.Id, ["result"] = manifest });
            else if (!operations.TryGetValue(call.Method, out var handlers))
                Fail(call, "method_not_found", $"no operation '{call.Method}'", null);
            else if (!handlers.HasObservers)
                Fail(call, "method_not_found", $"'{call.Method}' is not handled by the running workflow", null);
            else
                handlers.OnNext(call);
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

        void Send(byte[] identity, JObject reply)
        {
            var message = new NetMQMessage();
            message.Append(identity);
            message.Append(reply.ToString(Formatting.None), Encoding.UTF8);
            rpcOut.Enqueue(message);
        }

        static NetMQMessage Frames(string channel, JObject evt)
        {
            var message = new NetMQMessage();
            message.Append(channel, Encoding.UTF8);
            message.Append(evt.ToString(Formatting.None), Encoding.UTF8);
            return message;
        }

        static NetMQMessage Copy(NetMQMessage message)
        {
            var copy = new NetMQMessage();
            foreach (var frame in message) copy.Append(frame.ToByteArray());
            return copy;
        }

        public void Dispose()
        {
            poller.Stop();
            poller.Dispose();
            router.Dispose();
            xpub.Dispose();
            rpcOut.Dispose();
            eventsOut.Dispose();
        }
    }

    public sealed class RpcCallContext
    {
        internal RpcCallContext(RpcServer server, byte[] identity, string id, string method, JToken parameters)
        {
            Server = server;
            Identity = identity;
            Id = id;
            Method = method;
            Params = parameters;
        }

        internal RpcServer Server { get; }
        internal byte[] Identity { get; }
        public string Id { get; }
        public string Method { get; }
        public JToken Params { get; }
    }

    /// <summary>One request, typed. Reply or fail exactly once.</summary>
    public sealed class RpcCall<TRequest, TReply>
    {
        readonly RpcCallContext context;

        RpcCall(RpcCallContext context, TRequest request)
        {
            this.context = context;
            Request = request;
        }

        public string Id => context.Id;
        public TRequest Request { get; }

        public void Reply(TReply reply) => context.Server.Reply(context, reply);

        public void Fail(object error, string message = null)
        {
            var code = error.GetType().Name;
            context.Server.Fail(context, code, message ?? code, error);
        }

        internal static RpcCall<TRequest, TReply> TryCreate(RpcCallContext context)
        {
            try
            {
                return new RpcCall<TRequest, TReply>(context, context.Params.ToObject<TRequest>(RpcServer.Serializer));
            }
            catch (JsonException e)
            {
                context.Server.Fail(context, "invalid_params", e.Message, null);
                return null;
            }
        }

        public override string ToString() => $"{context.Method}#{Id}({Request})";
    }

    /// <summary>Lets operators find a server by name, like Harp devices or ZeroMQ connection ids.</summary>
    public static class RpcServerRegistry
    {
        static readonly Dictionary<string, BehaviorSubject<RpcServer>> servers = new Dictionary<string, BehaviorSubject<RpcServer>>();

        static BehaviorSubject<RpcServer> Slot(string name)
        {
            lock (servers)
            {
                if (!servers.TryGetValue(name, out var slot)) servers[name] = slot = new BehaviorSubject<RpcServer>(null);
                return slot;
            }
        }

        internal static void Register(RpcServer server) => Slot(server.Name).OnNext(server);

        internal static void Unregister(RpcServer server)
        {
            var slot = Slot(server.Name);
            if (slot.Value == server) slot.OnNext(null);
        }

        /// <summary>The named server, once it exists.</summary>
        public static IObservable<RpcServer> Get(string name) => Slot(name).Where(s => s != null).Take(1);

        public static void Publish(string name, string channel, object payload)
        {
            var server = Slot(name).Value;
            if (server == null) throw new InvalidOperationException($"no RPC server named '{name}' is running");
            server.Publish(channel, payload);
        }
    }
}
