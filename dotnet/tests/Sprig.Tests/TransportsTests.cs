using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bonsai.Sprig;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sprig;
using Sprig.Http;
using Sprig.ZeroMQ;

namespace Sprig.Tests
{
    [TestClass]
    public class TransportsTests
    {
        static readonly EndpointDefaults Spec = new EndpointDefaults(6555, 6556, 6557);

        static string[] Bound(IServerTransport transport)
        {
            var bound = ((ZmqServerTransport)transport).Bound;
            return new[] { bound["zmq.rpc"], bound["zmq.events"] };
        }

        [TestMethod]
        public void ServerDefaultsToSpecPorts()
        {
            var transports = Transports.ForServer("zmq://*", Spec);
            Assert.AreEqual(1, transports.Length);
            CollectionAssert.AreEqual(new[] { "tcp://*:6555", "tcp://*:6556" }, Bound(transports[0]));
        }

        [TestMethod]
        public void ServerExplicitPorts()
        {
            var transports = Transports.ForServer("zmq://*:7000?events=7001", Spec);
            CollectionAssert.AreEqual(new[] { "tcp://*:7000", "tcp://*:7001" }, Bound(transports[0]));
        }

        [TestMethod]
        public void ServerSeveralAddresses()
        {
            var transports = Transports.ForServer("zmq://*:7000, zmq://127.0.0.1:7100", Spec);
            Assert.AreEqual(2, transports.Length);
            CollectionAssert.AreEqual(new[] { "tcp://*:7000", "tcp://*:6556" }, Bound(transports[0]));
            CollectionAssert.AreEqual(new[] { "tcp://127.0.0.1:7100", "tcp://127.0.0.1:6556" }, Bound(transports[1]));
        }

        [TestMethod]
        public void ServerSeveralAddressesTellsEachClientItsOwnEventsAddress()
        {
            var (rpcA, eventsA) = Ports.Pair();
            var (rpcB, eventsB) = Ports.Pair();
            var transports = Transports.ForServer($"zmq://*:{rpcA}?events={eventsA}, zmq://127.0.0.1:{rpcB}?events={eventsB}", Spec);
            using (var server = new Examples.Fip.FipProtocolServer("fip", transports, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2)))
            {
                foreach (var (rpc, events) in new[] { (rpcA, eventsA), (rpcB, eventsB) })
                {
                    var transport = (ZmqClientTransport)Transports.ForClient($"zmq://127.0.0.1:{rpc}", Spec);
                    using (var client = new Examples.Fip.FipProtocolClient("tests", transport, TimeSpan.FromSeconds(5)))
                    {
                        var heartbeat = client.Events(ManagedChannels.Heartbeat).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait();
                        Assert.AreEqual("fip", heartbeat.Source);
                        Assert.AreEqual($"tcp://127.0.0.1:{events}", transport.EventsAddress);
                    }
                }
            }
        }

        [TestMethod]
        public void ClientDefaultsToSpecPort()
        {
            var transport = (ZmqClientTransport)Transports.ForClient("zmq://rig-3", Spec);
            Assert.AreEqual("tcp://rig-3:6555", transport.RpcAddress);
            Assert.IsNull(transport.EventsAddress);
        }

        [TestMethod]
        public void ClientExplicitPort()
        {
            var transport = (ZmqClientTransport)Transports.ForClient("zmq://rig-3:7000", Spec);
            Assert.AreEqual("tcp://rig-3:7000", transport.RpcAddress);
        }

