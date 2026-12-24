# nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using UnityEngine;
using RealityLog.Common;
using RealityLog.IO;

namespace RealityLog.OVR
{
    /// <summary>
    /// One node's pose (head or a controller) on its own sampling thread: every
    /// <see cref="GridSeconds"/> slot of the OVR clock (CLOCK_MONOTONIC on the Quest), it asks
    /// <c>GetNodePoseStateAtTime(T)</c> for exactly that slot. Every logger keeps the same absolute
    /// grid, so the head and both controllers are sampled at the same instants.
    ///
    /// <para><b>Why not FixedUpdate</b> (OQC#142, #137): Unity's main thread stalls for 60-370 ms
    /// during a take. A pose read in FixedUpdate then stops every stream at once and catches up
    /// with rows under 5 ms apart, all close to the current pose, so the motion in the stall is
    /// lost. The cadence also followed the display rate (14/28 ms at 72 Hz). This thread never
    /// waits on the main thread. On the bench it missed 0 of more than 39,000 slots, 0.5 ms
    /// after each slot.</para>
    ///
    /// <para><b>History:</b> the runtime keeps 240-280 ms of pose history. A slot asked later than
    /// that returns the current pose, still stamped with the asked time. So a slot older than
    /// <see cref="HistorySeconds"/> is never written; it is counted in the manifest as
    /// <c>slots_past_history</c> and shows as a gap.</para>
    ///
    /// <para><b>Columns:</b> <c>ovr_timestamp</c> is the slot T. <c>mono_time_ns</c> is the same
    /// instant on the process's monotonic clock: T plus the OVR-to-monotonic offset, read beside the
    /// pose. It is not the write time, so the seal's OVR clock fit stays at microseconds, however
    /// late a slot is written. The tracking flags are the node's, read right after the pose.</para>
    /// </summary>
    public class PoseLogger : MonoBehaviour
    {
        private static readonly string[] HEADER = new string[]
            {
                "unix_time", "ovr_timestamp", "mono_time_ns",
                "pos_x", "pos_y", "pos_z",
                "rot_x", "rot_y", "rot_z", "rot_w",
                // The runtime's own state of this sample (1/0), read right after the pose on
                // the same thread: OVRPlugin.GetNodePositionValid/Tracked and
                // GetNodeOrientationValid/Tracked. Valid: a usable value; tracked: measured
                // now, not held or inferred. The seal writes them as QuestPoseTrackingStatus
                // beside each pose (sx packages/sx-contracts/.../pose_tracking.proto); a CSV
                // without them recorded no state, which is never "valid".
                "position_valid", "position_tracked",
                "orientation_valid", "orientation_tracked",
            };

        /// <summary>The sampling grid: 50 Hz, the rate every pose stream has delivered.</summary>
        public const double GridSeconds = 0.020;
        // The take's grid: GridSeconds, unless a development headset's bench asked for another
        // (BenchSettings.PoseGridSeconds, OQC#142's higher-rate benchmark). Fixed at StartLogging.
        private double grid = GridSeconds;
        /// <summary>The oldest slot written: inside the runtime's 240-280 ms of pose history.</summary>
        public const double HistorySeconds = 0.240;
        // A slot is asked once it has passed by this much (a time the runtime has, not a prediction).
        private const double SettleSeconds = 0.0005;
        private const double LateMs = 5;

        [SerializeField] private OVRPlugin.Node node = OVRPlugin.Node.Head;
        [SerializeField] private string fileName = "poses.csv";
        [SerializeField] private string directoryName = "";
        [SerializeField] private bool startLoggingOnStart = false;

        private CsvWriter? writer = null;
        private Thread? sampler;
        private volatile bool sampling;

        private double baseOvrTimeSec;
        private long baseUnixTimeMs;

        // A controller only: it is read from whichever of the runtime's two slots holds it.
        private ControllerSlots? slots;

