// Builds Bonsai workflows from the generated operators and runs them with Bonsai's own compiler
// (ExpressionBuilderGraph.BuildObservable), the way the editor does when you press Start.
//
//   BonsaiHost [serve] <rpc> <events>        FIP server workflow (default)
//   BonsaiHost call-behavior <rpc> <events>  client workflow that drives the behavior server
//   BonsaiHost checks                        broken workflows, to show the errors users get
using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using Bonsai;
using Bonsai.Dag;
using Bonsai.Expressions;
using ComRx;
using Fip = Examples.Fip;
using Df = Examples.DynamicForaging;

var mode = args.Length > 0 && !args[0].StartsWith("tcp") ? args[0] : "serve";
var rest = mode == "serve" && (args.Length == 0 || args[0].StartsWith("tcp")) ? args : args.Skip(1).ToArray();
switch (mode)
{
    case "serve": Workflows.Serve(rest.ElementAtOrDefault(0) ?? "tcp://*:6555", rest.ElementAtOrDefault(1) ?? "tcp://*:6556"); break;
    case "call-behavior": Workflows.CallBehavior(rest.ElementAtOrDefault(0) ?? "tcp://localhost:7555", rest.ElementAtOrDefault(1) ?? "tcp://localhost:7556"); break;
    case "checks": Workflows.Checks(); break;
    default: Console.WriteLine($"unknown mode '{mode}'"); return 2;
}
return 0;

static class Workflows
{
    public static void Log(string message) => Console.WriteLine($"[bonsai] {message}");

