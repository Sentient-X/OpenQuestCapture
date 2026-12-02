# nullable enable

using UnityEngine;
using RealityLog.Common;

namespace RealityLog.Camera
{
    /// <summary>
    /// Holds the headset display at 90 Hz while the app runs. The Quest 3S passthrough cameras
    /// time their frames to the display: at 72 Hz the [60,60] source range delivers a 36 Hz
    /// lattice, whose frames fill a 30 Hz grid unevenly and leave the two cameras' frames
    /// unpaired (stereo_pair_fraction 0.89-0.96, refused by the seal), while at 90 Hz it
    /// delivers the 50 Hz lattice the 30 Hz selection was built on (pairs 0.9985, 0 gaps;
    /// measured on the bench 3S, 2026-10-19). Re-asserted every few seconds while idle, since the
    /// system may change the rate when the headset sleeps or another app has focus.
    ///
    /// Never while a recording runs, and never endlessly: a display mode set re-times the cameras,
    /// and on 2026-11-22 Pod 3 read 72 Hz on every check and set 90 Hz every 5 s all day, 17,903
    /// times, inside every one of its 96 takes (its takes still paired, so the cameras ran the 50 Hz
    /// lattice regardless); it was refused for head-video gaps at 4.66 per recorded hour, two to eight
    /// times the other pods. A rate the system will not hold after <see cref="MaxRefusals"/> tries is
    /// said once and retried only every <see cref="RefusedRetrySeconds"/>; a recording in progress
    /// is never touched, and the rate read at its start is logged beside the session, so a take that
    /// ran at 72 Hz says so. <see cref="HeldHz"/> and <see cref="Refused"/> are for the status.
    ///
    /// This is a request, not a lock: the system shell overrides it while its own panels are up
    /// (Rig 16 sat at 72 Hz on 2026-12-02 with this asking every minute). What hurts is the change:
    /// with display sync on, a change of rate makes the tracking service re-apply the colour cameras'
    /// mux mode (display-synced, mux 2), and the 36 Hz lattice above is that switched state. On the
    /// bench Quest 3S (2026-12-02, this pipeline under floor-like CPU load) 6 of 18 changes were
    /// followed within 1-2 s by one eye delivering nothing for 1.00-1.03 s, the 1 s head-video stall,
    /// and pairing fell to 79 % while switched. With <c>debug.oculus.refreshRate</c> pinned there was
    /// no mux change and every panel mode, 72 to 120 Hz, gave the same clean 50 Hz lattice. Only an adb
    /// shell may set that property and a reboot clears it, so the floor PC's <c>headset-lan keep</c>
    /// sets it on every Quest between takes (90 Hz, its one constant, until 72 is validated under
    /// load; then <see cref="CaptureHz"/> follows it). With it held the rate reads
    /// <see cref="CaptureHz"/> at every check and this sets nothing; the idle request stays as the
    /// fallback for a headset the floor PC does not reach. During a take the rate is read every
    /// <see cref="RecordingCheckSeconds"/> and a change is logged with its time into the take, so a
    /// stall that follows one says so (<see cref="SinceChange"/>).
    /// </summary>
    public class CaptureDisplayRate : MonoBehaviour
    {
        public const float CaptureHz = 90f;
        private const float CheckSeconds = 5f;
        /// <summary>How often the rate is read while a take records (a property read, no set).</summary>
        public const float RecordingCheckSeconds = 0.5f;
        /// <summary>A head-video stall this soon after a change of rate is said to follow it.</summary>
        public const float ChangeWindowSeconds = 6f;
        /// <summary>Consecutive sets the system did not hold before the app stops hammering it.</summary>
        public const int MaxRefusals = 3;
        /// <summary>Once refused, a set is tried again this often while idle.</summary>
        public const float RefusedRetrySeconds = 60f;

        private float lastCheck = float.NegativeInfinity;
        private bool reportedUnavailable;
        private int refusals;
        private bool reportedRefused;
        private RecordingManager? recordingManager;

        /// <summary>The display rate at the last check, Hz; 0 before the first.</summary>
        public static float HeldHz { get; private set; }

        /// <summary>True once the system refused to hold <see cref="CaptureHz"/> <see cref="MaxRefusals"/> times in a row.</summary>
        public static bool Refused { get; private set; }

        // The last change of rate this saw (realtimeSinceStartup), and from what to what.
        private static float lastChangeAt = float.NegativeInfinity;
        private static float lastChangeFrom;
        private static float lastChangeTo;
        // When the current take started (realtimeSinceStartup); NaN between takes.
        private float takeStartedAt = float.NaN;

