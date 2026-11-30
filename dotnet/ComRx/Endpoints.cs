using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace ComRx
{
    /// <summary>A running server or client that can publish on a channel.</summary>
    public interface IEndpoint
    {
        string Name { get; }
        void Publish(string channel, object payload);
    }

    /// <summary>Lets operators find a server or client by name, like Harp devices or ZeroMQ connection ids.</summary>
    public static class Endpoints
    {
        static readonly Dictionary<string, BehaviorSubject<IEndpoint>> slots = new Dictionary<string, BehaviorSubject<IEndpoint>>();

        static BehaviorSubject<IEndpoint> Slot(string name)
        {
            lock (slots)
            {
                if (!slots.TryGetValue(name, out var slot)) slots[name] = slot = new BehaviorSubject<IEndpoint>(null);
                return slot;
            }
        }

        internal static void Register(IEndpoint endpoint)
        {
            var slot = Slot(endpoint.Name);
            if (slot.Value != null)
                throw new InvalidOperationException($"A server or client named '{endpoint.Name}' is already running. Give each one a unique Name.");
            slot.OnNext(endpoint);
        }

        internal static void Unregister(IEndpoint endpoint)
        {
            var slot = Slot(endpoint.Name);
            if (slot.Value == endpoint) slot.OnNext(null);
        }

        /// <summary>The named endpoint, once it is running.</summary>
        public static IObservable<T> Get<T>(string name) where T : class, IEndpoint
        {
            return Slot(name).Where(e => e != null).Take(1).Select(e => e as T ?? throw new InvalidOperationException(
                $"'{name}' is a {e.GetType().Name}, not a {typeof(T).Name}."));
        }

        /// <summary>The named endpoint if it is running now.</summary>
        public static T Current<T>(string name) where T : class, IEndpoint
        {
            var endpoint = Slot(name).Value ?? throw new InvalidOperationException($"No server or client named '{name}' is running.");
            return endpoint as T ?? throw new InvalidOperationException($"'{name}' is a {endpoint.GetType().Name}, not a {typeof(T).Name}.");
        }
    }
}
