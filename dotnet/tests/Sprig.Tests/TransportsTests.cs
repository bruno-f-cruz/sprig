using System;
using System.Reactive.Linq;
using Bonsai.Sprig;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sprig;
using Sprig.ZeroMQ;

namespace Sprig.Tests
{
    [TestClass]
    public class TransportsTests
    {
        static readonly EndpointDefaults Spec = new EndpointDefaults(6555, 6556, null);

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
            var client = Assert.ThrowsException<ArgumentException>(() => Transports.ForClient("http://rig-3", Spec));
            StringAssert.Contains(client.Message, "zmq://");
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
