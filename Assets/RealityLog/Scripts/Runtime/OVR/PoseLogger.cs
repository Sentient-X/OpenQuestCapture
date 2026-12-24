# nullable enable

using System;
using System.Globalization;
using System.IO;
using UnityEngine;
using RealityLog.Common;
using RealityLog.IO;

namespace RealityLog.OVR
{
    public enum PoseStateMode
    {
        Immediate,
        Raw
    }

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

        [SerializeField] private OVRPlugin.Node node = OVRPlugin.Node.Head;
        [SerializeField] private PoseStateMode mode = PoseStateMode.Immediate;
        [SerializeField] private string fileName = "poses.csv";
        [SerializeField] private string directoryName = "";
        [SerializeField] private bool startLoggingOnStart = false;
        [Header("Optional")]
        [SerializeField] private Transform trackingSpace = default!;

        private CsvWriter? writer = null;

        private double baseOvrTimeSec;
        private long baseUnixTimeMs;

        private double latestTimestamp;

        // A controller only: it is read from whichever of the runtime's two slots holds it.
        private ControllerSlots? slots;

        // Stream stats for stream_manifest.json; captured at StopLogging so they stay readable after it.
        private long lastRowsWritten;
        private double firstTimestamp;
        private double lastTimestamp;

        public string FileName => fileName;

        /// <summary>Rows written by the current writer, or by the last one after StopLogging.</summary>
        public long RowsWritten => writer?.RowsWritten ?? lastRowsWritten;

        /// <summary>
        /// How the poses were read: <c>immediate</c> is GetNodePoseStateImmediate, the pose at
        /// its own sample time with no prediction to a display time; <c>raw</c> is
        /// GetNodePoseStateRaw at the render step.
        /// </summary>
        public string PoseMode => mode == PoseStateMode.Immediate ? "immediate" : "raw";

        /// <summary>
        /// JSON object with the pose mode, where the tracking-state columns come from and the
        /// first/last logged OVR timestamps (seconds), for stream_manifest.json.
        /// </summary>
        public string StatsJson()
        {
            var read = "{\"pose_mode\":\"" + PoseMode + "\",\"tracking_state\":\"ovrp_node_flags\"";
            if (slots is not null) read += ",\"controller_slots\":" + slots.Json();
            if (firstTimestamp <= 0) return read + "}";
            return read + ",\"first_ovr_timestamp\":" + firstTimestamp.ToString("R", CultureInfo.InvariantCulture)
                + ",\"last_ovr_timestamp\":" + lastTimestamp.ToString("R", CultureInfo.InvariantCulture) + "}";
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
                latestTimestamp = 0;
                lastRowsWritten = 0;
                firstTimestamp = 0;
                lastTimestamp = 0;
                slots = mode == PoseStateMode.Immediate && ControllerSlots.IsController(node)
                    ? new ControllerSlots(node, DirectoryName, fileName) : null;

                var filePath = Path.Combine(Application.persistentDataPath, DirectoryName, fileName);
                writer = new CsvWriter(filePath, HEADER);

                // Sample once now, exactly as FixedUpdate does, so pose coverage begins before the
                // cameras start (RecordingManager starts them after the loggers) however late the
                // next FixedUpdate comes. The seal refuses a camera frame more than 250 ms outside
                // the head-pose coverage; on 2026-10-20 a main-thread stall put the first
                // FixedUpdate row 291 ms after the first camera frame. A pose without a fresh
                // timestamp (tracking not yet valid) writes nothing, as in FixedUpdate.
                EnqueueRowIfNeeded(writer);

                Debug.Log($"[{Constants.LOG_TAG}] {fileName} - Reset base times: OVR={baseOvrTimeSec:F3}s, Unix={baseUnixTimeMs}ms, first pose OVR={(firstTimestamp > 0 ? firstTimestamp.ToString("F3", CultureInfo.InvariantCulture) + "s" : "none yet")}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] Failed to create CsvWriter: {ex.Message}");
                writer = null;
            }
        }

        /// <summary>Take no more rows; the writer drains while the other writers do (StopLogging waits).</summary>
        public void CloseWriter()
        {
            writer?.Close();
            slots?.CloseWriter();
        }

        public void StopLogging()
        {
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

        private void FixedUpdate()
        {
            if (writer == null)
                return;

            EnqueueRowIfNeeded(writer);
        }

        private void EnqueueRowIfNeeded(CsvWriter writer)
        {
            var poseState = mode switch 
                {
                    PoseStateMode.Immediate => OVRPlugin.GetNodePoseStateImmediate(node),
                    PoseStateMode.Raw => OVRPlugin.GetNodePoseStateRaw(node, OVRPlugin.Step.Render),
                    _ => OVRPlugin.PoseStatef.identity,
                };

            // The node's tracking state, read at once after the pose so it describes the same
            // runtime sample (PoseStatef carries no flags).
            var positionValid = OVRPlugin.GetNodePositionValid(node);
            var positionTracked = OVRPlugin.GetNodePositionTracked(node);
            var orientationValid = OVRPlugin.GetNodeOrientationValid(node);
            var orientationTracked = OVRPlugin.GetNodeOrientationTracked(node);

            var timestamp = poseState.Time;

            if (timestamp <= latestTimestamp)
            {
                return;
            }

            latestTimestamp = timestamp;
            if (firstTimestamp <= 0) firstTimestamp = timestamp;
            lastTimestamp = timestamp;

            if (slots is not null) poseState = slots.Resolve(poseState);

            var pose = poseState.Pose.ToOVRPose();

            var position = pose.position;
            var orientation = pose.orientation;

            if (trackingSpace != null)
            {
                position = trackingSpace.TransformPoint(position);
                orientation = trackingSpace.rotation * orientation;
            }

            writer.EnqueueRow(
                ConvertOvrSecToUnixTimeMs(timestamp), timestamp, MonotonicClock.Nanos(),
                position.x, position.y, position.z,
                orientation.x, orientation.y, orientation.z, orientation.w,
                Flag(positionValid), Flag(positionTracked),
                Flag(orientationValid), Flag(orientationTracked)
            );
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