using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sprig;
using Sprig.Http;
using Sprig.ZeroMQ;

namespace Bonsai.Sprig
{
    /// <summary>The ports a protocol's spec declares for its transports; null where the spec declares none.</summary>
    public sealed class EndpointDefaults
    {
        public EndpointDefaults(int? zmqRpc, int? zmqEvents, int? httpPort)
        {
            ZmqRpc = zmqRpc;
            ZmqEvents = zmqEvents;
            HttpPort = httpPort;
        }

        public int? ZmqRpc { get; }
        public int? ZmqEvents { get; }
        public int? HttpPort { get; }
    }

    /// <summary>Turns the addresses of a Create node (<c>zmq://host[:port]</c>, <c>http://host[:port]</c>) into transports, as Python's connect and serve do.</summary>
    public static class Transports
    {
        const string ZmqScheme = "zmq://";
        const string HttpScheme = "http://";

        /// <summary>Comma-separated <c>zmq://bind[:rpc][?events=port]</c> and <c>http://bind[:port]</c>; missing ports come from the spec.</summary>
        public static IServerTransport[] ForServer(string addresses, EndpointDefaults defaults)
        {
            var entries = (addresses ?? "").Split(',').Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();
            if (entries.Length == 0) throw Unsupported(addresses, Schemes);
            return entries.Select(a => ServerTransport(a, defaults)).ToArray();
        }

        /// <summary><c>zmq://host[:rpc]</c>, whose events address is the one the server reports, or <c>http://host[:port]</c>.</summary>
        public static IClientTransport ForClient(string address, EndpointDefaults defaults)
        {
            var trimmed = (address ?? "").Trim();
            string host;
            int? port;
            string query;
            if (trimmed.StartsWith(HttpScheme, StringComparison.OrdinalIgnoreCase))
            {
                Split(trimmed, HttpScheme, out host, out port, out query);
                if (query != null) throw new ArgumentException("Invalid address '" + trimmed + "'. Use http://host:port.");
                return new HttpClientTransport(HttpScheme + host + ":" + Required(port ?? defaults.HttpPort, trimmed, "http").ToString(CultureInfo.InvariantCulture));
            }
            if (!trimmed.StartsWith(ZmqScheme, StringComparison.OrdinalIgnoreCase)) throw Unsupported(trimmed, Schemes);
            Split(trimmed, ZmqScheme, out host, out port, out query);
            return new ZmqClientTransport(Endpoint(host, Required(port ?? defaults.ZmqRpc, trimmed, "rpc")));
        }

        static IServerTransport ServerTransport(string address, EndpointDefaults defaults)
        {
            string host;
            int? rpc;
            string query;
            if (address.StartsWith(HttpScheme, StringComparison.OrdinalIgnoreCase))
            {
                Split(address, HttpScheme, out host, out rpc, out query);
                if (query != null) throw new ArgumentException("Invalid address '" + address + "'. Use http://host:port.");
                return new HttpServerTransport(host, Required(rpc ?? defaults.HttpPort, address, "http"));
            }
            if (!address.StartsWith(ZmqScheme, StringComparison.OrdinalIgnoreCase)) throw Unsupported(address, Schemes);
            Split(address, ZmqScheme, out host, out rpc, out query);
            var events = defaults.ZmqEvents;
            if (query != null)
            {
                const string key = "events=";
                int parsed;
                if (!query.StartsWith(key, StringComparison.Ordinal) || !int.TryParse(query.Substring(key.Length), NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
                    throw new ArgumentException("Invalid address '" + address + "'. Use zmq://host:port?events=port.");
                events = parsed;
            }
            return new ZmqServerTransport(
                Endpoint(host, Required(rpc ?? defaults.ZmqRpc, address, "rpc")),
                Endpoint(host, Required(events, address, "events")));
        }

        static void Split(string address, string scheme, out string host, out int? port, out string query)
        {
            if (!address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) throw Unsupported(address, "zmq://host:port");
            var rest = address.Substring(scheme.Length).TrimEnd('/');
            var q = rest.IndexOf('?');
            query = q < 0 ? null : rest.Substring(q + 1);
            if (q >= 0) rest = rest.Substring(0, q);
            var colon = rest.LastIndexOf(':');
            if (colon < rest.LastIndexOf(']')) colon = -1;
            if (colon < 0)
            {
                host = rest;
                port = null;
            }
            else
            {
                int parsed;
                if (!int.TryParse(rest.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
                    throw new ArgumentException("Invalid port in address '" + address + "'. Use " + scheme + "host:port.");
                host = rest.Substring(0, colon);
                port = parsed;
            }
            if (host.Length == 0)
                throw new ArgumentException("Address '" + address + "' has no host. Use " + scheme + "host:port.");
        }

        const string Schemes = "zmq://host:port or http://host:port";

        static ArgumentException Unsupported(string address, string use)
        {
            return new ArgumentException("Unsupported address '" + address + "'. Use " + use + ".");
        }

        static int Required(int? port, string address, string which)
        {
            if (port == null)
                throw new ArgumentException("Address '" + address + "' has no " + which + " port and the protocol declares no default.");
            return port.Value;
        }

        static string Endpoint(string host, int port)
        {
            return "tcp://" + host + ":" + port.ToString(CultureInfo.InvariantCulture);
        }
    }
}
