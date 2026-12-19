using System;
using System.ComponentModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Sprig;

namespace Bonsai.Sprig.Design
{
    /// <summary>
    /// Draws the messages a server or client sends and receives inside an ImGui panel: a filterable table with
    /// request-reply latency and the JSON of the selected message.
    /// </summary>
    [Combinator]
    [WorkflowElementCategory(ElementCategory.Combinator)]
    [WorkflowElementIcon(typeof(Reply), "Bonsai.Sprig")]
    [Description("Draws the messages a server or client sends and receives inside an ImGui panel. Source1 = the frame tick of an ImGui window node (ImGuiVisualizer or ImPlotVisualizer from Bonsai.ImGui.Visualizers.Design, or ImGuiPanel from AllenNeuralDynamics.Core.Design); Source2 = the server or client.")]
    public class MonitorVisualizer
    {
        int capacity = MonitorLog.DefaultCapacity;

        [Description("The number of messages kept.")]
        public int Capacity
        {
            get => capacity;
            set => capacity = Math.Max(1, value);
        }

        [Description("Whether the panel is drawn. Messages are recorded either way.")]
        public bool Visible { get; set; } = true;

        /// <summary>Records the endpoint's messages and draws them on every notification of <paramref name="frames"/>.</summary>
        /// <returns>A notification after each frame is drawn.</returns>
        public IObservable<Unit> Process<TTick, TEndpoint>(IObservable<TTick> frames, IObservable<TEndpoint> endpoints)
            where TEndpoint : class, IEndpoint
        {
            return Process(frames, endpoints, () => new MonitorLog(Capacity));
        }

        internal IObservable<Unit> Process<TTick, TEndpoint>(IObservable<TTick> frames, IObservable<TEndpoint> endpoints, Func<MonitorLog> createLog)
            where TEndpoint : class, IEndpoint
        {
            return Observable.Create<Unit>(observer =>
            {
                var log = createLog();
                var view = new MonitorLogView(log);
                var entries = new Monitor().Process(endpoints).Subscribe(log.Add, observer.OnError);
                var ticks = frames.Subscribe(
                    _ =>
                    {
                        log.Capacity = Capacity;
                        if (Visible) view.Draw();
                        observer.OnNext(Unit.Default);
                    },
                    observer.OnError,
                    observer.OnCompleted);
                return new CompositeDisposable(entries, ticks);
            });
        }
    }
}
