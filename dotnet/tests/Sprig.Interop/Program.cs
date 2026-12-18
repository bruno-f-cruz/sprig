// Builds the example Bonsai workflows from the generated operators and runs them with Bonsai's own
// compiler (ExpressionBuilderGraph.BuildObservable), the way the editor does when you press Start.
//
//   Sprig.Interop [serve] [<rpc> <events> [<record dir>]]  FIP server workflow (optionally recorded)
//   BonsaiHost call-behavior [<rpc> <events>]  client workflow that drives the behavior server
//   BonsaiHost checks                          broken workflows, to show the errors users get
//   BonsaiHost export <dir>                    write fip_server.bonsai and behavior_client.bonsai
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using Bonsai;
using Bonsai.Dag;
using Bonsai.Expressions;
using Sprig.ZeroMQ;
using Sprig;
using Bonsai.Sprig;
using Examples.Rig;
using Fip = Examples.Fip;
using Df = Examples.Behavior;
using Node = Bonsai.Dag.Node<Bonsai.Expressions.ExpressionBuilder, Bonsai.Expressions.ExpressionBuilderArgument>;

var mode = args.Length > 0 && !args[0].StartsWith("tcp") ? args[0] : "serve";
var rest = args.Length > 0 && !args[0].StartsWith("tcp") ? args.Skip(1).ToArray() : args;
switch (mode)
{
    case "serve": Workflows.Run(Workflows.FipServer(rest.ElementAtOrDefault(0) ?? Workflows.FipRpc, rest.ElementAtOrDefault(1) ?? Workflows.FipEvents, rest.ElementAtOrDefault(2)), untilStdinCloses: true); break;
    case "call-behavior": Workflows.Run(Workflows.BehaviorClient(rest.ElementAtOrDefault(0) ?? Workflows.BehaviorRpc, rest.ElementAtOrDefault(1) ?? Workflows.BehaviorEvents), untilStdinCloses: false); break;
    case "watch-behavior": Workflows.Watch(TimeSpan.FromSeconds(double.Parse(rest.ElementAtOrDefault(0) ?? "10")), rest.ElementAtOrDefault(1) ?? Workflows.BehaviorRpc, rest.ElementAtOrDefault(2) ?? Workflows.BehaviorEvents); break;
    case "checks": Workflows.Checks(); break;
    case "export": Workflows.Export(rest.ElementAtOrDefault(0) ?? "."); break;
    default: Console.WriteLine($"unknown mode '{mode}'"); return 2;
}
return 0;

static class Workflows
{
    public const string FipRpc = "tcp://*:6555", FipEvents = "tcp://*:6556";
    public const string BehaviorRpc = "tcp://localhost:7555", BehaviorEvents = "tcp://localhost:7556";

