using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Fip = Examples.Fip;

namespace ComRx.Tests
{
    /// <summary>RpcServer and RpcClient in one process, without workflows.</summary>
    [TestClass]
    public class RuntimeTests
    {
        static int nextPort = 48100 + (System.Diagnostics.Process.GetCurrentProcess().Id % 50) * 40;

        static (Fip.FipProtocolServer server, Fip.FipProtocolClient client) Pair(double heartbeatSeconds = 0.2, double timeoutSeconds = 5)
        {
            var p = Interlocked.Add(ref nextPort, 2);
            var server = new Fip.FipProtocolServer("fip", $"tcp://*:{p}", $"tcp://*:{p + 1}", TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromSeconds(heartbeatSeconds));
            var client = new Fip.FipProtocolClient("tests", $"tcp://localhost:{p}", $"tcp://localhost:{p + 1}", TimeSpan.FromSeconds(timeoutSeconds));
            return (server, client);
        }

        /// <summary>Answers 'start' requests on the server the way Parse + Reply do.</summary>
        static IDisposable AnswerStart(RpcServer server)
        {
            var subscription = server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Request && m.Name == "start")
                .Subscribe(m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" }));
            return new System.Reactive.Disposables.CompositeDisposable(subscription, server.Claim("start"));
        }

        [TestMethod]
        public void RequestAndReply()
        {
            var (server, client) = Pair();
            using (server)
            using (client)
            using (AnswerStart(server))
            {
                var reply = client.Request("start", new Fip.StartRequest { FrameRateHz = 10 }).Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual("s1", (string)((JObject)reply.Payload)["session_id"]);
                Assert.AreEqual("fip", reply.Source);
            }
        }

        [TestMethod]
        public void SendReturnsErrorsAsValues()
        {
            var (server, client) = Pair(timeoutSeconds: 0.5);
            using (server)
            using (client)
            {
                var notHandled = client.Send("stop", new Empty()).Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual(ErrorCode.MethodNotFound, notHandled.Error.Code);
                Assert.AreEqual(notHandled.Request.Id, notHandled.Reply.Id);
                var claim = server.Claim("measure"); // claimed, never answered: the client times out
                var timedOut = client.Send("measure", new Fip.MeasureRequest()).Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual(ErrorCode.Timeout, timedOut.Error.Code);
                Assert.AreEqual("tests", timedOut.Reply.Source, "the client reported the timeout");
                claim.Dispose();
            }
        }

        [TestMethod]
        public void UnclaimedOperationsGetMethodNotFound()
        {
            var (server, client) = Pair();
            using (server)
            using (client)
            {
                var error = Assert.ThrowsException<RpcException>(() => client.Request("stop", new Empty()).Timeout(TimeSpan.FromSeconds(5)).Wait());
                Assert.AreEqual(ErrorCode.MethodNotFound, error.Code);
            }
        }

        [TestMethod]
        public void LifecycleStartedThenStopping()
        {
            var (server, client) = Pair();
            using (client)
            {
                var states = client.Events(ManagedChannels.Lifecycle).Select(m => (string)((JObject)m.Payload)["state"]).Replay();
                using (states.Connect())
                {
                    Assert.AreEqual("started", states.Take(1).Timeout(TimeSpan.FromSeconds(5)).Wait());
                    Assert.AreEqual(true, client.IsAlive);
                    Thread.Sleep(200);
                    server.Dispose();
                    Assert.AreEqual("stopping", states.Where(s => s != "started").Take(1).Timeout(TimeSpan.FromSeconds(5)).Wait());
                    Assert.AreEqual(false, client.IsAlive);
                }
            }
        }

        [TestMethod]
        public void HeartbeatsRepeatTheLatestStatus()
        {
            var (server, client) = Pair(heartbeatSeconds: 0.1);
            using (server)
            using (client)
            {
                var messages = client.Events(ManagedChannels.Heartbeat).Select(m => (string)((JObject)m.Payload)["message"]).Replay();
                using (messages.Connect())
                {
                    messages.Take(1).Timeout(TimeSpan.FromSeconds(5)).Wait();
                    server.Publish(ManagedChannels.Heartbeat, new Heartbeat { Code = HeartbeatCode.Warning, Message = "hot" });
                    var repeats = messages.Where(m => m == "hot").Take(3).ToList().Timeout(TimeSpan.FromSeconds(5)).Wait();
                    Assert.AreEqual(3, repeats.Count, "the status is re-sent every period");
                }
            }
        }

        [TestMethod]
        public void StoppingAnswersWaitingRequestsWithServerStopped()
        {
            var (server, client) = Pair(timeoutSeconds: 30);
            using (client)
            {
                var claim = server.Claim("measure"); // claimed, never answered
                var pending = client.Request("measure", new Fip.MeasureRequest()).Replay();
                using (pending.Connect())
                {
                    Thread.Sleep(300);
                    server.Dispose();
                    var error = Assert.ThrowsException<RpcException>(() => pending.Timeout(TimeSpan.FromSeconds(5)).Wait());
                    Assert.AreEqual(ErrorCode.ServerStopped, error.Code);
                }
                claim.Dispose();
            }
        }

        [TestMethod]
        public void LifecycleCannotBePublishedByUsers()
        {
            var (server, client) = Pair();
            using (server)
            using (client)
                Assert.ThrowsException<InvalidOperationException>(() => server.Publish(ManagedChannels.Lifecycle, new Lifecycle()));
        }

        [TestMethod]
        public void DisposedEndpointsThrow()
        {
            var (server, client) = Pair();
            server.Dispose();
            client.Dispose();
            Assert.ThrowsException<ObjectDisposedException>(() => server.Publish("state", new Fip.AcquisitionState()));
            Assert.ThrowsException<ObjectDisposedException>(() => server.Claim("start"));
            Assert.ThrowsException<ObjectDisposedException>(() => client.Publish("led_power", new Fip.LedPower()));
            server.Dispose(); // idempotent
        }
    }
}
