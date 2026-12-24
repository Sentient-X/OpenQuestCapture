# nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using RealityLog.Common;
using RealityLog.Rig;

namespace RealityLog
{
    /// <summary>
    /// A development headset's measurement aid (OQC#142, #137), never on a floor headset: it runs
    /// only under pod_config.json's <c>dev_offline</c>, and only while adb has left
    /// <c>files/bench_probe.json</c>:
    /// <code>{"stalls_ms": [80, 150, 250, 370], "every_s": 5, "truth": true,
    ///  "pose_grid_ms": 5, "display_hz_at_s": [[40, 90], [80, 90]]}</code>
    /// <list type="bullet">
    /// <item><c>stalls_ms</c>/<c>every_s</c>: the main thread sleeps each length in turn, every
    /// <c>every_s</c> seconds of the take, the way the field's stalls stop it. Logged as
    /// <c>bench/&lt;session&gt;_stalls.csv</c> (start and end on the monotonic clock).</item>
    /// <item><c>truth</c>: a thread asks GetNodePoseStateImmediate for the head and both controllers
    /// about every 1 ms, with each node's position-tracked flag, the active controller and, for a
    /// controller, whether the runtime judges it in hand: <c>bench/&lt;session&gt;_truth.csv</c>, the
    /// reference the recorded poses are measured against. It costs about a tenth of a core, so a run
    /// that measures cost leaves it off.</item>
    /// <item><c>pose_grid_ms</c>: the pose loggers' sampling grid for takes that start while it is
    /// set (1-20 ms; OQC#142's higher-rate benchmark). Read every 2 s while no take records, so push
    /// the file a few seconds before the start. Floor headsets always sample at 20 ms.</item>
    /// <item><c>display_hz_at_s</c>: at each take time (s), ask the runtime for that display rate,
    /// as #137 T1d did (CaptureDisplayRate switches it back), to re-check #113's one-eye stall under
    /// the rig's load. Logged as <c>bench/&lt;session&gt;_display.csv</c>.</item>
    /// </list>
    /// Everything goes to <c>files/bench/</c>, outside the take's folder, so the seal and custody
    /// never meet it. bench_take.sh pulls and removes it; whatever is left is pruned past 500 MB
    /// at the next take.
    /// </summary>
    public sealed class BenchProbe : MonoBehaviour
    {
        private const string RequestFile = "bench_probe.json";
        private const string Folder = "bench";
        private const long FolderBytes = 500L * 1024 * 1024;
        private const float RequestReadSeconds = 2f;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly OVRPlugin.Node[] TruthNodes =
            { OVRPlugin.Node.Head, OVRPlugin.Node.ControllerLeft, OVRPlugin.Node.ControllerRight };

        private RecordingManager? recorder;
        private bool recording;
        private string folder = "";
        private string session = "";
        private float nextRequestRead;
        private int[] stalls = Array.Empty<int>();
        private float everySeconds;
        private float nextStallAt;
        private int stallIndex;
        private StringBuilder? stallRows;
        private (float atS, float hz)[] displaySwitches = Array.Empty<(float, float)>();
        private int displayIndex;
        private float takeStartedAt;
        private StringBuilder? displayRows;
        private Thread? truth;
        private volatile bool truthRunning;
        // The active controller, read on the main thread (OVRInput's state), for the truth thread.
        private volatile int activeController;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (!RigCoordinator.DevOffline) return;
            var go = new GameObject(nameof(BenchProbe));
            go.AddComponent<BenchProbe>();
            DontDestroyOnLoad(go);
        }

        private void Awake() => folder = Path.Combine(Application.persistentDataPath, Folder);

