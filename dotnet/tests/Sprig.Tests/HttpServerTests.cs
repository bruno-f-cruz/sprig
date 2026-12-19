using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Sprig.Http;
using Fip = Examples.Fip;

namespace Sprig.Tests
{
    /// <summary>The C# HTTP server, spoken to with a raw HttpClient as any HTTP client would.</summary>
    [TestClass]
    public class HttpServerTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        sealed class Served : IDisposable
        {
            public Served(string host = "localhost", double timeoutSeconds = 5)
            {
                Port = Ports.Free();
                Server = new Fip.FipProtocolServer("fip", new[] { new HttpServerTransport(host, Port) }, TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromSeconds(10));
                Http = new HttpClient(new HttpClientHandler { MaxConnectionsPerServer = 100 }) { BaseAddress = new Uri($"http://localhost:{Port}"), Timeout = TimeSpan.FromSeconds(10) };
            }

            public int Port { get; }
            public Fip.FipProtocolServer Server { get; }
            public HttpClient Http { get; }

            public void Dispose()
            {
                Server.Dispose();
                Http.Dispose();
            }
        }

        static HttpResponseMessage Post(HttpClient http, string path, string json, string id = null) => PostAsync(http, path, json, id).Result;

        static Task<HttpResponseMessage> PostAsync(HttpClient http, string path, string json, string id = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (id != null) request.Headers.Add("x-sprig-id", id);
            return http.SendAsync(request);
        }

        static JObject Body(HttpResponseMessage response) => JObject.Parse(response.Content.ReadAsStringAsync().Result);

