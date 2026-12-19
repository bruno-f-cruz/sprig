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
    using ImGui = Hexa.NET.ImGui.ImGui;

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
        public void RecordsTheEndpointsMessages()
        {
            var ticks = new Subject<Unit>();
            var endpoint = new FakeEndpoint();
            var log = new MonitorLog();
            using (var gui = new HeadlessImGui())
            using (new MonitorVisualizer().Process(ticks, Observable.Return(endpoint), () => log).Subscribe(_ => { }))
            {
                endpoint.Raise("in", new JObject { ["kind"] = "request", ["name"] = "Start", ["id"] = "c-1", ["payload"] = new JObject() });
                endpoint.Raise("out", new JObject { ["kind"] = "reply", ["name"] = "Start", ["id"] = "c-1", ["payload"] = new JObject() });
                endpoint.Raise("out", new JObject { ["kind"] = "event", ["name"] = "Heartbeat", ["seq"] = 7, ["payload"] = new JObject() });
                Assert.IsTrue(SpinWait.SpinUntil(() => log.TotalCount >= 3, TimeSpan.FromSeconds(5)), $"{log.TotalCount} of 3 entries recorded");

                var rows = log.Visible();
                Assert.AreEqual(3, rows.Count);
                Assert.AreEqual(MessageKind.Request, rows[0].Entry.Kind);
                Assert.AreEqual(MessageDirection.In, rows[0].Entry.Direction);
                Assert.AreEqual(MessageKind.Reply, rows[1].Entry.Kind);
                Assert.AreEqual(MessageDirection.Out, rows[1].Entry.Direction);
                Assert.AreEqual("Start", rows[1].Entry.Name);
                Assert.AreEqual("c-1", rows[1].Entry.Id);
                Assert.IsNotNull(log.Latency(rows[1]));
                Assert.AreEqual(log.Latency(rows[0]), log.Latency(rows[1]));
                Assert.AreEqual(MessageKind.Event, rows[2].Entry.Kind);
                Assert.AreEqual("Heartbeat", rows[2].Entry.Name);
                Assert.AreEqual(7L, rows[2].Entry.Seq);
                Assert.IsNull(log.Latency(rows[2]));

                gui.Frames(2, () => ticks.OnNext(Unit.Default));
                Assert.AreEqual(0, gui.Errors.Count, string.Join("\n", gui.Errors));
            }
        }

        [TestMethod]
        public void AppliesCapacityChangesWhileRunning()
        {
            var ticks = new Subject<Unit>();
            var log = new MonitorLog();
            var visualizer = new MonitorVisualizer { Visible = false };
            using (visualizer.Process(ticks, Observable.Never<FakeEndpoint>(), () => log).Subscribe(_ => { }))
            {
                for (long seq = 1; seq <= 5; seq++) log.Add(Entry("out", "event", "Heartbeat", seq: seq));
                visualizer.Capacity = 2;
                ticks.OnNext(Unit.Default);
                Assert.AreEqual(2, log.Capacity);
                Assert.AreEqual(2, log.Visible().Count);
            }
        }

        [TestMethod]
        public void TwoMonitorsInOneWindowHaveNoIdConflicts()
        {
            var log = new MonitorLog(capacity: 100);
            for (int i = 0; i < 20; i++) log.Add(Entry("out", "event", "E" + (i % 3), seq: i, ms: i));
            var first = new MonitorLogView(log);
            var second = new MonitorLogView(log);
            first.Select(log.Visible()[2]);
            second.Select(log.Visible()[2]);
            using (var gui = new HeadlessImGui(1200, 400))
            {
                var conflicts = gui.FindIdConflicts(() =>
                {
                    ImGui.Columns(2, "side by side", false);
                    first.Draw();
                    ImGui.NextColumn();
                    second.Draw();
                    ImGui.Columns(1);
                }, step: 16f);
                Assert.AreEqual(0, conflicts.Count, string.Join(", ", conflicts));
                Assert.AreEqual(0, gui.Errors.Count, string.Join("\n", gui.Errors));
            }
        }

        [TestMethod]
        public void DrawsMalformedMessagesWithoutThrowing()
        {
            var log = new MonitorLog(capacity: 100);
            log.Add(Entry("in", "error", "Give", id: "a", payload: new JObject { ["code"] = new JObject(), ["message"] = new JArray() }));
            log.Add(new MonitorEntry("in", new JObject { ["kind"] = "error", ["name"] = "X", ["id"] = "b", ["payload"] = "text" }, T0));
            log.Add(Entry("out", "event", "Big", seq: 1, payload: new JObject { ["Text"] = new string('x', 5000) }));
            var view = new MonitorLogView(log);
            view.Select(log.Visible()[0]);
            using (var gui = new HeadlessImGui(800, 600))
            {
                gui.Frames(3, view.Draw);
                view.Select(log.Visible()[1]);
                gui.Frames(3, view.Draw);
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
