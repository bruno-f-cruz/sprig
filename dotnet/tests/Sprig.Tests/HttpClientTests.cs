using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Sprig.Http;
using Fip = Examples.Fip;

namespace Sprig.Tests
{
    /// <summary>The C# HTTP client against the C# HTTP server.</summary>
    [TestClass]
    public class HttpClientTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        static Fip.FipProtocolServer Serve(int port) =>
            new Fip.FipProtocolServer("fip", new[] { new HttpServerTransport("localhost", port) }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2));

        static Fip.FipProtocolClient Connect(int port, double timeoutSeconds = 5) =>
            new Fip.FipProtocolClient("tests", new HttpClientTransport($"http://localhost:{port}"), TimeSpan.FromSeconds(timeoutSeconds));

        static IDisposable AnswerStart(RpcServer server)
        {
            var subscription = server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Request && m.Name == "Start")
                .Subscribe(m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" }));
            return new System.Reactive.Disposables.CompositeDisposable(subscription, server.Claim("Start"));
        }

        static string State(RawMessage m) => (string)((JObject)m.Payload)["State"];

        static string Instance(RawMessage m) => (string)((JObject)m.Payload)["Instance"];

        /// <summary>The Fip protocol with one more server-to-client channel, which the server streams like any other.</summary>
        sealed class WideClient : RpcClient
        {
            public WideClient(IClientTransport transport)
                : base(Widen(Fip.FipProtocolInfo.Instance), "wide", transport, TimeSpan.FromSeconds(5)) { }

            static ProtocolInfo Widen(ProtocolInfo p) => new ProtocolInfo(p.Name, p.Version, p.ManifestJson, p.SpecYaml, p.Server, p.Client, p.Operations,
                p.Channels.Concat(new[] { new ChannelInfo("Extra", "Extra", typeof(JObject), true, false) }).ToArray());
        }

        [TestMethod]
        public void CallsAndReceivesReply()
        {
            var port = Ports.Free();
            using (var server = Serve(port))
            using (var client = Connect(port))
            using (AnswerStart(server))
            {
                var reply = client.Request("Start", new Fip.StartRequest { FrameRateHz = 10 }).Timeout(Wait).Wait();
                Assert.AreEqual("s1", (string)((JObject)reply.Payload)["SessionId"]);
                Assert.AreEqual("fip", reply.Source);
                var error = Assert.ThrowsException<RpcException>(() => client.Request("Stop", new Empty()).Timeout(Wait).Wait());
                Assert.AreEqual(ErrorCode.MethodNotFound, error.Code);
                Assert.IsNotNull(client.ServerManifest, "the client described the server");
                Assert.AreEqual("Fip", (string)client.ServerManifest["protocol"]);
            }
        }

        [TestMethod]
        public void ReceivesRetainedThenLiveEvents()
        {
            var port = Ports.Free();
            using (var server = Serve(port))
            {
                server.Publish("State", new Fip.AcquisitionState { Running = false });
                using (var client = Connect(port))
                {
                    var states = client.Events("State").Select(m => (bool)((JObject)m.Payload)["Running"]).Replay();
                    using (states.Connect())
                    {
                        Assert.IsFalse(states.Take(1).Timeout(Wait).Wait(), "the retained value comes first");
                        server.Publish("State", new Fip.AcquisitionState { Running = true });
                        Assert.IsTrue(states.Skip(1).Take(1).Timeout(Wait).Wait(), "then live events");
                    }
                    var heartbeat = client.Events(ManagedChannels.Heartbeat).FirstAsync().Timeout(Wait).Wait();
                    Assert.AreEqual("fip", heartbeat.Source);
                }
            }
        }

        [TestMethod]
        public void ManyChannelsAndConcurrentRequestsDoNotStall()
        {
            var port = Ports.Free();
            using (var server = Serve(port))
            using (AnswerStart(server))
            {
                server.Publish("State", new Fip.AcquisitionState { Running = true });
                using (var client = new WideClient(new HttpClientTransport($"http://localhost:{port}")))
                {
                    client.Events("State").FirstAsync().Timeout(Wait).Wait();
                    client.Events(ManagedChannels.Heartbeat).FirstAsync().Timeout(Wait).Wait();
                    client.Events(ManagedChannels.Lifecycle).FirstAsync().Timeout(Wait).Wait();
                    var clock = Stopwatch.StartNew();
                    var calls = Enumerable.Range(0, 20).Select(_ => client.Request("Start", new Fip.StartRequest()).ToTask()).ToArray();
                    Assert.IsTrue(Task.WaitAll(calls, Wait), "requests stalled behind the open event streams");
                    Assert.IsTrue(calls.All(c => (string)((JObject)c.Result.Payload)["SessionId"] == "s1"));
                    Assert.IsTrue(clock.Elapsed < Wait, $"20 requests took {clock.Elapsed}");
                }
            }
        }

        [TestMethod]
        public void ReconnectsAfterServerRestart()
        {
            var port = Ports.Free();
            var server = Serve(port);
            try
            {
                using (var client = Connect(port))
                {
                    var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                    using (lifecycle.Connect())
                    {
                        var first = lifecycle.Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                        server.Dispose();
                        lifecycle.Where(m => State(m) == "stopping").FirstAsync().Timeout(Wait).Wait();
                        server = Serve(port);
                        server.Publish("State", new Fip.AcquisitionState { Running = true });
                        var second = lifecycle.Where(m => State(m) == "started" && Instance(m) != Instance(first)).FirstAsync().Timeout(Wait).Wait();
                        Assert.AreNotEqual(Instance(first), Instance(second));
                        var seen = new List<string>();
                        using (lifecycle.Subscribe(m => seen.Add(State(m)))) { }
                        CollectionAssert.DoesNotContain(seen, "lost", "a stopped server is stopping, not lost: " + string.Join(", ", seen));
                        var state = client.Events("State").FirstAsync().Timeout(Wait).Wait();
                        Assert.IsTrue((bool)((JObject)state.Payload)["Running"], "the new server's retained value arrives");
                    }
                }
            }
            finally
            {
                server.Dispose();
            }
        }

        [TestMethod]
        public void NoServerGivesLocalTimeout()
        {
            var port = Ports.Free();
            using (var client = Connect(port, timeoutSeconds: 0.5))
            {
                var clock = Stopwatch.StartNew();
                var exchange = client.Send("Start", new Fip.StartRequest()).Timeout(Wait).Wait();
                Assert.AreEqual(ErrorCode.Timeout, exchange.Error.Code);
                Assert.AreEqual("tests", exchange.Reply.Source, "the client reported the timeout");
                Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
            }
        }
    }
}
