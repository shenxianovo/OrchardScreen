# HEVC recovery under network impairment

A 15 ms delay can cost a complete reference chain even when every datagram
arrives. In the development runs with occasional delayed packets and no
erasures, the original receiver assembled 39.35% of canvases within 120 ms.
The new receiver assembled 99.92%. On the clean LAN both scored 100%.

The results below describe v0.4.8. The [RTT follow-up](video-retries.md)
compares the current retry policy with that release.

## Reproduction

Use .NET 11, Python 3.12 or later and a clone containing commit
`5c5c5c567ae1f0a22ac8c10e82ebcd90627622df`. For the exact tables, run the following at `v0.4.8`

```sh
python3 tests/VideoLab/compare.py dev out/video --stages
python3 tests/VideoLab/compare.py validation out/video
python3 tests/VideoLab/compare.py stress out/video --stages
python3 tests/VideoLab/compare.py test out/video --stages
```

The [comparison script](../tests/VideoLab/compare.py) exports the original
Client with Git, builds each variant against the same driver and writes one
CSV row per session. It leaves the checkout intact. Use `--read` with the same
arguments to repeat the analysis from those files. Run the following to
inspect individual decisions with the current receiver.

```sh
dotnet run --project tests/VideoLab -c Release -- dev out/video/step.csv step 101
```

## What the simulator measures

The [driver](../tests/VideoLab/Program.cs) sends synthetic HEVC fragments
through [VideoTestLink](../tests/OrchardScreen.Client.Tests/VideoTestLink.cs).
The production receiver authenticates and decrypts SRTP, orders fragments by
source, merges strip pictures in decoding order, assembles access units and
generates feedback. The clock advances on arrivals and 5 ms idle ticks.
A consumer confirms a canvas only when every strip of that frame is present
in the same reference generation. It consumes instantly. Payloads exercise
framing only, so the results exclude decoding, rendering and visual quality.

Each session generates eight seconds of motion at 24–60 fps using
one or four strips and 1,200-byte SRTP datagrams. A bounded FIFO serializes
each packet at the capacity when its service starts. Overflow drops packets
before transmission. Erasures and outages consume wire time. The initial IDR
is exempt from independent random delays and erasures. Queues and outages
still apply. The driver drains arrivals for another 120 ms.

The sender is a model. A delivered full intra request (FIR) produces a larger
IDR at the next frame boundary. Concurrent requests coalesce. Each delivered
nonzero RCTL rate moves the target by the profile's gain toward 78% of that
estimate, bounded between 2 Mbps and the content demand. A zero gain ignores
rate feedback. Both controls incur reverse delay and share 10 ms loss slots.
Seeds determine the path scale, event offset and motion phase. Per-frame
random streams keep extra IDRs from shifting future impairments. The receiver
sees only normal packets and timestamps. No learned model runs in the client.

| Measure | Definition |
| --- | --- |
| Timely | Percentage of scheduled frames assembled within 120 ms of capture. Primary measure. |
| Stale | Percentage of the eight seconds when the newest complete frame is over 150 ms old. Startup gets 150 ms. |
| Useful | Timely payload budget divided by full-demand budget. IDR overhead earns no credit. This is a bitrate proxy. |
| P95 | 95th percentile capture-to-assembly time for completed canvases in each run, then averaged across runs with output. |
| Max gap | Longest interval between completions including both session boundaries, averaged across runs. |
| Ended | Number of sessions where the receiver gave up. All remaining frames count as missed. |
| Mbps | Offered SRTP traffic including IDRs and drops divided by the full duration. An early exit reduces this value. |
| Rate error | Mean absolute percentage difference between nonzero RCTL estimates and capacity at report time, averaged per session. Pacing can hide unused capacity. |

## How the policy changed

