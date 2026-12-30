using System.Buffers.Binary;
using System.Net.Sockets;

namespace OrchardScreen.Client;

internal static class TcpInfo
{
    // mstcpip.h: SIO_TCP_INFO = _WSAIORW(IOC_VENDOR, 39), with a DWORD version as input.
    private const int SioTcpInfo = unchecked((int)0xD8000027);
    private static readonly byte[] Version0 = new byte[4];

    internal static double? RoundTripTimeMs(Socket? socket)
    {
        if (socket is null) return null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // TCP_INFO_v0 has the same layout on x86, x64 and ARM64.
                const int size = 88, rttOffset = 20;
                var info = new byte[size];
                if (socket.IOControl(SioTcpInfo, Version0, info) < rttOffset + sizeof(uint)) return null;
                uint microseconds = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(rttOffset));
                return microseconds == uint.MaxValue ? null : microseconds / 1000.0;
            }

            // Native getsockopt layouts, with different units for the smoothed RTT.
            if (OperatingSystem.IsLinux()) // linux/tcp.h, TCP_INFO, tcp_info.tcpi_rtt
                return ReadField(socket, 11, 68) / 1000.0;
            if (OperatingSystem.IsMacOS()) // netinet/tcp.h, TCP_CONNECTION_INFO, tcp_connection_info.tcpi_srtt
                return ReadField(socket, 0x106, 44);
            return null;
        }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    private static uint? ReadField(Socket socket, int option, int offset)
    {
        Span<byte> info = stackalloc byte[256];
        int length = socket.GetRawSocketOption((int)ProtocolType.Tcp, option, info);
        return length >= offset + sizeof(uint) ? BitConverter.ToUInt32(info[offset..]) : null;
    }
}
