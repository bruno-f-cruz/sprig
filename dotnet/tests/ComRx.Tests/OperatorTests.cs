using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using Bonsai.ComRx;
using Bonsai.Dag;
using Bonsai.Expressions;
using Examples.Rig;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Fip = Examples.Fip;
using Df = Examples.Behavior;
using Node = Bonsai.Dag.Node<Bonsai.Expressions.ExpressionBuilder, Bonsai.Expressions.ExpressionBuilderArgument>;

namespace ComRx.Tests
{
    /// <summary>The mistakes the operators refuse, built the way the Bonsai editor builds a workflow.</summary>
    [TestClass]
    public class OperatorTests
    {
        static int nextPort = 47100 + (System.Diagnostics.Process.GetCurrentProcess().Id % 50) * 40;

        static (string rpc, string events) Ports()
        {
            var p = Interlocked.Add(ref nextPort, 2);
            return ($"tcp://*:{p}", $"tcp://*:{p + 1}");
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
                var (rpc, events) = Ports();
                g.Chain(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }), new Bonsai.Reactive.ResourceSubject { Name = "Fip" });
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
            Contains(Attempt(g => g.Answer(Server(g), new Fip.Parse { Type = "Start" }, reply)),
                     "must output StartReply, but it outputs StartCall");
        }

        [TestMethod]
        public void ReplyNeedsItsServerInputLast()
        {
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Parse { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted()))),
                     "requires at least 2 input connection(s)");
            Contains(Attempt(g => { var s = Server(g); g.TwoInputs(s, s, TestGraph.Nested(new TryStart(), new StartAccepted())); }),
                     "Reply takes the requests");
        }

        [TestMethod]
        public void ParseRefusesWrongInputsAndNames()
        {
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Parse { Type = "Frames" })), "goes from server to client");
            Contains(Attempt(g => g.Chain(Server(g), new Fip.Parse { Type = "Stat" })), "fip has no 'Stat'");
            Contains(Attempt(g => g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Parse { Type = "Start" })),
                     "Parse takes a fip server or client");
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
            Contains(Attempt(g => { for (var i = 0; i < 2; i++) g.Answer(Server(g), new Fip.Parse { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted())); }),
                     "'start' is already parsed from this server");
        }

        [TestMethod]
        public void NestedReplySurvivesBonsaisCopy()
        {
            // Bonsai copies nested operators keeping only the inner workflow; Reply has no settings to lose.
            var reply = TestGraph.Nested(new TryStart(), new StartAccepted());
            var copy = (Reply)Activator.CreateInstance(typeof(Reply), reply.Workflow);
            Assert.AreSame(reply.Workflow, copy.Workflow);
        }

        [TestMethod]
        public void AValidWorkflowStartsWithoutErrors()
        {
            Assert.IsNull(Attempt(g =>
            {
                var s = Server(g);
                g.Answer(s, new Fip.Parse { Type = "Start" }, TestGraph.Nested(new TryStart(), new StartAccepted(), new StartRejected()));
                g.Answer(Server(g), new Fip.Parse { Type = "Measure" }, TestGraph.Nested(new Measure()));
            }));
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
            if (rejected != null) w.Chain(tried, rejected, new Bonsai.ComRx.Raise());
            return reply;
        }
    }
}
