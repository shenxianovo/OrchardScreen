# When to request another keyframe

In the 237 ms round-trip scenario, v0.4.8 could ask for a second keyframe
after 200 ms, before the first one could reach the receiver. Allowing for
the round trip cut requests from 6.17 to 3.04 per eight seconds. Timely
delivery rose from 85.50% to 87.45%. When the request really was lost,
the longer wait could cost time. The mean longest gap in this scenario
increased from 371 to 392 ms.

## Receiver

The [receiver](../src/OrchardScreen.Client/MediaTransport/HevcVideoReceiver.cs)
samples the control socket once per recovery. It sends the initial full
intra request (FIR) as before. If video keeps arriving without a base IDR,
the first retry waits for the smoothed RTT plus 35 ms for frame scheduling,
bounded between 160 and 500 ms. Later waits use the elapsed recovery time at
the last request, with the same lower bound and a one-second upper bound.
For a 237 ms sample this gives approximately 272, 272, 544 and 1,000 ms
between requests. Arrival times affect the exact schedule.

The receiver keeps the one-second interval during silence, while a base IDR
is arriving or while awaiting canvas confirmation. The three-second recovery
deadline stays fixed. Without a socket estimate the v0.4.8 schedule applies.
The audio path, reorder wait, rate feedback and wire format are unchanged.