    // CreateFipProtocolServer -> ResourceSubject(Fip)
    // Fip -> Parse(Start)   -> Reply <- Fip { TryStart -> StartAccepted -> output; TryStart -> StartRejected -> Raise }
    // Fip -> Parse(Stop)    -> Reply <- Fip { TryStop -> StopAccepted -> output; TryStop -> StopRejected -> Raise }
    // Fip -> Parse(Measure) -> Reply <- Fip { Measure -> output }   (slow; requests overlap)
    // Fip -> Parse(LedPower) -> SetLed -> Publish(Heartbeat) <- Fip
    // Timer(1 s)   -> MakeState -> Publish(State) <- Fip   (heartbeat and lifecycle: the server sends them itself)
    // Timer(0.5 s) -> MakeFrames -> Publish(Frames) <- Fip
    public static ExpressionBuilderGraph FipServer(string rpc, string events, string recordTo = null)
    {
        var g = new Graph();
        g.Chain(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }), new Bonsai.Reactive.ResourceSubject { Name = "Fip" });
        Node FipSubject() => g.Add(new SubscribeSubject { Name = "Fip" });

        g.Chain(g.Answer(FipSubject(), new Fip.Parse { Type = "Start" }, Nested(new TryStart(), new StartAccepted(), new StartRejected())), new Print { Label = "start ->" });
        g.Chain(g.Answer(FipSubject(), new Fip.Parse { Type = "Stop" }, Nested(new TryStop(), new StopAccepted(), new StopRejected())), new Print { Label = "stop ->" });
        g.Chain(g.Answer(FipSubject(), new Fip.Parse { Type = "Measure" }, Nested(new Measure())), new Print { Label = "measure ->" });

        var fip = FipSubject();
        g.Publish(fip, g.Chain(fip, new Fip.Parse { Type = "LedPower" }, new SetLed(), new Print { Label = "led_power ->" }),
                  new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });

        var second = g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromSeconds(1) });
        g.Publish(FipSubject(), g.Chain(second, new MakeState()), new Fip.Publish { Channel = Fip.FipProtocolChannel.State });
        var frames = g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromMilliseconds(500) }), new MakeFrames());
        g.Publish(FipSubject(), frames, new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames });
        if (recordTo != null) g.Chain(FipSubject(), new Record { Path = recordTo }); // Fip -> Record: recordTo/fip/
        return g.Workflow;
    }

    // CreateBehaviorProtocolClient -> ResourceSubject(Behavior)
    // Behavior -> Parse(Trial) -> Print
    // Behavior -> Parse(State) -> Print
    // Behavior -> Parse(Lifecycle) -> Print   (started from the server; lost if its heartbeat stops)
    // Timer(0.3 s) -> MakeEmpty -> Request(Operation = Start) <- Behavior -> RaiseFromError -> Print
    // Timer(1.6 s) -> MakeEmpty -> Request(Operation = Stop)  <- Behavior -> RaiseFromError -> Print
    // Timer(2.0 s) -> MakeEmpty -> Request(Operation = Stop)  <- Behavior -> Print (error as a value) -> RaiseFromError (stops the workflow)
    public static ExpressionBuilderGraph BehaviorClient(string rpc, string events)
    {
        var g = new Graph();
        g.Chain(g.Add(new Df.CreateBehaviorProtocolClient { RpcAddress = rpc, EventsAddress = events }), new Bonsai.Reactive.ResourceSubject { Name = "Behavior" });
        Node Behavior() => g.Add(new SubscribeSubject { Name = "Behavior" });

        g.Chain(Behavior(), new Df.Parse { Type = "Trial" }, new Print { Label = "trial" });
        g.Chain(Behavior(), new Df.Parse { Type = "State" }, new Print { Label = "state" });
        g.Chain(Behavior(), new Df.Parse { Type = "Lifecycle" }, new Print { Label = "lifecycle" });
        foreach (var (at, op) in new[] { (0.3, Df.BehaviorProtocolOperation.Start), (1.6, Df.BehaviorProtocolOperation.Stop), (2.0, Df.BehaviorProtocolOperation.Stop) })
        {
            var empty = g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.FromSeconds(at) }), new MakeEmpty());
            var request = g.Publish(Behavior(), empty, new Df.Request { Operation = op });
            var label = op.ToString().ToLowerInvariant();
            if (at < 2.0) g.Chain(request, new RaiseFromError(), new Print { Label = $"{label} ->" }); // payload, or raise
            else g.Chain(request, new Print { Label = $"{label} again ->" }, new RaiseFromError());  // the error as a value, then raise
        }
        return g.Workflow;
    }

    // CreateBehaviorProtocolClient -> ResourceSubject(Behavior); Behavior -> Parse(Lifecycle) -> Print, for a while.
    public static void Watch(TimeSpan duration, string rpc, string events)
    {
        var g = new Graph();
        g.Chain(g.Add(new Df.CreateBehaviorProtocolClient { RpcAddress = rpc, EventsAddress = events }), new Bonsai.Reactive.ResourceSubject { Name = "Behavior" });
        g.Chain(g.Add(new SubscribeSubject { Name = "Behavior" }), new Df.Parse { Type = "Lifecycle" }, new Print { Label = "lifecycle" });
        using (g.Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => Console.WriteLine($"[bonsai] workflow error: {e.Message}")))
        {
            Console.WriteLine("ready");
            Thread.Sleep(duration);
        }
    }

    public static void Run(ExpressionBuilderGraph workflow, bool untilStdinCloses)
    {
        var done = new ManualResetEventSlim();
        using (workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => { Console.WriteLine($"[bonsai] workflow error: {e.Message}"); done.Set(); }, done.Set))
        {
            Console.WriteLine("ready");
            if (untilStdinCloses) Console.In.ReadToEnd(); // the Python demos close stdin to stop the workflow
            else done.Wait(TimeSpan.FromSeconds(5));
        }
        Console.WriteLine("[bonsai] stopped");
    }

    /// <summary>Writes the example workflows as .bonsai files. Example types resolve to the Extensions folder.</summary>
    public static void Export(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var (name, workflow) in new[] { ("fip_server.bonsai", FipServer(FipRpc, FipEvents)), ("behavior_client.bonsai", BehaviorClient(BehaviorRpc, BehaviorEvents)) })
        {
            var text = new StringWriter();
            using (var writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = true }))
                WorkflowBuilder.Serializer.Serialize(writer, new WorkflowBuilder(workflow));
            var xml = text.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"")
                                     .Replace($"assembly={typeof(Workflows).Assembly.GetName().Name}\"", "assembly=Extensions\"");
            var path = Path.Combine(directory, name);
            File.WriteAllText(path, xml + Environment.NewLine);

            // Read it back and build it the way the editor does, resolving Extensions types to this assembly.
            var local = File.ReadAllText(path).Replace("assembly=Extensions\"", $"assembly={typeof(Workflows).Assembly.GetName().Name}\"");
            using (var reader = XmlReader.Create(new StringReader(local)))
            {
                var loaded = (WorkflowBuilder)WorkflowBuilder.Serializer.Deserialize(reader);
                loaded.Workflow.ToInspectableGraph().Build();
                Console.WriteLine($"wrote {path}: {loaded.Workflow.Count} nodes, reloads and builds");
            }
        }
    }

    public static void Checks()
    {
        const string rpc = "tcp://*:6655", events = "tcp://*:6656";
        Node Server(Graph g)
        {
            if (!g.Workflow.Any(n => n.Value is Bonsai.Reactive.ResourceSubject))
                g.Chain(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }), new Bonsai.Reactive.ResourceSubject { Name = "Fip" });
            return g.Add(new SubscribeSubject { Name = "Fip" });
        }

        Attempt("Parse(Stop) -> Reply whose inside handles start", g =>
            g.Answer(Server(g), new Fip.Parse { Type = "Stop" }, Nested(new TryStart(), new StartAccepted())));
        Attempt("Reply's inside outputs the request instead of StartReply", g =>
        {
            var reply = new Reply();
            reply.Workflow.AddEdge(reply.Workflow.Add(new WorkflowInputBuilder()), reply.Workflow.Add(new WorkflowOutputBuilder()), new ExpressionBuilderArgument(0));
            g.Answer(Server(g), new Fip.Parse { Type = "Start" }, reply);
        });
        Attempt("Reply without its server input", g =>
            g.Chain(Server(g), new Fip.Parse { Type = "Start" }, Nested(new TryStart(), new StartAccepted())));
        Attempt("Reply fed the server twice, no requests", g =>
        {
            var server = Server(g);
            g.Publish(server, server, Nested(new TryStart(), new StartAccepted()));
        });
        Attempt("Reply wired to a different server than its Parse (a request arrives)", g =>
        {
            var a = Server(g);
            var b = g.Add(new Fip.CreateFipProtocolServer { Name = "fip-b", RpcAddress = "tcp://*:6661", EventsAddress = "tcp://*:6662" });
            var reply = g.Add(Nested(new TryStart(), new StartAccepted()));
            g.Edge(g.Chain(a, new Fip.Parse { Type = "Start" }), reply, 0);
            g.Edge(b, reply, 1);
            var client = g.Add(new Fip.CreateFipProtocolClient { Name = "probe", RpcAddress = "tcp://localhost:6655", EventsAddress = "tcp://localhost:6656" });
            g.Publish(client, g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.FromMilliseconds(300) }), new MakeStartRequest()), new Fip.Request());
        });
        Attempt("Parse(Frames) on the server: frames go server to client", g =>
            g.Chain(Server(g), new Fip.Parse { Type = "Frames" }));
        Attempt("Parse(Stat): no such operation or channel", g =>
            g.Chain(Server(g), new Fip.Parse { Type = "Stat" }));
        Attempt("Parse on a number", g =>
            g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Parse { Type = "Start" }));
        Attempt("Publish(Frames) fed a number", g =>
            g.Publish(Server(g), g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames }));
        Attempt("Publish with the server connected first", g =>
        {
            var publish = g.Add(new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });
            g.Edge(Server(g), publish, 0);
            g.Edge(g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeHeartbeat()), publish, 1);
        });
        Attempt("Publish(Lifecycle): the server publishes it itself", g =>
            g.Publish(Server(g), g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new Fip.Publish { Channel = Fip.FipProtocolChannel.Lifecycle }));
        Attempt("Publish(LedPower) from the server: led_power goes client to server", g =>
            g.Publish(Server(g), g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeHeartbeat()), new Fip.Publish { Channel = Fip.FipProtocolChannel.LedPower }));
        Attempt("Request with Empty, which both start and stop take", g =>
        {
            var client = g.Add(new Df.CreateBehaviorProtocolClient());
            g.Publish(client, g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero }), new MakeEmpty()), new Df.Request());
        });
        Attempt("two Parse(Start) on one server", g =>
        {
            for (var i = 0; i < 2; i++)
                g.Answer(Server(g), new Fip.Parse { Type = "Start" }, Nested(new TryStart(), new StartAccepted()));
        });
        Attempt("Publish fed a second server: endpoints bind once", g =>
        {
            var servers = g.Add(new Bonsai.Reactive.Merge());
            g.Edge(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }), servers, 0);
            g.Edge(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = "tcp://*:6657", EventsAddress = "tcp://*:6658" }), servers, 1);
            var heartbeats = g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromMilliseconds(100) }), new MakeHeartbeat());
            g.Publish(servers, heartbeats, new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });
        });
        Console.WriteLine("--- using a disposed server");
        var disposed = new Fip.FipProtocolServer("fip", new[] { new ZmqServerTransport("tcp://*:6659", "tcp://*:6660") }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        disposed.Dispose();
        try { disposed.Publish("Heartbeat", new Heartbeat()); Console.WriteLine("    (no error)"); }
        catch (ObjectDisposedException e) { Console.WriteLine($"    throws:       {e.Message.Split('\n')[0]}"); }
    }

    static void Attempt(string title, Action<Graph> build)
    {
        Console.WriteLine($"--- {title}");
        try
        {
            var g = new Graph();
            build(g);
            var error = new ManualResetEventSlim();
            string message = null;
            using (g.Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => { message = Innermost(e).Message; error.Set(); }))
                error.Wait(TimeSpan.FromSeconds(1));
            Console.WriteLine(message == null ? "    (no error)" : $"    when started: {message}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"    when built:   {Innermost(e).Message}");
        }
    }

    static Exception Innermost(Exception e) => e.InnerException == null ? e : Innermost(e.InnerException);

    /// <summary>A Reply whose inside is: input -> attempt -> accepted -> output, and attempt -> rejected -> Raise.</summary>
    static Reply Nested(object attempt, object accepted = null, object rejected = null)
    {
        var reply = new Reply();
        var w = new Graph(reply.Workflow);
        var tried = w.Chain(w.Add(new WorkflowInputBuilder()), attempt);
        if (accepted != null) w.Chain(tried, accepted, new WorkflowOutputBuilder());
        else w.Chain(tried, new WorkflowOutputBuilder());
        if (rejected != null) w.Chain(tried, rejected, new Raise());
        return reply;
    }
}

