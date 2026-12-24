"""One bench take's numbers against everything OQC#142 and #137 reported (bench_take.sh runs it).

    bench_report.py <run_dir>     writes <run_dir>/report.json and report.md

Pose cadence uses the field audit's definitions, so a take reads like a row of #142's table:
interval histogram (bins 0/5/10/17/24/31/40/60 ms), stops over 60 and 250 ms, time stopped,
rows under 5 ms apart. Then, as each input allows:
  - joint stops: a stop over 60 ms in the head that the controllers share (one stall, every stream);
  - grid: the share of intervals that are exactly the 20 ms slot (the sampling-thread fix);
  - the seal's OVR clock fit on hmd_poses (ovr_timestamp vs mono_time_ns, p95 <= 2 ms, max <= 50 ms);
  - the main thread: slow frames (stream_manifest.json main_thread) and whether each pose stop
    lines up with one; the pose sampler's own counts;
  - injected stalls (bench/<session>_stalls.csv): what each stall did to every pose stream;
  - truth (bench/<session>_truth.csv, ~1 ms GetNodePoseStateImmediate): position error of the
    recorded rows and of the linear path between them, and how often the tracker changed the pose;
  - head cameras: source-frame gaps over 45 ms, stereo pairing within 1 ms;
  - body: rate and stops (unchanged by this work, measured for the record);
  - CPU per thread (top -H): UnityMain, the pose samplers, IMU, the truth poll;
  - the sealed episode.mcap: the same pose cadence from the delivered messages and /sxd/quality.
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

import numpy as np
import pandas as pd

BINS = [0, 5, 10, 17, 24, 31, 40, 60, 1e9]
POSES = {"head": "hmd_poses.csv", "left_controller": "left_controller_poses.csv",
         "right_controller": "right_controller_poses.csv"}
TRUTH_NODE = {"head": 9, "left_controller": 12, "right_controller": 13}  # OVRPlugin.Node
MCAP_POSES = ["/quest3s/head_pose", "/quest3s/left_controller_pose", "/quest3s/right_controller_pose",
              "/quest3s/left_gripper_pose", "/quest3s/right_gripper_pose"]


def r(x, n=1):
    return None if x is None or not np.isfinite(x) else round(float(x), n)


def cadence(t_s: np.ndarray, grid_ms: float = 20.0) -> dict:
    """Pose cadence as #142 measured it, from sample times in seconds. ``grid_ms`` is the take's
    sampling grid (the manifest's, 20 ms unless a bench asked for another): rows under 5 ms apart
    count as catch-up only on the 20 ms grid."""
    out: dict = {"rows": int(len(t_s))}
    if len(t_s) < 10:
        return out
    dt = np.diff(t_s) * 1e3
    dur = t_s[-1] - t_s[0]
    stops = dt[dt > 60]
    out.update(
        hz=r(len(t_s) / dur, 2),
        seconds=r(dur, 1),
        grid_ms=grid_ms,
        hist_0_5_10_17_24_31_40_60=np.histogram(dt, bins=BINS)[0].tolist(),
        stops_over_60ms=int((dt > 60).sum()),
        stops_over_250ms=int((dt > 250).sum()),
        longest_interval_ms=r(dt.max(), 1),
        time_stopped_s=r(stops.sum() / 1e3, 2),
        rows_under_5ms=int((dt < 5).sum()) if grid_ms >= 10 else None,
        on_20ms_grid=r(np.mean(np.abs(dt - grid_ms) < 0.1), 4),
        interval_p50_p99_ms=[r(np.percentile(dt, 50), 2), r(np.percentile(dt, 99), 2)],
    )
    return out


def held_and_untracked(df: pd.DataFrame) -> dict:
    """#142 J-P and the Rig 10 field episode: a still controller's pose held exactly while still
    flagged tracked, position-untracked spans, and the jump at each tracked/untracked edge."""
    t = df["ovr_timestamp"].to_numpy()
    p = df[["pos_x", "pos_y", "pos_z"]].to_numpy()
    step_mm = np.linalg.norm(np.diff(p, axis=0), axis=1) * 1e3
    out: dict = {"repeated_rows": r(np.mean(step_mm == 0), 4),
                 "distinct_poses_per_s": r((step_mm > 0).sum() / (t[-1] - t[0]), 1)}
    tracked = df["position_tracked"].to_numpy() == 1 if "position_tracked" in df else np.ones(len(t), bool)

    def spans(mask: np.ndarray) -> list[tuple[int, int]]:
        edges = np.diff(np.concatenate([[0], mask.astype(int), [0]]))
        return list(zip(np.where(edges == 1)[0], np.where(edges == -1)[0]))

    same = np.concatenate([[False], step_mm == 0]) & tracked
    held = [(a, b) for a, b in spans(same) if t[b - 1] - t[max(a - 1, 0)] >= 1.0]
    out["held_while_tracked_ge1s"] = {"spans": len(held), "total_s": r(sum(t[b - 1] - t[max(a - 1, 0)] for a, b in held), 1)}
    lost = spans(~tracked)
    edge_jumps = []
    for a, b in lost:
        if a > 0:
            edge_jumps.append(step_mm[a - 1])
        if b < len(step_mm) + 1 and b - 1 < len(step_mm):
            edge_jumps.append(step_mm[b - 1])
    durations = [t[min(b, len(t) - 1)] - t[a] for a, b in lost]
    out["position_untracked"] = {
        "spans": len(lost), "total_s": r(sum(durations), 2), "longest_s": r(max(durations), 2) if durations else 0,
        "share_of_rows": r(np.mean(~tracked), 4),
        "edge_jump_mm_p50_max": [r(np.median(edge_jumps), 1), r(max(edge_jumps), 1)] if edge_jumps else None,
    }
    out["steps_over_100mm_while_tracked"] = int(((step_mm > 100) & tracked[1:] & tracked[:-1]).sum())
    return out


def stop_spans(t_s: np.ndarray, over_ms: float = 60) -> list[tuple[float, float]]:
    dt = np.diff(t_s) * 1e3
    return [(t_s[i], t_s[i + 1]) for i in np.where(dt > over_ms)[0]]


def overlaps(a: tuple[float, float], spans: list[tuple[float, float]]) -> bool:
    return any(s < a[1] and a[0] < e for s, e in spans)


def read_poses(session: Path) -> dict[str, pd.DataFrame]:
    out = {}
    for name, file in POSES.items():
        p = session / file
        if p.is_file():
            out[name] = pd.read_csv(p)
    return out


def clock_fit(df: pd.DataFrame) -> dict:
    """The seal's sensor-clock fit (sx-seal process/quest.rs fit_sensor_clock) on these rows."""
    d = df.dropna(subset=["ovr_timestamp", "mono_time_ns"])
    off = d["mono_time_ns"].to_numpy(np.int64) - np.rint(d["ovr_timestamp"].to_numpy() * 1e9).astype(np.int64)
    err = np.abs(off - np.median(off))
    p95 = float(np.sort(err)[max(0, int(np.ceil(0.95 * len(err))) - 1)])
    return {"p95_ms": r(p95 / 1e6, 4), "max_ms": r(err.max() / 1e6, 4),
            "passes": bool(p95 <= 2e6 and err.max() <= 50e6)}


def head_cameras(session: Path, switches_mono_s: list[float] | None = None) -> dict:
    """Source-frame gaps and stereo pairing; with display switches (#113), the gaps within 3 s of
    one and the pairing in the 3 s after each."""
    out: dict = {}
    eyes = {}
    for eye in ("left", "right"):
        p = session / f"{eye}_camera_timestamps.csv"
        if not p.is_file():
            continue
        c = pd.read_csv(p)
        c = c[c["is_duplicate"].astype(str).str.lower() != "true"] if "is_duplicate" in c else c
        t = c["sensor_timestamp_ns"].to_numpy(np.int64)
        eyes[eye] = t
        dt = np.diff(t) / 1e6
        out[eye] = {"frames": int(len(t)), "gaps_over_45ms": int((dt > 45).sum()), "max_gap_ms": r(dt.max(), 1)}
    if len(eyes) == 2:
        left, right = eyes["left"], np.sort(eyes["right"])
        idx = np.clip(np.searchsorted(right, left), 1, len(right) - 1)
        nearest = np.minimum(np.abs(right[idx] - left), np.abs(right[idx - 1] - left))
        out["stereo_paired_within_1ms"] = r(np.mean(nearest <= 1_000_000), 4)
        if switches_mono_s:
            per = []
            for s in switches_mono_s:
                near = {}
                for eye, t in eyes.items():
                    ts = t / 1e9
                    dt = np.diff(ts) * 1e3
                    near[eye] = int(((dt > 45) & (np.abs(ts[1:] - s) < 3)).sum())
                after = (left / 1e9 >= s) & (left / 1e9 < s + 3)
                per.append({"at_mono_s": r(s, 3), "gaps_over_45ms_within_3s": near,
                            "stereo_paired_3s_after": r(np.mean(nearest[after] <= 1_000_000), 4) if after.any() else None})
            out["display_switches"] = per
    return out


def body(session: Path) -> dict:
    p = session / "body_tracking.csv"
    if not p.is_file():
        return {}
    t = pd.read_csv(p, usecols=["ovr_timestamp"])["ovr_timestamp"].to_numpy()
    c = cadence(t)
    return {k: c[k] for k in ("rows", "hz", "stops_over_60ms", "longest_interval_ms", "rows_under_5ms") if k in c}


def manifest(session: Path) -> dict:
    p = session / "stream_manifest.json"
    if not p.is_file():
        return {}
    m = json.loads(p.read_text())
    out = {"main_thread": m.get("main_thread")}
    for s in m.get("streams", []):
        if s.get("file") in POSES.values():
            st = s.get("stats", {})
            out[s["file"]] = {k: st.get(k) for k in ("pose_mode", "grid_ms", "sampler") if k in st}
    return out


def truth_error(poses: dict[str, pd.DataFrame], truth_csv: Path) -> dict:
    """Recorded rows and the straight path between them, against the ~1 ms Immediate poll."""
    tr = pd.read_csv(truth_csv)
    out = {}
    for name, df in poses.items():
        t = tr[tr["node"] == TRUTH_NODE[name]].sort_values("ovr_time")
        t = t[t["ovr_time"].diff().fillna(1) > 0]
        if len(t) < 100 or len(df) < 10:
            continue
        tt = t["ovr_time"].to_numpy()
        tp = t[["pos_x", "pos_y", "pos_z"]].to_numpy()
        moved = np.linalg.norm(np.diff(tp, axis=0), axis=1) > 0
        ts = df["ovr_timestamp"].to_numpy()
        rp = df[["pos_x", "pos_y", "pos_z"]].to_numpy()
        inside = (ts > tt[0]) & (ts < tt[-1])
        at_rows = np.column_stack([np.interp(ts[inside], tt, tp[:, k]) for k in range(3)])
        row_err = np.linalg.norm(rp[inside] - at_rows, axis=1) * 1e3
        mid = (tt > ts[0]) & (tt < ts[-1])
        path = np.column_stack([np.interp(tt[mid], ts, rp[:, k]) for k in range(3)])
        path_err = np.linalg.norm(path - tp[mid], axis=1) * 1e3
        out[name] = {
            "truth_polls_per_s": r(len(tt) / (tt[-1] - tt[0]), 0),
            "pose_changes_per_s": r(moved.sum() / (tt[-1] - tt[0]), 0),
            "row_error_mm_p50_p95_max": [r(np.percentile(row_err, 50), 2), r(np.percentile(row_err, 95), 2), r(row_err.max(), 1)],
            "path_error_mm_p50_p95_p99_max": [r(np.percentile(path_err, q), 2) for q in (50, 95, 99)] + [r(path_err.max(), 1)],
            "truth_range_m": r(float(np.ptp(tp, axis=0).max()), 3),
        }
        if "in_hand" in t and name != "head":
            out[name]["in_hand_share"] = r(float((t["in_hand"] == 1).mean()), 3)
    if "active_controller" in tr:
        out["active_controller_share"] = {str(k): r(v, 3) for k, v in tr["active_controller"].value_counts(normalize=True).items()}
    return out


def stalls(poses: dict[str, pd.DataFrame], stalls_csv: Path) -> list[dict]:
    st = pd.read_csv(stalls_csv)
    out = []
    for _, s in st.iterrows():
        row = {"asked_ms": int(s["asked_ms"]), "measured_ms": r((s["end_mono_ns"] - s["start_mono_ns"]) / 1e6, 1)}
        for name, df in poses.items():
            m = df["mono_time_ns"].to_numpy(np.int64)
            inside = int(((m > s["start_mono_ns"]) & (m < s["end_mono_ns"])).sum())
            i = np.searchsorted(m, s["start_mono_ns"])
            j = np.searchsorted(m, s["end_mono_ns"])
            lo, hi = max(i - 1, 0), min(j, len(m) - 1)
            longest = np.diff(m[lo:hi + 1]).max() / 1e6 if hi > lo else None
            row[name] = {"rows_inside": inside, "longest_interval_ms": r(longest, 1)}
        out.append(row)
    return out


def cpu(top_txt: Path) -> dict:
    """Mean and max %CPU per thread name over top -H's samples (the first, since-boot, dropped)."""
    if not top_txt.is_file():
        return {}
    samples: dict[str, list[float]] = {}
    block = -1
    for line in top_txt.read_text(errors="replace").splitlines():
        if line.startswith("Threads:") or line.startswith("Tasks:"):
            block += 1
            continue
        f = line.split()
        if block < 1 or len(f) < 12 or not f[0].isdigit():
            continue
        try:
            pct = float(f[8])
        except ValueError:
            continue
        name = " ".join(f[11:])
        samples.setdefault(name, []).append(pct)
    keep = {}
    for name, v in samples.items():
        if re.search(r"UnityMain|Pose|IMU|BenchTruth|HttpServer|RigLifecycle|CsvWriter|Thread-", name) or np.mean(v) >= 5:
            keep[name] = {"mean": r(np.mean(v), 1), "max": r(np.max(v), 1), "samples": len(v)}
    return dict(sorted(keep.items(), key=lambda kv: -kv[1]["mean"]))


def sealed(episode_dir: Path) -> dict:
    mcap = episode_dir / "episode.mcap"
    if not mcap.is_file():
        return {}
    from mcap.reader import make_reader
    from mcap_protobuf.decoder import DecoderFactory
    reader = make_reader(open(mcap, "rb"), decoder_factories=[DecoderFactory()])
    times: dict[str, list[float]] = {t: [] for t in MCAP_POSES}
    body_t: list[float] = []
    for _, ch, msg, dec in reader.iter_decoded_messages(topics=MCAP_POSES + ["/quest3s/body_tracking"]):
        if ch.topic == "/quest3s/body_tracking":
            body_t.append(msg.log_time / 1e9)
        else:
            times[ch.topic].append(dec.timestamp.seconds + dec.timestamp.nanos / 1e9)
    out = {"poses": {t.split("/")[-1]: cadence(np.array(v)) for t, v in times.items() if v}}
    if body_t:
        out["body"] = {k: v for k, v in cadence(np.array(body_t)).items() if k in ("rows", "hz", "stops_over_60ms", "longest_interval_ms")}
    reader = make_reader(open(mcap, "rb"))
    for m in reader.iter_metadata():
        if m.name == "/sxd/quality":
            quality = dict(m.metadata)
            doc = json.loads(quality["json"]) if "json" in quality else quality
            out["quality"] = doc
    return out


def main(run: Path) -> None:
    session = run / "session"
    poses = read_poses(session)
    report: dict = {"run": run.name}
    for f in ("device.txt",):
        if (run / f).is_file():
            report["device"] = (run / f).read_text().strip().splitlines()
    if (run / "probe.json").is_file():
        report["probe"] = json.loads((run / "probe.json").read_text())
    grids = {n: (manifest(session).get(f) or {}).get("grid_ms") or 20.0 for n, f in POSES.items()}
    report["poses"] = {n: cadence(df["ovr_timestamp"].to_numpy(), float(grids[n])) for n, df in poses.items()}
    report["holds_and_tracking"] = {n: held_and_untracked(df) for n, df in poses.items() if len(df) > 10}
    if "head" in poses:
        head_stops = stop_spans(poses["head"]["ovr_timestamp"].to_numpy())
        others = {n: stop_spans(df["ovr_timestamp"].to_numpy()) for n, df in poses.items() if n != "head"}
        report["joint_stops_over_60ms"] = sum(all(overlaps(s, o) for o in others.values()) for s in head_stops) if others else None
        report["seal_clock_fit_hmd"] = clock_fit(poses["head"])
        mt = (manifest(session).get("main_thread") or {})
        slow = [(f["start_mono_ns"], f["end_mono_ns"]) for f in mt.get("slowest", [])]
        mono_stops = stop_spans(poses["head"]["mono_time_ns"].to_numpy(np.int64) / 1e9)
        report["head_stops_matching_a_slow_frame"] = [
            sum(overlaps(s, [(a / 1e9, b / 1e9) for a, b in slow]) for s in mono_stops), len(mono_stops)]
    report["manifest"] = manifest(session)
    side = run / "side"
    for f in side.glob("*_stalls.csv") if side.is_dir() else []:
        report["injected_stalls"] = stalls(poses, f)
    for f in side.glob("*_truth.csv") if side.is_dir() else []:
        report["truth"] = truth_error(poses, f)
    switches = None
    for f in side.glob("*_display.csv") if side.is_dir() else []:
        d = pd.read_csv(f)
        report["display_switches_asked"] = d.to_dict(orient="records")
        switches = (d["mono_ns"] / 1e9).tolist()
    report["head_cameras"] = head_cameras(session, switches)
    report["body"] = body(session)
    report["cpu_per_thread_pct"] = cpu(run / "top.txt")
    if (run / "episode").is_dir():
        report["sealed"] = sealed(run / "episode")
    logcat = run / "logcat.txt"
    if logcat.is_file():
        text = logcat.read_text(errors="replace")
        report["logcat"] = {
            "slow_frame_lines": len(re.findall(r"main thread: slow frame", text)),
            "exceptions": len(re.findall(r"Exception", text)),
            "pose_sampler_errors": len(re.findall(r"sampling thread (stopped|did not stop)", text)),
            "fatal": len(re.findall(r"FATAL|Fatal signal", text)),
        }
    (run / "report.json").write_text(json.dumps(report, indent=2))
    (run / "report.md").write_text(markdown(report))
    print(markdown(report))


def markdown(rep: dict) -> str:
    lines = [f"# {rep['run']}", ""]
    if rep.get("probe"):
        lines += [f"probe: `{json.dumps(rep['probe'])}`", ""]
    lines += ["| stream | rows | Hz | stops >60 / >250 ms | longest ms | stopped s | rows <5 ms | on 20 ms grid | hist 0/5/10/17/24/31/40/60 |",
              "|---|---|---|---|---|---|---|---|---|"]
    for n, c in rep.get("poses", {}).items():
        if "hz" in c:
            lines.append(f"| {n} | {c['rows']} | {c['hz']} | {c['stops_over_60ms']} / {c['stops_over_250ms']} | {c['longest_interval_ms']} | "
                         f"{c['time_stopped_s']} | {c['rows_under_5ms']} | {c['on_20ms_grid']} | `{c['hist_0_5_10_17_24_31_40_60']}` |")
    for k in ("joint_stops_over_60ms", "head_stops_matching_a_slow_frame", "seal_clock_fit_hmd", "manifest", "injected_stalls",
              "holds_and_tracking", "display_switches_asked",
              "truth", "head_cameras", "body", "cpu_per_thread_pct", "logcat"):
        if rep.get(k) not in (None, {}, []):
            lines += ["", f"**{k}**", "```json", json.dumps(rep[k], indent=1)[:4000], "```"]
    if rep.get("sealed"):
        s = rep["sealed"]
        lines += ["", "**sealed episode.mcap**", "", "| topic | rows | Hz | stops >60 / >250 | longest ms | rows <5 ms | on grid |", "|---|---|---|---|---|---|---|"]
        for n, c in s.get("poses", {}).items():
            if "hz" in c:
                lines.append(f"| {n} | {c['rows']} | {c['hz']} | {c['stops_over_60ms']} / {c['stops_over_250ms']} | {c['longest_interval_ms']} | {c['rows_under_5ms']} | {c['on_20ms_grid']} |")
        if "quality" in s:
            lines += ["", "```json", json.dumps(s["quality"], indent=1)[:3000], "```"]
    return "\n".join(lines) + "\n"


if __name__ == "__main__":
    main(Path(sys.argv[1]))