        // Written by the sampling thread, read by the main thread after it is joined.
        private long lastRowsWritten;
        private double firstTimestamp;
        private double lastTimestamp;
        private long slotsWritten, slotsPastHistory, slotsWithoutPose, slotsLate;
        private double maxLagMs;

        public string FileName => fileName;

        /// <summary>Rows written by the current writer, or by the last one after StopLogging.</summary>
        public long RowsWritten => writer?.RowsWritten ?? lastRowsWritten;

        /// <summary>
        /// JSON object for stream_manifest.json: how the poses were read (<c>at_time_grid</c>, the
        /// grid in ms), what the sampler did (slots written, past the history, with no pose, written
        /// over 5 ms late, the latest), where the tracking-state columns come from, and the
        /// first/last logged OVR timestamps (seconds).
        /// </summary>
        public string StatsJson()
        {
            var inv = CultureInfo.InvariantCulture;
            var read = "{\"pose_mode\":\"at_time_grid\",\"grid_ms\":" + Math.Round(grid * 1000, 4).ToString("R", inv)
                + ",\"sampler\":{\"slots_written\":" + slotsWritten
                + ",\"slots_past_history\":" + slotsPastHistory
                + ",\"slots_without_pose\":" + slotsWithoutPose
                + ",\"slots_over_5ms_late\":" + slotsLate
                + ",\"max_lag_ms\":" + Math.Round(maxLagMs, 2).ToString("R", inv) + "}"
                + ",\"tracking_state\":\"ovrp_node_flags\"";
            if (slots is not null) read += ",\"controller_slots\":" + slots.Json();
            if (firstTimestamp <= 0) return read + "}";
            return read + ",\"first_ovr_timestamp\":" + firstTimestamp.ToString("R", inv)
                + ",\"last_ovr_timestamp\":" + lastTimestamp.ToString("R", inv) + "}";
        }

        public string DirectoryName
        {
            get => directoryName;
            set => directoryName = value;
        }

        public void StartLogging()
        {
            try
            {
                StopLogging();

                // Reset base times when starting a new recording session
                // This ensures timestamps align with camera/depth that also reset on session start
                baseOvrTimeSec = OVRPlugin.GetTimeInSeconds();
                baseUnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                lastRowsWritten = 0;
                firstTimestamp = 0;
                lastTimestamp = 0;
                slotsWritten = slotsPastHistory = slotsWithoutPose = slotsLate = 0;
                maxLagMs = 0;
                slots = ControllerSlots.IsController(node) ? new ControllerSlots(node, DirectoryName, fileName) : null;

                var filePath = Path.Combine(Application.persistentDataPath, DirectoryName, fileName);
                writer = new CsvWriter(filePath, HEADER);

                // The first slot is the one just passed, so pose coverage begins before the cameras
                // start (RecordingManager starts them after the loggers): the seal refuses a camera
                // frame more than 250 ms outside the head-pose coverage.
                var asked = BenchSettings.PoseGridSeconds;
                grid = asked >= 0.001 && asked <= GridSeconds ? asked : GridSeconds;
                var first = Math.Floor((baseOvrTimeSec - SettleSeconds) / grid) * grid;
                sampling = true;
                sampler = new Thread(() => SamplingLoop(first))
                {
                    IsBackground = true,
                    Name = "Pose " + fileName,
                    Priority = System.Threading.ThreadPriority.Highest,
                };
                sampler.Start();

                Debug.Log($"[{Constants.LOG_TAG}] {fileName} - sampling thread on the {grid * 1000:F2} ms OVR grid from {first:F4}s; base OVR={baseOvrTimeSec:F3}s, Unix={baseUnixTimeMs}ms");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] Failed to start {fileName}: {ex.Message}");
                StopSampler();
                writer = null;
            }
        }

        /// <summary>Take no more rows; the writer drains while the other writers do (StopLogging waits).</summary>
        public void CloseWriter()
        {
            // The sampler adds rows: it stops first, or it would add to a closed writer.
            StopSampler();
            writer?.Close();
            slots?.CloseWriter();
        }

