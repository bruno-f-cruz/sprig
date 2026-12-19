using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Sprig;

namespace Bonsai.Sprig
{
    /// <summary>Whether a server or client received a message or sent it.</summary>
    public enum MessageDirection
    {
        In,
        Out,
    }

    /// <summary>One message a server or client sent or received.</summary>
    public sealed class MonitorEntry
    {
        internal MonitorEntry(string direction, JObject message, DateTimeOffset arrivedAt)
        {
            Direction = direction == "in" ? MessageDirection.In : MessageDirection.Out;
            Kind = Wire.ParseKind((string)message["kind"]);
            Name = (string)message["name"] ?? "";
            if (Kind == MessageKind.Event || Kind == MessageKind.Notification) Seq = (long?)message["seq"];
            else Id = (string)message["id"];
            ArrivedAt = arrivedAt;
            Json = message.ToString(Formatting.None);
        }

        /// <summary>In: the endpoint received the message; Out: it sent it.</summary>
        public MessageDirection Direction { get; }

        /// <summary>Request, reply, error, event or notification.</summary>
        public MessageKind Kind { get; }

        /// <summary>The operation or channel.</summary>
        public string Name { get; }

        /// <summary>The request id, on requests, replies and errors; otherwise null.</summary>
        public string Id { get; }

        /// <summary>The sequence number, on events and notifications; otherwise null.</summary>
        public long? Seq { get; }

        /// <summary>
        /// The local clock when the message was tapped. Messages tapped on different threads at nearly the same time
        /// may come out slightly out of ArrivedAt order.
        /// </summary>
        public DateTimeOffset ArrivedAt { get; }

        /// <summary>The message as on the wire.</summary>
        public string Json { get; }

        public override string ToString() => $"{Direction} {Kind} {Name}";
    }

    /// <summary>
    /// Emits one entry per message a server or client sends or receives, from its <c>Tap</c>. Entries are emitted
    /// in tap order on the monitor's own thread, so a slow subscriber delays only the monitor, never the server or
    /// client; entries queue meanwhile, as with ObserveOn. A subscriber that throws stops the monitor (the error is
    /// traced); the endpoint goes on. The output does not complete when the endpoint stops: it ends with the
    /// subscription.
    /// </summary>
    [Combinator]
    [Description("Emits one entry per message a server or client sends or receives.")]
    [WorkflowElementCategory(ElementCategory.Combinator)]
    [WorkflowElementIcon(typeof(Reply), "Bonsai.Sprig")]
    public class Monitor
    {
        public IObservable<MonitorEntry> Process<TEndpoint>(IObservable<TEndpoint> source) where TEndpoint : class, IEndpoint
        {
            return EndpointOps.Once(source).SelectMany(endpoint => Observable.Create<MonitorEntry>(observer =>
            {
                var taps = Observable.FromEvent<Action<string, JObject>, MonitorEntry>(
                    emit => (direction, message) => emit(new MonitorEntry(direction, message, DateTimeOffset.Now)),
                    handler => endpoint.Tap += handler,
                    handler => endpoint.Tap -= handler);
                var loop = new EventLoopScheduler();
                var failed = false;
                var subscription = taps.Subscribe(entry =>
                {
                    try
                    {
                        loop.Schedule(() =>
                        {
                            if (failed) return;
                            try { observer.OnNext(entry); }
                            catch (Exception e)
                            {
                                failed = true;
                                Trace.TraceError($"{endpoint.Name}: Monitor stopped, its subscriber failed: {e}");
                            }
                        });
                    }
                    catch (ObjectDisposedException) { } // tapped while the monitor was being disposed
                });
                return new CompositeDisposable(subscription, loop);
            }));
        }
    }
}
