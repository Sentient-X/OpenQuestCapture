# nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using RealityLog.Camera;
using RealityLog.Common;

namespace RealityLog.Rig
{
    /// <summary>
    /// The in-headset Pod setup: enroll this headset as a Factory pod. <b>Scan QR</b> reads the
    /// console's code ({"factory_url", "auth_url", "join_code"}) through the left passthrough
    /// camera and enrolls at once (the wearer cannot see a button); the Quest system keyboard
    /// fills <b>Factory URL</b>, <b>Auth URL</b> (prefilled with production) and <b>Join code</b>
    /// as a fallback, then <b>Enroll</b>. sx_rig_enroll_site answers with its steps (join,
    /// commission, rig, builds); each is told on the status line and with a sound: succeeded
    /// blips, unavailable a falling tone (it completes later), failed the buzz; enrolled ends
    /// with the chime: from then on the headset records, and declares what it records. The
    /// headset serial stays pod_config.json's.
    /// Shown by the recordings menu (RecordingListUI).
    /// </summary>
    public class PodSetupController : MonoBehaviour
    {
        private const float ScanTimeoutSeconds = 60f;
        private const float StepCueSpacingSeconds = 0.7f;

        public static PodSetupController? Instance { get; private set; }

        public string FactoryUrl { get; private set; } = PodSetupJson.DefaultFactoryUrl;
        public string AuthUrl { get; private set; } = PodSetupJson.DefaultAuthUrl;
        public string JoinCode { get; private set; } = "";
        /// <summary>
        /// What the panel says: a step's message while it runs and for a minute after, then
        /// the current state (enrolled or not). Nobody signs in on the headset: the paired
        /// phone's person is the collector.
        /// </summary>
        public string Status
        {
            get => PodStatusBoard.SetupStatus(status, Time.unscaledTime - statusSetAt, Busy,
                RigCoordinator.Instance is { Enrolled: true });
            private set
            {
                status = value;
                statusSetAt = Time.unscaledTime;
            }
        }
        /// <summary>A step's message while it runs and for a minute after; null once only the steady state is left.</summary>
        public string? StepMessage => PodStatusBoard.SetupMessage(status, Time.unscaledTime - statusSetAt, Busy);
        private string? status;
        private float statusSetAt;
        public bool Busy => scanning || enrolling;
        public bool Scanning => scanning;

        private bool scanning;
        private bool enrolling;
        private float scanStarted;
        private VideoRecorderSurfaceProvider? scanCamera;
        private TouchScreenKeyboard? keyboard;
        private Action<string>? keyboardDone;
        private readonly ConcurrentQueue<Action> mainThread = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (Instance is not null || RigCoordinator.DevOffline) return;
            var go = new GameObject(nameof(PodSetupController));
            Instance = go.AddComponent<PodSetupController>();
            DontDestroyOnLoad(go);
        }

        /// <summary>Starts scanning for the console's QR code (not while recording).</summary>
        public void StartScan()
        {
            if (Busy) return;
            if (FindFirstObjectByType<RecordingManager>() is { IsRecording: true })
            {
                Fail("Stop the recording before setting up the pod.");
                return;
            }
            if (PhoneCompanion.Instance is { Scanning: true })
            {
                Fail("Finish pairing the phone first.");
                return;
            }
            scanCamera = PassthroughQrCamera();
            if (scanCamera == null || !scanCamera.StartQrScan())
            {
                Fail("The passthrough camera is not available for scanning.");
                return;
            }
            scanning = true;
            scanStarted = Time.unscaledTime;
            Status = "Scanning: hold the console's QR code in front of the headset.";
        }

        public void CancelScan()
        {
            if (!scanning) return;
            if (scanCamera != null) scanCamera.StopQrScan();
            scanning = false;
            Status = "Scan cancelled.";
        }

        public void EditFactoryUrl() => OpenKeyboard(FactoryUrl, false, text =>
        {
            var (url, error) = PodSetupJson.NormalizeUrl(text, "Factory URL");
            if (error != null) Fail(error);
            else { FactoryUrl = url!; Status = $"Factory URL: {FactoryUrl}"; }
        });

        public void EditAuthUrl() => OpenKeyboard(AuthUrl, false, text =>
        {
            var (url, error) = PodSetupJson.NormalizeUrl(text, "Auth URL");
            if (error != null) Fail(error);
            else { AuthUrl = url!; Status = $"Auth URL: {AuthUrl}"; }
        });

        public void EditJoinCode() => OpenKeyboard(JoinCode, true, text =>
        {
            if (PodSetupJson.CheckJoinCode(text) is string error) Fail(error);
            else { JoinCode = text.Trim(); Status = "Join code entered."; }
        });

