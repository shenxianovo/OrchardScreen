using System.Diagnostics;
using System.Threading.Channels;

namespace OrchardScreen.Client;

internal readonly record struct VideoStep(VideoReceiveResult Picture, bool AcceptPeer, bool PollBeforeReceive,
    byte[]? ReceiverReport, byte[]? RateReport);

/// <summary>One video session, driven by datagrams and idle ticks. The caller serializes stream changes
/// and packet delivery. Decoder callbacks and snapshots share the shorter stats lock.</summary>
internal sealed class VideoPipeline(HevcVideoReceiver pictures, Lock statsLock, Channel<VideoAccessUnit> output)
{
    internal ReceptionReports Reports { get; } = new(0, "orchardscreen", VideoRateFeedback.ClockRate);
    internal VideoRateFeedback Rate { get; private set; } = null!;
    internal long VideoPackets { get; private set; }
    internal long AuthFailures { get; private set; }
    internal long RtcpReceived { get; private set; }
    private long reported, rateReported;

    // Both reporting intervals span reoffers and start when the receive loop starts.
    internal void StartReporting(long now) => reported = rateReported = now;

    internal void Answered(long now, uint senderSsrc, uint? videoBaseSsrc)
    {
        Reports.StartStream(senderSsrc);
        Rate = new(senderSsrc);
        pictures.Answered(now, videoBaseSsrc);
    }

    /// <summary>Null is an idle tick. An empty UDP datagram is still a packet.
    /// Consume the returned feedback before advancing to the next tick.</summary>
    internal VideoStep Receive(SrtpReceiver receiver, Memory<byte>? packet, long now, bool peerKnown,
        Action<ReadOnlySpan<byte>>? tap = null)
    {
        var wire = packet.GetValueOrDefault();
        var bytes = wire.Span;
        bool rtcp = bytes.Length >= 2 && bytes[1] is >= 200 and <= 207;
        bool retired = bytes.Length >= (rtcp ? 8 : 12) && !pictures.AcceptsSource(Wire.U32(bytes, rtcp ? 4 : 8));
        ReadOnlyMemory<byte> plain = default;
        ulong index = 0;
        bool check = packet.HasValue && !retired;
        bool rejected = false;
        if (check)
        {
            if (rtcp)
            {
                var control = receiver.UnprotectRtcp(bytes);
                rejected = control is null;
                if (control is not null) Reports.Compound(control, now);
            }
            else
            {
                plain = receiver.UnprotectRtp(wire, out bool authenticated, out index);
                rejected = !authenticated;
                if (!plain.IsEmpty) tap?.Invoke(plain.Span);
            }
        }

        bool acceptPeer = check && !rejected;
        // Read contiguous fragments directly. Poll at picture boundaries so an idle desktop
        // doesn't cause a stream of receive timeout exceptions.
        bool poll = plain.IsEmpty || (plain.Span[1] & 0x80) != 0;
        VideoReceiveResult result;
        lock (statsLock)
        {
            ReadOnlyMemory<byte> hevc = default;
            if (packet.HasValue) VideoPackets++;
            if (rtcp && acceptPeer) RtcpReceived++;
            if (rejected) AuthFailures++;
            if (acceptPeer && !rtcp && plain.IsEmpty && bytes.Length >= 12)
                Reports.Filtered(Wire.U32(bytes, 8), index);
            if (!plain.IsEmpty)
            {
                var rtp = plain.Span;
                uint source = Wire.U32(rtp, 8), timestamp = Wire.U32(rtp, 4);
                Reports.Packet(source, index, timestamp, now, bytes.Length);
                if ((rtp[1] & 0x7f) == 100)
                {
                    Rate.Packet(source, timestamp, index, now, bytes.Length, (rtp[1] & 0x80) != 0);
                    hevc = plain;
                }
            }
            result = pictures.Receive(hevc, index, now, output);
        }

        byte[]? report = null, rate = null;
        if ((peerKnown || acceptPeer) && now - reported >= Stopwatch.Frequency)
        {
            reported = now;
            report = Reports.Build(now);
        }
        if (now - rateReported >= Stopwatch.Frequency / 20)
        {
            rateReported = now;
            rate = Rate.Build(now);
        }
        return new(result, acceptPeer, poll, report, rate);
    }
}
