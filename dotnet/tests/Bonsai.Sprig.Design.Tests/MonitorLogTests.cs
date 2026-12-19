using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Sprig;

namespace Bonsai.Sprig.Design.Tests
{
    [TestClass]
    public class MonitorLogTests
    {
        internal static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

        internal static MonitorEntry Entry(string direction, string kind, string name, string id = null, long? seq = null,
                                           double ms = 0, JObject payload = null)
        {
            var message = new JObject { ["kind"] = kind, ["name"] = name, ["payload"] = payload ?? new JObject() };
            if (id != null) message["id"] = id;
            if (seq != null) message["seq"] = seq;
            return new MonitorEntry(direction, message, T0.AddMilliseconds(ms));
        }

        [TestMethod]
        public void PairsReplyWithRequestAndMeasuresLatency()
        {
            var log = new MonitorLog();
            log.Add(Entry("in", "request", "Start", id: "a"));
            log.Add(Entry("in", "request", "Stop", id: "b", ms: 5));
            log.Add(Entry("out", "reply", "Start", id: "a", ms: 40));
            var rows = log.Visible();
            Assert.AreEqual(3, rows.Count);
            Assert.AreEqual(TimeSpan.FromMilliseconds(40), log.Latency(rows[2]));
            Assert.AreEqual(TimeSpan.FromMilliseconds(40), log.Latency(rows[0]));
            Assert.IsNull(log.Latency(rows[1]));
        }

        [TestMethod]
        public void ErrorPairsLikeReply()
        {
            var log = new MonitorLog();
            log.Add(Entry("out", "request", "Start", id: "a"));
            log.Add(Entry("in", "error", "Start", id: "a", ms: 15));
            var rows = log.Visible();
            Assert.AreEqual(TimeSpan.FromMilliseconds(15), log.Latency(rows[1]));
            Assert.AreEqual(TimeSpan.FromMilliseconds(15), log.Latency(rows[0]));
        }

        [TestMethod]
        public void FiltersByKindNameAndText()
        {
            var log = new MonitorLog();
            log.Add(Entry("in", "request", "Start", id: "a"));
            log.Add(Entry("out", "reply", "Start", id: "a", ms: 1));
            log.Add(Entry("out", "event", "Heartbeat", seq: 1, ms: 2));
            log.Add(Entry("out", "event", "Lifecycle", seq: 2, ms: 3, payload: new JObject { ["State"] = "Running" }));

            log.HiddenKinds.Add(MessageKind.Reply);
            CollectionAssert.AreEqual(new[] { "Start", "Heartbeat", "Lifecycle" }, Names(log));
            log.HiddenKinds.Clear();

            log.HiddenNames.Add("Heartbeat");
            CollectionAssert.AreEqual(new[] { "Start", "Start", "Lifecycle" }, Names(log));
            log.HiddenNames.Clear();

            log.TextFilter = "running";
            CollectionAssert.AreEqual(new[] { "Lifecycle" }, Names(log));
            log.TextFilter = "START";
            CollectionAssert.AreEqual(new[] { "Start", "Start" }, Names(log));
            log.TextFilter = "";
            Assert.AreEqual(4, log.Visible().Count);
            CollectionAssert.AreEqual(new[] { "Heartbeat", "Lifecycle", "Start" }, log.Names().ToArray());
        }

        [TestMethod]
        public void PausedFreezesViewButKeepsRecording()
        {
            var log = new MonitorLog();
            log.Add(Entry("out", "event", "Heartbeat", seq: 1));
            log.Paused = true;
            log.Add(Entry("out", "event", "Heartbeat", seq: 2));
            log.Add(Entry("out", "event", "Heartbeat", seq: 3));
            Assert.AreEqual(1, log.Visible().Count);
            Assert.AreEqual(3, log.TotalCount);
            log.Paused = false;
            Assert.AreEqual(3, log.Visible().Count);
        }

        [TestMethod]
        public void ClearEmptiesLog()
        {
            var log = new MonitorLog();
            log.Add(Entry("in", "request", "Start", id: "a"));
            log.Add(Entry("out", "event", "Heartbeat", seq: 1));
            log.Paused = true;
            log.Clear();
            Assert.AreEqual(0, log.Visible().Count);
            Assert.AreEqual(0, log.TotalCount);
            log.Paused = false;
            log.Add(Entry("out", "reply", "Start", id: "a", ms: 10));
            Assert.IsNull(log.Latency(log.Visible().Single()));
        }

