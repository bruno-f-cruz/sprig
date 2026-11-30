// The example's own operators: what a rig's workflow would contain besides the generated ones.
// A simulated camera stands in for the FIP hardware. C# 5: Bonsai compiles Extensions with a C# 5 compiler.
using System;
using System.ComponentModel;
using System.Reactive.Linq;
using Bonsai;
using ComRx;
using Fip = Examples.Fip;
using Df = Examples.Behavior;

namespace Examples.Rig
{
    public sealed class SimulatedCamera
    {
        public static readonly SimulatedCamera Shared = new SimulatedCamera();

        DateTime started;

        public SimulatedCamera()
        {
            SessionId = "";
        }

        public bool Running { get; private set; }
        public double FrameRate { get; private set; }
        public string SessionId { get; private set; }

        public int Frames
        {
            get { return Running ? (int)((DateTime.UtcNow - started).TotalSeconds * FrameRate) : 0; }
        }

        public bool TryStart(double frameRate)
        {
            lock (this)
            {
                if (Running) return false;
                FrameRate = frameRate;
                started = DateTime.UtcNow;
                SessionId = "fip-" + started.ToString("HHmmss");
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

    /// <summary>Either a reply or a declared error, so a workflow can branch on it.</summary>
    public sealed class Outcome<TReply, TError>
    {
        public TReply Reply { get; set; }
        public TError Error { get; set; }
    }

    public abstract class AcceptedBase<TReply, TError> : Combinator<Outcome<TReply, TError>, TReply>
    {
        public override IObservable<TReply> Process(IObservable<Outcome<TReply, TError>> source)
        {
            return source.Where(x => x.Error == null).Select(x => x.Reply);
        }
    }

    public abstract class RejectedBase<TReply, TError> : Combinator<Outcome<TReply, TError>, TError>
    {
        public override IObservable<TError> Process(IObservable<Outcome<TReply, TError>> source)
        {
            return source.Where(x => x.Error != null).Select(x => x.Error);
        }
    }

    [Description("Starts the simulated camera at the requested frame rate.")]
    public class TryStart : Transform<Fip.StartCall, Outcome<Fip.StartReply, Fip.AlreadyRunning>>
    {
        public override IObservable<Outcome<Fip.StartReply, Fip.AlreadyRunning>> Process(IObservable<Fip.StartCall> source)
        {
            return source.Select(call =>
            {
                var rig = SimulatedCamera.Shared;
                var outcome = new Outcome<Fip.StartReply, Fip.AlreadyRunning>();
                if (rig.TryStart(call.Payload.FrameRateHz)) outcome.Reply = new Fip.StartReply { SessionId = rig.SessionId };
                else outcome.Error = new Fip.AlreadyRunning { SessionId = rig.SessionId };
                return outcome;
            });
        }
    }

    [Description("Keeps accepted starts.")]
    public class StartAccepted : AcceptedBase<Fip.StartReply, Fip.AlreadyRunning> { }

    [Description("Keeps rejected starts.")]
    public class StartRejected : RejectedBase<Fip.StartReply, Fip.AlreadyRunning> { }

    [Description("Stops the simulated camera.")]
    public class TryStop : Transform<Fip.StopCall, Outcome<Fip.StopReply, Fip.NotRunning>>
    {
        public override IObservable<Outcome<Fip.StopReply, Fip.NotRunning>> Process(IObservable<Fip.StopCall> source)
        {
            return source.Select(call =>
            {
                var frames = SimulatedCamera.Shared.TryStop();
                var outcome = new Outcome<Fip.StopReply, Fip.NotRunning>();
                if (frames >= 0) outcome.Reply = new Fip.StopReply { FramesAcquired = frames };
                else outcome.Error = new Fip.NotRunning();
                return outcome;
            });
        }
    }

    [Description("Keeps accepted stops.")]
    public class StopAccepted : AcceptedBase<Fip.StopReply, Fip.NotRunning> { }

    [Description("Keeps rejected stops.")]
    public class StopRejected : RejectedBase<Fip.StopReply, Fip.NotRunning> { }

    [Description("Averages a simulated LED signal for the requested duration, then replies. Requests overlap.")]
    public class Measure : Transform<Fip.MeasureCall, Fip.MeasureReply>
    {
        public override IObservable<Fip.MeasureReply> Process(IObservable<Fip.MeasureCall> source)
        {
            return source.SelectMany(call => Observable.Timer(TimeSpan.FromSeconds(call.Payload.DurationS)).Select(x => new Fip.MeasureReply
            {
                Led = call.Payload.Led,
                DurationS = call.Payload.DurationS,
                MeanCounts = 1000 + 10 * (int)call.Payload.Led + call.Payload.DurationS
            }));
        }
    }

    [Description("Applies an LED power message and reports it as a heartbeat message.")]
    public class SetLed : Transform<Event<Fip.LedPower>, Heartbeat>
    {
        public override IObservable<Heartbeat> Process(IObservable<Event<Fip.LedPower>> source)
        {
            return source.Select(m => new Heartbeat { Message = string.Format("{0} LED set to {1}%", m.Payload.Led.ToString().ToLowerInvariant(), m.Payload.PowerPercent) });
        }
    }

    [Description("A healthy heartbeat.")]
    public class MakeHeartbeat : Transform<long, Heartbeat>
    {
        public override IObservable<Heartbeat> Process(IObservable<long> source)
        {
            return source.Select(x => new Heartbeat());
        }
    }

    [Description("Whether the simulated camera is running.")]
    public class MakeState : Transform<long, Fip.AcquisitionState>
    {
        public override IObservable<Fip.AcquisitionState> Process(IObservable<long> source)
        {
            return source.Select(x => new Fip.AcquisitionState { Running = SimulatedCamera.Shared.Running });
        }
    }

    [Description("Frame statistics while the simulated camera runs.")]
    public class MakeFrames : Transform<long, Fip.FrameStats>
    {
        public override IObservable<Fip.FrameStats> Process(IObservable<long> source)
        {
            return source.Where(x => SimulatedCamera.Shared.Running)
                         .Select(x => new Fip.FrameStats { Fps = SimulatedCamera.Shared.FrameRate, FramesAcquired = SimulatedCamera.Shared.Frames });
        }
    }

    [Description("An empty request for the behavior task.")]
    public class MakeEmpty : Transform<long, Empty>
    {
        public override IObservable<Empty> Process(IObservable<long> source)
        {
            return source.Select(x => new Empty());
        }
    }

    [Description("Writes each value to the console with a label.")]
    public class Print : Sink
    {
        public string Label { get; set; }

        public override IObservable<T> Process<T>(IObservable<T> source)
        {
            return source.Do(x => Console.WriteLine("[bonsai] " + Label + " " + x));
        }
    }
}