    // CreateFipProtocolServer
    //   -> Reply(Operation = Start) { TryStart -> accepted: StartReply | rejected: AlreadyRunning -> Raise }
    //   -> Parse(Type = Stop) -> Reply { TryStop -> accepted: StopReply | rejected: NotRunning -> Raise }
    //   -> Parse(Type = LedPower) -> SetLed -> Publish(Channel = Heartbeat)
    // Timer(1 s)   -> Heartbeat -> Publish(Channel = Heartbeat), AcquisitionState -> Publish(Channel = State)
    // Timer(0.5 s) -> FrameStats (while running) -> Publish(Channel = Frames)
    public static void Serve(string rpc, string events)
    {
        var rig = new SimulatedCamera();
        var g = new Graph();
        var server = g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events });

        var start = g.Add(Nested(new Fip.Reply { Operation = Fip.FipProtocolOperation.Start },
            new TryStart(rig), new Accepted<Fip.StartReply, Fip.AlreadyRunning>(), new Rejected<Fip.StartReply, Fip.AlreadyRunning>()));
        g.Edge(server, start);
        g.Edge(start, g.Add(new Print("start ->")));

        var stop = g.Add(Nested(new Fip.Reply(),
            new TryStop(rig), new Accepted<Fip.StopReply, Fip.NotRunning>(), new Rejected<Fip.StopReply, Fip.NotRunning>()));
        g.Edge(g.Chain(server, new Fip.Parse { Type = Fip.FipProtocolMessage.Stop }), stop);
        g.Edge(stop, g.Add(new Print("stop ->")));

        g.Chain(server, new Fip.Parse { Type = Fip.FipProtocolMessage.LedPower }, new SetLed(),
                new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });

        var second = g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromSeconds(1) });
        g.Chain(second, new MakeHeartbeat(), new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });
        g.Chain(second, new MakeState(rig), new Fip.Publish { Channel = Fip.FipProtocolChannel.State });
        g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromMilliseconds(500) }),
                new MakeFrames(rig), new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames });

        using (g.Run(e => Log($"workflow error: {e.Message}")))
        {
            Log($"serving {Fip.FipProtocolInfo.Name} {Fip.FipProtocolInfo.Version} on {rpc} | {events}");
            Console.WriteLine("ready");
            Console.In.ReadToEnd(); // the Python demo closes stdin to stop the workflow
        }
        Log("stopped");
    }

    // CreateBehaviorProtocolClient -> Parse(Type = Trial) -> Print
    //                              -> Parse(Type = State) -> Print
    // Timer(0.3 s) -> Empty -> Request(Operation = Start) -> Print
    // Timer(1.6 s) -> Empty -> Request(Operation = Stop)  -> Print
    // Timer(2.0 s) -> Empty -> Request(Operation = Stop)  -> error: TaskNotRunning
    public static void CallBehavior(string rpc, string events)
    {
        var g = new Graph();
        var client = g.Add(new Df.CreateBehaviorProtocolClient { RpcAddress = rpc, EventsAddress = events });
        g.Chain(client, new Df.Parse { Type = Df.BehaviorProtocolMessage.Trial }, new Print("trial"));
        g.Chain(client, new Df.Parse { Type = Df.BehaviorProtocolMessage.State }, new Print("state"));
        foreach (var (at, op) in new[] { (0.3, Df.BehaviorProtocolOperation.Start), (1.6, Df.BehaviorProtocolOperation.Stop), (2.0, Df.BehaviorProtocolOperation.Stop) })
            g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.FromSeconds(at) }), new MakeEmpty(),
                    new Df.Request { Operation = op }, new Print($"{op.ToString().ToLowerInvariant()} ->"));

        var done = new ManualResetEventSlim();
        using (g.Run(e => { Log($"workflow error: {e.Message}"); done.Set(); }))
            done.Wait(TimeSpan.FromSeconds(5));
    }

    public static void Checks()
    {
        Attempt("Reply's inside outputs the request instead of StartReply", () =>
        {
            var g = new Graph();
            var reply = new Fip.Reply { Operation = Fip.FipProtocolOperation.Start };
            var input = reply.Workflow.Add(new WorkflowInputBuilder());
            reply.Workflow.AddEdge(input, reply.Workflow.Add(new WorkflowOutputBuilder()), new ExpressionBuilderArgument(0));
            g.Edge(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = "tcp://*:6655", EventsAddress = "tcp://*:6656" }), g.Add(reply));
            return g;
        });
        Attempt("Reply on raw messages without Operation", () =>
        {
            var g = new Graph();
            g.Chain(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = "tcp://*:6655", EventsAddress = "tcp://*:6656" }),
                    Nested(new Fip.Reply(), new TryStart(new SimulatedCamera()), new Accepted<Fip.StartReply, Fip.AlreadyRunning>()));
            return g;
        });
        Attempt("Publish(Channel = Frames) fed a number", () =>
        {
            var g = new Graph();
            g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames });
            return g;
        });
        Attempt("Request with Empty, which both start and stop take", () =>
        {
            var g = new Graph();
            g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeEmpty(), new Df.Request());
            return g;
        });
        Attempt("two Reply operators for start", () =>
        {
            var g = new Graph();
            var server = g.Add(new Fip.CreateFipProtocolServer { RpcAddress = "tcp://*:6655", EventsAddress = "tcp://*:6656" });
            var rig = new SimulatedCamera();
            for (var i = 0; i < 2; i++)
                g.Edge(server, g.Add(Nested(new Fip.Reply { Operation = Fip.FipProtocolOperation.Start },
                    new TryStart(rig), new Accepted<Fip.StartReply, Fip.AlreadyRunning>())));
            return g;
        });
    }

    static void Attempt(string title, Func<Graph> build)
    {
        Console.WriteLine($"--- {title}");
        try
        {
            var error = new ManualResetEventSlim();
            string message = null;
            using (build().Run(e => { message = e.Message; error.Set(); }))
                error.Wait(TimeSpan.FromSeconds(1));
            Console.WriteLine(message == null ? "    (no error)" : $"    when started: {message}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"    when built:   {Innermost(e).Message}");
        }
    }

    static Exception Innermost(Exception e) => e.InnerException == null ? e : Innermost(e.InnerException);

    /// <summary>A Reply whose inside is: input -> try -> accepted -> output, and try -> rejected -> Raise.</summary>
    static ExpressionBuilder Nested(WorkflowExpressionBuilder reply, object attempt, object accepted, object rejected = null)
    {
        var w = new Graph(reply.Workflow);
        var tried = w.Chain(w.Add(new WorkflowInputBuilder()), attempt);
        w.Chain(tried, accepted, new WorkflowOutputBuilder());
        if (rejected != null) w.Chain(tried, rejected, new Raise());
        return reply;
    }
}

/// <summary>Small helper over Bonsai's workflow graph.</summary>
sealed class Graph
{
    public Graph(ExpressionBuilderGraph workflow = null) => Workflow = workflow ?? new ExpressionBuilderGraph();

    public ExpressionBuilderGraph Workflow { get; }

    public Node<ExpressionBuilder, ExpressionBuilderArgument> Add(object element) =>
        Workflow.Add(element as ExpressionBuilder ?? new CombinatorBuilder { Combinator = element });

    public void Edge(Node<ExpressionBuilder, ExpressionBuilderArgument> from, Node<ExpressionBuilder, ExpressionBuilderArgument> to) =>
        Workflow.AddEdge(from, to, new ExpressionBuilderArgument(0));

    public Node<ExpressionBuilder, ExpressionBuilderArgument> Chain(Node<ExpressionBuilder, ExpressionBuilderArgument> from, params object[] elements)
    {
        foreach (var element in elements)
        {
            var node = Add(element);
            Edge(from, node);
            from = node;
        }
        return from;
    }

    /// <summary>Compiles the workflow with Bonsai and starts it. Build errors throw here.</summary>
    public IDisposable Run(Action<Exception> onError) =>
        Workflow.BuildObservable().Subscribe(_ => { }, onError);
}

