using System.Diagnostics;
using System.Threading.Channels;

namespace OrchardScreen.Client.Tests;

/// <summary>Single-threaded video link. All test times are microseconds from the answer.</summary>
internal sealed class VideoTestLink : IDisposable
{
    private static readonly byte[] TestKey = new byte[SrtpReceiver.BlobLength];
    private readonly SrtpReceiver receiver = new(TestKey);
    private readonly Channel<VideoAccessUnit> output = Channel.CreateUnbounded<VideoAccessUnit>();
    private readonly PriorityQueue<byte[], (int Time, int Order)> packets = new();
    private readonly VideoPipeline pipeline;
    private readonly Random jitter;
    private int order, now, nextFree, lastSent;
    private bool peerKnown;

    internal VideoTestLink(int seed = 0)
    {
        jitter = new(seed);
        pipeline = new(Pictures, new Lock(), output);
        pipeline.StartReporting(At(0));
        pipeline.Answered(At(0), 7, 20);
    }

    internal HevcVideoReceiver Pictures { get; } = new();
    internal ReceptionReports Reports => pipeline.Reports;
    internal long Gaps => Reports.Totals().Expected - Reports.Totals().Received;
    internal int JitterUs { get; init; }
    internal int BytesPerSecond { get; init; }
    internal int MaxQueueUs { get; init; } = int.MaxValue;
    internal int Dropped { get; private set; }
    internal Action<int>? OnRefresh { get; set; }
    internal bool CanSendRefresh { get; set; } = true;
    internal MediaEndReason? EndReason { get; private set; }
    internal List<int> ReceiverReports { get; } = [];
    internal List<(int Time, int Kbps)> RateReports { get; } = [];
    internal List<int> Refreshes { get; } = [];

    private static long At(int us) => Stopwatch.Frequency + us * Stopwatch.Frequency / 1_000_000;

    internal void Send(int us, ushort seq, byte[] payload, bool marker = true, int delayUs = 0,
        uint source = 20, uint timestamp = 0)
    {
        var data = SrtpSender.Protect(TestKey, seq, 0, source, payload, marker, timestamp);
        Assert.True(us >= now);
        // Serialize the wire bytes at the bottleneck, then apply independent path delay.
        if (BytesPerSecond > 0)
        {
            Assert.True(us >= lastSent, "Schedule transmissions in send order");
            lastSent = us;
            if (nextFree - us > MaxQueueUs)
            {
                Dropped++;
                return;
            }
            int duration = (int)Math.Ceiling(data.Length * 1_000_000d / BytesPerSecond);
            us = nextFree = Math.Max(us, nextFree) + duration;
        }
        packets.Enqueue(data, (us + delayUs + jitter.Next(JitterUs + 1), order++));
    }

    internal void AdvanceTo(int us)
    {
        Assert.True(us >= now);
        while (EndReason is null)
        {
            int tick = Math.Min(now + 5000, us);
            if (packets.TryPeek(out _, out var due) && due.Time <= tick)
                Deliver(due.Time, packets.Dequeue());
            else if (tick > now) Deliver(tick, null);
            else break;
        }
    }

    private void Deliver(int us, Memory<byte>? packet)
    {
        Assert.True(us >= now);
        now = us;
        var step = pipeline.Receive(receiver, packet, At(now), peerKnown);
        peerKnown |= step.AcceptPeer;
        EndReason = step.Picture.EndReason;
        if (step.ReceiverReport is not null) ReceiverReports.Add(now);
        if (step.RateReport is { } rate) RateReports.Add((now, Wire.U16(rate, 30) & ~7));
        if (step.Picture.RequestRefresh && CanSendRefresh)
        {
            Refreshes.Add(now);
            if (step.Picture.EarlyRefresh is { } gap) Pictures.EarlyRefreshSent(gap, At(now));
            OnRefresh?.Invoke(now);
        }
    }

    internal int[] ReadPictures()
    {
        var dons = new List<int>();
        while (output.Reader.TryRead(out var frame))
        {
            dons.Add(frame.Don);
            Pictures.ConfirmCanvas(frame.Generation);
        }
        return dons.ToArray();
    }

    public void Dispose() => receiver.Dispose();
}