        /// <summary>
        /// "; 2.8 s after the display changed 90 -> 72 Hz" when the rate changed within
        /// <see cref="ChangeWindowSeconds"/>, else "": appended to a head-video stall's log line.
        /// </summary>
        public static string SinceChange()
        {
            var ago = Time.realtimeSinceStartup - lastChangeAt;
            return ago <= ChangeWindowSeconds
                ? $"; {ago:F1} s after the display changed {lastChangeFrom:F0} -> {lastChangeTo:F0} Hz"
                : "";
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var go = new GameObject(nameof(CaptureDisplayRate));
            go.AddComponent<CaptureDisplayRate>();
            DontDestroyOnLoad(go);
        }

        private void Update()
        {
            recordingManager ??= FindFirstObjectByType<RecordingManager>();
            var recording = recordingManager != null && recordingManager.IsRecording;
            if (recording != !float.IsNaN(takeStartedAt))
            {
                takeStartedAt = recording ? Time.realtimeSinceStartup : float.NaN;
            }
            if (Time.unscaledTime - lastCheck < (recording ? RecordingCheckSeconds : CheckSeconds)) return;
            lastCheck = Time.unscaledTime;
            var current = OVRPlugin.systemDisplayFrequency;
            if (HeldHz > 0f && current > 0f && !Mathf.Approximately(current, HeldHz))
            {
                Changed(HeldHz, current);
            }
            HeldHz = current;
            if (Mathf.Approximately(current, CaptureHz))
            {
                if (refusals > 0 && reportedRefused)
                {
                    Debug.Log($"[{Constants.LOG_TAG}] CaptureDisplayRate: the system holds {CaptureHz} Hz again");
                }
                refusals = 0;
                reportedRefused = false;
                Refused = false;
                return;
            }
            if (recording)
            {
                // A mode set mid-take re-times both cameras; the rate the take started at is logged
                // by Describe() at its start, and the seal judges its pairing.
                return;
            }
            var available = OVRPlugin.systemDisplayFrequenciesAvailable;
            if (available == null || System.Array.FindIndex(available, hz => Mathf.Approximately(hz, CaptureHz)) < 0)
            {
                if (!reportedUnavailable)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] CaptureDisplayRate: {CaptureHz} Hz is not offered; the head cameras' frames may not pair");
                    reportedUnavailable = true;
                }
                return;
            }
            if (refusals >= MaxRefusals)
            {
                Refused = true;
                if (!reportedRefused)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] CaptureDisplayRate: the system did not hold {CaptureHz} Hz after {refusals} sets (reads {current} Hz); retrying every {RefusedRetrySeconds:F0} s while idle");
                    reportedRefused = true;
                }
                if (Time.unscaledTime - lastSet < RefusedRetrySeconds) return;
            }
            Debug.Log($"[{Constants.LOG_TAG}] CaptureDisplayRate: display {current} Hz -> {CaptureHz} Hz");
            OVRPlugin.systemDisplayFrequency = CaptureHz;
            lastSet = Time.unscaledTime;
            refusals++;
        }

        private float lastSet = float.NegativeInfinity;

        private void Changed(float from, float to)
        {
            lastChangeAt = Time.realtimeSinceStartup;
            lastChangeFrom = from;
            lastChangeTo = to;
            if (float.IsNaN(takeStartedAt))
            {
                Debug.Log($"[{Constants.LOG_TAG}] CaptureDisplayRate: display changed {from:F0} -> {to:F0} Hz (no take recording)");
                return;
            }
            // Not this app: it never sets the rate during a take. The shell (its panels, a system
            // dialog) or a sleep/wake did; the head cameras re-time and one eye may deliver nothing for ~1 s.
            Debug.LogWarning($"[{Constants.LOG_TAG}] CaptureDisplayRate: display changed {from:F0} -> {to:F0} Hz {lastChangeAt - takeStartedAt:F1} s into the take; the head cameras re-time and one eye may stop for ~1 s (debug.oculus.refreshRate {CaptureHz:F0} locks it, headset-lan keep)");
        }

        /// <summary>"display 90 Hz" or "display 72 Hz (90 Hz refused by the system)", for a recording's start log.</summary>
        public static string Describe() =>
            Refused ? $"display {HeldHz} Hz ({CaptureHz} Hz refused by the system)" : $"display {HeldHz} Hz";
    }
}
