# Pose and frame bench (OQC#142, #137)

Measured takes on a **development headset only**: `pod_config.json` must carry `"dev_offline": true`.
`bench_take.sh` refuses any other headset, and `BenchProbe` never runs without it. The take records and
seals on the headset exactly as a floor take does; only the probe's side files are extra.

```bash
# one take: 120 s, wrist rig attached, worn; no probe = exactly a floor take
tools/bench/bench_take.sh <serial> runs/plain 120
# main-thread stalls and the 1 ms truth poll
echo '{"stalls_ms":[80,150,250,370],"every_s":5,"truth":true}' > /tmp/p.json
tools/bench/bench_take.sh <serial> runs/stalls 120 /tmp/p.json
# side by side
uv run python tools/bench/bench_compare.py runs/plain runs/stalls ...
```

| `bench_probe.json` key | what it measures |
|---|---|
| (none) | the field's own stalls under full load (wrist rig, seal, cameras) and CPU per thread |
| `stalls_ms`, `every_s` | what a known main-thread stall does to each pose stream |
| `truth` | error of the recorded rows and the path between them against a ~1 ms poll; how often the tracker changes the pose; active controller and in-hand share. Costs about 10 % of a core: leave it off for CPU runs |
| `pose_grid_ms` (1–20) | the pose grid for the take (higher-rate benchmark: 5, 3.4, 1.7 ms); floor headsets always use 20 ms |
| `display_hz_at_s` `[[s, hz], ...]` | display-rate switches mid-take (#113): head camera gaps and stereo pairing around each |

`report.md` in each run folder has every number (cadence as in #142's table, joint stops, slow frames,
sampler counts, held and untracked controller spans, head cameras, body, CPU, the sealed MCAP and its
`/sxd/quality`); `report.json` feeds the comparison. The take stays on the headset; `bench_take.sh`
removes only its own side files (`files/bench/`).
