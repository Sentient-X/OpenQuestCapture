#!/usr/bin/env bash
# One measured take on a development headset (pod_config.json "dev_offline": true), then its report.
#   bench_take.sh <serial> <out_dir> <seconds> [probe.json]
# probe.json (optional) is pushed as files/bench_probe.json for this take (BenchProbe.cs):
#   {"stalls_ms": [80, 150, 250, 370], "every_s": 5, "truth": true}
# Without it the take runs as a floor take would. The headset must be worn, its controllers on
# and (for the full take) the wrist rig attached: the start goes through the rig's own checks.
# Pulls into <out_dir>: the OQC session folder, the rig's staged episode (sealed episode.mcap
# when the seal finished), the bench and controller-slot side files, logcat -v monotonic, per-thread
# CPU (top -H every 5 s), the OS build; removes the bench side files from the headset; writes
# report.json and report.md (bench_report.py). The take itself stays on the headset.
set -euo pipefail
serial="${1:?serial}"
out="${2:?out_dir}"
secs="${3:?seconds}"
probe="${4:-}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
pkg=com.samusynth.OpenQuestCapture
files=/sdcard/Android/data/$pkg/files
port=18080
a() { adb -s "$serial" "$@"; }
api() { curl -fsS -m 30 "$@"; }

[[ ! -e "$out" ]] || { echo "$out exists; each run gets its own folder" >&2; exit 1; }
mkdir -p "$out"
a forward tcp:$port tcp:8080 >/dev/null
api localhost:$port/api/status > "$out/status_before.json"
python3 - "$out/status_before.json" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
if d.get("devOffline") is not True:
    sys.exit("this headset is not dev_offline: refusing to measure on a floor headset")
if d.get("recording", {}).get("active"):
    sys.exit("the headset is recording")
PY
if [[ -n "$probe" ]]; then
    a push "$probe" "$files/bench_probe.json" >/dev/null
    cp "$probe" "$out/probe.json"
else
    a shell rm -f "$files/bench_probe.json"
fi
{
    a shell getprop ro.build.fingerprint
    a shell getprop ro.vros.build.version
    a shell dumpsys package $pkg | grep -m1 versionCode
    a shell dumpsys display | grep -m1 -o 'renderFrameRate [0-9.]*' || true
} > "$out/device.txt"

a logcat -c
pid="$(a shell pidof $pkg | tr -d '\r')"
[[ -n "$pid" ]] || { echo "the app is not running" >&2; exit 1; }
a shell "top -H -b -d 5 -n $((secs / 5 + 4)) -p $pid" > "$out/top.txt" 2>/dev/null &
top_job=$!

if ! api -X POST localhost:$port/api/start-recording -H 'Content-Type: application/json' -d '{}' > "$out/start.json"; then
    curl -sS -X POST localhost:$port/api/start-recording -d '{}' > "$out/start_refused.json" || true
    kill "$top_job" 2>/dev/null || true
    echo "start refused:" >&2; cat "$out/start_refused.json" >&2; exit 1
fi
session="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["file"])' "$out/start.json")"
episode="$(python3 -c 'import json,sys; r=json.load(open(sys.argv[1])).get("rig") or {}; print(r.get("episode_id") or "")' "$out/start.json")"
echo "recording $session (rig episode ${episode:-none}) for $secs s"
sleep "$secs"
api -X POST localhost:$port/api/stop-recording -H 'Content-Type: application/json' -d '{}' > "$out/stop.json"
wait "$top_job" 2>/dev/null || true

# The seal runs after the stop; wait for it to settle (up to 15 min), never longer.
if [[ -n "$episode" ]]; then
    for _ in $(seq 1 180); do
        api localhost:$port/api/status > "$out/status_after.json"
        state="$(python3 - "$out/status_after.json" "$episode" <<'PY'
import json, sys
seals = (json.load(open(sys.argv[1])).get("rig") or {}).get("seals") or {}
print((seals.get(sys.argv[2]) or {}).get("state", ""))
PY
)"
        case "$state" in
            queued|waiting*|sealing|pending|"") sleep 5 ;;
            *) echo "seal: $state"; break ;;
        esac
    done
fi

a pull "$files/$session" "$out/session" >/dev/null
if [[ -n "$episode" ]] && a shell "test -d $files/rig_staging/$episode"; then
    a pull "$files/rig_staging/$episode" "$out/episode" >/dev/null
fi
mkdir -p "$out/side"
for f in $(a shell "ls $files/bench/${session}_* $files/controller_slots/${session}_* 2>/dev/null" | tr -d '\r'); do
    a pull "$f" "$out/side/" >/dev/null
done
a shell "rm -f $files/bench/${session}_*"
a logcat -d -v monotonic > "$out/logcat.txt"
a shell cat /proc/uptime > "$out/uptime.txt"

uv run --quiet --with numpy --with pandas --with mcap --with mcap-protobuf-support \
    python "$here/bench_report.py" "$out"
