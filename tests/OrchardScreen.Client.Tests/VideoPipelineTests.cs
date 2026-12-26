namespace OrchardScreen.Client.Tests;

public class VideoPipelineTests
{
    [Theory]
    [InlineData(9900, false)]
    [InlineData(10000, true)]
    [InlineData(10100, true)]
    public void AGapCanCloseInReceptionAfterPlayoutHasMovedOn(int delayUs, bool lost)
    {
        using var link = new VideoTestLink();
        link.Send(0, 1, Keyframe(1));
        link.Send(1000, 2, Fragment(2, 0x80), marker: false);
        link.Send(2000, 3, Fragment(2, 0), marker: false, delayUs: delayUs);
        link.Send(2000, 4, Fragment(2, 0x40));
        link.AdvanceTo(2000);
        Assert.Equal(1, link.Gaps);
        Assert.Equal([1], link.ReadPictures());
        Assert.Equal([2000], link.Refreshes);
        link.AdvanceTo(2000 + delayUs);
        Assert.Equal(0, link.Gaps);
        Assert.Equal(1, link.Reports.ReorderedPackets);
        Assert.Equal(0, link.Reports.TooOldPackets);
        Assert.Equal(lost ? 1 : 0, link.Pictures.LatePackets);
        Assert.Equal(lost ? 1 : 0, link.Pictures.GapTimeouts);
        Assert.Equal(lost ? 1 : 0, link.Pictures.RecoveryAttempts);
        Assert.Equal(lost ? Array.Empty<int>() : [2], link.ReadPictures());
        Assert.Single(link.Refreshes);
    }

    [Theory]
    [InlineData(65, 0)]
    [InlineData(66, 1)]
    public void AShortDelayCanExceedThePacketWindowEvenWithoutNetworkLoss(int last, int missing)
    {
        using var link = new VideoTestLink();
        link.Send(0, 1, Keyframe(1));
        for (ushort seq = 2; seq <= last; seq++)
        {
            int flags = seq == 2 ? 0x80 : seq == last ? 0x40 : 0;
            link.Send(100, seq, Fragment(2, flags), marker: seq == last, delayUs: seq == 2 ? 500 : 0);
        }
        link.Send(700, (ushort)last, Fragment(2, 0x40)); // Duplicate of the last packet.
        link.AdvanceTo(800);
        Assert.Equal(0, link.Dropped);
        Assert.Equal(missing, link.Gaps);
        Assert.Equal(missing, link.Reports.TooOldPackets);
        Assert.Equal(missing, link.Pictures.WindowSkips);
        Assert.Equal(1, link.Reports.DuplicatePackets);
        Assert.Equal(0, link.Pictures.LatePackets);
        Assert.Equal(0, link.Pictures.GapTimeouts);
        Assert.Equal(missing == 0 ? [1, 2] : new[] { 1 }, link.ReadPictures());
    }

    [Fact]
    public void FourDelayedRunsLeaveEightyFourGapsWithZeroLinkDrops()
    {
        using var link = new VideoTestLink();
        for (byte strip = 0; strip < 4; strip++)
        {
            link.Send(0, 1, Keyframe((byte)(1 + strip)), source: 20u + strip);
            // Delay 21 fragments per strip until 64 subsequent packets have passed them.
            for (ushort seq = 2; seq <= 86; seq++)
            {
                int flags = seq == 2 ? 0x80 : seq == 86 ? 0x40 : 0;
                link.Send(100, seq, Fragment((byte)(5 + strip), flags), marker: seq == 86,
                    delayUs: seq <= 22 ? 500 : 0, source: 20u + strip);
            }
        }
        link.AdvanceTo(600);
        Assert.Equal(0, link.Dropped);
        Assert.Equal(84, link.Gaps);
        Assert.Equal(84, link.Reports.TooOldPackets);
        Assert.Equal(4, link.Pictures.WindowSkips);
        Assert.Equal(0, link.Pictures.GapTimeouts);
        Assert.Equal(0, link.Pictures.LatePackets);
    }

    [Theory]
    [InlineData(329, 4, 0)]
    [InlineData(248, 0, 4)]
    public void MissingBurstsAcrossStripsDoNotCountAsLateArrivals(int lost, int skips, int timeouts)
    {
        using var link = new VideoTestLink();
        for (byte strip = 0; strip < 4; strip++)
        {
            // Synthetic split across four independent sequence spaces.
            int gap = (lost + 3 - strip) / 4;
            link.Send(0, 1, Keyframe((byte)(1 + strip)), source: 20u + strip);
            link.Send(500, (ushort)(2 + gap), Keyframe((byte)(5 + strip)), source: 20u + strip);
        }
        link.AdvanceTo(10500);
        Assert.Equal(lost, link.Gaps);
        Assert.Equal(skips, link.Pictures.WindowSkips);
        Assert.Equal(timeouts, link.Pictures.GapTimeouts);
        Assert.Equal(0, link.Pictures.LatePackets);
        Assert.Equal(0, link.Reports.TooOldPackets);
    }

