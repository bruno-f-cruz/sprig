using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Sprig.ZeroMQ;
using Fip = Examples.Fip;

namespace Sprig.Tests
{
    /// <summary>RpcServer and RpcClient in one process, without workflows.</summary>
    [TestClass]
    public class RuntimeTests
    {
        static (Fip.FipProtocolServer server, Fip.FipProtocolClient client) Pair(double heartbeatSeconds = 0.2, double timeoutSeconds = 5)
        {
            var (rpc, events) = Ports.Pair();
            var server = new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromSeconds(heartbeatSeconds));
            var client = new Fip.FipProtocolClient("tests", new ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{events}"), TimeSpan.FromSeconds(timeoutSeconds));
            return (server, client);
        }

        /// <summary>Answers 'start' requests on the server the way Subscribe + Reply do.</summary>
        static IDisposable AnswerStart(RpcServer server)
        {
            var subscription = server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Request && m.Name == "Start")
                .Subscribe(m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" }));
            return new System.Reactive.Disposables.CompositeDisposable(subscription, server.Claim("Start"));
        }

        [TestMethod]
        public void ClientFollowsTheEventsAddressTheServerBound()
        {
            var (rpc, events) = Ports.Pair();
            var wrong = Ports.Free();
            while (wrong == rpc || wrong == events) wrong = Ports.Free();
            var transport = new ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{wrong}");
            using (var server = new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2)))
            using (var client = new Fip.FipProtocolClient("tests", transport, TimeSpan.FromSeconds(5)))
            {
                var heartbeat = client.Events(ManagedChannels.Heartbeat).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual("fip", heartbeat.Source);
                Assert.AreEqual($"tcp://localhost:{events}", transport.EventsAddress);
            }
        }

        [TestMethod]
        public void RequestAndReply()
        {
            var (server, client) = Pair();
            using (server)
            using (client)
            using (AnswerStart(server))
            {
                var reply = client.Request("Start", new Fip.StartRequest { FrameRateHz = 10 }).Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual("s1", (string)((JObject)reply.Payload)["SessionId"]);
                Assert.AreEqual("fip", reply.Source);
            }
        }

        [TestMethod]
        public void SendReturnsErrorsAsValues()
        {
            // The server waits longer than the client, so the client's timeout is the one that fires.
            var (rpc, events) = Ports.Pair();
            var server = new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2));
            var client = new Fip.FipProtocolClient("tests", new ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{events}"), TimeSpan.FromSeconds(0.5));
            using (server)
            using (client)
            {
                var notHandled = client.Send("Stop", new Empty()).Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual(ErrorCode.MethodNotFound, notHandled.Error.Code);
                Assert.AreEqual(notHandled.Request.Id, notHandled.Reply.Id);
                var claim = server.Claim("Measure"); // claimed, never answered: the client times out
                var timedOut = client.Send("Measure", new Fip.MeasureRequest()).Timeout(TimeSpan.FromSeconds(5)).Wait();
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
                var error = Assert.ThrowsException<RpcException>(() => client.Request("Stop", new Empty()).Timeout(TimeSpan.FromSeconds(5)).Wait());
                Assert.AreEqual(ErrorCode.MethodNotFound, error.Code);
            }
        }

        /// <summary>A restarted server numbers from 1 again; its events are not the old server's re-sent ones.</summary>
        [TestMethod]
        public void RestartedServerEventsAreNotDroppedAsDuplicates()
        {
            var (rpc, events) = Ports.Pair();
            Fip.FipProtocolServer Serve()
            {
                // NetMQ releases a closed socket's port in the background, so the second server may wait for it.
                for (var attempt = 0; ; attempt++)
                {
                    try { return new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2)); }
                    catch (InvalidOperationException) when (attempt < 40) { Thread.Sleep(50); }
                }
            }
            var server = Serve();
            try
            {
                using (var client = new Fip.FipProtocolClient("tests", new ZmqClientTransport($"tcp://localhost:{rpc}"), TimeSpan.FromSeconds(5)))
                {
                    var states = new System.Collections.Generic.List<(long seq, bool running)>();
                    var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                    using (lifecycle.Connect())
                    using (client.Events("State").Subscribe(m => { lock (states) states.Add((m.Seq, (bool)((JObject)m.Payload)["Running"])); }))
                    {
                        var first = lifecycle.Where(m => (string)((JObject)m.Payload)["State"] == "started").FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait();
                        Thread.Sleep(200);
                        server.Publish("State", new Fip.AcquisitionState { Running = false });
                        Thread.Sleep(200);
                        server.Dispose();
                        server = Serve();
                        server.Publish("State", new Fip.AcquisitionState { Running = true });
                        lifecycle.Where(m => (string)((JObject)m.Payload)["Instance"] != (string)((JObject)first.Payload)["Instance"]).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait();
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        while (clock.Elapsed < TimeSpan.FromSeconds(5)) { lock (states) if (states.Count == 2) break; Thread.Sleep(20); }
                        lock (states) CollectionAssert.AreEqual(new[] { (1L, false), (1L, true) }, states);
                    }
                }
            }
            finally
            {
                server.Dispose();
            }
        }

        [TestMethod]
        public void LifecycleStartedThenStopping()
        {
            var (server, client) = Pair();
            using (client)
            {
                var states = client.Events(ManagedChannels.Lifecycle).Select(m => (string)((JObject)m.Payload)["State"]).Replay();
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
                var payloads = client.Events(ManagedChannels.Heartbeat).Select(m => (JObject)m.Payload).Replay();
                using (payloads.Connect())
                {
                    var first = payloads.Take(1).Timeout(TimeSpan.FromSeconds(5)).Wait();
                    Assert.AreEqual(JTokenType.String, first["Code"].Type, "the code is sent as a string");
                    Assert.AreEqual("ok", (string)first["Code"]);
                    server.Publish(ManagedChannels.Heartbeat, new Heartbeat { Code = HeartbeatCode.Warning, Message = "hot" });
                    var repeats = payloads.Where(p => (string)p["Message"] == "hot").Take(3).ToList().Timeout(TimeSpan.FromSeconds(5)).Wait();
                    Assert.AreEqual(3, repeats.Count, "the status is re-sent every period");
                    Assert.IsTrue(repeats.All(p => (string)p["Code"] == "warning"), repeats[0].ToString());
                    Assert.AreEqual(HeartbeatCode.Warning, repeats[0].ToObject<Heartbeat>().Code);
                }
            }
        }

        [TestMethod]
        public void StoppingAnswersWaitingRequestsWithServerStopped()
        {
            var (server, client) = Pair(timeoutSeconds: 30);
            using (client)
            {
                var claim = server.Claim("Measure"); // claimed, never answered
                var pending = client.Request("Measure", new Fip.MeasureRequest()).Replay();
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
        public void RequestDuringStopFlushGetsServerStopped()
        {
            var (rpc, events) = Ports.Pair();
            var server = new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.Zero);
            using (var dealer = new NetMQ.Sockets.DealerSocket())
            using (AnswerStart(server))
            {
                dealer.Options.Linger = TimeSpan.Zero;
                dealer.Connect($"tcp://localhost:{rpc}");
                Thread.Sleep(200);
                var stopping = System.Threading.Tasks.Task.Run(() => server.Dispose());
                Thread.Sleep(100);
                Assert.IsFalse(stopping.IsCompleted);
                foreach (var name in new[] { "Start", ManagedChannels.Describe })
                {
                    var request = new JObject { ["kind"] = "request", ["name"] = name, ["id"] = name, ["source"] = "raw", ["payload"] = new JObject() };
                    NetMQ.OutgoingSocketExtensions.SendFrame(dealer, request.ToString());
                }
                var ids = new System.Collections.Generic.List<string>();
                for (var i = 0; i < 2; i++)
                {
                    Assert.IsTrue(NetMQ.ReceivingSocketExtensions.TryReceiveFrameString(dealer, TimeSpan.FromSeconds(2), out var json), "no reply");
                    var reply = JObject.Parse(json);
                    Assert.AreEqual("error", (string)reply["kind"]);
                    Assert.AreEqual(ErrorCode.ServerStopped, (string)reply["payload"]["code"]);
                    ids.Add((string)reply["id"]);
                }
                CollectionAssert.AreEquivalent(new[] { "Start", ManagedChannels.Describe }, ids);
                Assert.IsFalse(NetMQ.ReceivingSocketExtensions.TryReceiveFrameString(dealer, TimeSpan.FromMilliseconds(100), out _), "one response per request");
                Assert.IsTrue(stopping.Wait(TimeSpan.FromSeconds(5)));
            }
        }

        [TestMethod]
        public void ServerKnowsWhichClientsAreAlive()
        {
            var (server, client) = Pair(heartbeatSeconds: 0.2);
            using (server)
            {
                using (client)
                {
                    client.Events(ManagedChannels.Lifecycle).Take(1).Timeout(TimeSpan.FromSeconds(5)).Wait();
                    Thread.Sleep(900); // past 3 heartbeat periods: kept alive by '_alive'
                    var seen = server.Clients.Single(c => c.Name == "tests");
                    Assert.IsTrue(seen.Alive, seen.ToString());
                }
                Thread.Sleep(900);
                Assert.IsFalse(server.Clients.Single(c => c.Name == "tests").Alive, "gone after 3 silent periods");
            }
        }

        [TestMethod]
        public void RecorderWritesTheLayoutAndRefusesAnExistingFolder()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sprig-rec-" + Guid.NewGuid().ToString("N"));
            var (server, client) = Pair();
            using (client)
            {
                using (var recorder = Recorder.Attach(server, root))
                using (AnswerStart(server))
                {
                    client.Request("Start", new Fip.StartRequest { FrameRateHz = 5 }).Timeout(TimeSpan.FromSeconds(5)).Wait();
                    server.Publish("State", new Fip.AcquisitionState { Running = true });
                    Assert.AreEqual(System.IO.Path.Combine(root, "Fip"), recorder.Path);
                }
                server.Dispose();
            }
            var folder = System.IO.Path.Combine(root, "Fip");
            Assert.AreEqual(Fip.FipProtocolInfo.SpecYaml, System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "protocol.yml")));
            var rpc = System.IO.File.ReadAllLines(System.IO.Path.Combine(folder, "rpc.jsonl"));
            Assert.IsTrue(rpc.Any(l => l.Contains("\"direction\":\"in\"") && l.Contains("\"kind\":\"request\"")));
            Assert.IsTrue(rpc.Any(l => l.Contains("\"direction\":\"out\"") && l.Contains("\"kind\":\"reply\"")));
            Assert.IsTrue(System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "State.jsonl")).Contains("\"Running\":true"));
            Assert.IsTrue(System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "Lifecycle.jsonl")).Contains("started"), "starts from the retained state");
            var again = Pair();
            using (again.server)
            using (again.client)
            {
                Assert.ThrowsException<System.IO.IOException>(() => Recorder.Attach(again.server, root));
                Recorder.Attach(again.server, root, append: true).Dispose();
            }
            var session = JObject.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "session.json")));
            Assert.AreEqual(2, ((JArray)session["runs"]).Count);
            System.IO.Directory.Delete(root, true);
        }

        [TestMethod]
        public void RecorderClosesItsFilesBeforeDisposeReturns()
        {
            // An event tapped while the recorder disposes must not reopen a file after Dispose closed them:
            // the next recorder on the same folder could not open it, and the line would be lost.
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sprig-rec-" + Guid.NewGuid().ToString("N"));
            var (server, client) = Pair();
            var stop = false;
            using (client)
            using (server)
            {
                var publisher = new Thread(() =>
                {
                    var running = false;
                    while (!Volatile.Read(ref stop)) server.Publish("State", new Fip.AcquisitionState { Running = running = !running });
                });
                publisher.Start();
                try
                {
                    for (var i = 0; i < 200; i++)
                        Recorder.Attach(server, root, append: true).Dispose();
                }
                finally
                {
                    Volatile.Write(ref stop, true);
                    publisher.Join();
                }
            }
            var session = JObject.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Fip", "session.json")));
            Assert.AreEqual(200, ((JArray)session["runs"]).Count);
            System.IO.Directory.Delete(root, true); // fails while a file is still open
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
            Assert.ThrowsException<ObjectDisposedException>(() => server.Publish("State", new Fip.AcquisitionState()));
            Assert.ThrowsException<ObjectDisposedException>(() => server.Claim("Start"));
            Assert.ThrowsException<ObjectDisposedException>(() => client.Publish("LedPower", new Fip.LedPower()));
            server.Dispose(); // idempotent
        }
    }
}