        [TestMethod]
        public void CapacityDropsOldest()
        {
            var log = new MonitorLog(capacity: 3);
            for (long seq = 1; seq <= 5; seq++) log.Add(Entry("out", "event", "Heartbeat", seq: seq));
            CollectionAssert.AreEqual(new long?[] { 3, 4, 5 }, log.Visible().Select(row => row.Entry.Seq).ToArray());
            Assert.AreEqual(5, log.TotalCount);
            log.Capacity = 2;
            CollectionAssert.AreEqual(new long?[] { 4, 5 }, log.Visible().Select(row => row.Entry.Seq).ToArray());
            log.Capacity = 0;
            Assert.AreEqual(1, log.Capacity);
            Assert.AreEqual(MonitorLog.DefaultCapacity, new MonitorLog().Capacity);
        }

        [TestMethod]
        public void GrowingAWrappedLogKeepsOrder()
        {
            var log = new MonitorLog(capacity: 3);
            for (long seq = 1; seq <= 5; seq++) log.Add(Entry("out", "event", "Heartbeat", seq: seq));
            log.Capacity = 5;
            for (long seq = 6; seq <= 7; seq++) log.Add(Entry("out", "event", "Heartbeat", seq: seq));
            CollectionAssert.AreEqual(new long?[] { 3, 4, 5, 6, 7 }, log.Visible().Select(row => row.Entry.Seq).ToArray());
        }

        [TestMethod]
        public void VisibleIsReusedUntilSomethingChanges()
        {
            var log = new MonitorLog();
            log.Add(Entry("out", "event", "Heartbeat", seq: 1));
            var first = log.Visible();
            Assert.AreSame(first, log.Visible());

            log.Add(Entry("out", "event", "Lifecycle", seq: 2));
            var second = log.Visible();
            Assert.AreNotSame(first, second);
            Assert.AreEqual(2, second.Count);

            log.HiddenNames.Add("Heartbeat");
            CollectionAssert.AreEqual(new[] { "Lifecycle" }, Names(log));
            log.HiddenNames.Clear();
            log.HiddenKinds.Add(MessageKind.Event);
            Assert.AreEqual(0, log.Visible().Count);
            log.HiddenKinds.Clear();
            log.TextFilter = "life";
            CollectionAssert.AreEqual(new[] { "Lifecycle" }, Names(log));
            log.TextFilter = "";

            log.Paused = true;
            log.Add(Entry("out", "event", "Heartbeat", seq: 3));
            Assert.AreEqual(2, log.Visible().Count);
            log.Paused = false;
            Assert.AreEqual(3, log.Visible().Count);
            log.Capacity = 1;
            Assert.AreEqual(1, log.Visible().Count);
            log.Clear();
            Assert.AreEqual(0, log.Visible().Count);
        }

        [TestMethod]
        public void PayloadIsCompactJsonOrTheError()
        {
            var log = new MonitorLog();
            log.Add(Entry("in", "request", "Give", id: "a",
                          payload: new JObject { ["Side"] = "Left", ["VolumeUl"] = 4, ["At"] = "2026-12-18T09:00:00Z" }));
            log.Add(Entry("out", "error", "Give", id: "a", ms: 2,
                          payload: new JObject { ["code"] = "AlreadyRunning", ["message"] = "already running", ["data"] = new JObject { ["SessionId"] = "s1" } }));
            log.Add(Entry("out", "event", "Heartbeat", seq: 1, ms: 3));
            log.Add(new MonitorEntry("out", new JObject { ["kind"] = "event", ["name"] = "Bare", ["seq"] = 2 }, T0));
            var rows = log.Visible();

            Assert.AreEqual("{\"Side\":\"Left\",\"VolumeUl\":4,\"At\":\"2026-12-18T09:00:00Z\"}", rows[0].Payload);
            Assert.AreSame(rows[0].Payload, rows[0].Payload);
            Assert.AreEqual("AlreadyRunning: already running", rows[1].Payload);
            Assert.AreEqual("", rows[2].Payload);
            Assert.AreEqual("", rows[3].Payload);
        }

        [TestMethod]
        public void UnansweredRequestDroppedFromTheLogIsNotPaired()
        {
            var log = new MonitorLog(capacity: 2);
            log.Add(Entry("in", "request", "Start", id: "a"));
            log.Add(Entry("out", "event", "Heartbeat", seq: 1, ms: 1));
            log.Add(Entry("out", "event", "Heartbeat", seq: 2, ms: 2));
            log.Add(Entry("out", "reply", "Start", id: "a", ms: 3));
            Assert.IsNull(log.Latency(log.Visible().Last()));
        }

        static string[] Names(MonitorLog log) => log.Visible().Select(row => row.Entry.Name).ToArray();
    }
}
