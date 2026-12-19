using System;
using System.Collections.Generic;

namespace Sprig
{
    /// <summary>Carries a server's messages over one kind of connection. The server owns the protocol; the transport moves strings.</summary>
    public interface IServerTransport : IDisposable
    {
        /// <summary>Binds and starts delivering to <paramref name="host"/>. Throws <see cref="InvalidOperationException"/> when it cannot bind.</summary>
        void Start(IServerHost host);

        /// <summary>Sends a reply to <paramref name="peer"/>, the token the transport passed to <see cref="IServerHost.OnRequest"/>.</summary>
        void SendReply(object peer, string json);

        void SendEvent(string channel, string json);

        /// <summary>Runs <paramref name="farewell"/> on the transport's I/O thread, delivers what is queued within <paramref name="flush"/>, then closes.</summary>
        void Close(TimeSpan flush, Action farewell);

        /// <summary>The manifest's "bound" entries for this transport, e.g. "zmq.rpc" and "zmq.events".</summary>
        IReadOnlyDictionary<string, string> Bound { get; }
    }

    public interface IServerHost
    {
        /// <summary>A request or notification (including '_alive' and 'Describe') from <paramref name="peer"/>.</summary>
        void OnRequest(object peer, string json);

        /// <summary>The latest event on a retained channel, or null.</summary>
        string Retained(string channel);
    }

    /// <summary>Carries a client's messages over one kind of connection.</summary>
    public interface IClientTransport : IDisposable
    {
        void Start(IClientHost host);

        /// <summary>Sends a request (<paramref name="requestId"/> set) or a notification (null).</summary>
        void Send(string json, string requestId);

        /// <summary>The "bound" entries of the server's Describe reply.</summary>
        void OnDescribed(IReadOnlyDictionary<string, string> bound);

        /// <summary>The server's heartbeat stopped: replace any connection that may be silently dead.</summary>
        void OnLost();
    }

    public interface IClientHost
    {
        /// <summary>False once a request's caller has given up, so a transport can drop it instead of sending it late.</summary>
        bool IsPending(string requestId);

        /// <summary>How long a queued notification stays worth sending. Zero or less: forever.</summary>
        TimeSpan Timeout { get; }

        /// <summary>The server-to-client channels, including Heartbeat and Lifecycle, for transports that open one stream per channel.</summary>
        IReadOnlyCollection<string> EventChannels { get; }

        void OnReply(string json);

        void OnEvent(string json);
    }
}
