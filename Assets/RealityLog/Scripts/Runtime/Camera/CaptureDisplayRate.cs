# nullable enable

using UnityEngine;
using RealityLog.Common;

namespace RealityLog.Camera
{
    /// <summary>
    /// The display rate the capture runs at, <see cref="CaptureHz"/> (72 Hz, the owner's choice,
    /// 2026-12-02), and every change of it during a take, said.
    ///
    /// What hurts the head cameras is a change, not the rate: with display sync on, a change makes the
    /// tracking service re-apply the colour cameras' mux mode (display-synced, mux 2). On the bench
    /// Quest 3S (2026-12-02, this pipeline under floor-like CPU load) 6 of 18 changes were followed
    /// within 1-2 s by one eye delivering nothing for 1.00-1.03 s, the 1 s head-video stall, and L/R
    /// pairing fell to 79 % while switched (a 28/42/14/56 ms lattice; the 2026-10-19 "72 Hz gives
    /// 36 Hz, pairs 0.89-0.96" was that switched state). Pinned with <c>debug.oculus.refreshRate</c>
    /// every panel mode, 72 to 120 Hz, gave a clean 50 Hz lattice and 100 % pairing, and pinned 72 Hz
    /// under rig load plus CPU gave 0 stalls and 99.98 % pairing over 15 min.
    ///
    /// The lock is that property: only an adb shell may set it and a reboot clears it, so the floor
    /// PC's <c>headset-lan keep</c> sets it to the same value on every Quest between takes
    /// (<c>RATE_LOCK_HZ</c>; the two move together). This app can only request the rate
    /// (<c>OVRPlugin.systemDisplayFrequency</c>), which the shell overrides while its own panels are up
    /// and which without the lock leaves display sync free to switch the mux; with the lock held the
    /// rate reads <see cref="CaptureHz"/> at every check and this sets nothing. The idle request is a
    /// fallback only: never during a take, never endlessly (on 2026-11-22 Pod 3 was set 17,903 times in
    /// a day); a rate the system will not hold after <see cref="MaxRefusals"/> tries is said once and
    /// retried every <see cref="RefusedRetrySeconds"/>. The rate at a take's start is logged beside the
    /// session; during a take it is read every <see cref="RecordingCheckSeconds"/> and a change is logged
    /// with its time into the take, and a stall that follows one says so (<see cref="SinceChange"/>).
    /// <see cref="HeldHz"/> and <see cref="Refused"/> are for the status.
    /// </summary>
    public class CaptureDisplayRate : MonoBehaviour
    {
        public const float CaptureHz = (float)RealityLog.Rig.PodScreenBoard.CaptureHz;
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
        /// "; 2.8 s after the display changed 72 -> 90 Hz" when the rate changed within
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
            Debug.LogWarning($"[{Constants.LOG_TAG}] CaptureDisplayRate: display changed {from:F0} -> {to:F0} Hz {lastChangeAt - takeStartedAt:F1} s into the take; the head cameras re-time and one eye may stop for ~1 s (debug.oculus.refreshRate {CaptureHz:F0}, set by headset-lan keep, locks it)");
        }

        /// <summary>"display 72 Hz" or "display 90 Hz (72 Hz refused by the system)", for a recording's start log.</summary>
        public static string Describe() =>
            Refused ? $"display {HeldHz} Hz ({CaptureHz} Hz refused by the system)" : $"display {HeldHz} Hz";
    }
}
