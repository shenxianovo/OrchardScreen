using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private volatile MediaSession? media;
    private volatile TaskCompletionSource? retrySettled;
    private Task? framebufferResume;
    // The old Mac agent can close UDP before screensharingd has a replacement. While
    // waiting for the switch or fresh pixels, keep display RPCs off that dead agent.
    private volatile TaskCompletionSource? fallbackDisplayReady;
    private bool mediaOffered; // Last 0x1c was queued after the last 0x1d. Guarded by lifetime.
    private (int Audio, int Video)? announcedPorts;
    private (int Audio, int Video)? loginPorts;
    private bool awaitingSwitchAnnouncement;
    private bool restartMediaOnLayout;
    private bool reofferRequested;
    private PresentationRegion offeredRegion; // Written by the reader and by retries; guarded by lifetime.
    private PresentationRegion OfferedRegion
    {
        get { lock (lifetime) return offeredRegion; }
        set { lock (lifetime) offeredRegion = value; }
    }
    // The display the current media session captures. Canvas is the size its answer confirmed.
    private sealed record VideoTarget(uint? DisplayId, (int Width, int Height)? Canvas);
    private volatile VideoTarget? videoTarget;
    public MediaSession? Media => media;
    public bool MediaRequested => options.Media;
    /// <summary>Raised once per media session, including retries and announcements without ports.</summary>
    public event Action<MediaSession>? MediaStarted;
    public bool IsMediaBusy => retrySettled is not null || media is { State: MediaState.Negotiating } or { ReofferPending: true };
    /// <summary>A retry completed startup or a display request settled. Recheck pending work on this connection.</summary>
    public event Action? MediaOrDisplaySettled;

    private PresentationRegion VideoRegion(DisplayLayout layout)
    {
        var target = videoTarget;
        return layout.Combined.SessionRegion(target?.DisplayId, target?.Canvas);
    }

    /// <summary>The region a decoded video canvas of this size shows. Prefers the display the session already
    /// identified, so a same-sized display elsewhere in the layout does not take over the input.</summary>
    public PresentationRegion PresentedVideoRegion(DisplayLayout layout, (int Width, int Height) canvas) =>
        videoTarget is { DisplayId: { } id } ? layout.Combined.SessionRegion(id, canvas) : layout.Combined.PresentedRegion(canvas);

    public PresentationRegion SessionDisplay(DisplayLayout layout) =>
        layout.SingleDisplaySelected ? layout.FramebufferRegion : VideoRegion(layout);

    private async ValueTask HandleMedia(byte[] payload, CancellationToken ct)
    {
        if (!options.Media || payload.Length < 4) return;
        int type = Wire.U16(payload, 2);
        if (type == 2)
        {
            Count("media answer");
            var answer = MediaAnswer.Parse(payload);
            Report($"Media answer: video SSRC={answer?.VideoSsrc} canvas={answer?.CanvasSize}");
            var answering = media;
            if (answering is not null && (answering.State == MediaState.Negotiating || answering.ReofferPending) &&
                answer?.CanvasSize is { } canvas)
            {
                var confirmed = DesktopLayout.PresentedRegion(canvas);
                // The answer only gives a size. Keep the display this offer was for whenever it is consistent.
                var displayId = OfferedRegion is { DisplayId: { } offeredId } offered &&
                    (answering.ReofferPending || offered.PixelSize == canvas) ? offeredId : (uint?)null;
                var target = new VideoTarget(displayId ?? confirmed.DisplayId, canvas);
                videoTarget = target;
                if (confirmed.DisplayId.HasValue && confirmed.DisplayId == target.DisplayId) OfferedRegion = confirmed;
                answering.SetCanvasSize(canvas);
            }
            answering?.Answered(Stopwatch.GetTimestamp(), answer?.VideoSsrc);
            await ReofferIfChanged(ct);
            return;
        }
        if (type != 1 || media is not null && !awaitingSwitchAnnouncement && !loginWindowSeen) return;
        (int Audio, int Video)? ports = payload.Length >= 22 && Wire.U16(payload, 8) != 0 && Wire.U16(payload, 14) != 0
            ? (Wire.U16(payload, 8), Wire.U16(payload, 14)) : null;
        Report($"Media announcement {Convert.ToHexString(payload.AsSpan(0, Math.Min(payload.Length, 32)))}");
        if (media is not null)
        {
            // A port change can precede both the status and the desktop layout.
            // Keep the login window playing until one of them confirms the switch.
            if (loginWindowSeen && !awaitingSwitchAnnouncement)
            {
                if (ports is not null) loginPorts = ports;
                return;
            }
            // The new agent's announcement can even follow the answer to our same-size offer.
            if (ports is not null)
            {
                lock (lifetime) announcedPorts = ports;
                awaitingSwitchAnnouncement = false;
                await ReofferIfChanged(ct);
            }
            return;
        }
        await StartMedia(ports, retry: false, ct);
    }

    private async ValueTask StartMedia((int Audio, int Video)? ports, bool retry, CancellationToken ct)
    {
        MediaSession created;
        string? bindError = null;
        byte[]? offer = null;
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // A handoff may have started while a retry was waiting for the
            // previous framebuffer writes. Only the new layout may restart it.
            if (retry && restartMediaOnLayout) return;
            if (ports is not { } requested)
                created = new(MediaState.Unavailable, MediaEndReason.NoPorts);
            else
            {
                var local = ((IPEndPoint)client.Client.LocalEndPoint!).Address;
                try
                {
                    created = new(local, requested.Audio, requested.Video, PendingDisplayRequest, retry)
                    {
                        RoundTripMs = GetTcpRoundTripTimeMs
                    };
                }
                catch (SocketException error)
                {
                    bindError = error.Message;
                    created = new(MediaState.Failed, MediaEndReason.BindFailed);
                }
            }
            framebufferResume = null;
            reofferRequested = false;
            created.StateChanged += state =>
            {
                if (state == MediaState.Failed) _ = ResumeFramebuffer(created);
                if (retry) Report($"Media retry: {state} {created.EndReason}");
            };
            if (created.State == MediaState.Negotiating)
            {
                announcedPorts ??= ports;
                // A retry offers the previously captured display again, but only its answer confirms it.
                videoTarget = videoTarget?.DisplayId is { } previous ? new(previous, null) : null;
                offeredRegion = VideoRegion(DesktopLayout);
                if (displayLayout is not null) created.SetCanvasSize(offeredRegion.PixelSize);
                offer = created.CreateOffer(Probe.ReuseOffer);
            }
            media = created;
        }
        try
        {
            if (bindError is not null) Report($"Media UDP bind failed: {bindError}");
            MediaStarted?.Invoke(created);
            // No ports or no sockets: framebuffer updates need 0x3f2 withdrawn, as after media.
            if (offer is null)
            {
                if (retry) Report($"Media retry: {created.State} {created.EndReason}");
                await ResumeFramebuffer(created);
                return;
            }
            ValueTask combine;
            lock (lifetime)
                combine = created.State == MediaState.Negotiating && selectedDisplayId.HasValue
                    ? SetDisplay(null, ct) : ValueTask.CompletedTask;
            await combine;
            // A subscriber may already have stopped media.
            ValueTask sending;
            lock (lifetime)
            {
                if (created.State != MediaState.Negotiating) return;
                sending = SendMediaOffer(offer, retry, ct);
            }
            await sending.ConfigureAwait(false);
            created.OfferSent(Stopwatch.GetTimestamp());
        }
        catch
        {
            created.Stop("Sending the media offer failed.", MediaEndReason.ReceiveFailed);
            throw;
        }
        finally
        {
            if (offer is not null) CryptographicOperations.ZeroMemory(offer);
        }
    }

    private ValueTask SendMediaOffer(byte[] offer, bool retry, CancellationToken ct)
    {
        mediaOffered = true;
        return retry
            ? io.Send("SetEncodings", Messages.SetEncodings([0x3f2, .. Encodings]), ct, ("MediaStreamOptions", offer))
            : io.Send("MediaStreamOptions", offer, ct);
    }

    private async ValueTask ReofferIfChanged(CancellationToken ct)
    {
        if (media is not { State: MediaState.Active, ReofferPending: false } active ||
            displayLayout is not { } layout) return;
        if (announcedPorts is { } ports && ports != active.Ports && (reofferRequested || !DisplayRequestPending))
        {
            lock (lifetime)
            {
                if (disposed || media != active || active.State != MediaState.Active) return;
                media = null; // Retiring these sockets must not withdraw HEVC on the control connection.
            }
            active.Dispose();
            await StartMedia(ports, retry: false, ct);
            return;
        }
        var region = VideoRegion(layout);
        var offered = OfferedRegion;
        if (!reofferRequested && region.PixelSize == offered.PixelSize && region.LogicalSize == offered.LogicalSize) return;
        var offer = active.BeginReoffer(region.PixelSize, Probe.ReuseOffer);
        if (offer is null) return;
        OfferedRegion = region;
        reofferRequested = false;
        try
        {
            ValueTask sending;
            lock (lifetime)
            {
                if (disposed || media != active || active.State != MediaState.Active) return;
                sending = SendMediaOffer(offer, retry: false, ct);
            }
            await sending;
            active.OfferSent(Stopwatch.GetTimestamp());
            Count("media re-offer");
        }
        finally { CryptographicOperations.ZeroMemory(offer); }
    }

    /// <summary>Withdrawing 0x3f2 restores RFB pixels, but the Mac keeps sending UDP. Reapply the
    /// virtual display's current size to stop that stream. A retry can start it on the same connection.</summary>
    internal Task ResumeFramebuffer(MediaSession ended)
    {
        lock (lifetime)
        {
            if (disposed || !ReferenceEquals(media, ended)) return Task.CompletedTask;
            return framebufferResume ??= WithdrawMedia(ended);
        }
    }

    private async Task WithdrawMedia(MediaSession ended, bool rearm = true)
    {
        // An outstanding resize already stopped UDP. In that case ReadLayout will
        // select the display on its reply and no additional resize is needed.
        bool defer = UsesVirtualDisplay && ended.EndReason == MediaEndReason.ReceiveFailed &&
            (mediaOffered || PendingDisplayRequest() is not null);
        if (defer && mediaOffered) fallbackDisplayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        probeCombined = false;
        Volatile.Write(ref resync, Stopwatch.GetTimestamp());
        try
        {
            // Queue both writes under lifetime so a concurrent resize or retry sees the pending layout.
            var withdraw = io.Send("SetEncodings", Messages.SetEncodings(Encodings), CancellationToken.None);
            if (UsesVirtualDisplay && mediaOffered && !defer)
                withdraw = SentBoth(withdraw, SendResize(CurrentDisplayConfiguration(), CancellationToken.None));
            await withdraw;
            if (!rearm) return;
            if (!defer) await SelectFramebufferDisplay(CancellationToken.None, resuming: true);
            await RearmFramebuffer(CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Report($"Resuming framebuffer updates failed: {e.Message}");
        }
    }

    private void ReleaseFallbackDisplay()
    {
        fallbackDisplayReady?.TrySetResult();
        fallbackDisplayReady = null;
    }

    private ValueTask ResumeDisplayOnPixels(CancellationToken ct)
    {
        lock (lifetime)
        {
            if (disposed || fallbackDisplayReady is null || resync != 0) return default;
            // A combined desktop can have gaps. Select the captured display on the
            // first pixels so its framebuffer can become complete.
            var stop = Framebuffer.IsComplete ? SendResize(CurrentDisplayConfiguration(), ct) : default;
            return SentBoth(stop, SelectFramebufferDisplay(ct, resuming: true));
        }
    }

    private ValueTask SelectFramebufferDisplay(CancellationToken ct, bool resuming = false)
    {
        lock (lifetime)
        {
            if (restartMediaOnLayout || !resuming && fallbackDisplayReady is not null) return default;
            if (displayLayout is not { HasMultipleDisplays: true } layout ||
                media is { State: MediaState.Negotiating or MediaState.Active } || probeCombined)
                return ValueTask.CompletedTask;
            if (!resuming && selectedDisplayId.HasValue) return ValueTask.CompletedTask;
            var id = layout.Find(videoTarget?.DisplayId)?.Id ?? layout.Displays.FirstOrDefault(d => (d.Flags & 1) != 0)?.Id;
            return id.HasValue && id != selectedDisplayId ? SetDisplay(id, ct) : ValueTask.CompletedTask;
        }
    }

    private int[] Encodings => [.. (Probe.Encodings ?? Messages.Encodings).Where(e => e != 0x3f2)];

    /// <summary>Starts a fresh offer on the current agent's UDP ports after framebuffer fallback.</summary>
    public Task<bool> RetryMediaAsync(CancellationToken ct) => RetryMediaAsync(ct, afterSwitch: false);

    private async Task<bool> RetryMediaAsync(CancellationToken ct, bool afterSwitch)
    {
        MediaSession previous;
        (int Audio, int Video) ports;
        Task resumed;
        lock (lifetime)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!options.Media || restartMediaOnLayout != afterSwitch || IsMediaBusy || announcedPorts is not { } currentPorts ||
                media is not { State: MediaState.Failed } failed || failed.EndReason == MediaEndReason.BindFailed)
                return false;
            // A retry can observe Failed before the failure callback has queued the stop request.
            resumed = ResumeFramebuffer(failed);
            if (LayoutReplyPending) return false;
            previous = failed;
            ports = currentPorts;
            // Clear the switch only when reserving its retry. A resize that won
            // this lock first will give us another chance on its layout reply.
            restartMediaOnLayout = false;
            retrySettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // If no pixels or switch arrived, there is no 0x451 to wait for. The
            // new offer supersedes the old stream and its deferred stop.
            ReleaseFallbackDisplay();
        }
        try
        {
            await resumed.WaitAsync(ct).ConfigureAwait(false);
            previous.Dispose();
            ct.ThrowIfCancellationRequested();
            Report($"Retrying HEVC after {previous.EndReason} on the existing connection");
            await StartMedia(ports, retry: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = FinishRetry(media);
        }
        return true;
    }

    private async Task FinishRetry(MediaSession? attempt)
    {
        if (attempt?.RetryStartup is { } startup)
        {
            await startup.ConfigureAwait(false);
            if (attempt.State == MediaState.Active) Report("HEVC retry delivered video");
        }
        lock (lifetime)
        {
            retrySettled!.TrySetResult();
            retrySettled = null;
        }
        MediaOrDisplaySettled?.Invoke();
    }
}