[TcpInfo](../src/OrchardScreen.Client/TcpInfo.cs) uses the existing Windows
SIO_TCP_INFO reading, [Linux TCP_INFO](https://github.com/torvalds/linux/blob/master/include/uapi/linux/tcp.h)
and macOS TCP_CONNECTION_INFO. TCP can follow a different route from UDP.
The estimate can also lag behind route changes when the control socket is
idle. A moving average of observed keyframe response times would include
encoder and queueing delays. We kept the socket estimate because a clean
session supplies no recovery samples and an IDR carries no request ID to
distinguish replies after retries.

## Simulation

Run from the repository root with .NET 11, Python 3.12+ and the history
containing v0.4.8. Use `--read` to analyze a saved pair of CSV files.

```sh
for split in validation stress test rtt routes encoder
do
    python3 tests/VideoLab/compare.py "$split" out/retries --rtt --jobs 2
done
dotnet run --project tests/VideoLab -c Release -- rtt out/retries/trace.csv return-fade 860214
```

Each job builds a receiver in a separate temporary directory. Each receiver
can play up to four sessions in parallel. Multiple invocations writing the
same split should use different output directories. Serial and two-job runs
produced byte-identical CSVs for `routes --rtt` and `dev --stages`.

The [driver](../tests/VideoLab/Program.cs) uses the same sender and
[metrics](video-experiments.md#what-the-simulator-measures) for both receivers.
For the new receiver it models a socket estimate per session using the sum
of the path delays scaled by 0.92–1.08 plus 0–9 ms. Selected profiles bias
the control estimate further or add a delay before the encoder acts on a
request. No delivery outcome enters the controller.

In development a simple longer timeout compounded the delay on repeated
loss. In `return-fade` seed 860214 two consecutive retries were lost and
the next one came too late. We tried shorter floors, different backoffs
and early retries on broken IDR fragments. Giving a lost request a second
chance at the same interval removed the timeout in that run. The `rtt`
set became development data when we used this failure to change the policy.
The original `test` suite was also used for selection.

| Split | Pairs | Timely % | Stale % | FIR/run | Mean longest gap (ms) | Exits |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| validation | 240 | 95.60 → 96.03 | 2.75 → 2.31 | 2.68 → 2.73 | 206 → 173 | 0 → 0 |
| stress | 312 | 80.12 → 83.01 | 16.48 → 13.43 | 7.15 → 7.47 | 683 → 514 | 4 → 4 |
| test | 288 | 89.43 → 90.05 | 6.93 → 6.39 | 6.07 → 5.94 | 368 → 340 | 0 → 0 |
| rtt | 288 | 87.23 → 87.32 | 10.83 → 10.77 | 6.01 → 4.69 | 417 → 405 | 0 → 0 |
| routes (held out) | 480 | 86.13 → 86.56 | 12.01 → 11.62 | 5.63 → 4.84 | 486 → 457 | 3 → 2 |

We ran `routes` after freezing the receiver, using 12 new profiles and 40
seeds (410401–410440). Each pair uses the same path. The mean reduction
was 0.79 requests per run (95% paired bootstrap interval 0.67–0.91).
The timely delivery change of +0.43 percentage points has a wider interval
(−0.11 to +0.99). This supports fewer requests on these profiles. The data
are consistent with little change in timely delivery. The bootstrap resamples
whole seeds across the 12 profiles, 10,000 times.

The office control remained at 100% timely delivery with no FIRs. On the
369 ms path with 16% feedback loss, timely delivery fell from 78.50% to
76.69% and mean longest gap rose from 769 to 871 ms. Underestimating the
UDP round trip also caused extra retries in `fast-control` (8.18 → 8.70).

A separate `encoder` check varied RTT (10, 80, 150 ms) and encoder delay
(15 or 40 ms) at 30 fps, 24 seeds each. At 10 and 80 ms the number of
requests was unchanged. With 150 ms RTT plus 40 ms of encoding, mean
requests increased from 4.67 to 6.38. Timely delivery rose from 87.52%
to 87.95% and P95 delay increased by 2.22 ms. The 35 ms allowance does
not cover every encoder.

Across these six suites, 301 of the 1,752 v0.4.8 runs never entered
recovery. For each of those runs the new receiver matched every CSV field.

## Local Mac measurements

A temporary CLI probe connected to the Mac's actual screen sharing service
on the same machine. It acknowledged arriving access units and fed the
shared HEVC stream to FFmpeg in memory. The display stayed at 3072 × 1768
pixels. A non-interactive panel on the OrchardScreen virtual display played
a static grayscale desktop, scrolling text inside a 640 × 160 rectangle,
and a moving full-screen texture. The animations repeated a 24-frame loop
at 24 fps. All three workloads ran for six seconds per connection.

We rotated the order of three receivers across nine connections. The first
control used the four video transport files from `5c5c5c5`. All three used
the same v0.4.8 CLI probe. Each cell is the median of three runs. The
rate includes all received video RTP bytes between 0.85 and 5.85 seconds
of each phase. Updates count distinct RTP timestamps in that interval.

| Workload | Receiver | Mbps | Y PSNR (dB) | Y SSIM | Updates / 5 s |
| --- | --- | ---: | ---: | ---: | ---: |
| Static | Fixed 10 ms | 0.00272 | 45.82 | 0.99783 | 14 |
| Static | v0.4.8 | 0.00272 | 46.60 | 0.99817 | 14 |
| Static | RTT | 0.00272 | 47.19 | 0.99837 | 14 |
| Scroll | Fixed 10 ms | 0.270 | 51.85 | 0.99970 | 299 |
| Scroll | v0.4.8 | 0.268 | 51.82 | 0.99973 | 298 |
| Scroll | RTT | 0.258 | 51.83 | 0.99977 | 286 |
| Motion | Fixed 10 ms | 15.20 | 39.07 | 0.97946 | 297 |
| Motion | v0.4.8 | 15.16 | 39.10 | 0.97991 | 298 |
| Motion | RTT | 15.79 | 38.74 | 0.97759 | 290 |

The decoder returned full-range 4:4:4 strips, 3072 × 448 each. We composed
the latest strips, clipped the padded bottom rows and compared luma with
the original grayscale pixels at native scale. The region was the scroll
rectangle for text and the center 1920 × 1080 pixels otherwise. Samples
roughly 160 ms apart matched the closest loop frame by sparse squared
error. The static score used the last three samples. PSNR pools squared
errors before conversion to dB. SSIM averages non-overlapping 8 × 8 blocks.

All nine connections had zero missing packets, FIRs and recoveries.
The changed retry code never ran on these clean connections. We screened
for a median decline greater than 0.5 dB or 0.005 SSIM, a rate increase
above the larger of 10% and 0.1 Mbps, or over 5% fewer updates during
motion or scrolling. All three passed against v0.4.8. Motion rate rose 4.1%
and PSNR fell 0.37 dB. The ranges overlap across repeated runs. Three runs
cannot establish equivalence. These checks measure received luma and
traffic. They exclude color accuracy, presentation latency and real WANs.

### Checking for interference between capture and scoring

In the first series, scoring one run could overlap the next capture.
We repeated four connections in v0.4.8, RTT, RTT, v0.4.8 order and
deferred all decoding until after capture. We sampled moving images at
least 30 ms apart and gave equal weight to all 24 positions observed in
each animation. The table gives the median of two runs per version.

| Workload | Mbps | Y PSNR (dB) | Y SSIM | Updates / 5 s |
| --- | ---: | ---: | ---: | ---: |
| Static | 0.00272 → 0.00272 | 47.96 → 45.84 | 0.99859 → 0.99786 | 14 → 14 |
| Scroll | 0.265 → 0.270 | 51.83 → 51.85 | 0.99962 → 0.99962 | 289 → 298.5 |
| Motion | 14.85 → 14.62 | 38.28 → 38.17 | 0.97599 → 0.97555 | 295.5 → 298 |

The 2.12 dB static drop triggered investigation. Static scoring was the
same in both series. Across five runs per version, static PSNR ranged
from 44.90 to 49.70 dB on v0.4.8 and 45.04 to 49.69 dB on RTT, with
medians of 47.25 and 46.64 dB. Every static window had 14 updates and
reported 60,000 kbps to the sender. All 13 clean connections had zero
missing packets, FIRs and recoveries. We found no evidence tying the
variation to retry timing. The cause of the live variation remains open.

To isolate the receiver, we encoded the three reference patterns once
with x265 at 24 fps, using four 1920 × 272 strips per frame. We fed the
same 7,807 SRTP packets through both receivers using VideoTestLink.
All 288 output units matched the 8,784,942 input Annex B bytes. Delivery
times, strip metadata and the 59 rate and three receiver reports matched
byte for byte. FFmpeg decoded the stream without errors. The RTT callback
was never called. This controls for the input bitstream. Live desktop
pixels were held in memory only, so the replay uses synthetic input.

### Recovery on the same Mac

Two separate instrumented sessions requested recovery six times each
during full-screen motion. Each suppressed the first FIR on alternate
trials before the UDP send. We timed the interval from triggering recovery
to receiving a new generation's base-strip IDR. The candidate reported
1 ms TCP RTT. Both sessions delivered six base IDRs with six transmitted
requests, zero missing packets and no duplicate FIRs.

| First FIR | v0.4.8 (ms) | RTT (ms) |
| --- | --- | --- |
| Delivered | 34.96, 43.49, 22.24 | 35.56, 13.74, 29.01 |
| Suppressed | 215.59, 234.43, 237.50 | 189.32, 176.40, 201.45 |

The median with the first FIR suppressed fell from 234.43 to 189.32 ms.
This is the reason for keeping the shorter floor on low-latency connections.