        /// <summary>Enrolls with the URLs and join code entered (or scanned).</summary>
        public void Enroll()
        {
            if (Busy) return;
            var (factory, factoryError) = PodSetupJson.NormalizeUrl(FactoryUrl, "Factory URL");
            if (factoryError != null) { Fail(factoryError); return; }
            var (auth, authError) = PodSetupJson.NormalizeUrl(AuthUrl, "Auth URL");
            if (authError != null) { Fail(authError); return; }
            if (PodSetupJson.CheckJoinCode(JoinCode) is string codeError) { Fail(codeError); return; }
            var rig = RigCoordinator.Instance;
            if (rig is null) { Fail("The rig coordinator is not running."); return; }
            if (FindFirstObjectByType<RecordingManager>() is { IsRecording: true })
            {
                Fail("Stop the recording before setting up the pod.");
                return;
            }
            // The rig opens on its own lane (sx_rig_open waits on the rig lock); never on this thread.
            var prepare = rig.BeginEnrollmentAsync();
            enrolling = true;
            Status = "Opening the rig...";
            var code = JoinCode;
            Task.Run(() =>
            {
                RigRefusal? refusal;
                try { refusal = prepare.GetAwaiter().GetResult(); }
                catch (Exception ex) { refusal = new RigRefusal("rig_open_failed", ex.Message); }
                if (refusal != null)
                {
                    mainThread.Enqueue(() =>
                    {
                        enrolling = false;
                        Fail($"Cannot enroll: {refusal.Message}");
                    });
                    return;
                }
                mainThread.Enqueue(() => Status = $"Enrolling at {factory}...");
                try
                {
                    var answer = rig.Enroll(factory!, auth!, code);
                    var steps = PodSetupJson.Steps(answer);
                    mainThread.Enqueue(() =>
                    {
                        rig.FinishEnrollment(true);
                        enrolling = false;
                        JoinCode = "";
                        Status = "Enrolled (" + RigStatusJson.EnrollmentSummary(answer) + "): " + PodSetupJson.Describe(steps) + ".";
                        StartCoroutine(PlaySteps(steps, enrolled: true));
                    });
                }
                catch (SxRigException ex)
                {
                    var steps = PodSetupJson.Steps(ex.ErrorJson);
                    mainThread.Enqueue(() =>
                    {
                        enrolling = false;
                        var detail = steps.Count > 0 ? PodSetupJson.Describe(steps) : RigStatusJson.ErrorDetail(ex.ErrorJson, ex.Message);
                        Status = "Enrollment failed: " + detail;
                        Debug.LogWarning($"[{Constants.LOG_TAG}] PodSetup: {Status}");
                        if (steps.Count > 0) StartCoroutine(PlaySteps(steps, enrolled: false));
                        else rig.QueueCue(RigCues.Cue.Refused, "enrollment failed");
                    });
                }
            });
        }

        /// <summary>One sound per step, spaced so each is heard, then the chime when enrolled.</summary>
        private IEnumerator PlaySteps(List<EnrollmentStep> steps, bool enrolled)
        {
            var rig = RigCoordinator.Instance;
            if (rig is null) yield break;
            foreach (var step in steps)
            {
                RigCues.Cue? cue = step.State switch
                {
                    "succeeded" => RigCues.Cue.Sealed,
                    "unavailable" => RigCues.Cue.Stop,
                    "failed" => RigCues.Cue.Refused,
                    _ => null, // skipped: already done
                };
                if (cue is RigCues.Cue play)
                {
                    rig.Cue(play, $"enrollment step {step.State}");
                    yield return new WaitForSecondsRealtime(StepCueSpacingSeconds);
                }
            }
            if (enrolled) rig.Cue(RigCues.Cue.Chime, "pod enrolled");
        }

        private void Update()
        {
            while (mainThread.TryDequeue(out var action)) action();

            if (scanning && scanCamera == null)
            {
                scanning = false;
                Fail("Camera disconnected. Try scanning again.");
            }
            if (scanning && scanCamera != null)
            {
                var (text, failure) = scanCamera.PollQrScan();
                if (failure != null)
                {
                    CancelScan();
                    Fail(failure + ". Try scanning again.");
                }
                else if (text != null)
                {
                    scanCamera.StopQrScan();
                    scanning = false;
                    var (factory, auth, code, error) = PodSetupJson.ParseQr(text);
                    if (CompanionCard.IsOffer(text))
                    {
                        Fail("That is a phone's pairing code: tap Pair phone to pair it.");
                    }
                    else if (error != null)
                    {
                        Fail(error);
                    }
                    else
                    {
                        FactoryUrl = factory!;
                        AuthUrl = auth!;
                        JoinCode = code!;
                        Status = $"Scanned the code for {FactoryUrl}.";
                        RigCoordinator.Instance?.QueueCue(RigCues.Cue.Sealed, "setup code scanned");
                        Enroll(); // the wearer cannot see a button: a scanned code enrolls at once
                    }
                }
                else if (Time.unscaledTime - scanStarted > ScanTimeoutSeconds)
                {
                    scanCamera.StopQrScan();
                    scanning = false;
                    Fail("No QR code found in 60 s.");
                }
            }

            if (keyboard != null && keyboard.status != TouchScreenKeyboard.Status.Visible)
            {
                var done = keyboard.status == TouchScreenKeyboard.Status.Done;
                var text = keyboard.text ?? "";
                var apply = keyboardDone;
                keyboard = null;
                keyboardDone = null;
                if (done) apply?.Invoke(text);
            }
        }

        private void OpenKeyboard(string current, bool secure, Action<string> done)
        {
            if (Busy) return;
            keyboardDone = done;
            keyboard = TouchScreenKeyboard.Open(current, TouchScreenKeyboardType.URL, false, false, secure);
        }

        private string Fail(string message)
        {
            Status = message;
            Debug.LogWarning($"[{Constants.LOG_TAG}] PodSetup: {message}");
            RigCoordinator.Instance?.QueueCue(RigCues.Cue.Refused, "pod setup: " + message);
            return message;
        }

        /// <summary>
        /// The passthrough camera a QR scan reads (the left eye's recorder, else any): the scan
        /// uses the session the recorder keeps open and never opens one of its own.
        /// </summary>
        internal static VideoRecorderSurfaceProvider? PassthroughQrCamera()
        {
            VideoRecorderSurfaceProvider? first = null;
            foreach (var provider in FindObjectsByType<VideoRecorderSurfaceProvider>(FindObjectsSortMode.None))
            {
                first ??= provider;
                if (provider.OutputVideoFileName.StartsWith("left", StringComparison.Ordinal)) return provider;
            }
            return first;
        }
    }
}