        static IDisposable Answer(RpcServer server, string operation, Action<RawMessage> answer)
        {
            var subscription = server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Request && m.Name == operation)
                .Subscribe(answer);
            return new System.Reactive.Disposables.CompositeDisposable(subscription, server.Claim(operation));
        }

        /// <summary>Reads one SSE frame (up to the blank line) from a stream.</summary>
        /// <summary>
        /// Runs blocking test work on its own thread. On a 2-core net472 runner the pool starts with 2 workers and adds
        /// about one every half second, so test threads parked on the pool starve the server and net472's HttpClient,
        /// which starts every request on a pool thread.
        /// </summary>
        static Task<T> Background<T>(Func<T> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        static Task Background(Action work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        static string ReadFrame(StreamReader reader)
        {
            var frame = new StringBuilder();
            string line;
            while ((line = reader.ReadLine()) != null && line.Length > 0) frame.Append(line).Append('\n');
            return line == null && frame.Length == 0 ? null : frame.ToString();
        }

        static string NextFrame(StreamReader reader)
        {
            var frame = Background(() => ReadFrame(reader));
            Assert.IsTrue(frame.Wait(Wait), "no SSE frame");
            return frame.Result;
        }

        static StreamReader OpenEvents(HttpClient http, string channel)
        {
            var response = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/events/{channel}"), HttpCompletionOption.ResponseHeadersRead).Result;
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType.MediaType);
            return new StreamReader(response.Content.ReadAsStreamAsync().Result, Encoding.UTF8);
        }

        [TestMethod]
        public void DescribeReturnsManifest()
        {
            using (var s = new Served())
            {
                var response = s.Http.GetAsync("/describe").Result;
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var manifest = Body(response);
                Assert.AreEqual("Fip", (string)manifest["protocol"]);
                Assert.IsNull(manifest["kind"], "the body is the manifest, not a reply envelope");
                Assert.AreEqual($"http://localhost:{s.Port}", (string)manifest["bound"]["http"]);
                Assert.AreEqual(false, (bool)manifest["operations"]["Start"]["handled"]);
            }
        }

        [TestMethod]
        public void RpcReplyIs200()
        {
            using (var s = new Served())
            using (Answer(s.Server, "Start", m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" })))
            {
                var response = Post(s.Http, "/rpc/Start", "{\"FrameRateHz\": 10}", id: "abc123");
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var reply = Body(response);
                Assert.AreEqual("reply", (string)reply["kind"]);
                Assert.AreEqual("abc123", (string)reply["id"]);
                Assert.AreEqual("fip", (string)reply["source"]);
                Assert.AreEqual("s1", (string)reply["payload"]["SessionId"]);
            }
        }

        [TestMethod]
        public void DeclaredErrorIs409()
        {
            using (var s = new Served())
            using (Answer(s.Server, "Start", m => new Fip.StartCall(m).Fail("AlreadyRunning", "already running", new Fip.AlreadyRunning { SessionId = "s0" })))
            {
                var response = Post(s.Http, "/rpc/Start", "{}");
                Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
                var error = Body(response);
                Assert.AreEqual("error", (string)error["kind"]);
                Assert.AreEqual("AlreadyRunning", (string)error["payload"]["code"]);
                Assert.AreEqual("s0", (string)error["payload"]["data"]["SessionId"]);
            }
        }

        [TestMethod]
        public void UnknownOperationIs404()
        {
            using (var s = new Served())
            {
                var response = Post(s.Http, "/rpc/reset", "{}");
                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
                Assert.AreEqual(ErrorCode.MethodNotFound, (string)Body(response)["payload"]["code"]);
            }
        }

        [TestMethod]
        public void InvalidParamsIs422()
        {
            using (var s = new Served())
            using (Answer(s.Server, "Start", m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" })))
            {
                var response = Post(s.Http, "/rpc/Start", "{\"FrameRateHz\": \"fast\"}");
                Assert.AreEqual(422, (int)response.StatusCode);
                Assert.AreEqual(ErrorCode.InvalidParams, (string)Body(response)["payload"]["code"]);
            }
        }

        [TestMethod]
        public void UnreadableBodyIs400WithoutEnvelope()
        {
            using (var s = new Served())
            {
                var response = Post(s.Http, "/rpc/Start", "{not json");
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                StringAssert.DoesNotMatch(response.Content.ReadAsStringAsync().Result, new System.Text.RegularExpressions.Regex("\"kind\""));
            }
        }

        [TestMethod]
        public void BodyThatIsNotUtf8Is400()
        {
            using (var s = new Served())
            {
                var content = new ByteArrayContent(new byte[] { (byte)'{', (byte)'"', 0xff, 0xfe, (byte)'"', (byte)':', (byte)'1', (byte)'}' });
                var response = s.Http.PostAsync("/rpc/Start", content).Result;
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }

        [TestMethod]
        public void ConcurrentRequestsReachSubscribersOneAtATime()
        {
            using (var s = new Served())
            {
                var inside = 0;
                var overlapped = false;
                var subscription = s.Server.Messages.OfType<RawMessage>().Where(m => m.Name == "Start").Subscribe(m =>
                {
                    if (Interlocked.Increment(ref inside) > 1) overlapped = true;
                    Thread.Sleep(10);
                    Interlocked.Decrement(ref inside);
                    new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" });
                });
                using (subscription)
                using (s.Server.Claim("Start"))
                {
                    // Sent without a blocked thread each (see Background).
                    var calls = Enumerable.Range(0, 20).Select(_ => PostAsync(s.Http, "/rpc/Start", "{}")).ToArray();
                    Assert.IsTrue(Task.WaitAll(calls, TimeSpan.FromSeconds(10)), "not every request was answered");
                    Assert.IsTrue(calls.All(c => c.Result.StatusCode == HttpStatusCode.OK));
                    Assert.IsFalse(overlapped, "a subscriber was called while it was still handling another request");
                }
            }
        }

        /// <summary>Each farewell goes out at once, whichever transport is listed first; the stop takes one flush.</summary>
        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void StopOnZmqAndHttpTogetherAnswersBothAtOnce(bool zmqFirst)
        {
            var (rpc, events) = Ports.Pair();
            var port = Ports.Free();
            IServerTransport zmq = new Sprig.ZeroMQ.ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}");
            IServerTransport web = new HttpServerTransport("localhost", port);
            var server = new Fip.FipProtocolServer("fip", zmqFirst ? new[] { zmq, web } : new[] { web, zmq }, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            var client = new Fip.FipProtocolClient("tests", new Sprig.ZeroMQ.ZmqClientTransport($"tcp://localhost:{rpc}"), TimeSpan.FromSeconds(10));
            var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            try
            {
                var claim = server.Claim("Measure");
                var arrivals = 0;
                var bothArrived = new ManualResetEventSlim();
                using (server.Messages.Where(m => m.Name == "Measure").Subscribe(_ => { if (Interlocked.Increment(ref arrivals) == 2) bothArrived.Set(); }))
                {
                    var watch = new Stopwatch();
                    var overHttp = Background(() => { var r = Post(http, "/rpc/Measure", "{}"); return (r, at: watch.Elapsed); });
                    var overZmq = Background(() => { var r = client.Send("Measure", new Fip.MeasureRequest()).Wait(); return (r, at: watch.Elapsed); });
                    Assert.IsTrue(bothArrived.Wait(Wait), "the requests did not reach the server");

                    watch.Start();
                    var disposing = Background(() => server.Dispose());
                    Assert.IsTrue(Task.WaitAll(new Task[] { overHttp, overZmq }, Wait), "a pending request was not answered");
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, overHttp.Result.r.StatusCode);
                    Assert.AreEqual(ErrorCode.ServerStopped, (string)Body(overHttp.Result.r)["payload"]["code"]);
                    Assert.AreEqual(ErrorCode.ServerStopped, overZmq.Result.r.Error.Code);
                    foreach (var at in new[] { overHttp.Result.at, overZmq.Result.at })
                        Assert.IsTrue(at < TimeSpan.FromMilliseconds(300), $"answered {at.TotalMilliseconds:0} ms into the stop");
                    Assert.IsTrue(disposing.Wait(Wait), "Dispose did not finish");
                    Assert.IsTrue(watch.Elapsed < TimeSpan.FromMilliseconds(1500), $"the stop took {watch.ElapsedMilliseconds} ms");
                }
                claim.Dispose();
            }
            finally
            {
                server.Dispose();
                client.Dispose();
                http.Dispose();
            }
        }

        [TestMethod]
        public void TimeoutIs504()
        {
            using (var s = new Served(timeoutSeconds: 0.3))
            using (s.Server.Claim("Measure"))
            {
                var response = Post(s.Http, "/rpc/Measure", "{}");
                Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
                Assert.AreEqual(ErrorCode.Timeout, (string)Body(response)["payload"]["code"]);
            }
        }

        [TestMethod]
        public void EventsStreamStartsWithRetained()
        {
            using (var s = new Served())
            {
                var reader = OpenEvents(s.Http, "Heartbeat");
                var frame = NextFrame(reader);
                StringAssert.StartsWith(frame, "id: 1\nevent: Heartbeat\ndata: {");
                var data = JObject.Parse(frame.Split('\n')[2].Substring("data: ".Length));
                Assert.AreEqual("event", (string)data["kind"]);
                Assert.AreEqual(1L, (long)data["seq"]);

                s.Server.Publish(ManagedChannels.Heartbeat, new Heartbeat { Code = HeartbeatCode.Warning, Message = "live" });
                var live = Background(() => ReadFrame(reader));
                Assert.IsTrue(live.Wait(Wait), "no live event");
                StringAssert.StartsWith(live.Result, "id: 2\nevent: Heartbeat\ndata: {");
                StringAssert.Contains(live.Result, "\"live\"");
            }
        }

        [TestMethod]
        public void EventsStreamWithoutRetainedOpensAtOnce()
        {
            using (var s = new Served())
            {
                var opened = Background(() => OpenEvents(s.Http, "Frames"));
                Assert.IsTrue(opened.Wait(Wait), "no response headers before the first event");
                Assert.AreEqual(":\n", NextFrame(opened.Result), "an SSE comment opens the stream");
                s.Server.Publish("Frames", new Fip.FrameStats { Fps = 20, FramesAcquired = 3 });
                var frame = Background(() => ReadFrame(opened.Result));
                Assert.IsTrue(frame.Wait(Wait), "no event");
                StringAssert.StartsWith(frame.Result, "id: 1\nevent: Frames\ndata: {");
            }
        }

        [TestMethod]
        public void NotificationIs202AndReachesServer()
        {
            using (var s = new Served())
            {
                var received = s.Server.Messages.OfType<RawMessage>().Where(m => m.Kind == MessageKind.Notification).FirstAsync().Timeout(Wait).ToTask();
                var request = new HttpRequestMessage(HttpMethod.Post, "/events/LedPower") { Content = new StringContent("{\"Led\": \"green\", \"PowerPercent\": 40}", Encoding.UTF8, "application/json") };
                request.Headers.Add("x-sprig-seq", "7");
                request.Headers.Add("x-sprig-source", "tests");
                var response = s.Http.SendAsync(request).Result;
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
                var message = received.Result;
                Assert.AreEqual("LedPower", message.Name);
                Assert.AreEqual(7L, message.Seq);
                Assert.AreEqual("tests", message.Source);
                Assert.AreEqual(40, (int)message.Payload["PowerPercent"]);

                var alive = Post(s.Http, "/events/_Alive", "{}");
                Assert.AreEqual(HttpStatusCode.Accepted, alive.StatusCode);
            }
        }

        [TestMethod]
        public void LoopbackIpAndLocalhostBothServed()
        {
            foreach (var host in new[] { "localhost", "LOCALHOST", "127.0.0.1" })
            {
                using (var s = new Served(host))
                {
                    foreach (var name in new[] { "localhost", "127.0.0.1" })
                    {
                        var response = s.Http.GetAsync($"http://{name}:{s.Port}/describe").Result;
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"bound {host}, called {name}");
                        Assert.AreEqual($"http://{host}:{s.Port}", (string)Body(response)["bound"]["http"]);
                    }
                }
            }
        }

        [TestMethod]
        public void StopAnswersRunningAnd503DuringFlush()
        {
            var s = new Served();
            try
            {
                var claim = s.Server.Claim("Measure");
                var arrived = s.Server.Messages.FirstAsync(m => m.Name == "Measure").Timeout(Wait).ToTask();
                var lifecycle = OpenEvents(s.Http, "Lifecycle");
                StringAssert.Contains(NextFrame(lifecycle), "\"started\"");
                var running = Background(() => Post(s.Http, "/rpc/Measure", "{}"));
                arrived.Wait();

                var watch = Stopwatch.StartNew();
                var disposing = Background(() => s.Server.Dispose());
                Assert.IsTrue(running.Wait(Wait), "the running request was not answered");
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, running.Result.StatusCode);
                Assert.AreEqual(ErrorCode.ServerStopped, (string)Body(running.Result)["payload"]["code"]);
                StringAssert.Contains(NextFrame(lifecycle), "\"stopping\"");
                var end = Background(() => (frame: ReadFrame(lifecycle), at: watch.Elapsed));

                Thread.Sleep(200);
                Assert.IsFalse(disposing.IsCompleted, "the server stays up for the flush");
                var late = Post(s.Http, "/rpc/Start", "{}");
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, late.StatusCode);
                Assert.AreEqual(ErrorCode.ServerStopped, (string)Body(late)["payload"]["code"]);

                Assert.IsTrue(end.Wait(Wait), "the event stream did not end");
                Assert.IsNull(end.Result.frame);
                Assert.IsTrue(end.Result.at >= TimeSpan.FromMilliseconds(450), $"the stream ended {end.Result.at.TotalMilliseconds:0} ms into the stop, before the flush");
                Assert.IsTrue(disposing.Wait(Wait), "Dispose did not finish");
                claim.Dispose();
            }
            finally
            {
                s.Dispose();
            }
        }
    }
}
