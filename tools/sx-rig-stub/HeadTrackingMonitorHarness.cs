// Admission regressions against the production monitor. The SDK seam supplies explicit
// tracking states; this is host branch coverage, not a substitute for Quest acceptance.
#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using RealityLog;
using RealityLog.OVR;

static class HeadTrackingMonitorHarness
{
    static int failures;
    static int checks;
    static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    static void Expect(bool ok, string what)
    {
        checks++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) failures++;
    }
    static void Healthy()
    {
        Cold();
        // A whole rate window of 50 Hz body states (and poses) ending at the source time 100.
        Run(50, 2.0);
        OVRPlugin.Reset();
    }
    static void Cold()
    {
        typeof(HeadTrackingMonitor).GetMethod("ResetStatics", PrivateStatic)!.Invoke(null, null);
        OVRPlugin.Reset();
        OVRInput.LeftConnected = OVRInput.RightConnected = true;
    }
    // Refreshes at 90 Hz for `seconds` ending at source time 100; the body advances at `bodyHz`.
    static void Run(double bodyHz, double seconds)
    {
        var start = 100 - seconds;
        var nextBody = start;
        for (var t = start; t <= 100 + 1e-9; t += 1.0 / 90)
        {
            OVRPlugin.Now = t;
            for (var i = 0; i < 3; i++) OVRPlugin.Times[i] = t;
            if (t + 1e-9 >= nextBody) { OVRPlugin.BodyTime = t; nextBody += 1.0 / bodyHz; }
            HeadTrackingMonitor.RefreshNow();
        }
    }
    static void Refuses(Action change, string contains, string what)
    {
        Healthy();
        HeadTrackingMonitor.RefreshNow(); // previously good cached state must not win
        change();
        HeadTrackingMonitor.RefreshNow();
        var reason = HeadTrackingMonitor.StartRefusal;
        Expect(reason != null && reason.Contains(contains), what);
    }
    static void BodyCadence()
    {
        // OQC#22: a degraded tracker delivers every 160-320 ms; sampled right after an
        // advance it is fresh, so only the rate refuses it.
        // Unattended (focus, but no head move or button for a minute): a low rate refuses the
        // start but never starts the idle restart clock (pod5 2026-11-15: a restart every minute
        // while the headset lay unworn).
        Cold();
        Run(7, 2.0);
        OVRPlugin.BodyTime = OVRPlugin.Now;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("updating at") == true && BodyHealth.DegradedSeconds == 0,
            "an unattended headset's low body rate refuses a start but starts no restart clock");

        Cold();
        Attendance.Shared.Input(Stopwatch.GetTimestamp());
        Run(7, 2.0);
        OVRPlugin.BodyTime = OVRPlugin.Now;
        HeadTrackingMonitor.RefreshNow();
        var reason = HeadTrackingMonitor.StartRefusal;
        Expect(reason != null && reason.Contains("updating at") && reason.Contains("needs 30 Hz") && reason.Contains("restart the capture app"),
            $"a fresh body sample at 7 Hz refuses with the rate and what to do ({reason})");
        Expect(HeadTrackingMonitor.StatusJson("").Contains("\"bodyUpdateHz\": 8") || HeadTrackingMonitor.StatusJson("").Contains("\"bodyUpdateHz\": 7"),
            "/api/status tracking carries the measured body rate");
        Expect(BodyHealth.DegradedSeconds >= 0 && BodyHealth.DegradedSeconds < 5 && BodyHealth.Summary.Contains("bodyHz="),
            "a degraded rate starts the idle-recovery clock");
        typeof(BodyHealth).GetMethod("SetDegradedSince", PrivateStatic)!.Invoke(null, new object[] { Stopwatch.GetTimestamp() - 16 * Stopwatch.Frequency });
        HeadTrackingMonitor.RefreshNow();
        Expect(BodyHealth.DegradedSeconds >= 15, "a degraded rate keeps its first refusal time while it stays low");
        BodyHealth.NoteRestart();
        Expect(BodyHealth.DegradedSeconds == 0 && HeadTrackingMonitor.StatusJson("").Contains("\"bodyTrackerRestarts\": 1"),
            "a tracker restart is counted and measures the rate over");
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("being measured") == true, "after a restart the start waits for a new window");

        Cold();
        Run(29, 2.0);
        OVRPlugin.BodyTime = OVRPlugin.Now;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("Hz") == true, "29 Hz refuses");
        Cold();
        Run(36, 2.0);
        OVRPlugin.BodyTime = OVRPlugin.Now;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null && BodyHealth.DegradedSeconds == 0, "36 Hz admits and clears the recovery clock");

        Healthy();
        HeadTrackingMonitor.RefreshNow();
        OVRPlugin.Now = OVRPlugin.BodyTime = 5;
        for (var i = 0; i < 3; i++) OVRPlugin.Times[i] = 5;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("being measured") == true, "a source clock that went back measures the rate over");

        Healthy();
        UnityEngine.Debug.Warnings.Clear();
        OVRPlugin.Calibration = OVRPlugin.BodyTrackingCalibrationState.Calibrating;
        HeadTrackingMonitor.RefreshNow();
        HeadTrackingMonitor.RefreshNow();
        OVRPlugin.Calibration = OVRPlugin.BodyTrackingCalibrationState.Valid;
        HeadTrackingMonitor.RefreshNow();
        var calibrationLines = UnityEngine.Debug.Warnings.FindAll(w => w.Contains("calibration_status"));
        Expect(calibrationLines.Count == 2 && calibrationLines[0].Contains("1 (valid) -> 2 (calibrating)")
            && calibrationLines[1].Contains("2 (calibrating) -> 1 (valid) after"),
            "each calibration_status change is logged once, with how long the last one held");
        Expect(HeadTrackingMonitor.StartRefusal == null, "calibrating alone does not refuse a start (healthy episodes mix 1 and 2)");

        // The recording's body rows: the interval the seal bounds at 100 ms.
        var gaps = new BodyGapCounter();
        BodyGapCounter.Publish(gaps);
        var at = 10.0;
        for (var i = 0; i < 50; i++) { gaps.Row(at); at += .02; }
        gaps.Row(at += .13);
        gaps.Row(at += .1);
        gaps.Row(double.NaN);
        gaps.Row(at += .02);
        Expect(gaps.Gaps == 1 && Math.Abs(gaps.LongestGapMs - 150) < .1,
            $"one interval over 100 ms is one gap; exactly 100 ms is not (gaps={gaps.Gaps}, max={gaps.LongestGapMs})");
        Expect(gaps.StatsFields() == "\"gaps_over_100ms\":1,\"max_gap_ms\":150.0", $"stream manifest stats fields ({gaps.StatsFields()})");
        var status = HeadTrackingMonitor.StatusJson("");
        Expect(status.Contains("\"bodyRecordingGaps\": 1") && status.Contains("\"bodyLongestGapMs\": 150"),
            "/api/status carries the live recording's body gaps");
        Expect(gaps.Latest == null && HeadTrackingMonitor.ControllersJson("").Contains("\"gap\": null"),
            "rows without mono stamps place no gap for the rig");

        // Rows stamped with mono_time_ns: the latest gap over the law is placed by both rows'
        // stamps, so the rig can tell one inside its episode from one before its anchor.
        var placed = new BodyGapCounter();
        BodyGapCounter.Publish(placed);
        long mono = 7_000_000_000;
        at = 20.0;
        for (var i = 0; i < 10; i++) { placed.Row(at, mono); at += .02; mono += 20_000_000; }
        // The loop left `at` and `mono` one 20 ms step past the last row: this row is 175.242 ms after it.
        placed.Row(at += .155242, mono += 155_242_000);
        Expect(placed.Latest is { } first && Math.Abs(first.Ms - 175.242) < 1e-6
            && first.StartMonoNs == 7_000_000_000 + 9 * 20_000_000 && first.EndMonoNs == first.StartMonoNs + 175_242_000,
            $"a gap over the law is placed by the rows before and after it ({placed.Latest?.ToJson()})");
        placed.Row(at += .02, mono += 20_000_000);
        placed.Row(at += .11, mono += 110_000_000);
        var latest = placed.Latest!;
        Expect(Math.Abs(latest.Ms - 110) < 1e-6 && latest.EndMonoNs == mono,
            $"the latest gap over the law replaces the earlier one ({latest.ToJson()})");
        var controllers = HeadTrackingMonitor.ControllersJson("");
        Expect(controllers.Contains("\"gap\": {\"ms\": 110.000, \"startMonoNs\": " + (mono - 110_000_000) + ", \"endMonoNs\": " + mono + "}"),
            $"the controllers block carries body.gap for libsx_rig ({controllers})");
        Expect(placed.Gaps == 2 && Math.Abs(placed.LongestGapMs - 175.242) < .01, "counts and the longest gap are unchanged by placing");
    }

    static OVRPlugin.BodyJointLocation Joint(float x) => new()
    {
        LocationFlags = OVRPlugin.SpaceLocationFlags.PositionValid | OVRPlugin.SpaceLocationFlags.OrientationValid,
        Pose = new OVRPlugin.Posef { Position = new OVRPlugin.Vector3f { x = x, y = 1.5f }, Orientation = new OVRPlugin.Quatf { w = 1 } },
    };

    static void Shoulders()
    {
        // The rig's law needs shoulders 0.15-0.7 m apart: the upper-arm roots (10, 15), never
        // Meta's clavicle "shoulders" (8, 13), 0.058 m apart on pod5's collector.
        Healthy();
        OVRPlugin.Joints[8] = Joint(-0.029f);
        OVRPlugin.Joints[13] = Joint(0.029f);
        OVRPlugin.Joints[10] = Joint(-0.18f);
        OVRPlugin.Joints[15] = Joint(0.18f);
        HeadTrackingMonitor.RefreshNow();
        var json = HeadTrackingMonitor.ControllersJson("");
        Expect(json.Contains("\"leftShoulder\": {\"connected\": false, \"positionTracked\": true, \"orientationTracked\": true, \"pose\": {\"position\": {\"x\": -0.18")
            && json.Contains("\"rightShoulder\": {\"connected\": false, \"positionTracked\": true, \"orientationTracked\": true, \"pose\": {\"position\": {\"x\": 0.18")
            && !json.Contains("0.029"),
            "the controllers block's shoulders are the upper-arm roots (FullBody 10 and 15), not the clavicles (8 and 13)");
    }

    static void Attended()
    {
        var f = Stopwatch.Frequency;
        long t = 1_000 * f;
        var a = new Attendance();
        a.Observe(true, true, 0, 1.6f, 0, 0, 0, 0, 1, t);
        Expect(!a.Attended(t), "a first head pose anchors and is not yet activity");
        a.Observe(true, true, 0.01f, 1.6f, 0, 0, 0, 0, 1, t + f);
        Expect(!a.Attended(t + f), "1 cm of head drift is no activity (a headset on a table)");
        a.Observe(true, true, 0.02f, 1.6f, 0, 0, 0, 0, 1, t + 2 * f);
        Expect(a.Attended(t + 2 * f), "2 cm of head movement is someone wearing it");
        Expect(a.Attended(t + 63 * f) == false, "a minute without movement or a button is unattended");
        var turned = (float)Math.Sin(5 * Math.PI / 360);
        a.Observe(true, true, 0.02f, 1.6f, 0, 0, turned, 0, (float)Math.Sqrt(1 - turned * turned), t + 64 * f);
        Expect(a.Attended(t + 64 * f), "a 5 degree head turn is activity");
        a.Observe(false, true, 0.02f, 1.6f, 0, 0, turned, 0, (float)Math.Sqrt(1 - turned * turned), t + 65 * f);
        Expect(!a.Attended(t + 65 * f), "without the app's focus nobody is using it");
        var b = new Attendance();
        b.Observe(true, false, 0, 0, 0, 0, 0, 0, 1, t);
        b.Input(t);
        Expect(b.Attended(t + 30 * f), "a button press is attendance even with the head pose frozen");
        Expect(!b.Attended(t + 61 * f), "and it lasts a minute");
    }

    static int Main()
    {
        Shoulders();
        Attended();
        Cold();
        Expect(HeadTrackingMonitor.StartRefusal != null, "no samples refuse a start");
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("being measured") == true, "one fresh sample does not admit before a whole body-rate window");
        Healthy();
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "fresh, connected, fully tracked stationary poses admit");

        Refuses(() => OVRPlugin.Position[1] = false, "left controller", "refresh rejects lost left position despite orientation tracking");
        Refuses(() => OVRPlugin.Orientation[1] = false, "left controller", "left position alone does not admit");
        Refuses(() => OVRPlugin.Position[2] = false, "right controller", "refresh rejects lost right position");
        Refuses(() => OVRPlugin.Orientation[2] = false, "right controller", "right position alone does not admit");
        Refuses(() => OVRInput.LeftConnected = false, "left controller", "left disconnected with retained valid pose refuses");
        Refuses(() => OVRInput.RightConnected = false, "right controller", "right disconnected with retained valid pose refuses");
        Refuses(() => OVRPlugin.Position[0] = false, "head", "fresh head timestamp cannot excuse untracked position");
        Refuses(() => OVRPlugin.Orientation[0] = false, "head", "fresh head timestamp cannot excuse untracked orientation");

        foreach (var invalid in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity })
        {
            Refuses(() => OVRPlugin.Times[0] = invalid, "head", $"invalid head source time {invalid} refuses");
            Refuses(() => OVRPlugin.Times[1] = invalid, "left controller", $"invalid left source time {invalid} refuses");
            Refuses(() => OVRPlugin.Times[2] = invalid, "right controller", $"invalid right source time {invalid} refuses");
            Refuses(() => OVRPlugin.BodyTime = invalid, "body", $"invalid body source time {invalid} refuses");
        }

        Refuses(() => OVRPlugin.Times[0] = OVRPlugin.Now - .101, "head", "head source older than100 ms refuses despite new observed timestamp");
        Refuses(() => OVRPlugin.Times[1] = OVRPlugin.Now - .101, "left controller", "left source older than100 ms refuses");
        Refuses(() => OVRPlugin.Times[2] = OVRPlugin.Now - .101, "right controller", "right source older than100 ms refuses");
        Refuses(() => OVRPlugin.BodyTime = OVRPlugin.Now - .101, "body", "body source older than100 ms refuses");
        Refuses(() => OVRPlugin.BodyActive = false, "body", "inactive body source refuses");
        Refuses(() => OVRPlugin.BodyHasJoints = false, "body", "incomplete body result refuses without throwing");
        Refuses(() => OVRPlugin.BodyTime = OVRPlugin.Now + .101, "body", "body predicted beyond existing100 ms allowance refuses");
        Refuses(() => OVRPlugin.Times[1] = OVRPlugin.Now + .101, "left controller", "controller source time beyond bounded future allowance refuses");
        Refuses(() => OVRPlugin.Now = double.NaN, "head", "invalid source clock does not admit");

        Healthy();
        OVRPlugin.BodyTime = OVRPlugin.Now + .05;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "normal predicted Step.Render body timestamp remains accepted");
        Healthy();
        for (var i = 0; i < 3; i++) OVRPlugin.Times[i] += .000001;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "tiny negative immediate source age does not refuse for clock comparison skew");
        Healthy();
        for (var i = 0; i < 3; i++) OVRPlugin.Times[i] -= .09;
        OVRPlugin.BodyTime -= .09;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "all source samples within100 ms remain accepted");

        Healthy();
        HeadTrackingMonitor.RefreshNow();
        typeof(HeadTrackingMonitor).GetField("controllerSampleTicks", PrivateStatic)!.SetValue(null,
            Stopwatch.GetTimestamp() - Stopwatch.Frequency / 5);
        Expect(HeadTrackingMonitor.StartRefusal != null, "cached snapshot itself ages while the main thread is stalled");
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "fresh complete refresh recovers without waiting for Update");

        Healthy();
        OVRPlugin.AfterBodyRead = () => OVRPlugin.Now += .2;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal != null, "time spent sampling other SDK sources ages the earlier head and controller reads");

        Healthy();
        HeadTrackingMonitor.RefreshNow();
        OVRPlugin.Now += .02;
        for (var i = 0; i < 3; i++) OVRPlugin.Times[i] = OVRPlugin.Now;
        OVRPlugin.BodyTime = OVRPlugin.Now;
        HeadTrackingMonitor.RefreshNow();
        Expect(HeadTrackingMonitor.StartRefusal == null, "no movement or changed coordinates are required for tracked poses");

        var reads = OVRPlugin.Reads;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { _ = HeadTrackingMonitor.StartRefusal; _ = HeadTrackingMonitor.StatusJson(""); }
            catch (Exception ex) { error = ex; }
        });
        thread.Start(); thread.Join();
        Expect(error == null && OVRPlugin.Reads == reads, "HTTP/status reads do not invoke the SDK on a worker thread");

        Healthy();
        var monitor = new HeadTrackingMonitor();
        var update = typeof(HeadTrackingMonitor).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)!;
        update.Invoke(monitor, null);
        OVRPlugin.Position[2] = false;
        update.Invoke(monitor, null);
        Expect(HeadTrackingMonitor.StartRefusal?.Contains("right controller") == true, "normal Update publishes the same complete readiness decision");
        Expect(OVRPlugin.Times[0] == 100 && OVRPlugin.Times[1] == 100 && OVRPlugin.Times[2] == 100 && OVRPlugin.BodyTime == 100,
            "admission leaves all input sample timestamps unchanged");
        BodyCadence();
        Console.WriteLine($"{checks - failures}/{checks} admission checks passed");
        return failures == 0 ? 0 : 1;
    }
}

