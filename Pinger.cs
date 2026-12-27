using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.InternetHealth;

/// <summary>ICMP echo over an unprivileged datagram socket, so Jellyfin needs neither root nor a ping binary.</summary>
public static class Pinger
{
    private static int _sequence;

    /// <returns>Round trip in milliseconds, or null when there was no answer.</returns>
    /// <exception cref="InvalidOperationException">The system does not allow unprivileged pings.</exception>
    public static async Task<double?> Ping(IPAddress address, TimeSpan timeout, CancellationToken cancel)
    {
        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Icmp);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException("This system does not allow Jellyfin to send pings: " + ex.Message, ex);
        }
        using (socket)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            var sequence = (ushort)Interlocked.Increment(ref _sequence);
            var packet = new byte[32];
            packet[0] = 8;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), sequence);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), Checksum(packet));
            var buffer = new byte[256];
            limit.CancelAfter(timeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, 0), limit.Token).ConfigureAwait(false);
                var started = Stopwatch.GetTimestamp();
                await socket.SendAsync(packet, SocketFlags.None, limit.Token).ConfigureAwait(false);
                while (true)
                {
                    var length = await socket.ReceiveAsync(buffer, SocketFlags.None, limit.Token).ConfigureAwait(false);
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (IsReply(buffer.AsSpan(0, length), sequence)) return elapsed;
                }
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return null;
            }
            catch (SocketException)
            {
                return null; // Unreachable network or host.
            }
        }
    }

    public static bool IsReply(ReadOnlySpan<byte> data, ushort sequence)
    {
        // Some platforms include the IPv4 header.
        if (data.Length > 20 && data[0] >> 4 == 4) data = data[((data[0] & 15) * 4)..];
        return data.Length >= 8 && data[0] == 0 && data[1] == 0 &&
            BinaryPrimitives.ReadUInt16BigEndian(data[6..]) == sequence;
    }

    public static ushort Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (var i = 0; i + 1 < data.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        while (sum >> 16 != 0) sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)~sum;
    }
}
