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
    /// only under pod_config.json's <c>dev_offline</c>, and only for a take that begins while adb has
    /// left <c>files/bench_probe.json</c>:
    /// <code>{"stalls_ms": [80, 150, 250, 370], "every_s": 5, "truth": true}</code>
    /// <list type="bullet">
    /// <item><c>stalls_ms</c>/<c>every_s</c>: the main thread sleeps each length in turn, every
    /// <c>every_s</c> seconds of the take, the way the field's stalls stop it. Logged as
    /// <c>bench/&lt;session&gt;_stalls.csv</c> (start and end on the monotonic clock).</item>
    /// <item><c>truth</c>: a thread asks GetNodePoseStateImmediate for the head and both controllers
    /// about every 1 ms, <c>bench/&lt;session&gt;_truth.csv</c>: the reference the recorded poses are
    /// measured against. It costs about a tenth of a core, so a run that measures cost leaves it off.</item>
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
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly OVRPlugin.Node[] TruthNodes =
            { OVRPlugin.Node.Head, OVRPlugin.Node.ControllerLeft, OVRPlugin.Node.ControllerRight };

        private RecordingManager? recorder;
        private bool recording;
        private string folder = "";
        private string session = "";
        private int[] stalls = Array.Empty<int>();
        private float everySeconds;
        private float nextStallAt;
        private int stallIndex;
        private StringBuilder? stallRows;
        private Thread? truth;
        private volatile bool truthRunning;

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
            var now = recorder is { IsRecording: true };
            if (now && !recording) Begin(recorder!.CurrentSessionDirectory ?? DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            else if (!now && recording) End();
            recording = now;
            if (!recording || stallRows == null || stalls.Length == 0 || Time.unscaledTime < nextStallAt) return;
            var ms = stalls[stallIndex++ % stalls.Length];
            var start = MonotonicClock.Nanos();
            Thread.Sleep(ms);
            stallRows.Append(start).Append(',').Append(MonotonicClock.Nanos()).Append(',').Append(ms).Append('\n');
            nextStallAt = Time.unscaledTime + everySeconds;
        }

        private void Begin(string take)
        {
            session = take;
            stalls = Array.Empty<int>();
            stallRows = null;
            var request = Path.Combine(Application.persistentDataPath, RequestFile);
            if (!File.Exists(request)) return;
            JObject asked;
            try
            {
                asked = JObject.Parse(File.ReadAllText(request));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: {RequestFile} unreadable, nothing measured: {ex.Message}");
                return;
            }
            Directory.CreateDirectory(folder);
            Prune();
            stalls = asked["stalls_ms"] is JArray list ? list.Select(v => (int)v).Where(v => v > 0).ToArray() : Array.Empty<int>();
            everySeconds = Math.Max(1f, (float?)asked["every_s"] ?? 5f);
            stallIndex = 0;
            nextStallAt = Time.unscaledTime + everySeconds;
            stallRows = new StringBuilder("start_mono_ns,end_mono_ns,asked_ms\n");
            if ((bool?)asked["truth"] == true)
            {
                truthRunning = true;
                var path = Path.Combine(folder, session + "_truth.csv");
                truth = new Thread(() => TruthLoop(path)) { IsBackground = true, Name = "BenchTruth" };
                truth.Start();
            }
            Debug.Log($"[{Constants.LOG_TAG}] BenchProbe: {session} stalls [{string.Join(",", stalls)}] every {everySeconds:F0} s, truth {(truth != null ? "on" : "off")}");
        }

        private void End()
        {
            truthRunning = false;
            truth?.Join(1000);
            truth = null;
            if (stallRows != null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(folder, session + "_stalls.csv"), stallRows.ToString());
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] BenchProbe: stalls not written: {ex.Message}");
                }
            }
            stallRows = null;
        }

        private void TruthLoop(string path)
        {
            try
            {
                using var file = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
                file.Write("mono_ns,node,ovr_time,pos_x,pos_y,pos_z,rot_x,rot_y,rot_z,rot_w,position_tracked\n");
                var line = new StringBuilder(160);
                while (truthRunning)
                {
                    foreach (var node in TruthNodes)
                    {
                        var state = OVRPlugin.GetNodePoseStateImmediate(node);
                        var tracked = OVRPlugin.GetNodePositionTracked(node);
                        var pose = state.Pose.ToOVRPose();
                        line.Clear().Append(MonotonicClock.Nanos()).Append(',').Append((int)node).Append(',')
                            .Append(state.Time.ToString("R", Inv)).Append(',')
                            .Append(pose.position.x.ToString("R", Inv)).Append(',').Append(pose.position.y.ToString("R", Inv)).Append(',')
                            .Append(pose.position.z.ToString("R", Inv)).Append(',').Append(pose.orientation.x.ToString("R", Inv)).Append(',')
                            .Append(pose.orientation.y.ToString("R", Inv)).Append(',').Append(pose.orientation.z.ToString("R", Inv)).Append(',')
                            .Append(pose.orientation.w.ToString("R", Inv)).Append(',').Append(tracked ? 1 : 0).Append('\n');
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
