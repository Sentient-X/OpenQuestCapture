# nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using RealityLog.Common;
using RealityLog.IO;

namespace RealityLog.OVR
{
    /// <summary>
    /// One controller, read from both of the runtime's slots. The Quest keeps a controller it judges held in
    /// one slot and moves one it judges put down to a second, "detached" one; our collectors hold the gripper,
    /// so a controller changes slot while it records (customer issue 2.1). OVRPlugin 81 reads them so:
    /// <list type="bullet">
    /// <item>GetNodePoseStateImmediate, the pose at its own time: with controllerDrivenHandPosesType off, always
    /// the in-hand slot, which may hold no pose once the controller has left it. With it on, the detached slot
    /// too, but without the conversion every other read has, so the pose turns 60 degrees and moves 5 cm.</item>
    /// <item>GetNodePoseStateRaw, the pose of the frame being drawn: the slot the controller is in, always
    /// converted, but predicted to that frame's display time.</item>
    /// </list>
    /// So a held controller is the first read, and one in the detached slot is the second, interpolated over
    /// its recent frames to the first read's time: one pose convention and one clock throughout.
    /// </summary>
    public sealed class ControllerSlots
    {
        private const int MaxLines = 40;
        private const float ApartDeg = 30f;
        // Beyond this from the nearest frame there is no pose to give for the instant.
        private const double ReachS = 0.06;
        // Both slots' rows, outside the take's folder so the seal and custody never meet them. Bounded:
        // the oldest files go first, at the next start, so it drains itself.
        private const string Folder = "controller_slots";
        private const long FolderBytes = 100L * 1024 * 1024;

        private static readonly string[] HEADER =
        {
            "ovr_timestamp", "mono_time_ns", "in_hand", "from_detached",
            "held_pos_x", "held_pos_y", "held_pos_z", "held_rot_x", "held_rot_y", "held_rot_z", "held_rot_w",
            "frame_ovr_timestamp",
            "frame_pos_x", "frame_pos_y", "frame_pos_z", "frame_rot_x", "frame_rot_y", "frame_rot_z", "frame_rot_w",
        };

        private readonly OVRPlugin.Node node;
        private readonly string name;
        private readonly CsvWriter? writer;
        private readonly OVRPlugin.PoseStatef[] frames = new OVRPlugin.PoseStatef[16];
        private int frameCount;

        private bool? held;
        private double detachedSince, longestDetached;
        private Quaternion? last;
        private int lines;
        private long samples, detached, changes, heldEmpty, apart, fromDetached, unreachable, jumps;

        public ControllerSlots(OVRPlugin.Node node, string session, string fileName)
        {
            this.node = node;
            name = fileName;
            try
            {
                var folder = Path.Combine(Application.persistentDataPath, Folder);
                Task.Run(() => Prune(folder));
                writer = new CsvWriter(Path.Combine(folder, session + "_" + fileName), HEADER);
            }
            catch (Exception ex)
            {
                // The side file is evidence; the recorded pose does not need it.
                Debug.LogWarning($"[{Constants.LOG_TAG}] ControllerSlots: no side file for {fileName}: {ex.Message}");
            }
        }

        public static bool IsController(OVRPlugin.Node node) =>
            node is OVRPlugin.Node.ControllerLeft or OVRPlugin.Node.ControllerRight;

        /// <summary>The controller's pose now, from the slot it is in, for a check and not a record: a detached
        /// one is the drawn frame's, a few tens of ms ahead.</summary>
        public static OVRPlugin.PoseStatef Current(OVRPlugin.Node node)
        {
            var state = OVRPlugin.GetNodePoseStateImmediate(node);
            if (!OVRPlugin.GetControllerIsInHand(OVRPlugin.Step.Render, node))
                state.Pose = OVRPlugin.GetNodePoseStateRaw(node, OVRPlugin.Step.Render).Pose;
            return state;
        }

        /// <summary>The pose to record for this sample. <paramref name="heldSlot"/> is the immediate read.</summary>
        public OVRPlugin.PoseStatef Resolve(OVRPlugin.PoseStatef heldSlot)
        {
            var inHand = OVRPlugin.GetControllerIsInHand(OVRPlugin.Step.Render, node);
            var frame = OVRPlugin.GetNodePoseStateRaw(node, OVRPlugin.Step.Render);
            Remember(frame);

            var result = heldSlot;
            var used = false;
            if (!inHand)
            {
                used = At(heldSlot.Time, out var pose);
                if (used) result.Pose = pose;
                else unreachable++;
            }
            Observe(heldSlot, frame, result, inHand, used);
            return result;
        }

        private void Remember(OVRPlugin.PoseStatef frame)
        {
            if (!Real(frame.Pose)) return;
            if (frameCount > 0 && frame.Time <= frames[frameCount - 1].Time) return;
            if (frameCount == frames.Length)
            {
                Array.Copy(frames, 1, frames, 0, frames.Length - 1);
                frameCount--;
            }
            frames[frameCount++] = frame;
        }