        [TestMethod]
        public void UnknownSchemeFails()
        {
            var server = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer("tcp://*:5555", Spec));
            StringAssert.Contains(server.Message, "zmq://");
            StringAssert.Contains(server.Message, "http://");
            var client = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("tcp://rig-3", Spec));
            StringAssert.Contains(client.Message, "zmq://");
            StringAssert.Contains(client.Message, "http://");
        }

        [TestMethod]
        public void HttpClientDefaultsToSpecPort()
        {
            var transport = (HttpClientTransport)Transports.ForClient("http://rig-3", Spec);
            Assert.AreEqual("http://rig-3:6557", transport.BaseUrl);
            var explicitPort = (HttpClientTransport)Transports.ForClient("HTTP://rig-3:7002/", Spec);
            Assert.AreEqual("http://rig-3:7002", explicitPort.BaseUrl);
            var e = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("http://rig-3", new EndpointDefaults(6555, 6556, null)));
            StringAssert.Contains(e.Message, "http://rig-3");
        }

        [TestMethod]
        public void HttpServerDefaultsToSpecPort()
        {
            var transports = Transports.ForServer("http://*", Spec);
            Assert.AreEqual(1, transports.Length);
            Assert.IsInstanceOfType(transports[0], typeof(HttpServerTransport));
            Assert.AreEqual("http://*:6557", transports[0].Bound["http"]);
        }

        [TestMethod]
        public void ServerZmqAndHttpTogether()
        {
            var transports = Transports.ForServer("zmq://*:7000?events=7001, http://localhost:7002", Spec);
            Assert.AreEqual(2, transports.Length);
            CollectionAssert.AreEqual(new[] { "tcp://*:7000", "tcp://*:7001" }, Bound(transports[0]));
            Assert.AreEqual("http://localhost:7002", transports[1].Bound["http"]);
        }

        [TestMethod]
        public void HttpMissingPortWithoutDefaultFails()
        {
            var e = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer("http://localhost", new EndpointDefaults(6555, 6556, null)));
            StringAssert.Contains(e.Message, "http://localhost");
            StringAssert.Contains(e.Message, "http port");
        }

        [TestMethod]
        public void UrlAclHintNamesNetsh()
        {
            var message = HttpServerTransport.AccessDenied("http://+:7002/").Message;
            StringAssert.Contains(message, "netsh http add urlacl url=http://+:7002/");
            StringAssert.Contains(message, "run as administrator");
        }

        [TestMethod]
        public void MissingPortWithoutDefaultFails()
        {
            var none = new EndpointDefaults(null, null, null);
            var server = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer("zmq://*", none));
            StringAssert.Contains(server.Message, "zmq://*");
            var client = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("zmq://rig-3", none));
            StringAssert.Contains(client.Message, "zmq://rig-3");
        }

        [TestMethod]
        public void SchemeIsCaseInsensitive()
        {
            var transport = (ZmqClientTransport)Transports.ForClient("ZMQ://rig-3", Spec);
            Assert.AreEqual("tcp://rig-3:6555", transport.RpcAddress);
        }

        [TestMethod]
        public void BracketedIpv6WithoutPortUsesDefault()
        {
            var bare = (ZmqClientTransport)Transports.ForClient("zmq://[::1]", Spec);
            Assert.AreEqual("tcp://[::1]:6555", bare.RpcAddress);
            var explicitPort = (ZmqClientTransport)Transports.ForClient("zmq://[::1]:7000", Spec);
            Assert.AreEqual("tcp://[::1]:7000", explicitPort.RpcAddress);
        }

        [TestMethod]
        public void NullOrEmptyAddressFailsTheSameWay()
        {
            var empty = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("", Spec));
            var none = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient(null, Spec));
            Assert.AreEqual(empty.Message, none.Message);
            var emptyServer = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer("", Spec));
            var nullServer = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer(null, Spec));
            Assert.AreEqual(emptyServer.Message, nullServer.Message);
        }

        [TestMethod]
        public void EmptyServerEntriesAreSkipped()
        {
            Assert.AreEqual(1, Transports.ForServer("zmq://*,", Spec).Length);
            Assert.ThrowsException<ArgumentException>(() => Transports.ForServer(" , ", Spec));
        }

        /// <summary>Holds each request on the poller thread until released, then replies to it.</summary>
        sealed class SlowServerHost : IServerHost
        {
            public IServerTransport Transport;
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            public Exception ReplyError;

            public void OnRequest(object peer, string json)
            {
                Entered.Set();
                Release.Wait();
                try { Transport.SendReply(peer, json); }
                catch (Exception e) { ReplyError = e; }
            }

            public string Retained(string channel) => null;
        }

        sealed class SilentClientHost : IClientHost
        {
            public bool IsPending(string requestId) => true;
            public TimeSpan Timeout => TimeSpan.Zero;
            public IReadOnlyCollection<string> EventChannels => new string[0];
            public void OnReply(string json) { }
            public void OnEvent(string json) { }
        }

        [TestMethod]
        public void ReplyFromAHandlerRunningWhileTheServerIsDisposedIsDropped()
        {
            var (rpc, events) = Ports.Pair();
            var host = new SlowServerHost();
            var server = new ZmqServerTransport($"tcp://127.0.0.1:{rpc}", $"tcp://127.0.0.1:{events}");
            host.Transport = server;
            server.Start(host);
            var client = new ZmqClientTransport($"tcp://127.0.0.1:{rpc}");
            client.Start(new SilentClientHost());
            try
            {
                client.Send("{}", null);
                Assert.IsTrue(host.Entered.Wait(TimeSpan.FromSeconds(5)), "the request never reached the server");

                // Dispose marks the transport closed, then waits for the poller to finish the running handler.
                var disposing = Task.Run(() => server.Dispose());
                Assert.IsFalse(disposing.Wait(TimeSpan.FromMilliseconds(200)), "Dispose must wait for the running handler");
                host.Release.Set(); // the handler now replies to a closed transport
                Assert.IsTrue(disposing.Wait(TimeSpan.FromSeconds(5)), "Dispose did not finish");
                Assert.IsNull(host.ReplyError, $"a reply after close must be dropped, not fail: {host.ReplyError}");
            }
            finally
            {
                host.Release.Set();
                server.Dispose();
                client.Dispose();
            }
        }

        [TestMethod]
        public void SendsAfterDisposeAreDropped()
        {
            var (rpc, events) = Ports.Pair();
            var server = new ZmqServerTransport($"tcp://127.0.0.1:{rpc}", $"tcp://127.0.0.1:{events}");
            server.Start(new SlowServerHost { Transport = server });
            var client = new ZmqClientTransport($"tcp://127.0.0.1:{rpc}");
            client.Start(new SilentClientHost());
            server.Dispose();
            client.Dispose();
            server.SendReply(Convert.ToBase64String(new byte[] { 1 }), "{}");
            server.SendEvent("State", "{}");
            client.Send("{}", null);
        }

        [TestMethod]
        public void MissingPortErrorNamesThePort()
        {
            var rpc = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("zmq://rig-3", new EndpointDefaults(null, 1, null)));
            StringAssert.Contains(rpc.Message, "rpc port");
            var events = Assert.ThrowsException<ArgumentException>(() => Transports.ForServer("zmq://*", new EndpointDefaults(1, null, null)));
            StringAssert.Contains(events.Message, "events port");
        }
    }
}