/// <summary>A default start request, for checks that need a client to send one.</summary>
sealed class MakeStartRequest : Transform<long, Fip.StartRequest>
{
    public override IObservable<Fip.StartRequest> Process(IObservable<long> source) =>
        System.Reactive.Linq.Observable.Select(source, _ => new Fip.StartRequest { FrameRateHz = 10 });
}

/// <summary>Small helper over Bonsai's workflow graph.</summary>
sealed class Graph
{
    public Graph(ExpressionBuilderGraph workflow = null) => Workflow = workflow ?? new ExpressionBuilderGraph();

    public ExpressionBuilderGraph Workflow { get; }

    public Node Add(object element) =>
        Workflow.Add(element as ExpressionBuilder ?? new CombinatorBuilder { Combinator = element });

    public void Edge(Node from, Node to, int index = 0) =>
        Workflow.AddEdge(from, to, new ExpressionBuilderArgument(index));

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

    /// <summary>server -> parse -> reply, and server -> reply: the Reply's two inputs, requests first.</summary>
    public Node Answer(Node server, object parse, object reply)
    {
        var node = Add(reply);
        Edge(Chain(server, parse), node, 0);
        Edge(server, node, 1);
        return node;
    }

    /// <summary>A two-input operator (Publish, Request): the values first, the endpoint last.</summary>
    public Node Publish(Node endpoint, Node values, object element)
    {
        var node = Add(element);
        Edge(values, node, 0);
        Edge(endpoint, node, 1);
        return node;
    }
}