        private void Update()
        {
            recorder ??= FindFirstObjectByType<RecordingManager>();
            activeController = (int)OVRInput.GetActiveController();
            var now = recorder is { IsRecording: true };
            if (now && !recording) Begin(recorder!.CurrentSessionDirectory ?? DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            else if (!now && recording) End();
            recording = now;
            if (!recording)
            {
                if (Time.unscaledTime >= nextRequestRead)
                {
                    nextRequestRead = Time.unscaledTime + RequestReadSeconds;
                    PublishPoseGrid(ReadRequest());
                }
                return;
            }
            SwitchDisplayWhenDue();
            if (stallRows == null || stalls.Length == 0 || Time.unscaledTime < nextStallAt) return;
            var ms = stalls[stallIndex++ % stalls.Length];
            var start = MonotonicClock.Nanos();
            Thread.Sleep(ms);
            stallRows.Append(start).Append(',').Append(MonotonicClock.Nanos()).Append(',').Append(ms).Append('\n');
            nextStallAt = Time.unscaledTime + everySeconds;
        }

        private JObject? ReadRequest()
        {
            var request = Path.Combine(Application.persistentDataPath, RequestFile);
            if (!File.Exists(request)) return null;
            try
            {
                return JObject.Parse(File.ReadAllText(request));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: {RequestFile} unreadable, nothing measured: {ex.Message}");
                return null;
            }
        }

        private static void PublishPoseGrid(JObject? asked)
        {
            var ms = (double?)asked?["pose_grid_ms"] ?? 0;
            var seconds = ms >= 1 && ms <= 20 ? ms / 1000 : 0;
            if (Math.Abs(BenchSettings.PoseGridSeconds - seconds) < 1e-9) return;
            BenchSettings.PoseGridSeconds = seconds;
            Debug.Log($"[{Constants.LOG_TAG}] BenchProbe: pose grid for the next take {(seconds > 0 ? (seconds * 1000).ToString("F2", Inv) + " ms" : "default")}");
        }

        private void Begin(string take)
        {
            session = take;
            stalls = Array.Empty<int>();
            stallRows = null;
            displaySwitches = Array.Empty<(float, float)>();
            displayRows = null;
            var asked = ReadRequest();
            if (asked == null) return;
            Directory.CreateDirectory(folder);
            Prune();
            stalls = asked["stalls_ms"] is JArray list ? list.Select(v => (int)v).Where(v => v > 0).ToArray() : Array.Empty<int>();
            everySeconds = Math.Max(1f, (float?)asked["every_s"] ?? 5f);
            stallIndex = 0;
            nextStallAt = Time.unscaledTime + everySeconds;
            stallRows = new StringBuilder("start_mono_ns,end_mono_ns,asked_ms\n");
            if (asked["display_hz_at_s"] is JArray switches)
            {
                displaySwitches = switches.OfType<JArray>().Where(p => p.Count == 2)
                    .Select(p => ((float)p[0], (float)p[1])).OrderBy(p => p.Item1).ToArray();
            }
            displayIndex = 0;
            takeStartedAt = Time.unscaledTime;
            displayRows = new StringBuilder("mono_ns,take_s,asked_hz,display_hz_before\n");
            if ((bool?)asked["truth"] == true)
            {
                truthRunning = true;
                var path = Path.Combine(folder, session + "_truth.csv");
                truth = new Thread(() => TruthLoop(path)) { IsBackground = true, Name = "BenchTruth" };
                truth.Start();
            }
            Debug.Log($"[{Constants.LOG_TAG}] BenchProbe: {session} stalls [{string.Join(",", stalls)}] every {everySeconds:F0} s, " +
                $"display switches {displaySwitches.Length}, pose grid {(BenchSettings.PoseGridSeconds > 0 ? (BenchSettings.PoseGridSeconds * 1000).ToString("F2", Inv) + " ms" : "default")}, truth {(truth != null ? "on" : "off")}");
        }

        private void SwitchDisplayWhenDue()
        {
            if (displayRows == null || displayIndex >= displaySwitches.Length) return;
            var (atS, hz) = displaySwitches[displayIndex];
            var takeS = Time.unscaledTime - takeStartedAt;
            if (takeS < atS) return;
            displayIndex++;
            var before = OVRPlugin.systemDisplayFrequency;
            OVRPlugin.systemDisplayFrequency = hz;
            displayRows.Append(MonotonicClock.Nanos()).Append(',').Append(takeS.ToString("F3", Inv)).Append(',')
                .Append(hz.ToString("F1", Inv)).Append(',').Append(before.ToString("F1", Inv)).Append('\n');
            Debug.Log($"[{Constants.LOG_TAG}] BenchProbe: display {before:F0} Hz -> asked {hz:F0} Hz at take {takeS:F1} s");
        }

        private void End()
        {
            truthRunning = false;
            truth?.Join(1000);
            truth = null;
            Write("_stalls.csv", stallRows);
            if (displaySwitches.Length > 0) Write("_display.csv", displayRows);
            stallRows = null;
            displayRows = null;
        }

        private void Write(string suffix, StringBuilder? rows)
        {
            if (rows == null) return;
            try
            {
                File.WriteAllText(Path.Combine(folder, session + suffix), rows.ToString());
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: {suffix} not written: {ex.Message}");
            }
        }

        private void TruthLoop(string path)
        {
            try
            {
                using var file = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
                file.Write("mono_ns,node,ovr_time,pos_x,pos_y,pos_z,rot_x,rot_y,rot_z,rot_w,position_tracked,in_hand,active_controller\n");
                var line = new StringBuilder(180);
                while (truthRunning)
                {
                    var active = activeController;
                    foreach (var node in TruthNodes)
                    {
                        var state = OVRPlugin.GetNodePoseStateImmediate(node);
                        var tracked = OVRPlugin.GetNodePositionTracked(node);
                        var inHand = node == OVRPlugin.Node.Head ? -1
                            : OVRPlugin.GetControllerIsInHand(OVRPlugin.Step.Render, node) ? 1 : 0;
                        var pose = state.Pose.ToOVRPose();
                        line.Clear().Append(MonotonicClock.Nanos()).Append(',').Append((int)node).Append(',')
                            .Append(state.Time.ToString("R", Inv)).Append(',')
                            .Append(pose.position.x.ToString("R", Inv)).Append(',').Append(pose.position.y.ToString("R", Inv)).Append(',')
                            .Append(pose.position.z.ToString("R", Inv)).Append(',').Append(pose.orientation.x.ToString("R", Inv)).Append(',')
                            .Append(pose.orientation.y.ToString("R", Inv)).Append(',').Append(pose.orientation.z.ToString("R", Inv)).Append(',')
                            .Append(pose.orientation.w.ToString("R", Inv)).Append(',').Append(tracked ? 1 : 0).Append(',')
                            .Append(inHand).Append(',').Append(active).Append('\n');
                        file.Write(line);
                    }
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: truth poll stopped: {ex.Message}");
            }
        }

        private void Prune()
        {
            try
            {
                long kept = 0;
                foreach (var file in new DirectoryInfo(folder).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc))
                {
                    kept += file.Length;
                    if (kept > FolderBytes) file.Delete();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: old files not pruned: {ex.Message}");
            }
        }

        private void OnDestroy() => End();
    }
}