        // The frames' pose at an instant: between the two around it, else the nearest within reach.
        private bool At(double time, out OVRPlugin.Posef pose)
        {
            pose = default;
            if (frameCount == 0) return false;
            var after = 0;
            while (after < frameCount && frames[after].Time < time) after++;
            if (after == 0 || after == frameCount)
            {
                var nearest = frames[after == 0 ? 0 : frameCount - 1];
                pose = nearest.Pose;
                return Math.Abs(nearest.Time - time) <= ReachS;
            }
            var a = frames[after - 1];
            var b = frames[after];
            if (b.Time - a.Time > 2 * ReachS) return false;
            var t = (float)((time - a.Time) / (b.Time - a.Time));
            var p = Vector3.Lerp(Position(a.Pose), Position(b.Pose), t);
            var q = Quaternion.Slerp(Rotation(a.Pose), Rotation(b.Pose), t);
            pose.Position = new OVRPlugin.Vector3f { x = p.x, y = p.y, z = p.z };
            pose.Orientation = new OVRPlugin.Quatf { x = q.x, y = q.y, z = q.z, w = q.w };
            return true;
        }

        private void Observe(OVRPlugin.PoseStatef heldSlot, OVRPlugin.PoseStatef frame, OVRPlugin.PoseStatef result,
            bool inHand, bool used)
        {
            samples++;
            if (used) fromDetached++;
            var real = Real(heldSlot.Pose);
            if (!real) heldEmpty++;
            var degrees = real && Real(frame.Pose)
                ? Quaternion.Angle(Rotation(heldSlot.Pose), Rotation(frame.Pose)) : 0f;
            if (degrees > ApartDeg) apart++;
            if (Real(result.Pose))
            {
                var now = Rotation(result.Pose);
                if (last is Quaternion before && Quaternion.Angle(before, now) > ApartDeg) jumps++;
                last = now;
            }

            var changed = held is bool was && was != inHand;
            if (!inHand)
            {
                detached++;
                if (held != false) detachedSince = heldSlot.Time;
                longestDetached = Math.Max(longestDetached, heldSlot.Time - detachedSince);
            }
            held = inHand;
            if (changed)
            {
                changes++;
                if (lines++ < MaxLines)
                    Debug.Log($"[{Constants.LOG_TAG}] ControllerSlots: {name} {(inHand ? "in hand" : "detached")} at OVR"
                        + $" {F(heldSlot.Time)} s; in-hand slot {(real ? "has a pose" : "is empty")}, the two reads {F(degrees)} deg apart");
            }

            // Every detached row and every change; a held stretch at a tenth, for comparison.
            if (writer == null || (inHand && !changed && samples % 10 != 0)) return;
            var h = heldSlot.Pose;
            var f = frame.Pose;
            writer.EnqueueRow(heldSlot.Time, MonotonicClock.Nanos(), inHand ? 1 : 0, used ? 1 : 0,
                h.Position.x, h.Position.y, h.Position.z, h.Orientation.x, h.Orientation.y, h.Orientation.z, h.Orientation.w,
                frame.Time,
                f.Position.x, f.Position.y, f.Position.z, f.Orientation.x, f.Orientation.y, f.Orientation.z, f.Orientation.w);
        }

        public void CloseWriter() => writer?.Close();

        public void Stop()
        {
            try
            {
                writer?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] ControllerSlots: side file of {name}: {ex.Message}");
            }
        }

        /// <summary>The take's counts, for stream_manifest.json.</summary>
        public string Json() =>
            "{\"samples\":" + samples + ",\"detached\":" + detached + ",\"changes\":" + changes
            + ",\"longest_detached_s\":" + F(longestDetached) + ",\"in_hand_slot_empty\":" + heldEmpty
            + ",\"recorded_from_detached\":" + fromDetached + ",\"detached_without_pose\":" + unreachable
            + ",\"reads_over_30_deg_apart\":" + apart + ",\"recorded_jumps_over_30_deg\":" + jumps + "}";

        private static void Prune(string folder)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                long kept = 0;
                foreach (var file in new DirectoryInfo(folder).GetFiles("*.csv").OrderByDescending(f => f.LastWriteTimeUtc))
                {
                    kept += file.Length;
                    if (kept > FolderBytes) file.Delete();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] ControllerSlots: old side files not removed: {ex.Message}");
            }
        }

        // A slot without a pose reads as a zero quaternion, converted or not.
        private static bool Real(OVRPlugin.Posef pose)
        {
            var q = pose.Orientation;
            return q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w > 0.5f;
        }

        // The runtime's own axes: both poses interpolated are in them, and ToOVRPose comes after.
        private static Vector3 Position(OVRPlugin.Posef pose) => new(pose.Position.x, pose.Position.y, pose.Position.z);
        private static Quaternion Rotation(OVRPlugin.Posef pose) =>
            new(pose.Orientation.x, pose.Orientation.y, pose.Orientation.z, pose.Orientation.w);

        private static string F(double value) => value.ToString("F3", CultureInfo.InvariantCulture);
    }
}
