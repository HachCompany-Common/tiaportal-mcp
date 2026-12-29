// Lab patch: Windows OpenSSH does not deliver stdin to a .NET Framework process after its first read, so the server
// can serve one TCP client on loopback instead; the host reaches it with 'ssh -W 127.0.0.1:<port>'.
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using TiaMcpServer.Siemens;

namespace TiaMcpServer
{
    public static class LabTransport
    {
        // One Portal for every TCP client, so an attached or started TIA Portal survives between connections.
        public static readonly Portal SharedPortal = new Portal();

        public static Stream? Accept(int? port)
        {
            if (port == null) return null;
            var listener = new TcpListener(IPAddress.Loopback, port.Value);
            listener.Start();
            var client = listener.AcceptTcpClient();
            listener.Stop();
            client.NoDelay = true;
            return client.GetStream();
        }

        public static IMcpServerBuilder WithLabTransport(this IMcpServerBuilder builder, Stream? stream)
        {
            return stream == null ? builder.WithStdioServerTransport() : builder.WithStreamServerTransport(stream, stream);
        }
    }
}
