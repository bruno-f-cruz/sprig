using System;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Threading;
using Bonsai.Expressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Sprig;
using static Bonsai.Sprig.Design.Tests.MonitorLogTests;

namespace Bonsai.Sprig.Design.Tests
{
    [TestClass]
    public class MonitorVisualizerTests
    {
        sealed class FakeEndpoint : IEndpoint
        {
            public string Name => "fake";
            public ProtocolInfo Protocol => null;
            public void Publish(string channel, object payload) { }
            public event Action<string, JObject> Tap;
            public void Raise(string direction, JObject message) => Tap?.Invoke(direction, message);
        }

        [TestMethod]
        public void DrawsOnEachTick()
        {
            var ticks = new Subject<Unit>();
            var endpoint = new FakeEndpoint();
            var drawn = 0;
            using (var gui = new HeadlessImGui())
            using (new MonitorVisualizer().Process(ticks, Observable.Return(endpoint)).Subscribe(_ => drawn++))
            {
                endpoint.Raise("in", new JObject { ["kind"] = "request", ["name"] = "Start", ["id"] = "a", ["payload"] = new JObject() });
                endpoint.Raise("out", new JObject { ["kind"] = "reply", ["name"] = "Start", ["id"] = "a", ["payload"] = new JObject() });
                gui.Frames(3, () => ticks.OnNext(Unit.Default));
                Assert.AreEqual(3, drawn);
                Assert.AreEqual(0, gui.Errors.Count, string.Join("\n", gui.Errors));
            }
        }

        [TestMethod]
        public void NoIdConflicts()
        {
            var log = new MonitorLog(capacity: 100);
            for (int i = 0; i < 50; i++)
            {
                var ms = i * 10;
                switch (i % 3)
                {
                    case 0: log.Add(Entry("in", "request", "Start", id: "r" + i, ms: ms)); break;
                    case 1: log.Add(Entry("out", "reply", "Start", id: "r" + (i - 1), ms: ms)); break;
                    default: log.Add(Entry("out", "event", "Heartbeat", seq: i, ms: ms)); break;
                }
            }
            var view = new MonitorLogView(log);
            view.Select(log.Visible()[3]);
            using (var gui = new HeadlessImGui(800, 600))
            {
                var conflicts = gui.FindIdConflicts(view.Draw, step: 16f);
                Assert.AreEqual(0, conflicts.Count, string.Join(", ", conflicts));
                Assert.AreEqual(0, gui.Errors.Count, string.Join("\n", gui.Errors));
            }
        }

        [TestMethod]
        public void BuildsInAWorkflowWithAGeneratedServer()
        {
            var (rpc, events) = global::Sprig.Tests.Ports.Pair();
            var workflow = new ExpressionBuilderGraph();
            var ticks = workflow.Add(new CombinatorBuilder { Combinator = new Bonsai.Reactive.Timer { Period = TimeSpan.FromMilliseconds(10) } });
            var server = workflow.Add(new CombinatorBuilder { Combinator = new Examples.Fip.CreateFipProtocolServer { Addresses = $"zmq://*:{rpc}?events={events}" } });
            var monitor = workflow.Add(new CombinatorBuilder { Combinator = new MonitorVisualizer { Visible = false } });
            workflow.AddEdge(ticks, monitor, new ExpressionBuilderArgument(0));
            workflow.AddEdge(server, monitor, new ExpressionBuilderArgument(1));

            var inspectable = workflow.ToInspectableGraph();
            var observable = inspectable.BuildObservable();
            var node = inspectable.Select(n => (InspectBuilder)n.Value)
                .Single(b => b.Builder is CombinatorBuilder c && c.Combinator is MonitorVisualizer);
            Assert.AreEqual(typeof(Unit), node.ObservableType);
            var frames = 0;
            using (node.Output.Merge().Subscribe(_ => Interlocked.Increment(ref frames)))
            using (observable.Subscribe(_ => { }))
            {
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref frames) >= 3, TimeSpan.FromSeconds(5)));
            }
        }

        [TestMethod]
        public void HasTheSprigIcon()
        {
            var attribute = typeof(MonitorVisualizer).GetCustomAttribute<WorkflowElementIconAttribute>();
            Assert.IsNotNull(attribute);
            var iconType = Type.GetType(attribute.TypeName);
            using (var stream = iconType.Assembly.GetManifestResourceStream(iconType.Namespace + "." + attribute.Name + ".svg"))
            {
                Assert.IsNotNull(stream);
            }
        }
    }
}
