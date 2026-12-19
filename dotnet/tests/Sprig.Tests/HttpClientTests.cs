using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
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

        static Fip.FipProtocolClient Connect(int port, double timeoutSeconds = 5, string host = "localhost") =>
            new Fip.FipProtocolClient("tests", new HttpClientTransport($"http://{host}:{port}"), TimeSpan.FromSeconds(timeoutSeconds));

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

        /// <summary>Collects this process's trace warnings that mention one server address.</summary>
        sealed class Warnings : TraceListener
        {
            readonly string address;
            readonly List<string> lines = new List<string>();

            public Warnings(string address)
            {
                this.address = address;
                Trace.Listeners.Add(this);
            }

            public string[] Lines
            {
                get { lock (lines) return lines.ToArray(); }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                if (eventType != TraceEventType.Warning || message == null || !message.Contains(address)) return;
                lock (lines) lines.Add(message);
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args) =>
                TraceEvent(eventCache, source, eventType, id, args == null || args.Length == 0 ? format : string.Format(format, args));

            public override void Write(string message) { }

            public override void WriteLine(string message) { }

            protected override void Dispose(bool disposing)
            {
                Trace.Listeners.Remove(this);
                base.Dispose(disposing);
            }
        }

        static void Publish(RpcServer server, params bool[] running)
        {
            foreach (var value in running) server.Publish("State", new Fip.AcquisitionState { Running = value });
        }

        static void WaitFor(Func<bool> condition, string message)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > Wait) Assert.Fail(message);
                System.Threading.Thread.Sleep(20);
            }
        }

        /// <summary>
        /// The old server numbered State 1..3; the new one numbers from 1 again. A State subscription open across
        /// the restart sees the new server's retained value and its live events.
        /// </summary>
        [TestMethod]
        public void ReconnectsAfterServerRestart()
        {
            var port = Ports.Free();
            var server = Serve(port);
            Publish(server, false);
            try
            {
                using (var warnings = new Warnings($"http://localhost:{port}"))
                using (var client = Connect(port))
                {
                    var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                    var states = new List<(long seq, bool running)>();
                    using (lifecycle.Connect())
                    using (client.Events("State").Subscribe(m => { lock (states) states.Add((m.Seq, (bool)((JObject)m.Payload)["Running"])); }))
                    {
                        var first = lifecycle.Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                        WaitFor(() => { lock (states) return states.Count == 1; }, "the first server's retained State");
                        Publish(server, false, false);
                        WaitFor(() => { lock (states) return states.Count == 3; }, "the first server's State events");
                        server.Dispose();
                        lifecycle.Where(m => State(m) == "stopping").FirstAsync().Timeout(Wait).Wait();
                        System.Threading.Thread.Sleep(2000); // the streams end after the flush and reconnect meanwhile
                        server = Serve(port);
                        Publish(server, true);
                        var second = lifecycle.Where(m => State(m) == "started" && Instance(m) != Instance(first)).FirstAsync().Timeout(Wait).Wait();
                        Assert.AreNotEqual(Instance(first), Instance(second));
                        var seen = new List<string>();
                        using (lifecycle.Subscribe(m => seen.Add(State(m)))) { }
                        CollectionAssert.DoesNotContain(seen, "lost", "a stopped server is stopping, not lost: " + string.Join(", ", seen));
                        WaitFor(() => { lock (states) return states.Count == 4; }, "the new server's retained State (seq 1) never arrived");
                        Publish(server, false);
                        WaitFor(() => { lock (states) return states.Count == 5; }, "the new server's live State (seq 2) never arrived");
                        lock (states) CollectionAssert.AreEqual(new[] { (1L, false), (2L, false), (3L, false), (1L, true), (2L, false) }, states);
                        // HTTP.sys holds a reconnect to the stopped port until a listener registers again, so the outage may log nothing.
                        Assert.IsTrue(warnings.Lines.Length <= 1, "at most one warning per outage: " + string.Join(" | ", warnings.Lines));
                    }
                }
            }
            finally
            {
                server.Dispose();
            }
        }

        /// <summary>A server that dies without saying stopping: the client reports lost, then the new instance and its values.</summary>
        [TestMethod]
        public void ReportsTheNewInstanceAfterACrash()
        {
            var port = Ports.Free();
            var crashing = new HttpServerTransport("localhost", port);
            var first = new Fip.FipProtocolServer("fip", new[] { crashing }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2));
            Fip.FipProtocolServer second = null;
            try
            {
                Publish(first, false);
                using (var client = Connect(port))
                {
                    var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                    using (lifecycle.Connect())
                    {
                        var before = lifecycle.Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                        Assert.IsFalse((bool)((JObject)client.Events("State").FirstAsync().Timeout(Wait).Wait().Payload)["Running"]);
                        crashing.Dispose();
                        lifecycle.Where(m => State(m) == "lost").FirstAsync().Timeout(Wait).Wait();
                        second = Serve(port);
                        Publish(second, true);
                        var after = lifecycle.Where(m => State(m) == "started" && Instance(m) != Instance(before)).FirstAsync().Timeout(Wait).Wait();
                        Assert.AreEqual(second.Instance, Instance(after));
                        var state = client.Events("State").Where(m => (bool)((JObject)m.Payload)["Running"]).FirstAsync().Timeout(Wait).Wait();
                        Assert.AreEqual(1, state.Seq, "the new server's State seq 1 is not the old server's seq 1");
                    }
                }
            }
            finally
            {
                second?.Dispose();
                first.Dispose();
            }
        }

        /// <summary>Forwards TCP to the server; can freeze the connections it has, which then neither carry data nor close.</summary>
        sealed class StallingProxy : IDisposable
        {
            readonly System.Net.Sockets.TcpListener listener;
            readonly int target;
            readonly List<Pipe> pipes = new List<Pipe>();

            sealed class Pipe
            {
                public volatile bool Stalled;
                public volatile bool Events; // a request on it opened an event stream, which holds it from then on
                public System.Net.Sockets.TcpClient A, B;
            }

            public StallingProxy(int target)
            {
                this.target = target;
                listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                Task.Run(Accept);
            }

            public int Port { get; }

            public void StallExisting()
            {
                lock (pipes) foreach (var pipe in pipes) pipe.Stalled = true;
            }

            /// <summary>Freezes the event streams only: the server goes silent while requests still flow.</summary>
            public void StallEventStreams()
            {
                lock (pipes) foreach (var pipe in pipes) if (pipe.Events) pipe.Stalled = true;
            }

            async Task Accept()
            {
                while (true)
                {
                    System.Net.Sockets.TcpClient a;
                    try { a = await listener.AcceptTcpClientAsync(); }
                    catch (Exception) { return; }
                    var b = new System.Net.Sockets.TcpClient();
                    await b.ConnectAsync(System.Net.IPAddress.Loopback, target);
                    var pipe = new Pipe { A = a, B = b };
                    lock (pipes) pipes.Add(pipe);
                    _ = Pump(pipe, a.GetStream(), b.GetStream(), inspect: true);
                    _ = Pump(pipe, b.GetStream(), a.GetStream(), inspect: false);
                }
            }

            static async Task Pump(Pipe pipe, System.IO.Stream from, System.IO.Stream to, bool inspect)
            {
                var buffer = new byte[8192];
                try
                {
                    int n;
                    while ((n = await from.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        if (inspect && Encoding.ASCII.GetString(buffer, 0, n).StartsWith("GET /events/", StringComparison.Ordinal)) pipe.Events = true;
                        if (!pipe.Stalled) await to.WriteAsync(buffer, 0, n);
                    }
                }
                catch (Exception) { }
                if (pipe.Stalled) return;
                pipe.A.Close();
                pipe.B.Close();
            }

            public void Dispose()
            {
                listener.Stop();
                lock (pipes) foreach (var pipe in pipes) { pipe.A.Close(); pipe.B.Close(); }
            }
        }

        /// <summary>Connections that stop carrying data without closing are replaced once the heartbeat goes silent.</summary>
        [TestMethod]
        public void ReopensStreamsThatGoSilent()
        {
            var port = Ports.Free();
            using (var server = Serve(port))
            using (var proxy = new StallingProxy(port))
            using (AnswerStart(server))
            using (var warnings = new Warnings($"http://127.0.0.1:{proxy.Port}"))
            using (var client = Connect(proxy.Port, host: "127.0.0.1"))
            {
                var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                using (lifecycle.Connect())
                {
                    var started = lifecycle.Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                    client.Events(ManagedChannels.Heartbeat).Skip(1).FirstAsync().Timeout(Wait).Wait();
                    System.Threading.Thread.Sleep(300); // every stream's connection is open
                    proxy.StallExisting();
                    lifecycle.Where(m => State(m) == "lost").FirstAsync().Timeout(Wait).Wait();
                    var back = lifecycle.SkipWhile(m => State(m) != "lost").Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                    Assert.AreEqual(Instance(started), Instance(back), "the same server, heard again");
                    Assert.AreEqual(1, warnings.Lines.Length, "one warning for the outage, not one per stream: " + string.Join(" | ", warnings.Lines));
                    Assert.AreEqual("s1", (string)((JObject)client.Request("Start", new Fip.StartRequest()).Timeout(Wait).Wait().Payload)["SessionId"]);
                }
            }
        }

        /// <summary>The server is live but silent while it works on a request: the lost client still gets the reply.</summary>
        [TestMethod]
        public void RequestInFlightAcrossLostGetsItsReply()
        {
            var port = Ports.Free();
            using (var server = Serve(port))
            using (var proxy = new StallingProxy(port))
            using (var client = Connect(proxy.Port, host: "127.0.0.1"))
            using (server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Request && m.Name == "Start")
                .Subscribe(m => Task.Delay(1500).ContinueWith(_ => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "slow" }))))
            using (server.Claim("Start"))
            {
                var lifecycle = client.Events(ManagedChannels.Lifecycle).Replay();
                using (lifecycle.Connect())
                {
                    lifecycle.Where(m => State(m) == "started").FirstAsync().Timeout(Wait).Wait();
                    client.Events(ManagedChannels.Heartbeat).Skip(1).FirstAsync().Timeout(Wait).Wait();
                    System.Threading.Thread.Sleep(300); // every stream's connection is open
                    var call = client.Send("Start", new Fip.StartRequest()).ToTask();
                    proxy.StallEventStreams();
                    lifecycle.Where(m => State(m) == "lost").FirstAsync().Timeout(Wait).Wait();
                    Assert.IsFalse(call.IsCompleted, "the reply came before the client reported lost; the test needs a slower handler");
                    Assert.IsTrue(call.Wait(Wait), "no outcome");
                    Assert.IsNull(call.Result.Error, $"the request failed: {call.Result.Error?.Code} {call.Result.Error?.Message}");
                    Assert.AreEqual("slow", (string)((JObject)call.Result.Reply.Payload)["SessionId"]);
                }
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
