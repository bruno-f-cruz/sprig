using System;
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
    }
}
