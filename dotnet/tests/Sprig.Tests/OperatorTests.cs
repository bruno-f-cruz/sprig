using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using Bonsai.Sprig;
using Bonsai.Dag;
using Bonsai.Expressions;
using Examples.Rig;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Fip = Examples.Fip;
using Df = Examples.Behavior;
using Node = Bonsai.Dag.Node<Bonsai.Expressions.ExpressionBuilder, Bonsai.Expressions.ExpressionBuilderArgument>;

namespace Sprig.Tests
{
    /// <summary>The mistakes the operators refuse, built the way the Bonsai editor builds a workflow.</summary>
    [TestClass]
    public class OperatorTests
    {
        static string Addresses()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            return $"zmq://*:{rpc}?events={events}";
        }

        /// <summary>Builds and starts the workflow. Returns the build or start error, or null if there was none.</summary>
        static string Attempt(Action<TestGraph> build)
        {
            var g = new TestGraph();
            build(g);
            try
            {
                string message = null;
                var error = new ManualResetEventSlim();
                using (g.Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => { message = Innermost(e).Message; error.Set(); }))
                    error.Wait(TimeSpan.FromSeconds(1));
                return message;
            }
            catch (Exception e)
            {
                return Innermost(e).Message;
            }
        }

        static Exception Innermost(Exception e) => e.InnerException == null ? e : Innermost(e.InnerException);

        static Node Server(TestGraph g)
        {
            if (!g.Workflow.Any(n => n.Value is Bonsai.Reactive.ResourceSubject))
            {
                g.Chain(g.Add(new Fip.CreateFipProtocolServer { Addresses = Addresses() }), new Bonsai.Reactive.ResourceSubject { Name = "Fip" });
            }
            return g.Add(new SubscribeSubject { Name = "Fip" });
        }

        static void Contains(string actual, string expected) =>
            Assert.IsTrue(actual != null && actual.Contains(expected), $"expected an error containing \"{expected}\", got: {actual ?? "(no error)"}");

        [TestMethod]
        public void ReplyInsideMustOutputTheReplyType()
        {
            var reply = new Reply();
            reply.Workflow.AddEdge(reply.Workflow.Add(new WorkflowInputBuilder()), reply.Workflow.Add(new WorkflowOutputBuilder()), new ExpressionBuilderArgument(0));
            Contains(Attempt(g => g.Answer(Server(g), new Fip.Subscribe { Type = "Start" }, reply)),
                     "must output StartReply, but it outputs StartCall");
        }

        [TestMethod]
        public void ReplyNeedsItsServerInputLast()
        {
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Subscribe { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted()))),
                     "requires at least 2 input connection(s)");
            Contains(Attempt(g => { var s = Server(g); g.TwoInputs(s, s, TestGraph.Nested(new TryStart(), new StartAccepted())); }),
                     "Reply takes the requests");
        }

        [TestMethod]
        public void ParseRefusesWrongInputsAndNames()
        {
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Subscribe { Type = "Frames" })), "goes from server to client");
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Subscribe { Type = "Stat" })), "Fip has no 'Stat'");
            Contains(Attempt(g => g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Subscribe { Type = "Start" })),
                     "Subscribe takes a Fip server or client");
        }

        [TestMethod]
        public void PublishChecksPayloadDirectionAndInputOrder()
        {
            Contains(Attempt(g => g.TwoInputs(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), Server(g), new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames })),
                     "'Frames' carries FrameStats, but the input is Int64");
            Contains(Attempt(g => g.TwoInputs(g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeHeartbeat()), Server(g), new Fip.Publish { Channel = Fip.FipProtocolChannel.LedPower })),
                     "a server cannot publish it");
            Contains(Attempt(g => g.TwoInputs(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), Server(g), new Fip.Publish { Channel = Fip.FipProtocolChannel.Lifecycle })),
                     "published by the server automatically");
            Contains(Attempt(g => g.TwoInputs(Server(g), g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeHeartbeat()), new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat })),
                     "The inputs are reversed");
        }

        [TestMethod]
        public void RequestNeedsOperationWhenAmbiguous()
        {
            Contains(Attempt(g => g.TwoInputs(g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeEmpty()), g.Add(new Df.CreateBehaviorProtocolClient()), new Df.Request())),
                     "Several operations take Empty (Start, Stop). Set Operation.");
        }

        [TestMethod]
        public void OneParsePerOperationPerServer()
        {
            Contains(Attempt(g => { for (var i = 0; i < 2; i++) g.Answer(Server(g), new Fip.Subscribe { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted())); }),
                     "'Start' is already parsed from this server");
        }

        [TestMethod]
        public void NestedReplySurvivesBonsaisCopy()
        {
            // Bonsai copies nested operators keeping only the inner workflow; Reply keeps its settings with the inner nodes.
            var reply = TestGraph.Nested(new TryStart(), new StartAccepted());
            reply.Sequential = true;
            var copy = (Reply)Activator.CreateInstance(typeof(Reply), reply.Workflow);
            Assert.AreSame(reply.Workflow, copy.Workflow);
            Assert.IsTrue(copy.Sequential);
        }

        [TestMethod]
        public void AValidWorkflowStartsWithoutErrors()
        {
            Assert.IsNull(Attempt(g =>
            {
                var s = Server(g);
                g.Answer(s, new Fip.Subscribe { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted(), new StartRejected()));
                g.Answer(Server(g), new Fip.Subscribe { Type = "Measure" }, TestGraph.Nested(new Measure()));
            }));
        }
    }

    /// <summary>Reply's Sequential: requests handled one at a time, in arrival order, skipping those already answered.</summary>
    [TestClass]
    public class ReplySequentialTests
    {
        /// <summary>Answers Start after a delay, recording when each run started and ended.</summary>
        [Bonsai.Combinator]
        public sealed class SlowStart
        {
            readonly TimeSpan delay;
            readonly Stopwatch clock = Stopwatch.StartNew();
            readonly List<Tuple<TimeSpan, TimeSpan>> runs = new List<Tuple<TimeSpan, TimeSpan>>();
            readonly List<TimeSpan> starts = new List<TimeSpan>();

            public SlowStart(TimeSpan delay) => this.delay = delay;

            /// <summary>Runs that finished: (start, end).</summary>
            public List<Tuple<TimeSpan, TimeSpan>> Runs
            {
                get { lock (runs) return runs.ToList(); }
            }

            /// <summary>When each run started, finished or not.</summary>
            public List<TimeSpan> Starts
            {
                get { lock (runs) return starts.ToList(); }
            }

            public IObservable<Fip.StartReply> Process(IObservable<Fip.StartCall> source)
            {
                return source.Select(call =>
                {
                    var start = clock.Elapsed;
                    lock (runs) starts.Add(start);
                    Thread.Sleep(delay);
                    lock (runs) runs.Add(Tuple.Create(start, clock.Elapsed));
                    return new Fip.StartReply { SessionId = "s" };
                });
            }
        }

        static Reply Answering(SlowStart handler, bool sequential)
        {
            var reply = new Reply { Sequential = sequential };
            var w = new TestGraph(reply.Workflow);
            w.Chain(w.Add(new WorkflowInputBuilder()), handler, new WorkflowOutputBuilder());
            return reply;
        }

        /// <summary>
        /// Runs a Fip server workflow whose Start is answered by <paramref name="handler"/>, sends <paramref name="count"/>
        /// Starts <paramref name="stagger"/> apart, and returns the error codes (null for a reply) in sending order.
        /// </summary>
        static string[] Run(SlowStart handler, bool sequential, int count, TimeSpan timeout, TimeSpan stagger = default)
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var g = new TestGraph();
            var server = g.Add(new Fip.CreateFipProtocolServer { Addresses = $"zmq://*:{rpc}?events={events}", Timeout = timeout });
            g.Answer(server, new Fip.Subscribe { Type = "Start" }, Answering(handler, sequential));
            Exception error = null;
            using (g.Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => error = e))
            using (var client = new Fip.FipProtocolClient("tests", new global::Sprig.ZeroMQ.ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{events}"), TimeSpan.FromSeconds(10)))
            {
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    var described = client.Send("Describe", new Newtonsoft.Json.Linq.JObject()).Timeout(TimeSpan.FromSeconds(5)).Wait();
                    return described.Error == null && (bool?)described.Reply.Payload["operations"]?["Start"]?["handled"] == true;
                }, TimeSpan.FromSeconds(10)), "the workflow claims Start");
                var codes = Enumerable.Range(0, count)
                    .Select(i => client.Send("Start", new Fip.StartRequest { FrameRateHz = 5 })
                        .DelaySubscription(TimeSpan.FromTicks(stagger.Ticks * i))
                        .Select(x => Tuple.Create(i, x.Error?.Code)))
                    .Merge().ToArray().Timeout(TimeSpan.FromSeconds(10)).Wait();
                Assert.IsNull(error, error?.ToString());
                return codes.OrderBy(c => c.Item1).Select(c => c.Item2).ToArray();
            }
        }

        static bool Overlap(List<Tuple<TimeSpan, TimeSpan>> runs)
        {
            var ordered = runs.OrderBy(r => r.Item1).ToList();
            return ordered.Zip(ordered.Skip(1), (a, b) => b.Item1 < a.Item2).Any(x => x);
        }

        [TestMethod]
        public void ReplySequentialRunsOneAtATime()
        {
            var handler = new SlowStart(TimeSpan.FromMilliseconds(200));
            var codes = Run(handler, sequential: true, count: 3, timeout: TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new string[] { null, null, null }, codes);
            Assert.AreEqual(3, handler.Runs.Count);
            Assert.IsFalse(Overlap(handler.Runs), "runs overlap");
        }

        [TestMethod]
        public void ReplySequentialCancelsTimedOutRequests()
        {
            // The first request runs at 0 and times out at 300 ms, which cancels its workflow. The second, sent at 100 ms,
            // starts then, long before the first workflow's 1 s would have ended, and times out at 400 ms.
            var handler = new SlowStart(TimeSpan.FromSeconds(1));
            var codes = Run(handler, sequential: true, count: 2, timeout: TimeSpan.FromMilliseconds(300), stagger: TimeSpan.FromMilliseconds(100));
            CollectionAssert.AreEqual(new[] { ErrorCode.Timeout, ErrorCode.Timeout }, codes);
            var starts = handler.Starts;
            Assert.AreEqual(2, starts.Count, "the second request was still open when the first timed out, so it ran");
            var gap = starts[1] - starts[0];
            Assert.IsTrue(gap >= TimeSpan.FromMilliseconds(250) && gap < TimeSpan.FromMilliseconds(700), $"the second started {gap.TotalMilliseconds} ms after the first");
        }

        [TestMethod]
        public void ReplySequentialSkipsAnsweredRequests()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            using (var server = new Fip.FipProtocolServer("fip", new[] { new global::Sprig.ZeroMQ.ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.Zero))
            {
                var body = Wire.Envelope(MessageKind.Request, "Start", "tests", new Fip.StartRequest { FrameRateHz = 5 });
                body["id"] = "answered";
                var call = new Fip.StartCall(new RawMessage(body) { Server = server });
                Assert.IsFalse(call.IsOpen, "the server holds no pending entry for it, as after a timeout");
                var ran = 0;
                var replies = ReplyOps.Process(Observable.Return(server), Observable.Return(call),
                                               c => { ran++; return Observable.Return(new Fip.StartReply()); },
                                               RpcOperationAttribute.Of(typeof(Fip.StartCall)), sequential: true)
                    .ToArray().Timeout(TimeSpan.FromSeconds(5)).Wait();
                Assert.AreEqual(0, replies.Length);
                Assert.AreEqual(0, ran);
            }
        }

        [TestMethod]
        public void ReplyIsConcurrentByDefault()
        {
            var handler = new SlowStart(TimeSpan.FromMilliseconds(200));
            var codes = Run(handler, sequential: false, count: 3, timeout: TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new string[] { null, null, null }, codes);
            Assert.IsTrue(Overlap(handler.Runs), "runs do not overlap");
        }

        [TestMethod]
        public void ReplySequentialSurvivesSaveAndLoad()
        {
            // The editor's path: load, make inspectable (Bonsai copies nested nodes), edit, strip, save, load again.
            var g = new TestGraph();
            g.Add(TestGraph.Nested(new TryStart(), new StartAccepted()));
            var editing = g.Workflow.ToInspectableGraph();
            ((Reply)((InspectBuilder)editing.Single().Value).Builder).Sequential = true;
            var text = new System.IO.StringWriter();
            using (var writer = System.Xml.XmlWriter.Create(text, new System.Xml.XmlWriterSettings { Indent = true }))
                Bonsai.WorkflowBuilder.Serializer.Serialize(writer, new Bonsai.WorkflowBuilder(editing.FromInspectableGraph()));
            Bonsai.WorkflowBuilder loaded;
            using (var reader = System.Xml.XmlReader.Create(new System.IO.StringReader(text.ToString())))
                loaded = (Bonsai.WorkflowBuilder)Bonsai.WorkflowBuilder.Serializer.Deserialize(reader);
            Assert.IsTrue(((Reply)loaded.Workflow.Single().Value).Sequential);
            Assert.IsTrue(((Reply)((InspectBuilder)loaded.Workflow.ToInspectableGraph().Single().Value).Builder).Sequential);
        }
    }

    /// <summary>Record with the folder arriving as an input.</summary>
    [TestClass]
    public class RecordTests
    {
        static (Fip.FipProtocolServer server, Fip.FipProtocolClient client) Pair()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var server = new Fip.FipProtocolServer("fip", new[] { new global::Sprig.ZeroMQ.ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2));
            var client = new Fip.FipProtocolClient("tests", new global::Sprig.ZeroMQ.ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{events}"), TimeSpan.FromSeconds(5));
            return (server, client);
        }

        static string TempRoot() => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sprig-rec-" + Guid.NewGuid().ToString("N"));

        static Tuple<IEndpoint, string> Input(IEndpoint endpoint, string folder) => Tuple.Create(endpoint, folder);

        static IDisposable AnswerStart(global::Sprig.RpcServer server) =>
            new System.Reactive.Disposables.CompositeDisposable(
                server.Messages.OfType<global::Sprig.RawMessage>()
                    .Where(m => m.Kind == global::Sprig.MessageKind.Request && m.Name == "Start")
                    .Subscribe(m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" })),
                server.Claim("Start"));

        static void Start(Fip.FipProtocolClient client) =>
            client.Request("Start", new Fip.StartRequest { FrameRateHz = 5 }).Timeout(TimeSpan.FromSeconds(5)).Wait();

        static string RpcLog(string root) => System.IO.Path.Combine(root, "Fip", "rpc.jsonl");

        [TestMethod]
        public void RecordTakesFolderFromInput()
        {
            var root = TempRoot();
            var (server, client) = Pair();
            using (server)
            using (client)
            using (AnswerStart(server))
            {
                var inputs = new System.Reactive.Subjects.Subject<Tuple<IEndpoint, string>>();
                using (new Record { Path = "ignored" }.Process(inputs).Subscribe(_ => { }))
                {
                    inputs.OnNext(Input(server, root));
                    Start(client);
                }
            }
            var rpc = System.IO.File.ReadAllLines(RpcLog(root));
            Assert.IsTrue(rpc.Any(l => l.Contains("\"kind\":\"request\"")));
            Assert.IsTrue(rpc.Any(l => l.Contains("\"kind\":\"reply\"")));
            System.IO.Directory.Delete(root, true);
        }

        [TestMethod]
        public void RecordSwitchesFolder()
        {
            var first = TempRoot();
            var second = TempRoot();
            var (server, client) = Pair();
            using (server)
            using (client)
            using (AnswerStart(server))
            {
                var inputs = new System.Reactive.Subjects.Subject<Tuple<IEndpoint, string>>();
                using (new Record().Process(inputs).Subscribe(_ => { }))
                {
                    inputs.OnNext(Input(server, first));
                    Start(client);
                    inputs.OnNext(Input(server, second));
                    var written = System.IO.File.ReadAllText(RpcLog(first));
                    Start(client);
                    Assert.AreEqual(written, System.IO.File.ReadAllText(RpcLog(first)), "the first recorder is closed");
                }
            }
            Assert.IsTrue(System.IO.File.Exists(System.IO.Path.Combine(first, "Fip", "session.json")));
            Assert.IsTrue(System.IO.File.Exists(System.IO.Path.Combine(second, "Fip", "session.json")));
            Assert.IsTrue(System.IO.File.ReadAllText(RpcLog(second)).Contains("\"kind\":\"request\""));
            System.IO.Directory.Delete(first, true);
            System.IO.Directory.Delete(second, true);
        }

        [TestMethod]
        public void RecordSameFolderWithAppend()
        {
            var root = TempRoot();
            var (server, client) = Pair();
            using (server)
            using (client)
            {
                var inputs = new System.Reactive.Subjects.Subject<Tuple<IEndpoint, string>>();
                using (new Record { Append = true }.Process(inputs).Subscribe(_ => { }))
                {
                    inputs.OnNext(Input(server, root));
                    inputs.OnNext(Input(server, root));
                }
            }
            var session = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Fip", "session.json")));
            Assert.AreEqual(2, ((Newtonsoft.Json.Linq.JArray)session["runs"]).Count);
            System.IO.Directory.Delete(root, true);
        }
        [TestMethod]
        public void RecordingStartsWithoutAGap()
        {
            // Events published while the recorder writes its files are neither lost nor recorded twice.
            var root = TempRoot();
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
                Thread.Sleep(100);
                using (global::Sprig.Recorder.Attach(server, root))
                    Thread.Sleep(300);
                Volatile.Write(ref stop, true);
                publisher.Join();
            }
            var seqs = System.IO.File.ReadAllLines(System.IO.Path.Combine(root, "Fip", "State.jsonl"))
                .Select(line => (long)Newtonsoft.Json.Linq.JObject.Parse(line)["message"]["seq"]).ToList();
            System.IO.Directory.Delete(root, true);
            Assert.IsTrue(seqs.Count > 2, $"recorded {seqs.Count} State events");
            for (var i = 1; i < seqs.Count; i++)
                Assert.AreEqual(seqs[i - 1] + 1, seqs[i], $"line {i + 1}: seq {seqs[i]} after {seqs[i - 1]}");
        }

        [TestMethod]
        public void RecordTakesAGeneratedServerZippedWithAFolder()
        {
            // CreateFipProtocolServer + folder -> Zip -> Record, built the way the Bonsai editor builds it.
            var root = TempRoot();
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var g = new TestGraph();
            var server = g.Add(new Fip.CreateFipProtocolServer { Addresses = $"zmq://*:{rpc}?events={events}" });
            var folder = g.Add(new Bonsai.Expressions.StringProperty { Value = root });
            var zip = g.TwoInputs(server, folder, new Bonsai.Reactive.Zip());
            g.Chain(zip, new Record());
            Exception error = null;
            using (g.Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => error = e))
            {
                var session = System.IO.Path.Combine(root, "Fip", "session.json");
                SpinWait.SpinUntil(() => error != null || System.IO.File.Exists(session), TimeSpan.FromSeconds(5));
                Assert.IsNull(error, error?.ToString());
                Assert.IsTrue(System.IO.File.Exists(session));
            }
            System.IO.Directory.Delete(root, true);
        }
    }

    /// <summary>Monitor: one entry per message a server or client sends or receives.</summary>
    [TestClass]
    public class MonitorTests
    {
        static (Fip.FipProtocolServer server, Fip.FipProtocolClient client) Pair()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var server = new Fip.FipProtocolServer("fip", new[] { new global::Sprig.ZeroMQ.ZmqServerTransport($"tcp://*:{rpc}", $"tcp://*:{events}") }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2));
            var client = new Fip.FipProtocolClient("tests", new global::Sprig.ZeroMQ.ZmqClientTransport($"tcp://localhost:{rpc}", $"tcp://localhost:{events}"), TimeSpan.FromSeconds(5));
            return (server, client);
        }

        static IDisposable AnswerStart(global::Sprig.RpcServer server) =>
            new System.Reactive.Disposables.CompositeDisposable(
                server.Messages.OfType<global::Sprig.RawMessage>()
                    .Where(m => m.Kind == global::Sprig.MessageKind.Request && m.Name == "Start")
                    .Subscribe(m => new Fip.StartCall(m).Reply(new Fip.StartReply { SessionId = "s1" })),
                server.Claim("Start"));

        static string Start(Fip.FipProtocolClient client) =>
            client.Request("Start", new Fip.StartRequest { FrameRateHz = 5 }).Timeout(TimeSpan.FromSeconds(5)).Wait().Id;

        sealed class Entries
        {
            readonly List<MonitorEntry> items = new List<MonitorEntry>();

            public void Add(MonitorEntry entry)
            {
                lock (items) items.Add(entry);
            }

            public List<MonitorEntry> Where(Func<MonitorEntry, bool> predicate)
            {
                lock (items) return items.Where(predicate).ToList();
            }

            public int Count
            {
                get { lock (items) return items.Count; }
            }

            public List<MonitorEntry> WaitFor(Func<MonitorEntry, bool> predicate, int count)
            {
                SpinWait.SpinUntil(() => Where(predicate).Count >= count, TimeSpan.FromSeconds(5));
                var found = Where(predicate);
                Assert.IsTrue(found.Count >= count, $"expected {count} entries, got {found.Count}");
                return found;
            }
        }

        static IDisposable Watch<TEndpoint>(TEndpoint endpoint, Entries entries) where TEndpoint : class, IEndpoint =>
            new Bonsai.Sprig.Monitor().Process(Observable.Return(endpoint)).Subscribe(entries.Add);

        [TestMethod]
        public void MonitorEmitsRequestAndReply()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (AnswerStart(server))
            using (Watch(server, entries))
            {
                var before = DateTimeOffset.Now;
                var id = Start(client);
                var start = entries.WaitFor(e => e.Name == "Start", 2);
                Assert.AreEqual(MessageDirection.In, start[0].Direction);
                Assert.AreEqual(MessageKind.Request, start[0].Kind);
                Assert.AreEqual(MessageDirection.Out, start[1].Direction);
                Assert.AreEqual(MessageKind.Reply, start[1].Kind);
                Assert.AreEqual(id, start[0].Id);
                Assert.AreEqual(id, start[1].Id);
                Assert.IsNull(start[0].Seq);
                var wire = Newtonsoft.Json.Linq.JObject.Parse(start[1].Json);
                Assert.AreEqual("reply", (string)wire["kind"]);
                Assert.AreEqual(id, (string)wire["id"]);
                Assert.AreEqual("s1", (string)wire["payload"]["SessionId"]);
                Assert.IsTrue(start[0].ArrivedAt >= before && start[1].ArrivedAt <= DateTimeOffset.Now);
            }
        }

        [TestMethod]
        public void MonitorEmitsEventsWithSeq()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (Watch(server, entries))
            {
                server.Publish("Frames", new Fip.FrameStats());
                server.Publish("Frames", new Fip.FrameStats());
                var frames = entries.WaitFor(e => e.Name == "Frames", 2);
                Assert.IsTrue(frames.All(e => e.Direction == MessageDirection.Out && e.Kind == MessageKind.Event && e.Id == null));
                Assert.AreEqual(frames[0].Seq + 1, frames[1].Seq);
                Assert.AreEqual(frames[1].Seq, (long)Newtonsoft.Json.Linq.JObject.Parse(frames[1].Json)["seq"]);
            }
        }

        [TestMethod]
        public void MonitorOnClient()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (AnswerStart(server))
            using (Watch(client, entries))
            {
                var id = Start(client);
                var start = entries.WaitFor(e => e.Name == "Start", 2);
                Assert.AreEqual(MessageDirection.Out, start[0].Direction);
                Assert.AreEqual(MessageKind.Request, start[0].Kind);
                Assert.AreEqual(MessageDirection.In, start[1].Direction);
                Assert.AreEqual(MessageKind.Reply, start[1].Kind);
                Assert.AreEqual(id, start[1].Id);
                server.Publish("Frames", new Fip.FrameStats());
                var frame = entries.WaitFor(e => e.Name == "Frames", 1)[0];
                Assert.AreEqual(MessageDirection.In, frame.Direction);
                Assert.IsNotNull(frame.Seq);
            }
        }

        [TestMethod]
        public void MonitorStopsOnDispose()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (AnswerStart(server))
            {
                using (Watch(server, entries))
                {
                    Start(client);
                    entries.WaitFor(e => e.Name == "Start", 2);
                }
                var seen = entries.Count;
                Start(client);
                server.Publish("Frames", new Fip.FrameStats());
                Thread.Sleep(500);
                Assert.AreEqual(seen, entries.Count);
            }
        }

        [TestMethod]
        public void MonitorSubscriberExceptionDoesNotBreakServer()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (AnswerStart(server))
            using (new Bonsai.Sprig.Monitor().Process(Observable.Return(server)).Subscribe(_ => throw new InvalidOperationException("subscriber failed")))
            using (Watch(server, entries))
            {
                Start(client);
                Assert.AreEqual("s1", (string)client.Request("Start", new Fip.StartRequest { FrameRateHz = 5 }).Timeout(TimeSpan.FromSeconds(5)).Wait().Payload["SessionId"]);
                entries.WaitFor(e => e.Name == "Start", 4);
            }
        }

        [TestMethod]
        public void MonitorEmitsNotificationsAndErrors()
        {
            var (server, client) = Pair();
            var entries = new Entries();
            using (server)
            using (client)
            using (Watch(server, entries))
            {
                client.Events(ManagedChannels.Heartbeat).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait();
                client.Publish("LedPower", new Fip.LedPower { Led = Fip.Led.Green, PowerPercent = 40 });
                var power = entries.WaitFor(e => e.Name == "LedPower", 1)[0];
                Assert.AreEqual(MessageDirection.In, power.Direction);
                Assert.AreEqual(MessageKind.Notification, power.Kind);
                Assert.AreEqual(1L, power.Seq);
                Assert.IsNull(power.Id);
                var failed = client.Send("Stop", new Empty()).Timeout(TimeSpan.FromSeconds(5)).Wait();
                var error = entries.WaitFor(e => e.Name == "Stop" && e.Kind == MessageKind.Error, 1)[0];
                Assert.AreEqual(MessageDirection.Out, error.Direction);
                Assert.AreEqual(failed.Request.Id, error.Id);
                Assert.IsNull(error.Seq);
            }
        }

        [TestMethod]
        public void SlowMonitorSubscriberDoesNotDelayReplies()
        {
            var (server, client) = Pair();
            var release = new ManualResetEventSlim();
            using (server)
            using (client)
            using (AnswerStart(server))
            using (new Bonsai.Sprig.Monitor().Process(Observable.Return(server)).Subscribe(_ => release.Wait(TimeSpan.FromSeconds(10))))
            {
                Start(client);
                var watch = Stopwatch.StartNew();
                Start(client);
                watch.Stop();
                release.Set();
                Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"the reply took {watch.Elapsed}");
            }
        }

        [TestMethod]
        public void MonitorTakesAGeneratedServer()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var g = new TestGraph();
            g.Chain(g.Add(new Fip.CreateFipProtocolServer { Addresses = $"zmq://*:{rpc}?events={events}" }), new Bonsai.Sprig.Monitor());
            var inspectable = g.Workflow.ToInspectableGraph();
            using (inspectable.BuildObservable().Subscribe(_ => { }))
            {
                var monitor = (InspectBuilder)inspectable.Single(n => ((InspectBuilder)n.Value).Builder is CombinatorBuilder c && c.Combinator is Bonsai.Sprig.Monitor).Value;
                Assert.AreEqual(typeof(MonitorEntry), monitor.ObservableType);
            }
        }
    }

    /// <summary>Small helper over Bonsai's workflow graph (same as the interop host's).</summary>
    sealed class TestGraph
    {
        public TestGraph(ExpressionBuilderGraph workflow = null) => Workflow = workflow ?? new ExpressionBuilderGraph();

        public ExpressionBuilderGraph Workflow { get; }

        public Node Add(object element) => Workflow.Add(element as ExpressionBuilder ?? new CombinatorBuilder { Combinator = element });

        public void Edge(Node from, Node to, int index = 0) => Workflow.AddEdge(from, to, new ExpressionBuilderArgument(index));

        public Node Chain(Node from, params object[] elements)
        {
            foreach (var element in elements)
            {
                var node = Add(element);
                Edge(from, node);
                from = node;
            }
            return from;
        }

        /// <summary>server -> parse -> reply, and server -> reply (requests first, server last).</summary>
        public Node Answer(Node server, object parse, object reply)
        {
            var node = Add(reply);
            Edge(Chain(server, parse), node, 0);
            Edge(server, node, 1);
            return node;
        }

        /// <summary>A two-input operator, inputs in the given order.</summary>
        public Node TwoInputs(Node first, Node second, object element)
        {
            var node = Add(element);
            Edge(first, node, 0);
            Edge(second, node, 1);
            return node;
        }

        public static Reply Nested(object attempt, object accepted = null, object rejected = null)
        {
            var reply = new Reply();
            var w = new TestGraph(reply.Workflow);
            var tried = w.Chain(w.Add(new WorkflowInputBuilder()), attempt);
            if (accepted != null) w.Chain(tried, accepted, new WorkflowOutputBuilder());
            else w.Chain(tried, new WorkflowOutputBuilder());
            if (rejected != null) w.Chain(tried, rejected, new Bonsai.Sprig.Raise());
            return reply;
        }
    }
}
