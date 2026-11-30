// Builds the example Bonsai workflows from the generated operators and runs them with Bonsai's own
// compiler (ExpressionBuilderGraph.BuildObservable), the way the editor does when you press Start.
//
//   BonsaiHost [serve] [<rpc> <events>]        FIP server workflow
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
using ComRx;
using Examples.Rig;
using Fip = Examples.Fip;
using Df = Examples.DynamicForaging;

var mode = args.Length > 0 && !args[0].StartsWith("tcp") ? args[0] : "serve";
var rest = args.Length > 0 && !args[0].StartsWith("tcp") ? args.Skip(1).ToArray() : args;
switch (mode)
{
    case "serve": Workflows.Run(Workflows.FipServer(rest.ElementAtOrDefault(0) ?? Workflows.FipRpc, rest.ElementAtOrDefault(1) ?? Workflows.FipEvents), untilStdinCloses: true); break;
    case "call-behavior": Workflows.Run(Workflows.BehaviorClient(rest.ElementAtOrDefault(0) ?? Workflows.BehaviorRpc, rest.ElementAtOrDefault(1) ?? Workflows.BehaviorEvents), untilStdinCloses: false); break;
    case "checks": Workflows.Checks(); break;
    case "export": Workflows.Export(rest.ElementAtOrDefault(0) ?? "."); break;
    default: Console.WriteLine($"unknown mode '{mode}'"); return 2;
}
return 0;

static class Workflows
{
    public const string FipRpc = "tcp://*:6555", FipEvents = "tcp://*:6556";
    public const string BehaviorRpc = "tcp://localhost:7555", BehaviorEvents = "tcp://localhost:7556";

    // CreateFipProtocolServer
    //   -> Reply(Operation = Start) { TryStart -> StartAccepted -> output; TryStart -> StartRejected -> Raise }
    //   -> Parse(Type = Stop) -> Reply { TryStop -> StopAccepted -> output; TryStop -> StopRejected -> Raise }
    //   -> Parse(Type = LedPower) -> SetLed -> Publish(Channel = Heartbeat)
    // Timer(1 s)   -> MakeHeartbeat -> Publish(Channel = Heartbeat); MakeState -> Publish(Channel = State)
    // Timer(0.5 s) -> MakeFrames -> Publish(Channel = Frames)
    public static ExpressionBuilderGraph FipServer(string rpc, string events)
    {
        var g = new Graph();
        var server = g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events });

        var start = g.Add(Nested(new Fip.Reply { Operation = Fip.FipProtocolOperation.Start }, new TryStart(), new StartAccepted(), new StartRejected()));
        g.Edge(server, start);
        g.Chain(start, new Print { Label = "start ->" });

        var stop = g.Add(Nested(new Fip.Reply(), new TryStop(), new StopAccepted(), new StopRejected()));
        g.Edge(g.Chain(server, new Fip.Parse { Type = Fip.FipProtocolMessage.Stop }), stop);
        g.Chain(stop, new Print { Label = "stop ->" });

        g.Chain(server, new Fip.Parse { Type = Fip.FipProtocolMessage.LedPower }, new SetLed(),
                new Print { Label = "led_power ->" }, new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });

        var second = g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromSeconds(1) });
        g.Chain(second, new MakeHeartbeat(), new Fip.Publish { Channel = Fip.FipProtocolChannel.Heartbeat });
        g.Chain(second, new MakeState(), new Fip.Publish { Channel = Fip.FipProtocolChannel.State });
        g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.Zero, Period = TimeSpan.FromMilliseconds(500) }),
                new MakeFrames(), new Fip.Publish { Channel = Fip.FipProtocolChannel.Frames });
        return g.Workflow;
    }

    // CreateBehaviorProtocolClient -> Parse(Type = Trial) -> Print
    //                              -> Parse(Type = State) -> Print
    // Timer(0.3 s) -> MakeEmpty -> Request(Operation = Start) -> Print
    // Timer(1.6 s) -> MakeEmpty -> Request(Operation = Stop)  -> Print
    // Timer(2.0 s) -> MakeEmpty -> Request(Operation = Stop)  -> error: TaskNotRunning, stops the workflow
    public static ExpressionBuilderGraph BehaviorClient(string rpc, string events)
    {
        var g = new Graph();
        var client = g.Add(new Df.CreateBehaviorProtocolClient { RpcAddress = rpc, EventsAddress = events });
        g.Chain(client, new Df.Parse { Type = Df.BehaviorProtocolMessage.Trial }, new Print { Label = "trial" });
        g.Chain(client, new Df.Parse { Type = Df.BehaviorProtocolMessage.State }, new Print { Label = "state" });
        foreach (var (at, op) in new[] { (0.3, Df.BehaviorProtocolOperation.Start), (1.6, Df.BehaviorProtocolOperation.Stop), (2.0, Df.BehaviorProtocolOperation.Stop) })
            g.Chain(g.Add(new Bonsai.Reactive.Timer { DueTime = TimeSpan.FromSeconds(at) }), new MakeEmpty(),
                    new Df.Request { Operation = op }, new Print { Label = $"{op.ToString().ToLowerInvariant()} ->" });
        return g.Workflow;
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

            // Read it back and build it, resolving Extensions types to this assembly.
            var local = File.ReadAllText(path).Replace("assembly=Extensions\"", $"assembly={typeof(Workflows).Assembly.GetName().Name}\"");
            using (var reader = XmlReader.Create(new StringReader(local)))
            {
                var loaded = (WorkflowBuilder)WorkflowBuilder.Serializer.Deserialize(reader);
                loaded.Workflow.Build();
                Console.WriteLine($"wrote {path}: {loaded.Workflow.Count} nodes, reloads and builds");
            }
        }
    }

    public static void Checks()
    {
        const string rpc = "tcp://*:6655", events = "tcp://*:6656";
        Attempt("Reply's inside outputs the request instead of StartReply", () =>
        {
            var g = new Graph();
            var reply = new Fip.Reply { Operation = Fip.FipProtocolOperation.Start };
            var input = reply.Workflow.Add(new WorkflowInputBuilder());
            reply.Workflow.AddEdge(input, reply.Workflow.Add(new WorkflowOutputBuilder()), new ExpressionBuilderArgument(0));
            g.Edge(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }), g.Add(reply));
            return g;
        });
        Attempt("Reply on raw messages without Operation", () =>
        {
            var g = new Graph();
            g.Chain(g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events }),
                    Nested(new Fip.Reply(), new TryStart(), new StartAccepted()));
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
            var server = g.Add(new Fip.CreateFipProtocolServer { RpcAddress = rpc, EventsAddress = events });
            for (var i = 0; i < 2; i++)
                g.Edge(server, g.Add(Nested(new Fip.Reply { Operation = Fip.FipProtocolOperation.Start }, new TryStart(), new StartAccepted())));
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
            using (build().Workflow.ToInspectableGraph().BuildObservable().Subscribe(_ => { }, e => { message = e.Message; error.Set(); }))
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
}