Following [Heuristic Learning](https://trinkle23897.github.io/beating-neural-nets/#zh),
we inspected failure traces, edited the receiver and replayed paired paths.
An initial pilot exposed periodic losses from adjacent random seeds. We mixed
the seed identifiers, shifted network events between runs, added paced traffic
and correlated delay, applied reverse loss to rate reports and reran the
comparisons. All tables use the revised driver.

1. A gap alone provides little evidence of reordering. Start at 10 ms. When
   a lower sequence number actually arrives after a higher one, allow 20 ms
   across all video strips for one second. The decoding-order limit remains
   20 ms and each source retains its 64-packet replay window.
2. During that second, wait for confirmed loss before requesting an IDR.
   In the jitter profile this removed eight speculative requests per run
   without losing any timely canvases.
3. When video keeps arriving without a usable base IDR, retry a lost FIR
   after about 200 ms. Subsequent intervals are twice the elapsed recovery
   time at the previous request, clamped to 200–1,000 ms. Keep the one-second
   interval during silence, while a base IDR is arriving or while awaiting
   canvas confirmation. The three-second recovery deadline stays fixed.
   Without the in-flight check, the distant profile averaged 6.1 requests
   per run. The check brought that down to 3.5.
4. After the sender backs off, a strip can fall below four packets and
   prevent any upward measurement. Count interleaved datagrams toward the
   minimum four-packet span. Take at most one sample per frame timestamp
   and use a median of three samples to limit the influence of isolated
   bursts and late markers. In the capacity step profile, rate error fell
   from 33.55% to 5.01%.

### Development and validation

Development used seeds 101–108 across ten profiles. Validation used
1501–1524 on those same profiles. The clean LAN and jitter controls retained
100% timely delivery in both splits. Each profile has equal weight.

| Development variant | Timely % | Stale % | Useful % | Max gap ms | FIR/run | Ended / 80 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Original 10 ms | 84.01 | 13.40 | 79.39 | 752.0 | 5.4 | 4 |
| Fixed 4 ms | 78.79 | 18.59 | 74.14 | 1,053.3 | 5.4 | 7 |
| Fixed 20 ms | 90.19 | 8.23 | 85.59 | 546.1 | 4.0 | 2 |
| Fixed 30 ms | 88.83 | 9.55 | 84.22 | 623.0 | 4.3 | 2 |
| Adaptive wait alone | 91.15 | 7.28 | 86.58 | 458.1 | 4.0 | 2 |
| Add FIR policy | 95.40 | 3.05 | 90.31 | 193.0 | 2.8 | 0 |
| Add rate feedback (full) | 95.29 | 3.15 | 92.65 | 202.1 | 2.8 | 0 |
| Full with wait fixed at 20 ms | 95.38 | 3.02 | 92.76 | 197.4 | 2.7 | 0 |

Validation improved timely delivery from 86.10% to 95.60%, stale time from
11.12% to 2.75% and useful budget from 81.42% to 92.73%. Early exits fell
from 7/240 to 0/240. We retained the shorter initial wait for a genuine loss
on an ordered connection. The full-policy development scores alone cannot
distinguish the two waits reliably.

### Stress runs and a regression

The first unseen suite (`stress`, seeds 73001–73024) included 13 profiles
with feedback loss, batch delivery, variable capacity and senders ignoring
rate feedback. An earlier candidate scored 81.23% timely against 61.25%.
Review found a counterexample. A single 8 Mbps canvas delivered in one burst
pushed the estimate to 38.056 Mbps because the four strips counted separately
and short trains could only raise it. The
[regression test](../tests/OrchardScreen.Client.Tests/VideoRateFeedbackTests.cs)
now checks that the estimate stays at 8 Mbps, then falls to 4 Mbps after two
slow canvases. We retired these profiles from independent evaluation.

On replay the final policy scored 80.12% timely, down 1.11 percentage points
from the earlier candidate. Against the original, stale time fell from 35.00%
to 16.48% and exits from 29 to 4 in 312 runs. The rate change has a cost.
Keeping the original rate estimator alongside the new recovery rules achieved
83.31% timely but only 70.72% useful budget, versus 74.01% useful with the
full policy. Mean traffic rose from 9.92 to 10.67 Mbps between those two
variants. The new estimate lets the sender use more capacity and can overfill
a shallow queue.

### Held-out networks

We froze the driver and the final receiver before evaluating the following
12 new profiles with seeds 974101–974124. Each row below uses the same 288
sessions. The three fixed-wait controls change only the original wait. The
last control keeps the new FIR and rate policies, including the reordering
signal used by FIR, and forces the wait to 20 ms.

| Receiver | Timely % | Stale % | Useful % | Max gap ms | FIR/run | Ended | Mbps | Rate error % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Original 10 ms | 78.34 | 18.00 | 70.55 | 941 | 7.26 | 12 | 9.94 | 19.16 |
| Fixed 4 ms | 70.60 | 25.76 | 64.47 | 1,464 | 7.03 | 32 | 9.59 | 19.02 |
| Fixed 20 ms | 85.54 | 11.24 | 77.40 | 700 | 6.65 | 3 | 10.00 | 19.15 |
| Fixed 30 ms | 85.80 | 11.40 | 77.66 | 682 | 6.21 | 4 | 9.97 | 19.16 |
| Adaptive wait alone | 84.97 | 11.74 | 76.92 | 718 | 6.75 | 5 | 10.00 | 19.13 |
| Add FIR policy | 89.61 | 6.78 | 81.00 | 366 | 5.99 | 0 | 10.07 | 18.94 |
| Full | 89.43 | 6.93 | 82.23 | 368 | 6.07 | 0 | 10.24 | 14.70 |
| Full with wait fixed at 20 ms | 89.26 | 7.17 | 82.05 | 396 | 5.92 | 0 | 10.24 | 14.66 |

Timely delivery improved in 141 pairs, tied in 106 and declined in 41.
The mean change was +11.09 percentage points (95% interval +9.78 to +12.53)
against the original, and +3.89 (+2.82 to +5.01) against fixed 20 ms.
Stale time fell by 11.07 points (9.70 to 12.55) against the original.
Intervals use 10,000 paired bootstrap draws, resampling seeds with all their
profiles together. They quantify seed variation within these scenarios.
The profiles are hand-designed and share one sender model.

| Profile | Main impairment | Timely % original → full | Stale % original → full |
| --- | --- | ---: | ---: |
| asymmetric | 145 ms reverse delay, 39% feedback loss | 64.51 → 80.99 | 33.33 → 16.59 |
| coalesced | Four small strips delivered in batches | 100 → 100 | 0 → 0 |
| cross-traffic | Periodic 8 Mbps bottleneck | 87.04 → 89.08 | 6.90 → 4.81 |
| downstairs | Four successive capacity cuts | 92.51 → 95.73 | 7.18 → 3.72 |
| high-rtt | 237 ms propagation round trip, large IDRs | 86.65 → 85.50 | 11.86 → 12.22 |
| hotspot | Alternating capacity and 8 ms jitter | 88.60 → 99.97 | 7.72 → 0 |
| lossy | Independent losses and delayed packets | 80.93 → 87.41 | 9.74 → 1.59 |
| mobile | Two overlapping capacity cycles | 64.78 → 78.72 | 30.74 → 15.53 |
| ordered | Paced traffic with FIFO delay | 100 → 100 | 0 → 0 |
| paced-wan | Batching and recurring 15 ms outages | 88.89 → 88.84 | 5.29 → 5.42 |
| split-path | 0.5% of packets delayed by 11.5–23 ms | 17.33 → 88.70 | 73.08 → 2.48 |
| tunnel | 720 ms blackout and 22% feedback loss | 68.82 → 78.21 | 30.11 → 20.81 |

Removing the largest gain (split-path) still leaves 83.89% → 89.50% timely.
The adaptive wait alone trailed fixed 20 ms. Recovery accounts for most of
the additional improvement over that control. Rate feedback traded 0.18
points of timely delivery for 1.23 points of useful budget over recovery
alone. The full policy raised mean offered traffic by 0.30 Mbps over the
original, and mean dropped datagrams rose from 99 to 111 per run. P95 delay
on successful canvases went from 55.08 to 55.60 ms.

On high-rtt the first 200 ms retry can precede the first possible response.
FIRs rose from 2.96 to 6.17 per run and P95 delay rose from 102.00 to
110.62 ms. The estimator also needs two slow samples to reject an isolated
burst once its history is full. Staggered strip transmission can look like a
capacity cut, and an isolated burst just after a pause has no history to
filter it. The simulation cannot establish how a particular Mac schedules
strips or reacts to RCTL. Live fallback and decode checks exercise protocol
compatibility only. Future policy selection needs a fresh holdout.
