# Pose and frame bench (OQC#142, #137)

Measured takes on a **development headset only**: `pod_config.json` must carry `"dev_offline": true`.
`bench_take.sh` refuses any other headset, and `BenchProbe` never runs without it.

```bash
# one take: 120 s, the wrist rig attached, worn; no probe = exactly a floor take
tools/bench/bench_take.sh <serial> runs/141-plain 120
# with main-thread stalls injected and the 1 ms truth poll
echo '{"stalls_ms":[80,150,250,370],"every_s":5,"truth":true}' > /tmp/stalls.json
tools/bench/bench_take.sh <serial> runs/141-stalls 120 /tmp/stalls.json
# side by side
uv run python tools/bench/bench_compare.py runs/141-plain runs/142-plain runs/141-stalls runs/142-stalls
```

| run | what it shows |
|---|---|
| plain, no probe | the field's own stalls under full load (wrist rig, seal, cameras), and CPU per thread |
| `stalls_ms` | what a known stall does to each pose stream: rows inside it, the longest interval around it |
| `truth` | position error of the recorded rows and of the straight path between them, against a ~1 ms poll; costs about 10 % of a core, so leave it off for CPU runs |

`report.md` in each run folder has every number; `report.json` feeds the comparison. The take stays on
the headset; `bench_take.sh` removes only its own side files (`files/bench/`).