        public void StopLogging()
        {
            StopSampler();
            try
            {
                writer?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] Failed to dispose CsvWriter: {ex.Message}");
            }

            slots?.Stop();

            if (writer != null)
            {
                lastRowsWritten = writer.RowsWritten;
            }
            writer = null;
        }

        private void StopSampler()
        {
            sampling = false;
            var thread = sampler;
            sampler = null;
            // One slot is at most one GetNodePoseStateAtTime and a queue add.
            if (thread != null && !thread.Join(500))
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] {fileName} - sampling thread did not stop within 500 ms");
            }
        }

        private void Start()
        {
            baseOvrTimeSec = OVRPlugin.GetTimeInSeconds();
            baseUnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Debug.Log($"[Time Log] Base OVR Time (sec): {baseOvrTimeSec}, Base Unix Time (ms): {baseUnixTimeMs}");

            if (startLoggingOnStart)
            {
                StartLogging();
            }
        }

        private void SamplingLoop(double next)
        {
            try
            {
                while (sampling)
                {
                    var now = OVRPlugin.GetTimeInSeconds();
                    var due = next + SettleSeconds;
                    if (now < due)
                    {
                        Thread.Sleep(Math.Max(1, (int)((due - now) * 1000)));
                        continue;
                    }
                    var w = writer;
                    if (w == null) return;
                    if (now - next > HistorySeconds)
                    {
                        slotsPastHistory++;
                    }
                    else
                    {
                        Sample(w, next, now);
                    }
                    next += grid;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] {fileName} - sampling thread stopped: {ex}");
            }
        }

        private void Sample(CsvWriter writer, double slot, double now)
        {
            var poseState = OVRPlugin.GetNodePoseStateAtTime(slot, node);

            // The node's tracking state, read at once after the pose (PoseStatef carries no flags).
            var positionValid = OVRPlugin.GetNodePositionValid(node);
            var positionTracked = OVRPlugin.GetNodePositionTracked(node);
            var orientationValid = OVRPlugin.GetNodeOrientationValid(node);
            var orientationTracked = OVRPlugin.GetNodeOrientationTracked(node);

            // No pose yet (tracking not started): nothing is written, as before.
            if (poseState.Time <= 0)
            {
                slotsWithoutPose++;
                return;
            }
            poseState.Time = slot;

            // The slot on the monotonic clock: the offset read between two monotonic reads.
            var before = MonotonicClock.Nanos();
            var ovrNs = (long)Math.Round(OVRPlugin.GetTimeInSeconds() * 1e9);
            var after = MonotonicClock.Nanos();
            var monoNs = (long)Math.Round(slot * 1e9) + (before + (after - before) / 2 - ovrNs);

            if (slots is not null) poseState = slots.Resolve(poseState);

            var pose = poseState.Pose.ToOVRPose();
            var position = pose.position;
            var orientation = pose.orientation;

            writer.EnqueueRow(
                ConvertOvrSecToUnixTimeMs(slot), slot, monoNs,
                position.x, position.y, position.z,
                orientation.x, orientation.y, orientation.z, orientation.w,
                Flag(positionValid), Flag(positionTracked),
                Flag(orientationValid), Flag(orientationTracked)
            );

            slotsWritten++;
            if (firstTimestamp <= 0) firstTimestamp = slot;
            lastTimestamp = slot;
            var lagMs = (now - slot) * 1000;
            if (lagMs > maxLagMs) maxLagMs = lagMs;
            if (lagMs > LateMs) slotsLate++;
        }

        private static double Flag(bool value) => value ? 1 : 0;

        private long ConvertOvrSecToUnixTimeMs(double ovrTime)
        {
            var deltaSec = ovrTime - baseOvrTimeSec;
            var deltaMs = (long) (deltaSec * 1000.0);
            return baseUnixTimeMs + deltaMs;
        }

        private void OnDestroy()
        {
            // StopLogging keeps the row count, so a manifest written after this still has it.
            StopLogging();
        }
    }
}
