"""Bench takes side by side: bench_compare.py <run_dir>... (each with report.json from bench_report.py).

One row per #142/#137 measure, one column per run, so build 141 (FixedUpdate poses) and a later
build read against each other and against the field numbers quoted in #142.
"""
import json
import sys
from pathlib import Path


def get(d, path, default="—"):
    for k in path:
        if isinstance(d, dict) and k in d:
            d = d[k]
        elif isinstance(d, list) and isinstance(k, int) and k < len(d):
            d = d[k]
        else:
            return default
    return d


ROWS = [
    ("app versionCode", ["device", 2]),
    ("probe", ["probe"]),
    ("head Hz", ["poses", "head", "hz"]),
    ("head stops >60 ms", ["poses", "head", "stops_over_60ms"]),
    ("head stops >250 ms", ["poses", "head", "stops_over_250ms"]),
    ("head longest interval ms", ["poses", "head", "longest_interval_ms"]),
    ("head time stopped s", ["poses", "head", "time_stopped_s"]),
    ("head rows <5 ms apart", ["poses", "head", "rows_under_5ms"]),
    ("head on exact 20 ms grid", ["poses", "head", "on_20ms_grid"]),
    ("head hist 0/5/10/17/24/31/40/60", ["poses", "head", "hist_0_5_10_17_24_31_40_60"]),
    ("left ctrl stops >60 / rows <5", None),
    ("right ctrl stops >60 / rows <5", None),
    ("joint stops >60 ms (all streams)", ["joint_stops_over_60ms"]),
    ("head stops matching a slow frame", ["head_stops_matching_a_slow_frame"]),
    ("main thread slow frames (>bound)", ["manifest", "main_thread", "slow_frames"]),
    ("main thread slow-frame bound ms", ["manifest", "main_thread", "slow_frame_ms"]),
    ("main thread longest frame ms", ["manifest", "main_thread", "longest_ms"]),
    ("sampler slots past history (head)", ["manifest", "hmd_poses.csv", "sampler", "slots_past_history"]),
    ("sampler max lag ms (head)", ["manifest", "hmd_poses.csv", "sampler", "max_lag_ms"]),
    ("seal clock fit p95 / max ms", None),
    ("truth: head pose changes/s", ["truth", "head", "pose_changes_per_s"]),
    ("truth: right ctrl pose changes/s", ["truth", "right_controller", "pose_changes_per_s"]),
    ("truth: right ctrl path error p50/p95/p99/max mm", ["truth", "right_controller", "path_error_mm_p50_p95_p99_max"]),
    ("truth: left ctrl path error p50/p95/p99/max mm", ["truth", "left_controller", "path_error_mm_p50_p95_p99_max"]),
    ("head cams: stereo paired ≤1 ms", ["head_cameras", "stereo_paired_within_1ms"]),
    ("head cams: left gaps >45 ms", ["head_cameras", "left", "gaps_over_45ms"]),
    ("body Hz", ["body", "hz"]),
    ("body stops >60 ms", ["body", "stops_over_60ms"]),
    ("sealed head_pose stops >60 / rows <5", None),
    ("sealed quality findings", ["sealed", "quality", "findings"]),
    ("CPU UnityMain mean %", None),
    ("CPU pose samplers mean % (sum)", None),
]


def derived(name, rep):
    if name.startswith("left ctrl"):
        return f"{get(rep, ['poses', 'left_controller', 'stops_over_60ms'])} / {get(rep, ['poses', 'left_controller', 'rows_under_5ms'])}"
    if name.startswith("right ctrl"):
        return f"{get(rep, ['poses', 'right_controller', 'stops_over_60ms'])} / {get(rep, ['poses', 'right_controller', 'rows_under_5ms'])}"
    if name.startswith("seal clock"):
        return f"{get(rep, ['seal_clock_fit_hmd', 'p95_ms'])} / {get(rep, ['seal_clock_fit_hmd', 'max_ms'])}"
    if name.startswith("sealed head_pose"):
        return f"{get(rep, ['sealed', 'poses', 'head_pose', 'stops_over_60ms'])} / {get(rep, ['sealed', 'poses', 'head_pose', 'rows_under_5ms'])}"
    cpu = rep.get("cpu_per_thread_pct", {})
    if name.startswith("CPU UnityMain"):
        return next((v["mean"] for k, v in cpu.items() if "UnityMain" in k), "—")
    if name.startswith("CPU pose"):
        vals = [v["mean"] for k, v in cpu.items() if k.startswith("Pose")]
        return round(sum(vals), 1) if vals else "—"
    return "—"


def cell(v):
    if isinstance(v, (dict, list)):
        return "`" + json.dumps(v, separators=(",", ":"))[:80] + "`"
    return str(v)


runs = [Path(p) for p in sys.argv[1:]]
reps = [json.loads((p / "report.json").read_text()) for p in runs]
print("| measure | " + " | ".join(p.name for p in runs) + " |")
print("|---|" + "---|" * len(runs))
for name, path in ROWS:
    print(f"| {name} | " + " | ".join(cell(derived(name, rep) if path is None else get(rep, path)) for rep in reps) + " |")
