"""Aggregate opt-in compiler timings; intervals are not wall-clock job durations."""
import os
import sys
from collections import defaultdict
from pathlib import Path

directory = Path(sys.argv[1])
samples = defaultdict(list)
for path in sorted(directory.glob("*.tsv")):
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        phase, milliseconds = line.split("\t")
        samples[phase].append(float(milliseconds))

lines = [
    "### Compiler process timing",
    "",
    "Cumulative durations across invocations (not CI wall time).",
    "",
    "| Phase | Samples | Total (s) | Mean (ms) |",
    "| --- | ---: | ---: | ---: |",
]
for phase, durations in sorted(samples.items(), key=lambda item: -sum(item[1])):
    lines.append(
        f"| {phase} | {len(durations)} | {sum(durations)/1000:.2f} | "
        f"{sum(durations)/len(durations):.1f} |"
    )
if not samples:
    lines.append("| No compiler timing samples | 0 | 0 | 0 |")
report = "\n".join(lines) + "\n"
print(report)
if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
    with open(summary, "a", encoding="utf-8") as stream:
        stream.write(report)