    [Fact]
    public void JitterReordersFragmentsButAllFourStripsArriveBeforeExpiry()
    {
        using var link = new VideoTestLink(seed: 26) { JitterUs = 4000 };
        for (ushort seq = 1; seq <= 16; seq++)
        {
            int flags = seq == 1 ? 0x80 : seq == 16 ? 0x40 : 0;
            for (byte strip = 0; strip < 4; strip++)
                link.Send(seq == 1 ? 0 : 5000, seq, Fragment((byte)(1 + strip), flags, type: 20),
                    marker: seq == 16, source: 20u + strip);
        }
        link.AdvanceTo(20000);
        Assert.True(link.Reports.ReorderedPackets > 0);
        Assert.Equal(0, link.Gaps);
        Assert.Equal(0, link.Pictures.RecoveryAttempts);
        Assert.Equal([1, 2, 3, 4], link.ReadPictures());
    }

    [Fact]
    public void InterleavedStripsMeasureTheSharedLink()
    {
        using var link = new VideoTestLink { BytesPerSecond = 1_000_000 };
        for (ushort seq = 1; seq <= 4; seq++)
        {
            int flags = seq == 1 ? 0x80 : seq == 4 ? 0x40 : 0;
            for (byte strip = 0; strip < 4; strip++)
                link.Send(0, seq, Fragment((byte)(1 + strip), flags, type: 20), marker: seq == 4, source: 20u + strip);
        }
        link.AdvanceTo(1000);
        Assert.Equal([1, 2, 3, 4], link.ReadPictures());
        link.AdvanceTo(50000);
        Assert.Equal([(50000, 8000)], link.RateReports);
        link.AdvanceTo(1000000);
        Assert.Equal([1000000], link.ReceiverReports);
        Assert.Equal(20, link.RateReports.Count);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(50, false)]
    public void SpacingTheSamePacketsAvoidsOverflowAtAFixedBottleneck(int spacingUs, bool overflow)
    {
        using var link = new VideoTestLink { BytesPerSecond = 1_000_000, MaxQueueUs = 1000 };
        for (ushort seq = 1; seq <= 100; seq++)
            link.Send(seq * spacingUs, seq, Keyframe((byte)seq));
        link.Send(10000, 101, Keyframe(101));
        link.AdvanceTo(21000);
        Assert.Equal(overflow, link.Dropped > 0);
        Assert.Equal(link.Dropped, link.Gaps);
        Assert.Equal(0, link.Reports.TooOldPackets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARefreshReturnsOnTheSameStreamAfterAFragmentWasLost(bool earlySent)
    {
        using var link = new VideoTestLink { CanSendRefresh = earlySent };
        link.OnRefresh = now => link.Send(now + 30000, 5, Keyframe(3));
        StartGap(link);
        link.CanSendRefresh = true;
        link.AdvanceTo(12000);
        int sent = earlySent ? 2000 : 12000;
        Assert.Equal([sent], link.Refreshes);
        Assert.Equal(1, link.Pictures.RecoveryAttempts);
        link.AdvanceTo(sent + 29999);
        Assert.Empty(link.ReadPictures());
        link.AdvanceTo(sent + 30000);
        Assert.Equal([3], link.ReadPictures());
        Assert.Equal(1, link.Pictures.CompletedRecoveries);
        link.AdvanceTo(4000000);
        Assert.Null(link.EndReason);
        Assert.Single(link.Refreshes);
    }

    [Fact]
    public void SilenceAfterLossRetriesRefreshThenEndsAtTheRecoveryDeadline()
    {
        using var link = new VideoTestLink();
        StartGap(link);
        link.AdvanceTo(3011999);
        Assert.Null(link.EndReason);
        link.AdvanceTo(3012000);
        Assert.Equal(MediaEndReason.RecoveryTimeout, link.EndReason);
        Assert.Equal([2000, 1002000, 2002000, 3002000], link.Refreshes);
    }

    private static void StartGap(VideoTestLink link)
    {
        link.Send(0, 1, Keyframe(1));
        link.Send(1000, 2, Fragment(2, 0x80), marker: false);
        link.Send(2000, 4, Fragment(2, 0x40));
        link.AdvanceTo(2000);
        Assert.Equal([1], link.ReadPictures());
    }

    private static byte[] Keyframe(byte don) => [40, 1, 0, don, 7];
    private static byte[] Fragment(byte don, int flags, int type = 1) => [0x62, 1, (byte)(flags | type), 0, don, 7];
}