namespace UnityEngine
{
    [AttributeUsage(AttributeTargets.Class)] public sealed class DefaultExecutionOrder : Attribute { public DefaultExecutionOrder(int value) {} }
    public enum RuntimeInitializeLoadType { SubsystemRegistration, AfterSceneLoad }
    [AttributeUsage(AttributeTargets.Method)] public sealed class RuntimeInitializeOnLoadMethod : Attribute { public RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType value) {} }
    public class MonoBehaviour { protected static void DontDestroyOnLoad(object value) {} }
    public class GameObject { public GameObject(string name) {} public T AddComponent<T>() where T : new() => new T(); }
    public static class Time { public static int frameCount; }
    public static class Mathf { public static float Sqrt(float value) => (float)Math.Sqrt(value); }
    public static class Debug
    {
        public static readonly System.Collections.Generic.List<string> Warnings = new();
        public static void LogWarning(string text) => Warnings.Add(text);
    }
}
namespace RealityLog.Common { public static class Constants { public const string LOG_TAG = "test"; } }

public static class OVRManager
{
    public static bool isHmdPresent = true, hasVrFocus = true, hasInputFocus = true;
#pragma warning disable CS0067
    public static event Action? HMDLost, HMDAcquired, TrackingLost, TrackingAcquired, VrFocusLost, VrFocusAcquired, InputFocusLost, InputFocusAcquired;
#pragma warning restore CS0067
}
public static class OVRInput
{
    public enum Controller { LTouch, RTouch }
    public static bool LeftConnected = true, RightConnected = true;
    public static bool IsControllerConnected(Controller controller) => controller == Controller.LTouch ? LeftConnected : RightConnected;
}
public static class OVRPlugin
{
    public enum Node { Head, ControllerLeft, ControllerRight }
    public enum Step { Render }
    public enum BodyJointSet { FullBody }
    [Flags] public enum SpaceLocationFlags { PositionValid = 1, OrientationValid = 2 }
    public struct Vector3f { public float x, y, z; }
    public struct Quatf { public float x, y, z, w; }
    public struct Posef { public Vector3f Position; public Quatf Orientation; }
    public struct PoseStatef { public double Time; public Posef Pose; }
    public struct BodyJointLocation { public SpaceLocationFlags LocationFlags; public Posef Pose; }
    public enum BodyTrackingCalibrationState { Valid = 1, Calibrating = 2, Invalid = 3 }
    public struct BodyState { public BodyJointLocation[] JointLocations; public double Time; public float Confidence; public BodyTrackingCalibrationState CalibrationStatus; }
    public static double Now, BodyTime;
    public static double[] Times = new double[3];
    public static bool[] Position = new bool[3], Orientation = new bool[3];
    public static bool BodyActive, BodyHasJoints;
    public static BodyTrackingCalibrationState Calibration = BodyTrackingCalibrationState.Valid;
    public static Action? AfterBodyRead;
    public static readonly System.Collections.Generic.Dictionary<int, BodyJointLocation> Joints = new();
    public static int Reads;
    public static void Reset()
    {
        Now = BodyTime = 100;
        for (int i = 0; i < 3; i++) { Times[i] = 100; Position[i] = Orientation[i] = true; }
        BodyActive = BodyHasJoints = true;
        Calibration = BodyTrackingCalibrationState.Valid;
        AfterBodyRead = null;
        Joints.Clear();
        Reads = 0;
    }
    public static PoseStatef GetNodePoseStateImmediate(Node node)
    {
        Reads++;
        return new PoseStatef { Time = Times[(int)node], Pose = new Posef { Orientation = new Quatf { w = 1 } } };
    }
    public static bool GetNodePositionTracked(Node node) { Reads++; return Position[(int)node]; }
    public static bool GetNodeOrientationTracked(Node node) { Reads++; return Orientation[(int)node]; }
    public static double GetTimeInSeconds() { Reads++; return Now; }
    public static bool GetBodyState4(Step step, BodyJointSet joints, ref BodyState body)
    {
        Reads++;
        if (!BodyActive) return false;
        body.Time = BodyTime;
        body.Confidence = 1;
        body.CalibrationStatus = Calibration;
        body.JointLocations = new BodyJointLocation[BodyHasJoints ? 84 : 0];
        if (BodyHasJoints) foreach (var joint in Joints) body.JointLocations[joint.Key] = joint.Value;
        AfterBodyRead?.Invoke();
        return true;
    }
}

namespace RealityLog.OVR
{
    // The monitor's one controller read; the slots themselves need the runtime.
    public static class ControllerSlots
    {
        public static OVRPlugin.PoseStatef Current(OVRPlugin.Node node) => OVRPlugin.GetNodePoseStateImmediate(node);
    }
}
