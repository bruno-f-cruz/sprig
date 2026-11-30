using System.Net;
using System.Net.Sockets;

namespace Sprig.Tests
{
    /// <summary>Free TCP ports from the OS (fixed ranges can fall in ranges Windows reserves, e.g. for Hyper-V).</summary>
    static class Ports
    {
        public static int Free()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public static (int rpc, int events) Pair()
        {
            var rpc = Free();
            var events = Free();
            while (events == rpc) events = Free();
            return (rpc, events);
        }
    }
}
