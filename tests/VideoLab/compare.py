"""Run the same VideoTestLink driver against isolated copies of the receiver."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import csv
import math
from pathlib import Path
import random
import shutil
import statistics
import subprocess
import tarfile
import tempfile

LAB = Path(__file__).resolve().parent
ROOT = LAB.parents[1]
BASE = "5c5c5c567ae1f0a22ac8c10e82ebcd90627622df"
PREVIOUS = "5697550fd08f389759feede458e9d8daab26133d"
CLIENT = Path("src/OrchardScreen.Client")
VIDEO = ROOT / CLIENT / "MediaTransport"


def replace(path, old, new):
    text = path.read_text()
    if text.count(old) != 1:
        raise ValueError(f"Unexpected receiver source in {path}")
    path.write_text(text.replace(old, new))


def run(name, split, destination):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        if name == "full":
            client = ROOT / CLIENT
        else:
            archive = root / "client.tar"
            revision = PREVIOUS if name == "v048" else BASE
            subprocess.run(["git", "archive", "-o", archive, revision, CLIENT], cwd=ROOT, check=True)
            with tarfile.open(archive) as files:
                files.extractall(root, filter="data")
            client = root / CLIENT
            video = client / "MediaTransport"
            # Vary the wait on the original receiver, then add stages in isolation.
            if name.startswith("fixed"):
                replace(video / "RtpPacketOrder.cs", "Stopwatch.Frequency / 100;",
                        f"Stopwatch.Frequency * {int(name[5:])} / 1000;")
            if name in ("adaptive", "recovery", "full20"):
                shutil.copy(VIDEO / "RtpPacketOrder.cs", video)
                if name == "adaptive":
                    replace(video / "HevcVideoReceiver.cs", "RtpPacketOrder packets = new();",
                            "RtpPacketOrder packets = new(adaptive: true);")
                else:
                    for file in ("HevcVideoReceiver.cs", "HevcDepacketizer.cs"):
                        shutil.copy(VIDEO / file, video)
                if name == "full20":
                    shutil.copy(VIDEO / "VideoRateFeedback.cs", video)
                    replace(video / "RtpPacketOrder.cs", "(RecentlyReordered(packet.Arrived) ? 2 : 1)", "2")
        legacy = [] if name in ("full", "full20", "recovery") else ["-p:LegacyReceiver=true"]
        # Concurrent builds must never share MSBuild intermediates or a receiver binary.
        subprocess.run(["dotnet", "run", "--project", LAB, "-c", "Release",
                        "--artifacts-path", root / "build", f"-p:ClientDir={client}",
                        *legacy, "--", split, destination], cwd=ROOT, check=True)


def load(path):
    with path.open() as f:
        rows = list(csv.DictReader(f))
    data = {(r["profile"], int(r["seed"])): {k: float(v) for k, v in r.items() if k != "profile"} for r in rows}
    if len(data) != len(rows) or not rows:
        raise ValueError(f"Empty or duplicate results in {path}")
    return data


def summary(name, data):
    cells = []
    for field in FIELDS:
        values = [row[field] for row in data.values() if math.isfinite(row[field])]
        if field == "ended":
            cells.append(f"{int(sum(values)):9}")
        else:
            cells.append(f"{statistics.fmean(values) if values else math.nan:9.2f}")
    print(f"{name:21}", *cells)


def paired(baseline, candidate, retry=False):
    # The same seed controls multiple profiles. Keep that whole block together.
    seeds = sorted({seed for _, seed in baseline})
    fields = ["timely", "stale", "useful"]
    if retry:
        fields.append("fir")
    for field in fields:
        delta = {k: candidate[k][field] - row[field] for k, row in baseline.items()}
        by_seed = [statistics.fmean(d for (_, s), d in delta.items() if s == seed) for seed in seeds]
        rng = random.Random(42)
        draws = sorted(statistics.fmean(rng.choices(by_seed, k=len(seeds))) for _ in range(10000))
        up = sum(d > 0 for d in delta.values())
        down = sum(d < 0 for d in delta.values())
        unit = "requests/run" if field == "fir" else "pp"
        print(f"{field}: {statistics.fmean(by_seed):+.2f} {unit} [{draws[250]:+.2f}, {draws[9749]:+.2f}]"
              f"  higher/tied/lower {up}/{len(delta) - up - down}/{down}")


FIELDS = "timely stale useful p95ms maxGapMs fir ended mbps drops rateError".split()
if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("split", choices=["dev", "validation", "stress", "test", "rtt", "routes", "encoder"])
    parser.add_argument("directory", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--rtt", action="store_true", help="Compare retry timing with v0.4.8")
    mode.add_argument("--stages", action="store_true", help="Include wait, recovery and fixed-wait controls")
    parser.add_argument("--jobs", type=int, default=1, help="Receiver variants to run in parallel")
    parser.add_argument("--read", action="store_true", help="Summarize existing CSV files only")
    args = parser.parse_args()
    variants = ["base", "fixed20", "full"]
    if args.rtt:
        variants = ["v048", "full"]
    if args.stages:
        variants = ["base", "fixed4", "fixed20", "fixed30", "adaptive", "recovery", "full20", "full"]
    out = args.directory.resolve()
    out.mkdir(parents=True, exist_ok=True)
    paths = {name: out / f"{args.split}-{name}.csv" for name in variants}
    if not args.read:
        with ThreadPoolExecutor(max_workers=args.jobs) as pool:
            jobs = [pool.submit(run, name, args.split, path) for name, path in paths.items()]
            for job in jobs:
                job.result()
    results = {}
    for name, path in paths.items():
        results[name] = load(path)
        if results[name].keys() != results[variants[0]].keys():
            raise ValueError(f"Unpaired runs in {path}")
    print(f"{'receiver':21}", *(f"{field:>9}" for field in FIELDS))
    for name in variants:
        summary(name, results[name])
    for profile in sorted({p for p, _ in results[variants[0]]}):
        for name in (variants[0], "full"):
            summary(f"{profile}/{name}", {k: v for k, v in results[name].items() if k[0] == profile})
    for reference in (["v048"] if args.rtt else ["base", "fixed20"]):
        print(f"Full minus {reference}")
        paired(results[reference], results["full"], args.rtt)
