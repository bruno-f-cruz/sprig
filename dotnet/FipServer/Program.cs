// Runs the generated FIP operators the way a Bonsai workflow would: each block below is
// one branch of the workflow (operator -> transform -> operator). Only the generated
// operators and the Aind.Rpc runtime touch the wire.
using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using AindPhysiologyFip.Rpc;

var rpcAddress = args.Length > 0 ? args[0] : "tcp://*:6555";
var eventsAddress = args.Length > 1 ? args[1] : "tcp://*:6556";
var rig = new SimulatedCamera();
var workflow = new CompositeDisposable();
void Log(string message) => Console.WriteLine($"[bonsai] {message}");

// CreateFipProtocolServer
workflow.Add(new CreateFipProtocolServer { RpcAddress = rpcAddress, EventsAddress = eventsAddress }
    .Generate()
    .Subscribe(server => Log($"serving {FipProtocolManifest.Name} {FipProtocolManifest.Version} on {rpcAddress} | {eventsAddress}")));

// OnStart -> Condition(not running) -> ReplyStart, else FailStartAlreadyRunning
var starts = new OnStart().Generate()
    .Select(call => (call, accepted: rig.TryStart(call.Request.FrameRateHz)))
    .Publish().RefCount();
workflow.Add(new ReplyStart().Process(starts.Where(x => x.accepted)
        .Select(x => Tuple.Create(x.call, new StartReply { SessionId = rig.SessionId })))
    .Subscribe(x => Log($"start {x.Item1.Request} -> {x.Item2}")));
workflow.Add(new FailStartAlreadyRunning().Process(starts.Where(x => !x.accepted)
        .Select(x => Tuple.Create(x.call, new AlreadyRunning { SessionId = rig.SessionId })))
    .Subscribe(x => Log($"start rejected: {x.Item2}")));

// OnStop -> Condition(running) -> ReplyStop, else FailStopNotRunning
var stops = new OnStop().Generate()
    .Select(call => (call, frames: rig.TryStop()))
    .Publish().RefCount();
workflow.Add(new ReplyStop().Process(stops.Where(x => x.frames >= 0)
        .Select(x => Tuple.Create(x.call, new StopReply { FramesAcquired = x.frames })))
    .Subscribe(x => Log($"stop -> {x.Item2}")));
workflow.Add(new FailStopNotRunning().Process(stops.Where(x => x.frames < 0)
        .Select(x => Tuple.Create(x.call, new NotRunning())))
    .Subscribe(x => Log("stop rejected: not running")));

// Timer(1 s) -> Heartbeat -> PublishHeartbeat
workflow.Add(new PublishHeartbeat().Process(Observable.Timer(TimeSpan.Zero, TimeSpan.FromSeconds(1))
        .Select(_ => new Heartbeat { Running = rig.Running }))
    .Subscribe());

// Timer(500 ms) -> Condition(running) -> FrameStats -> PublishFrames
workflow.Add(new PublishFrames().Process(Observable.Interval(TimeSpan.FromMilliseconds(500))
        .Where(_ => rig.Running)
        .Select(_ => new FrameStats { Fps = rig.FrameRate, FramesAcquired = rig.Frames }))
    .Subscribe());

// ReceiveLedPower -> (set LED) -> LogEntry -> PublishLog
workflow.Add(new PublishLog().Process(new ReceiveLedPower().Generate()
        .Do(x => Log($"led_power {x}"))
        .Select(x => new LogEntry { Level = LogLevel.Info, Message = $"{x.Led} LED set to {x.PowerPercent}%" }))
    .Subscribe());

Console.WriteLine("ready");
Console.In.ReadToEnd(); // the Python demo closes stdin to stop the workflow
workflow.Dispose();
Log("stopped");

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