// ---- the user's own operators: what a Bonsai user would write or pick from other packages ----

sealed class Outcome<TReply, TError>
{
    public TReply Reply { get; set; }
    public TError Error { get; set; }
}

class Accepted<TReply, TError> : Combinator<Outcome<TReply, TError>, TReply>
{
    public override IObservable<TReply> Process(IObservable<Outcome<TReply, TError>> source) =>
        source.Where(x => x.Error == null).Select(x => x.Reply);
}

class Rejected<TReply, TError> : Combinator<Outcome<TReply, TError>, TError>
{
    public override IObservable<TError> Process(IObservable<Outcome<TReply, TError>> source) =>
        source.Where(x => x.Error != null).Select(x => x.Error);
}

class TryStart : Transform<Fip.StartCall, Outcome<Fip.StartReply, Fip.AlreadyRunning>>
{
    readonly SimulatedCamera rig;
    public TryStart(SimulatedCamera rig) => this.rig = rig;

    public override IObservable<Outcome<Fip.StartReply, Fip.AlreadyRunning>> Process(IObservable<Fip.StartCall> source) =>
        source.Select(call => rig.TryStart(call.Payload.FrameRateHz)
            ? new Outcome<Fip.StartReply, Fip.AlreadyRunning> { Reply = new Fip.StartReply { SessionId = rig.SessionId } }
            : new Outcome<Fip.StartReply, Fip.AlreadyRunning> { Error = new Fip.AlreadyRunning { SessionId = rig.SessionId } });
}

class TryStop : Transform<Fip.StopCall, Outcome<Fip.StopReply, Fip.NotRunning>>
{
    readonly SimulatedCamera rig;
    public TryStop(SimulatedCamera rig) => this.rig = rig;

    public override IObservable<Outcome<Fip.StopReply, Fip.NotRunning>> Process(IObservable<Fip.StopCall> source) =>
        source.Select(_ =>
        {
            var frames = rig.TryStop();
            return frames >= 0
                ? new Outcome<Fip.StopReply, Fip.NotRunning> { Reply = new Fip.StopReply { FramesAcquired = frames } }
                : new Outcome<Fip.StopReply, Fip.NotRunning> { Error = new Fip.NotRunning() };
        });
}

class SetLed : Transform<Event<Fip.LedPower>, Heartbeat>
{
    public override IObservable<Heartbeat> Process(IObservable<Event<Fip.LedPower>> source) =>
        source.Select(m =>
        {
            Workflows.Log($"led_power from {m.Source} seq={m.Seq}: {m.Payload.Led} {m.Payload.PowerPercent}%");
            return new Heartbeat { Message = $"{m.Payload.Led} LED set to {m.Payload.PowerPercent}%" };
        });
}

class MakeHeartbeat : Transform<long, Heartbeat>
{
    public override IObservable<Heartbeat> Process(IObservable<long> source) => source.Select(_ => new Heartbeat());
}

class MakeState : Transform<long, Fip.AcquisitionState>
{
    readonly SimulatedCamera rig;
    public MakeState(SimulatedCamera rig) => this.rig = rig;
    public override IObservable<Fip.AcquisitionState> Process(IObservable<long> source) =>
        source.Select(_ => new Fip.AcquisitionState { Running = rig.Running });
}

class MakeFrames : Transform<long, Fip.FrameStats>
{
    readonly SimulatedCamera rig;
    public MakeFrames(SimulatedCamera rig) => this.rig = rig;
    public override IObservable<Fip.FrameStats> Process(IObservable<long> source) =>
        source.Where(_ => rig.Running).Select(_ => new Fip.FrameStats { Fps = rig.FrameRate, FramesAcquired = rig.Frames });
}

class MakeEmpty : Transform<long, Df.Empty>
{
    public override IObservable<Df.Empty> Process(IObservable<long> source) => source.Select(_ => new Df.Empty());
}

class Print : Sink
{
    readonly string label;
    public Print(string label) => this.label = label;
    public override IObservable<T> Process<T>(IObservable<T> source) => source.Do(x => Workflows.Log($"{label} {x}"));
}

sealed class SimulatedCamera
{
    DateTime started;
    public bool Running { get; private set; }
    public double FrameRate { get; private set; }
    public string SessionId { get; private set; } = "";
    public int Frames => Running ? (int)((DateTime.UtcNow - started).TotalSeconds * FrameRate) : 0;

    public bool TryStart(double frameRate)
    {
        lock (this)
        {
            if (Running) return false;
            FrameRate = frameRate;
            started = DateTime.UtcNow;
            SessionId = $"fip-{started:HHmmss}";
            Running = true;
            return true;
        }
    }

    public int TryStop()
    {
        lock (this)
        {
            if (!Running) return -1;
            var frames = Frames;
            Running = false;
            return frames;
        }
    }
}
