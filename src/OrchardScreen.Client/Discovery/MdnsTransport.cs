using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OrchardScreen.Client.Discovery;

internal static class MdnsTransport
{
    internal const int ResponderPort = 5353;
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), ResponderPort);

    internal static List<UnicastIPAddressInformation> Interfaces()
    {
        var interfaces = new List<UnicastIPAddressInformation>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !nic.SupportsMulticast ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var ipv4 = nic.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 is not null) interfaces.Add(ipv4);
            }
            catch (NetworkInformationException) { }
        }
        return interfaces;
    }

    internal static async Task<IReadOnlyList<NearbyMac>> BrowseAsync(IPAddress local, CancellationToken ct)
    {
        var round = new MdnsRound();
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(local, 0));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            await socket.SendToAsync(round.ServiceQuery(), SocketFlags.None, Group, ct);
            var buffer = new byte[9000];
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                var datagram = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
                var queries = round.Receive(((IPEndPoint)datagram.RemoteEndPoint).Port, buffer.AsSpan(0, datagram.ReceivedBytes));
                foreach (var query in queries) await socket.SendToAsync(query, SocketFlags.None, Group, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        // A link can disappear mid-round. Each other interface has its own socket and deadline.
        catch (SocketException) { }
        return round.Macs();
    }
}
