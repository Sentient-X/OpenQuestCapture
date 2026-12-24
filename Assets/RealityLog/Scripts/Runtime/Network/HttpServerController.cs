# nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using RealityLog.Common;
using RealityLog.FileOperations;
using RealityLog.Rig;
using RealityLog.UI;

namespace RealityLog.Network
{
    /// <summary>
    /// MonoBehaviour that starts the embedded HTTP server and routes requests
    /// to RecordingManager, RecordingListManager, and RecordingOperations.
    /// Implements the Quest HTTP API contract for FieldData Pro phone control.
    /// Auto-bootstraps at runtime — no need to manually add to the scene.
    /// </summary>
    public class HttpServerController : MonoBehaviour
    {
        [Header("Server Settings")]
        [SerializeField] private int port = 8080;

        [Header("Dependencies")]
        [SerializeField] private RecordingManager? recordingManager;
        [SerializeField] private RecordingListManager? recordingListManager;
        [SerializeField] private RecordingOperations? recordingOperations;



        [Header("Storage")]
        [Tooltip("Minimum free bytes required to start recording (500 MB)")]
        [SerializeField] private long minFreeStorageBytes = 524_288_000;

        private EmbeddedHttpServer? server;
        private float appStartTime;
        private long appStartUnixMs; // For background-thread-safe uptime calc
        private string cachedDataPath = ""; // Cache for background thread access

        // State tracked across start/stop for response metadata
        private string? currentRecordingFile;
        private string? currentRecordingStartedAt;
        private long currentRecordingStartMs;

        // Sidecar metadata for recordings (sessionId, employeeId, etc.)
        private readonly Dictionary<string, string> recordingMetadata = new();

        private static readonly Regex RecordingDirPattern = new(@"^\d{8}_\d{6}$", RegexOptions.Compiled);

        // Cached status values (refreshed every Update, read lock-free by HTTP thread)
        private volatile int cachedBattery = 100;
        private long cachedStorageFree = long.MaxValue;
        private long cachedStorageTotal = 0;
        private volatile bool cachedIsRecording = false;
        private float cachedDuration = 0f;
        private string cachedAppVersion = "";
        private float lastStorageRefresh = 0f;
        private float lastHeartbeat = 0f;

        // Keep-awake: wake lock handle to prevent Quest from sleeping when headset is removed
#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject? wakeLock;
#endif

        private void Awake()
        {
            Instance = this;
            // The Pod card's and the phone's Start and Stop run the menu button's path.
            PodControls.StartOrStop = StartOrStop;
            PodControls.StartOrStopInProgress = () => StartOrStopInProgress;
            appStartTime = Time.realtimeSinceStartup;
            cachedAppVersion = Application.version;

            // Auto-discover dependencies if not assigned
            recordingManager ??= FindFirstObjectByType<RecordingManager>();
            recordingListManager ??= FindFirstObjectByType<RecordingListManager>();
            recordingOperations ??= FindFirstObjectByType<RecordingOperations>();

            if (recordingManager == null)
                Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: RecordingManager not found!");
            else
            {
                recordingManager.CameraFailed += OnCameraFailed;
                recordingManager.HeadVideoGapped += OnHeadVideoGap;
            }
        }

        private void Start()
        {
            // No foreground service: the manifest's RecordingForegroundService was never in any
            // QuestCameraLib build (ClassNotFoundException at every launch through build 75,
            // sx#4210), so none ever ran; the app keeps itself awake (KeepAwakeBootstrap).

            cachedDataPath = Application.persistentDataPath; // Cache on main thread
            appStartUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            server = new EmbeddedHttpServer(port, loopbackOnly: RigCoordinator.DevOffline);
            RegisterRoutes();
            server.Start();

            // Auto-apply keep-awake so Quest never sleeps when headset is removed
            ApplyKeepAwakeSettings();
            Debug.Log($"[{Constants.LOG_TAG}] KeepAwake: Auto-applied on startup");
        }

        private void Update()
        {
            using var trace = RigTrace.Enter("OQC.Http.Update");
            server?.ProcessMainThreadQueue();

            // A rig episode that fails while recording stops the recording (once subscribed).
            if (!rigFailureSubscribed && RigCoordinator.Instance is { } rigForEvents)
            {
                rigForEvents.EpisodeFailed += OnRigEpisodeFailed;
                rigFailureSubscribed = true;
            }

            // The left controller's menu button (☰, three lines; in OpenXR the app's menu button,
            // never the system one, which is the right Oculus button) toggles recording. Every
            // press logs; one dropped for lost input focus buzzes (MenuButtons). While focus is
            // lost the runtime delivers no presses at all, so the loss and return are logged too.
            var inputFocus = OVRManager.hasInputFocus;
            if (inputFocus != hadInputFocus)
            {
                hadInputFocus = inputFocus;
                if (!inputFocus) { inputFocusLostAt = Time.realtimeSinceStartup; inputFocusLossCued = false; }
                Debug.Log(inputFocus
                    ? $"[{Constants.LOG_TAG}] input focus back after {Time.realtimeSinceStartup - inputFocusLostAt:F1} s; button presses in that time never reached the app"
                    : $"[{Constants.LOG_TAG}] input focus lost: menu, Y and controller presses do not reach the app until it returns");
            }
            // pod5 2026-11-16 (build 75): "Y does not open the menu". No Y press reached the app:
            // the system Navigator (vrshell, NavigatorInvoked 13:58:36: the Meta button or the
            // palm pinch of a hand whose controller sits on the rig) held input focus 8 times in
            // 3 min, once for 97 s, and OpenXR delivers no presses then. The wearer never sees the
            // display, so a loss that lasts says so aloud, once.
            if (!inputFocus && !inputFocusLossCued
                && Time.realtimeSinceStartup - inputFocusLostAt > InputFocusLossCueSeconds)
            {
                inputFocusLossCued = true;
                RigCues.Play(RigCues.Cue.Refused, "the system menu holds the controllers; Y and the menu button do nothing until it closes", gameObject);
            }
            if (OVRInput.GetDown(OVRInput.Button.Start, OVRInput.Controller.LTouch))
            {
                OnMenuButton(inputFocus);
            }

            // Refresh cached values on main thread (safe for JNI)
            cachedIsRecording = recordingManager != null && recordingManager.IsRecording;
            cachedDuration = recordingManager != null ? recordingManager.RecordingDuration : 0f;
            cachedBattery = GetBatteryPercent();

            // Refresh storage every 30 seconds (expensive JNI call), and on the first frame:
            // until then status reported storage as unknown (total 0), which made the pod's
            // storage check fail for the first 30 s after every app (re)launch.
            if (lastStorageRefresh <= 0f || Time.realtimeSinceStartup - lastStorageRefresh > 30f)
            {
                using var storageTrace = RigTrace.Enter("OQC.Http.Storage");
                cachedStorageFree = GetStorageFreeBytes();
                cachedStorageTotal = GetStorageTotalBytes();
                cachedAppVersion = Application.version;
                lastStorageRefresh = Time.realtimeSinceStartup;
            }

            // Heartbeat log every 60 seconds — confirms server is alive and shows IP info
            if (Time.realtimeSinceStartup - lastHeartbeat > 60f)
            {
                lastHeartbeat = Time.realtimeSinceStartup;
                // The address lookup is a resolver call that can wait seconds with no DNS; on the
                // main thread it held the frame, and a frame held past 500 ms is a body-tracking
                // gap that fails the take. It runs on the pool, with what this frame read.
                var heartbeatPort = port;
                var battery = cachedBattery;
                var recording = cachedIsRecording;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        var ips = new List<string>();
                        var hostName = System.Net.Dns.GetHostName();
                        foreach (var addr in System.Net.Dns.GetHostAddresses(hostName))
                        {
                            if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                ips.Add(addr.ToString());
                        }
                        Debug.Log($"[{Constants.LOG_TAG}] HEARTBEAT: Server alive on port {heartbeatPort} | IPs: {string.Join(", ", ips)} | Battery: {battery}% | Recording: {recording}");
                    }
                    catch (Exception ex)
                    {
                        Debug.Log($"[{Constants.LOG_TAG}] HEARTBEAT: Server alive on port {heartbeatPort} | IP lookup failed: {ex.Message}");
                    }
                });
            }
        }

        private void OnDestroy()
        {
            if (recordingManager != null)
            {
                recordingManager.CameraFailed -= OnCameraFailed;
                recordingManager.HeadVideoGapped -= OnHeadVideoGap;
            }
            if (ReferenceEquals(Instance, this))
            {
                Instance = null;
                PodControls.StartOrStop = null;
                PodControls.StartOrStopInProgress = null;
            }
            server?.Stop();

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                if (wakeLock != null)
                {
                    wakeLock.Call("release");
                    wakeLock.Dispose();
                    wakeLock = null;
                    Debug.Log($"[{Constants.LOG_TAG}] KeepAwake: Wake lock released");
                }
            }
            catch { }
#endif
        }

        private void OnApplicationPause(bool paused)
        {
            // Keep server alive through pause/resume — it's low-overhead when idle.
            // HeadTrackingMonitor tracks the pause itself (app.paused in /api/status).
        }

        // ── A rig episode failing mid-recording ──

        private bool rigFailureSubscribed;

        /// <summary>
        /// Main thread, once per failed rig episode (the refused cue has played): records the
        /// failure beside the session as rig_refusal.json (GET /api/recordings shows it as
        /// rigRefusal, the in-headset list as "refused: ...") and stops the recording through
        /// the same path as POST /api/stop-recording, which writes the rig's stop receipt
        /// (outcome failed, cause, failure_cause). The recording then reads idle, so the next
        /// menu-button press starts a new episode.
        /// </summary>
        private void OnRigEpisodeFailed(string session, JObject failure)
        {
            var refusal = new JObject
            {
                ["code"] = "rig_episode_failed",
                ["message"] = "the rig's episode failed while recording: " + RigStatusJson.FailureDetail(failure),
                ["detail"] = failure,
            };
            WriteSessionJson(session, "rig_refusal.json", refusal.ToString(Formatting.None));
            StopFailedRecording(session, "rig-failure");
        }

        /// <summary>
        /// Main thread, once per recording whose head camera failed while it recorded
        /// (RecordingManager's watch of QuestCameraLib's getCaptureError, sx#4210): the episode
        /// is stopped as failed with that cause. The operator hears the refused cue at once and
        /// the Pod card and phone show the head_camera_failed notice; the cause is kept beside the
        /// session as rig_refusal.json (code camera_failed) and as the eye's capture_error, which
        /// the seal refuses the episode on. The stop runs the normal path, so the rig's receipt
        /// and seal follow as for any stop.
        /// </summary>
        private void OnCameraFailed(string session, RealityLog.Camera.CaptureFailure failure)
        {
            var refusal = new JObject
            {
                ["code"] = "camera_failed",
                ["message"] = failure.Describe(),
                ["detail"] = new JObject { ["eye"] = failure.Eye, ["side"] = failure.Side, ["capture_error"] = failure.Error },
            };
            WriteSessionJson(session, "rig_refusal.json", refusal.ToString(Formatting.None));
            var notice = OperatorNotice.Of(RealityLog.Camera.CaptureFailure.NoticeCode, ("side", failure.Side), ("camera", "head"));
            PodStartLog.Shared.RecordFailure("camera_failed", failure.Describe(), notice, DateTime.Now);
            var reason = $"{failure.Side} head camera failed mid-episode";
            if (RigCoordinator.Instance is { } rig) rig.Cue(RigCues.Cue.Refused, reason);
            else RigCues.Play(RigCues.Cue.Refused, reason, gameObject);
            StopFailedRecording(session, "camera-failure");
        }

        /// <summary>
        /// Main thread, once per recording whose head camera stalled while it recorded
        /// (RecordingManager's watch of the recorder's live counters, OQC#44): the episode is stopped
        /// as failed now, with the seal's own notice (seal_video_gap: "the {side} head camera skipped
        /// frames"), instead of recording on for minutes to the same refusal at the seal (the 109
        /// refused takes of 2026-11-22 averaged 434 s). The cause is kept beside the session as
        /// rig_refusal.json (code head_video_gap) with the eye, the gap, when it began and whether the
        /// eye's camera thread or the camera itself took it. The stop runs the normal path, so the rig's
        /// receipt and seal follow as for any stop; the seal's refusal then names the same gap.
        /// </summary>
        private void OnHeadVideoGap(string session, RealityLog.Camera.HeadVideoGap gap)
        {
            var refusal = new JObject
            {
                ["code"] = "head_video_gap",
                ["message"] = gap.Describe(),
                ["detail"] = new JObject
                {
                    ["eye"] = gap.Eye,
                    ["side"] = gap.Side,
                    ["lost_frames"] = gap.LostFrames,
                    ["gap_ms"] = Math.Round(gap.GapMs, 1),
                    ["at_seconds"] = Math.Round(gap.AtSeconds, 1),
                    ["camera_thread_blocked"] = gap.CameraThreadBlocked,
                    ["camera_callback_max_ms"] = Math.Round(gap.FrameCallbackMaxMs, 1),
                },
            };
            WriteSessionJson(session, "rig_refusal.json", refusal.ToString(Formatting.None));
            var notice = OperatorNotice.Of(RealityLog.Camera.HeadVideoGap.NoticeCode, ("side", gap.Side), ("camera", "head"));
            PodStartLog.Shared.RecordFailure("head_video_gap", gap.Describe(), notice, DateTime.Now);
            var reason = $"{gap.Side} head camera skipped {gap.LostFrames} frames mid-episode";
            if (RigCoordinator.Instance is { } rig) rig.Cue(RigCues.Cue.Refused, reason);
            else RigCues.Play(RigCues.Cue.Refused, reason, gameObject);
            StopFailedRecording(session, "head-video-gap");
        }

        /// <summary>Stops <paramref name="session"/> through POST /api/stop-recording's path, off the main thread.</summary>
        private void StopFailedRecording(string session, string why)
        {
            if (recordingManager == null || !recordingManager.IsRecording
                || recordingManager.CurrentSessionDirectory != session)
            {
                return;
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var response = HandleStopRecording(new HttpRequest { Method = "POST", Path = "/api/stop-recording", Body = "{}" });
                    Debug.Log($"[{Constants.LOG_TAG}] {why} stop -> {response.StatusCode} {response.Body}");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[{Constants.LOG_TAG}] {why} stop failed: {ex}");
                }
            });
        }

        // ── Left menu button: start / stop recording ──

        // 1 while a menu-button start or stop runs; presses meanwhile are ignored (a start arms
        // the rig for ~3.5 s).
        private int menuBusy;

        /// <summary>The scene's controller, for the Pod card's and the phone's Start and Stop.</summary>
        public static HttpServerController? Instance { get; private set; }

        private bool hadInputFocus = true;
        private float inputFocusLostAt;
        private bool inputFocusLossCued;
        private const float InputFocusLossCueSeconds = 3f;

        private void OnMenuButton(bool inputFocus) => MenuButtons.Start(
            inputFocus, StartOrStopInProgress, recordingManager != null && recordingManager.State != RecordingState.Idle,
            recordingManager == null ? null : (start, done) => StartOrStop(start, done, new StartTiming("menu")),
            line => Debug.Log($"[{Constants.LOG_TAG}] {line}"),
            reason => RigCues.Play(RigCues.Cue.Refused, reason, gameObject));

        /// <summary>A start or stop runs now, so a press is ignored (any thread).</summary>
        public bool StartOrStopInProgress =>
            Volatile.Read(ref menuBusy) != 0 || recordingManager?.State == RecordingState.Stopping;

        /// <summary>
        /// Starts or stops a recording exactly as POST /api/start-recording (rig check, OQC
        /// session first, sx_rig_start_armed) or /api/stop-recording does, with an empty body:
        /// the rig seals the pod's collector (the paired phone's person), or none. Runs on a worker thread, since a start
        /// waits on the main thread and on the rig. The operator may not see the display:
        /// every outcome is a sound (start rises, stop falls, refused buzzes).
        /// The left menu button toggles (<paramref name="start"/> null); the Pod card and the
        /// phone ask for one (a start while recording, or a stop while idle, is refused).
        /// <paramref name="done"/> hears how it ended, on the worker thread. Returns why it
        /// did not begin, or null.
        /// </summary>
        public string? StartOrStop(bool? start, Action<bool, string>? done, StartTiming? timing = null)
        {
            if (server == null || recordingManager == null)
            {
                return "the recorder is not running";
            }
            var state = recordingManager.State;
            if (state == RecordingState.Stopping || Interlocked.CompareExchange(ref menuBusy, 1, 0) != 0)
            {
                Debug.Log($"[{Constants.LOG_TAG}] menu-button ignored: a start or stop is in progress");
                return "a start or stop is in progress";
            }
            var starting = state == RecordingState.Idle;
            if (start is bool wanted && wanted != starting)
            {
                Volatile.Write(ref menuBusy, 0);
                return wanted ? "an episode is already recording" : "no episode is recording";
            }
            if (starting) timing ??= new StartTiming("control");
            var rigExpected = RigCoordinator.Instance is { } r && r.IsExpected;
            // A start that would certainly be refused is not offered: the card and the phone
            // disable it, and the menu button buzzes with the same reason.
            // dev_offline has no Factory for the card to wait on: the rig's own check judges.
            if (starting && rigExpected && !RigCoordinator.DevOffline
                && PodScreenBoard.StartBlocker(RigCoordinator.StatusJsonOrDefault) is { } blocked)
            {
                Volatile.Write(ref menuBusy, 0);
                Debug.Log($"[{Constants.LOG_TAG}] menu-button start not offered: {blocked.Headline} ({blocked.Action})");
                if (done == null) RigCoordinator.Instance?.QueueCue(RigCues.Cue.Refused, "start not offered: " + blocked.Headline);
                return blocked.Headline + ": " + blocked.Action;
            }
            Debug.Log($"[{Constants.LOG_TAG}] menu-button {(starting ? "start" : "stop")}{(start == null ? "" : " (asked)")}");
            System.Threading.Tasks.Task.Run(() =>
            {
                var ok = false;
                var words = "";
                try
                {
                    var request = new HttpRequest
                    {
                        Method = "POST",
                        Path = starting ? "/api/start-recording" : "/api/stop-recording",
                        Body = "{}",
                    };
                    var response = starting ? RecordStart(HandleStartRecording(request, timing!)) : HandleStopRecording(request);
                    ok = response.StatusCode is >= 200 and < 300;
                    words = PodControlWords.HttpWords(response.StatusCode, response.Body, starting);
                    Debug.Log($"[{Constants.LOG_TAG}] menu-button {(starting ? "start" : "stop")} -> {response.StatusCode} {response.Body}");
                    // The rig path cues its own start, stop and refusals (rig_not_ready); every
                    // other outcome is cued here.
                    var cue = (ok, starting) switch
                    {
                        (true, true) when !rigExpected => RigCues.Cue.Start,
                        (true, false) when !rigExpected => RigCues.Cue.Stop,
                        (false, _) when !(response.Body ?? "").Contains("\"rig_not_ready\"") => RigCues.Cue.Refused,
                        _ => (RigCues.Cue?)null,
                    };
                    if (cue is RigCues.Cue play && RigCoordinator.Instance is { } rig)
                    {
                        rig.QueueCue(play, $"menu-button {(starting ? "start" : "stop")} -> {response.StatusCode}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[{Constants.LOG_TAG}] menu-button {(starting ? "start" : "stop")} failed: {ex}");
                    RigCoordinator.Instance?.QueueCue(RigCues.Cue.Refused, $"menu-button {(starting ? "start" : "stop")} failed");
                    words = ex.Message;
                }
                finally
                {
                    Volatile.Write(ref menuBusy, 0);
                }
                done?.Invoke(ok, words);
            });
            return null;
        }

        // ── Route registration ──

        private void RegisterRoutes()
        {
            if (server == null) return;

            // An enrolled headset requires the rig's bearer token on every request; one not
            // enrolled serves only what setting it up needs (RigApiGuard.OpenBeforeSetUp).
            server.Guard = request =>
            {
                var rig = RigCoordinator.Instance;
                // dev_offline listens on loopback only: whoever reaches it holds adb.
                if (rig is null || RigCoordinator.DevOffline) return null;
                request.Headers.TryGetValue("Authorization", out var authorization);
                return RigApiGuard.Authorized(authorization, rig.ApiToken, rig.Enrolled, request.Method, request.Path)
                    ? null
                    : TypedError(401, "unauthorized", "headset authorization is unavailable or the bearer token is missing or invalid");
            };
            server.Get("/api/status", HandleStatus);
            server.Post("/api/start-recording", request => RecordStart(HandleStartRecording(request, new StartTiming("http"))));
            server.Post("/api/stop-recording", HandleStopRecording);
            server.Get("/api/recordings", HandleListRecordings);
            server.WildcardGet("/api/recordings/", HandleStreamRecording);
            server.WildcardDelete("/api/recordings/", HandleDeleteRecording);
            server.Post("/api/mark-episode", HandleMarkEpisode);
            server.Post("/api/keep-awake", HandleKeepAwake);
            server.Get("/api/diagnostics", HandleDiagnostics);
            server.Post("/api/timesync/ping", HandleTimesyncPing);
            server.Post("/api/enroll", HandleEnroll);
            server.Post("/api/command", HandleCommand);
        }

        // ── GET /api/status ──

        private HttpResponse HandleStatus(HttpRequest request)
        {
            // Read cached values — no main thread dispatch needed, no blocking
            bool isRecording = cachedIsRecording;
            string? currentFile = isRecording ? currentRecordingFile : null;
            int durationMs = (int)(cachedDuration * 1000);
            long uptimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - appStartUnixMs;

            // `state` is read live (it turns "stopping" the moment a stop is accepted), while
            // `active` comes from the per-frame cache and keeps its meaning: true until
            // StopRecording() has closed the loggers. Never report idle while active is true.
            var manager = recordingManager;
            var liveState = manager is null ? RecordingState.Idle : manager.State;
            string recordingState = liveState switch
            {
                RecordingState.Recording => "recording",
                RecordingState.Stopping => "stopping",
                _ => "idle",
            };
            if (isRecording && liveState == RecordingState.Idle)
            {
                recordingState = "stopping";
            }

            long fileSizeBytes = 0;
            if (isRecording && currentFile != null)
            {
                var videoPath = FindVideoFile(currentFile);
                if (videoPath != null && File.Exists(videoPath))
                {
                    try { fileSizeBytes = new FileInfo(videoPath).Length; } catch { }
                }
            }

            var json = "{\n" +
                $"  \"device\": \"MetaQuest3\",\n" +
                $"  \"lastRigStart\": {StartTiming.Last},\n" +
                $"  \"batteryPercent\": {cachedBattery},\n" +
                $"  \"storageFreeBytes\": {cachedStorageFree},\n" +
                $"  \"storageTotalBytes\": {cachedStorageTotal},\n" +
                $"  \"recording\": {{\n" +
                $"    \"active\": {(isRecording ? "true" : "false")},\n" +
                $"    \"state\": \"{recordingState}\",\n" +
                $"    \"currentFile\": {(currentFile != null ? $"\"{EscapeJson(currentFile)}\"" : "null")},\n" +
                $"    \"durationMs\": {durationMs},\n" +
                $"    \"fileSizeBytes\": {fileSizeBytes}\n" +
                $"  }},\n" +
                $"  \"tracking\": {HeadTrackingMonitor.StatusJson("  ")},\n" +
                $"  \"app\": {HeadTrackingMonitor.AppJson("  ")},\n" +
                $"  \"selfRelaunch\": {FrozenHeadRecovery.StatusJson()},\n" +
                $"  \"controllers\": {HeadTrackingMonitor.ControllersJson("  ")},\n" +
                $"  \"rig\": {RigCoordinator.StatusJsonOrDefault},\n" +
                $"  \"devOffline\": {(RigCoordinator.DevOffline ? "true" : "false")},\n" +
                $"  \"apkVersion\": \"{EscapeJson(cachedAppVersion)}\",\n" +
                $"  \"uptimeMs\": {uptimeMs}\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        // ── POST /api/start-recording ──

        /// <summary>
        /// Notes a start's answer for the recordings menu's Pod card (the last refusal,
        /// cleared by a start that succeeds); the answer itself is unchanged.
        /// </summary>
        private static HttpResponse RecordStart(HttpResponse response)
        {
            PodStartLog.Shared.Record(response.StatusCode, response.Body, DateTime.Now);
            return response;
        }

        private HttpResponse HandleStartRecording(HttpRequest request, StartTiming timing)
        {
            timing.Mark("worker_ms");
            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }
            // A headset not set up records nothing, rig or no rig: there is no Local only mode,
            // so no take stays where the Factory cannot see it. No coordinator refuses too, except
            // a development headset's dev_offline, whose rig opens off the Factory and whose
            // takes (wrist rig included) stay on the headset.
            var setUp = RigCoordinator.Instance;
            if (!RigCoordinator.DevOffline && (setUp == null || !setUp.Enrolled))
            {
                return NotEnrolledResponse();
            }
            // The check (seconds) and the arming run on this thread; the log says whether the
            // main thread kept its frames meanwhile.
            MainThreadFrames.Watch("start request", 12);

            // The wrist rig, when expected, on this HTTP worker thread (its calls take seconds and
            // must not block Unity's main thread): (1) sx_rig_check and reserve the session name;
            // (2) OQC's session starts on the main thread under that name; (3) sx_rig_start_armed
            // arms every stream and anchors the episode once all deliver, inside OQC's recording,
            // which keeps running until the rig stops after it. A refused arming stops OQC's
            // session again and answers the typed refusal.
            var rig = RigCoordinator.Instance;
            string? reservedSession = null;
            string? taskForRig = null;
            string? modeForRig = null;
            if (rig is not null && rig.IsExpected)
            {
                if (recordingManager is not null && recordingManager.State != RecordingState.Idle)
                {
                    return AlreadyRecordingResponse();
                }
                // The body names no operator: the rig seals the collector of the pod's Factory
                // shift (the paired phone's person), or none when it records unattributed.
                if (!StartBodyIsObject(request.Body, out var bodyError))
                {
                    return bodyError!;
                }
                if (!StartBodyCollection(request.Body, out var taskAssignmentId, out var mode, out var collectionError))
                {
                    return collectionError!;
                }
                // The rig takes part (decided once, here): the check runs and must pass.
                var session = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                timing.Check(session);
                if (rig.CheckAndReserve(session) is RigRefusal checkRefusal)
                {
                    return RigRefusalResponse(rig, checkRefusal);
                }
                timing.Mark("checked_ms");
                reservedSession = session;
                taskForRig = taskAssignmentId;
                modeForRig = mode;
            }
            void DisarmUnlessStarted()
            {
                if (reservedSession != null && rig is not null)
                {
                    rig.Unreserve(reservedSession);
                }
            }

            // Main thread only. A timed-out start or refused arming must not leave
            // a headset session running on its own, or stop someone else's session.
            System.Threading.Tasks.Task? StopUnarmedSession()
            {
                if (reservedSession == null || recordingManager == null || !recordingManager.IsRecording
                    || recordingManager.CurrentSessionDirectory != reservedSession) return null;

                var stop = recordingManager.StopRecordingAsync();
                currentRecordingFile = null;
                currentRecordingStartedAt = null;
                currentRecordingStartMs = 0;
                return stop;
            }

            bool alreadyRecording = false;
            bool success = false;
            bool storageFull = false;
            long freeBytes = 0;
            string? errorMessage = null;
            RigRefusal? rigRefusal = null;
            const int pending = 0, running = 1, abandoned = 2, finished = 3;
            int claim = pending;

            var signal = server!.EnqueueOnMainThread(() =>
            {
                // Never start a recording after the caller was told the start failed.
                if (Interlocked.CompareExchange(ref claim, running, pending) != pending)
                {
                    return;
                }
                bool attempted = false;
                try
                {
                    // Storage check on main thread (JNI-safe)
                    freeBytes = GetStorageFreeBytes();
                    if (freeBytes > 0 && freeBytes < minFreeStorageBytes)
                    {
                        storageFull = true;
                        return;
                    }

                    if (recordingManager == null)
                    {
                        errorMessage = "RecordingManager not available";
                        return;
                    }

                    if (recordingManager.IsRecording)
                    {
                        alreadyRecording = true;
                        return;
                    }

                    if (Volatile.Read(ref claim) == abandoned) return;
                    attempted = true;
                    timing.Mark("recording_ms");
                    recordingManager.StartRecording();

                    // Capture metadata
                    currentRecordingFile = recordingManager.CurrentSessionDirectory;
                    currentRecordingStartMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    currentRecordingStartedAt = DateTimeOffset.UtcNow.ToString("O");

                    // Save sidecar metadata from request body
                    if (!string.IsNullOrEmpty(request.Body) && currentRecordingFile != null)
                    {
                        SaveSidecarMetadata(currentRecordingFile, request.Body);
                    }

                    success = true;
                }
                catch (RigRefusedException ex)
                {
                    rigRefusal = ex.Refusal;
                    errorMessage = ex.Message;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: StartRecording error: {ex}");
                }
                finally
                {
                    // Publish the result before the queue signals. If the worker has
                    // already returned, this callback alone owns the reservation.
                    bool timedOut = Interlocked.CompareExchange(ref claim, finished, running) == abandoned;
                    if (timedOut || !success)
                    {
                        try
                        {
                            if (attempted) _ = StopUnarmedSession();
                        }
                        finally { DisarmUnlessStarted(); }
                    }
                }
            });
            if (!signal.Wait(5000))
            {
                if (Interlocked.CompareExchange(ref claim, abandoned, pending) == pending)
                {
                    DisarmUnlessStarted();
                    return MainThreadTimeoutResponse("Main thread did not run the start within 5 s; recording was not started");
                }
                // The start began just as the wait ran out; give it time to finish.
                if (!signal.Wait(5000) && (reservedSession == null ||
                    Interlocked.CompareExchange(ref claim, abandoned, running) == running))
                {
                    return MainThreadTimeoutResponse("Start is still running on the main thread; check /api/status");
                }
            }

            if (storageFull)
            {
                return HttpResponse.StorageFull(freeBytes, minFreeStorageBytes);
            }

            if (alreadyRecording)
            {
                return AlreadyRecordingResponse();
            }

            if (rigRefusal != null)
            {
                return RigNotReadyResponse(rigRefusal);
            }

            if (!success)
            {
                return HttpResponse.InternalError(errorMessage ?? "Failed to start recording");
            }

            // (3) OQC records; the rig arms and anchors the episode inside that recording.
            string rigStartJson = "null";
            if (reservedSession != null && rig is not null)
            {
                timing.Mark("arm_ms");
                var (started, armRefusal) = rig.StartArmed(reservedSession, taskForRig, modeForRig);
                if (armRefusal != null)
                {
                    // No episode without the rig: stop OQC's session again (its files stay, with
                    // the refusal beside them) and answer the refusal. The stop's drain runs off
                    // the main thread; this thread waits for it.
                    System.Threading.Tasks.Task? stopTask = null;
                    var stopped = server!.EnqueueOnMainThread(() =>
                    {
                        try
                        {
                            stopTask = StopUnarmedSession();
                        }
                        catch (Exception ex)
                        {
                            Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: stop after a refused arming: {ex}");
                        }
                    });
                    if (stopped.Wait(5000)) stopTask?.Wait(15000);
                    WriteSessionJson(reservedSession, "rig_refusal.json", armRefusal.ToJson());
                    return RigRefusalResponse(rig, armRefusal, reservedSession);
                }
                timing.Mark("armed_ms");
                rigStartJson = started ?? "null";
                WriteSessionJson(reservedSession, "rig_start.json", rigStartJson);
                rig.QueueCue(RigCues.Cue.Start, "rig armed and anchored", timing); // the operator cannot see the display
            }

            var json = "{\n" +
                $"  \"status\": \"recording\",\n" +
                $"  \"file\": \"{EscapeJson(currentRecordingFile ?? "")}\",\n" +
                $"  \"startedAt\": \"{EscapeJson(currentRecordingStartedAt ?? "")}\",\n" +
                // The rig's anchors are the episode's start: episode_id, monotonic_anchor_ns,
                // utc_anchor_ns, arm_utc_anchor, arming_ms.
                $"  \"rig\": {rigStartJson}\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        // ── POST /api/stop-recording ──

        private HttpResponse HandleStopRecording(HttpRequest request)
        {
            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }

            bool notRecording = false;
            bool success = false;
            string? errorMessage = null;
            string? stoppedFile = null;
            long durationMs = 0;
            string? startedAt = null;
            long stopDurationMs = -1;
            string? streamsJson = null;
            string? rigReceiptJson = null;
            System.Threading.Tasks.Task? stopTask = null;
            var stopWait = System.Diagnostics.Stopwatch.StartNew();

            // Show the stop in /api/status (recording.state) before the main thread reaches it.
            var manager = recordingManager;
            if (manager is not null)
            {
                manager.MarkStopRequested();
            }

            var signal = server!.EnqueueOnMainThread(() =>
            {
                try
                {
                    if (recordingManager == null)
                    {
                        errorMessage = "RecordingManager not available";
                        return;
                    }

                    if (!recordingManager.IsRecording)
                    {
                        notRecording = true;
                        return;
                    }

                    durationMs = (long)(recordingManager.RecordingDuration * 1000);
                    stoppedFile = currentRecordingFile;
                    startedAt = currentRecordingStartedAt;

                    // Returns once the main thread's part is done; the drain and the rig's
                    // stop finish on a worker (stopTask), which this thread waits for below.
                    stopTask = recordingManager.StopRecordingAsync();

                    // Clear recording state
                    currentRecordingFile = null;
                    currentRecordingStartedAt = null;
                    currentRecordingStartMs = 0;

                    success = true;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: StopRecording error: {ex}");
                }
            });
            // 3.5 s, not 5: the pod's own request timeout is 5 s, so a 202 sent at 5 s
            // would arrive after it had already given up on the request.
            if (!signal.Wait(3500)
                || (stopTask != null && !stopTask.Wait(Math.Max(0, 3500 - (int)stopWait.ElapsedMilliseconds))))
            {
                // The stop is still queued or running on the main thread and will finish
                // there. It is not a failure: confirm it through /api/status.
                Debug.LogWarning($"[{Constants.LOG_TAG}] HttpServerController: StopRecording still running after 3.5 s; answering 202");
                var stoppingJson = "{\n" +
                    $"  \"status\": \"stopping\",\n" +
                    $"  \"file\": \"{EscapeJson(currentRecordingFile ?? "")}\",\n" +
                    $"  \"message\": \"Stop is still running; poll /api/status until recording.active is false\"\n" +
                    "}";
                var accepted = HttpResponse.Json(202, stoppingJson);
                accepted.StatusText = "Accepted";
                return accepted;
            }

            if (notRecording)
            {
                return HttpResponse.Conflict("not_recording", "No recording in progress");
            }
            if (success && recordingManager is { } stoppedManager)
            {
                stopDurationMs = stoppedManager.LastStopDurationMs;
                streamsJson = stoppedManager.LastStreamManifestJson;
                rigReceiptJson = stoppedManager.LastRigStopReceiptJson;
            }

            if (!success)
            {
                return HttpResponse.InternalError(errorMessage ?? "Failed to stop recording");
            }

            // Get file size
            long fileSizeBytes = 0;
            if (stoppedFile != null)
            {
                var videoPath = FindVideoFile(stoppedFile);
                if (videoPath != null)
                {
                    // Wait briefly for finalization
                    for (int i = 0; i < 20; i++)
                    {
                        try
                        {
                            if (File.Exists(videoPath))
                            {
                                var size = new FileInfo(videoPath).Length;
                                if (size > 0) { fileSizeBytes = size; break; }
                            }
                        }
                        catch { }
                        Thread.Sleep(100);
                    }
                }
            }

            var stoppedAt = DateTimeOffset.UtcNow.ToString("O");
            var json = "{\n" +
                $"  \"status\": \"stopped\",\n" +
                $"  \"file\": \"{EscapeJson(stoppedFile ?? "")}\",\n" +
                $"  \"durationMs\": {durationMs},\n" +
                $"  \"fileSizeBytes\": {fileSizeBytes},\n" +
                $"  \"startedAt\": \"{EscapeJson(startedAt ?? "")}\",\n" +
                $"  \"stoppedAt\": \"{EscapeJson(stoppedAt)}\",\n" +
                $"  \"stopDurationMs\": {stopDurationMs},\n" +
                $"  \"streams\": {streamsJson ?? "null"},\n" +
                $"  \"rig\": {rigReceiptJson ?? "null"}\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        // ── GET /api/recordings ──

        private HttpResponse HandleListRecordings(HttpRequest request)
        {
            int limit = 20;
            if (request.QueryParams.TryGetValue("limit", out var limitStr) && int.TryParse(limitStr, out var l))
                limit = Math.Max(1, Math.Min(l, 100));

            string? afterFilter = null;
            if (request.QueryParams.TryGetValue("after", out var after) && !string.IsNullOrEmpty(after))
                afterFilter = after;

            var recordings = ScanRecordings(limit, afterFilter);

            var items = new List<string>();
            foreach (var rec in recordings)
            {
                var metaJson = "null";
                if (recordingMetadata.TryGetValue(rec.DirectoryName, out var meta))
                    metaJson = meta;
                else
                {
                    var sidecarMeta = LoadSidecarMetadata(rec.DirectoryName);
                    if (sidecarMeta != null) metaJson = sidecarMeta;
                }

                var (sealJson, mcapJson) = RigEpisodeArtifacts(rec.DirectoryName);
                items.Add(
                    "    {\n" +
                    $"      \"file\": \"{EscapeJson(rec.DirectoryName)}\",\n" +
                    $"      \"durationMs\": {(int)(rec.DurationSeconds * 1000)},\n" +
                    $"      \"fileSizeBytes\": {rec.SizeBytes},\n" +
                    $"      \"createdAt\": \"{rec.CreationTime:O}\",\n" +
                    $"      \"metadata\": {metaJson},\n" +
                    $"      \"seal\": {sealJson},\n" +
                    $"      \"rigRefusal\": {SessionJsonOrNull(rec.DirectoryName, "rig_refusal.json")},\n" +
                    $"      \"rigStop\": {SessionJsonOrNull(rec.DirectoryName, "rig_stop_receipt.json")},\n" +
                    $"      \"interrupted\": {(SessionRecovery.IsInterrupted(Path.Combine(cachedDataPath, rec.DirectoryName)) ? "true" : "false")},\n" +
                    $"      \"episodeMcap\": {mcapJson}\n" +
                    "    }");
            }

            int total = CountAllRecordings();

            var json = "{\n" +
                $"  \"recordings\": [\n{string.Join(",\n", items)}\n  ],\n" +
                $"  \"total\": {total}\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        /// <summary>
        /// The rig's verdict for a session (its seal.json: state sealed | refused | pending,
        /// detail, sha256, size_bytes, frames, build) and its sealed episode.mcap
        /// (<c>{"path", "sizeBytes", "download"}</c>), each "null" when absent (a recording
        /// without the rig, or a seal still to come).
        /// </summary>
        private (string seal, string mcap) RigEpisodeArtifacts(string session)
        {
            var directory = RigCoordinator.EpisodeDirectory(cachedDataPath, session);
            var seal = "null";
            var mcap = "null";
            try
            {
                var sealPath = Path.Combine(directory, "seal.json");
                if (File.Exists(sealPath))
                {
                    seal = JToken.Parse(File.ReadAllText(sealPath)).ToString(Formatting.None);
                }
                var mcapPath = Path.Combine(directory, "episode.mcap");
                if (File.Exists(mcapPath))
                {
                    mcap = new JObject
                    {
                        ["path"] = mcapPath,
                        ["sizeBytes"] = new FileInfo(mcapPath).Length,
                        ["download"] = $"/api/recordings/{session}?artifact=mcap",
                    }.ToString(Formatting.None);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                seal = new JObject { ["state"] = "unreadable", ["detail"] = ex.Message }.ToString(Formatting.None);
            }
            return (seal, mcap);
        }

        // ── GET /api/recordings/:filename[?camera=left|right | ?artifact=mcap] ──

        private HttpResponse HandleStreamRecording(HttpRequest request)
        {
            var filename = request.PathParam;

            // The rig's sealed episode.mcap, through the same ranged file response.
            if (request.QueryParams.TryGetValue("artifact", out var artifact) && !string.IsNullOrEmpty(artifact))
            {
                if (artifact != "mcap")
                {
                    return HttpResponse.BadRequest($"Unknown artifact '{artifact}' — expected 'mcap'");
                }
                if (!RecordingDirPattern.IsMatch(filename))
                {
                    return HttpResponse.BadRequest($"Invalid recording name: {filename}");
                }
                var mcapPath = Path.Combine(RigCoordinator.EpisodeDirectory(cachedDataPath, filename), "episode.mcap");
                if (!File.Exists(mcapPath))
                {
                    return HttpResponse.NotFound($"No sealed episode.mcap for {filename}");
                }
                return HttpResponse.File(mcapPath, "application/octet-stream");
            }

            // Default to the left stream so existing clients keep getting the same file.
            var camera = "left";
            if (request.QueryParams.TryGetValue("camera", out var requested) && !string.IsNullOrEmpty(requested))
            {
                camera = requested.ToLowerInvariant();
            }

            if (camera != "left" && camera != "right")
            {
                return HttpResponse.BadRequest($"Unknown camera '{camera}' — expected 'left' or 'right'");
            }

            var videoPath = FindVideoFile(filename, camera);

            if (videoPath == null || !File.Exists(videoPath))
            {
                return HttpResponse.NotFound($"Recording not found: {filename} ({camera} camera)");
            }

            return HttpResponse.File(videoPath, "video/mp4");
        }

        // ── DELETE /api/recordings/:filename ──

        private HttpResponse HandleDeleteRecording(HttpRequest request)
        {
            var filename = request.PathParam;

            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }

            // Check if this recording is currently being recorded
            bool isCurrentRecording = false;
            var signal = server!.EnqueueOnMainThread(() =>
            {
                if (recordingManager != null && recordingManager.IsRecording
                    && currentRecordingFile == filename)
                {
                    isCurrentRecording = true;
                }
            });
            // Without an answer we cannot rule out deleting the live recording.
            if (!signal.Wait(3000))
            {
                return MainThreadTimeoutResponse("Main thread did not answer within 3 s; nothing was deleted");
            }

            if (isCurrentRecording)
            {
                return HttpResponse.Conflict("recording_in_progress", "Cannot delete file that is currently being recorded");
            }

            // The one delete rule (RecordingDeletePolicy): only a session directory (never
            // rig_staging, the config or the credentials), not while its rig episode is
            // unsettled, and a sealed one only with ?confirm=<episode_id>.
            request.QueryParams.TryGetValue("confirm", out var confirm);
            var (verdict, refusal, allowedPath) = RecordingDeletePolicy.Check(cachedDataPath, filename, confirm);
            switch (verdict)
            {
                case DeleteVerdict.InvalidName:
                    return TypedError(400, "invalid_name", refusal);
                case DeleteVerdict.NotFound:
                    return HttpResponse.NotFound(refusal);
                case DeleteVerdict.RigUnsettled:
                    return TypedError(409, "rig_episode_unsettled", refusal);
                case DeleteVerdict.NeedsConfirm:
                    var body = new JObject { ["error"] = "confirm_required", ["message"] = refusal, ["episode_id"] = filename };
                    return HttpResponse.Json(409, body.ToString(Formatting.None));
            }
            var dirPath = allowedPath!;

            long freedBytes = 0;
            try
            {
                // Calculate size before deletion
                var files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
                foreach (var f in files)
                {
                    try { freedBytes += new FileInfo(f).Length; } catch { }
                }

                Directory.Delete(dirPath, true);
                recordingMetadata.Remove(filename);

                Debug.Log($"[{Constants.LOG_TAG}] HttpServerController: Deleted recording {filename}");
            }
            catch (Exception ex)
            {
                return HttpResponse.InternalError($"Failed to delete: {ex.Message}");
            }

            var json = "{\n" +
                $"  \"deleted\": \"{EscapeJson(filename)}\",\n" +
                $"  \"freedBytes\": {freedBytes}\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        // ── POST /api/mark-episode ──
        // Called by the phone app when the operator presses the Mark button.
        // Shows a visual flash inside the VR headset so the wearer knows a new episode started.

        private HttpResponse HandleMarkEpisode(HttpRequest request)
        {
            int episodeNumber = 0;
            bool success = false;
            string? errorMessage = null;

            // Parse episode number from request body
            if (!string.IsNullOrEmpty(request.Body))
            {
                try
                {
                    var payload = JsonUtility.FromJson<MarkEpisodePayload>(request.Body);
                    episodeNumber = payload.episodeNumber;
                }
                catch { }
            }

            if (episodeNumber <= 0) episodeNumber = 1;

            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }

            var signal = server!.EnqueueOnMainThread(() =>
            {
                try
                {
                    var marker = FindFirstObjectByType<EpisodeMarkerController>();
                    if (marker != null)
                    {
                        marker.MarkFromPhone(episodeNumber);
                        success = true;
                    }
                    else
                    {
                        errorMessage = "EpisodeMarkerController not found";
                    }
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: MarkEpisode error: {ex}");
                }
            });
            if (!signal.Wait(3000))
            {
                return MainThreadTimeoutResponse("Main thread did not run the mark within 3 s");
            }

            if (!success)
            {
                return HttpResponse.InternalError(errorMessage ?? "Failed to mark episode");
            }

            return HttpResponse.Ok($"{{\"status\": \"marked\", \"episodeNumber\": {episodeNumber}}}");
        }

        [Serializable]
        private class MarkEpisodePayload
        {
            public int episodeNumber;
        }

        // ── POST /api/keep-awake ──
        // Called by the phone app on every connection to ensure Quest stays awake
        // even when the headset is removed (proximity sensor disabled).

        private HttpResponse HandleKeepAwake(HttpRequest request)
        {
            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }

            bool success = false;
            string errorMessage = "";
            var applied = new List<string>();

            var signal = server!.EnqueueOnMainThread(() =>
            {
                try
                {
                    ApplyKeepAwakeSettings(applied);
                    success = true;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: KeepAwake error: {ex}");
                }
            });
            if (!signal.Wait(5000))
            {
                return MainThreadTimeoutResponse("Main thread did not apply keep-awake within 5 s");
            }

            if (!success)
            {
                return HttpResponse.InternalError(errorMessage);
            }

            var appliedJson = string.Join(", ", applied.Select(a => $"\"{EscapeJson(a)}\""));
            var json = "{\n" +
                $"  \"status\": \"applied\",\n" +
                $"  \"settings\": [{appliedJson}]\n" +
                "}";

            return HttpResponse.Ok(json);
        }

        /// <summary>
        /// Apply Android system settings to prevent the Quest from sleeping
        /// when the headset is removed. Safe to call multiple times (idempotent).
        /// </summary>
        private void ApplyKeepAwakeSettings(List<string>? log = null)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // 1. Acquire partial wake lock — keeps CPU alive even when display off
            try
            {
                if (wakeLock == null)
                {
                    using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                    using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                    using var powerManager = activity.Call<AndroidJavaObject>("getSystemService", "power");
                    wakeLock = powerManager.Call<AndroidJavaObject>("newWakeLock", 1 /* PARTIAL_WAKE_LOCK */, "RealityLog:KeepAwake");
                    wakeLock.Call("acquire");
                    log?.Add("wake_lock_acquired");
                    Debug.Log($"[{Constants.LOG_TAG}] KeepAwake: Wake lock acquired");
                }
                else
                {
                    log?.Add("wake_lock_already_held");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] KeepAwake: Wake lock failed: {ex.Message}");
            }

            // 2. Keep screen on via Window flag, set on Android's UI thread. The stay-on, screen
            // timeout and proximity settings are provision-headset.sh --keep-awake's (adb): an app
            // cannot write them, and the Runtime.exec calls that tried threw NoSuchMethodError at
            // every launch through build 75 (sx#4210).
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                KeepAwakeBootstrap.KeepScreenOn(unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"));
                log?.Add("flag_keep_screen_on");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] KeepAwake: Window flag failed: {ex.Message}");
            }
#else
            log?.Add("editor_mock_applied");
#endif
        }

        // ── GET /api/diagnostics ──
        // Returns all network interfaces, server state, and connection info for debugging

        private HttpResponse HandleDiagnostics(HttpRequest request)
        {
            var interfaces = new List<string>();
            try
            {
                var hostName = System.Net.Dns.GetHostName();
                var addresses = System.Net.Dns.GetHostAddresses(hostName);
                foreach (var addr in addresses)
                {
                    if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        interfaces.Add($"\"{addr}\"");
                    }
                }
            }
            catch { }

            long uptimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - appStartUnixMs;

            var json = "{\n" +
                $"  \"device\": \"MetaQuest3\",\n" +
                $"  \"hostname\": \"{EscapeJson(System.Net.Dns.GetHostName())}\",\n" +
                $"  \"serverPort\": {port},\n" +
                $"  \"ipAddresses\": [{string.Join(", ", interfaces)}],\n" +
                $"  \"uptimeMs\": {uptimeMs},\n" +
                $"  \"batteryPercent\": {cachedBattery},\n" +
                $"  \"isRecording\": {(cachedIsRecording ? "true" : "false")},\n" +
                $"  \"tracking\": {HeadTrackingMonitor.StatusJson("  ")},\n" +
                $"  \"app\": {HeadTrackingMonitor.AppJson("  ")},\n" +
                $"  \"selfRelaunch\": {FrozenHeadRecovery.StatusJson()},\n" +
                $"  \"apkVersion\": \"{EscapeJson(cachedAppVersion)}\",\n" +
                $"  \"timestamp\": \"{DateTimeOffset.UtcNow:O}\"\n" +
                "}";

            Debug.Log($"[{Constants.LOG_TAG}] Diagnostics requested — IPs: {string.Join(", ", interfaces)}");
            return HttpResponse.Ok(json);
        }

        // ── POST /api/timesync/ping ──
        // Cristian's algorithm endpoint. Pi 5 orchestrator sends host monotonic at request
        // time; Quest replies with its boot-relative monotonic at request entry/exit plus
        // wall-clock at midpoint. Handled on the HTTP thread (no main-thread dispatch) so the
        // sample is not biased by Unity's frame cadence.

        private HttpResponse HandleTimesyncPing(HttpRequest request)
        {
            long recvMonoNs = MonotonicNanos();

            long pingId = 0;
            long hostSendUtcNs = 0;
            if (!string.IsNullOrEmpty(request.Body))
            {
                try
                {
                    var payload = JsonUtility.FromJson<TimesyncPingPayload>(request.Body);
                    pingId = payload.ping_id;
                    hostSendUtcNs = payload.host_send_utc_ns;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] HttpServerController: " +
                        $"TimesyncPing: failed to parse body: {ex.Message}");
                }
            }

            long midUtcNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
            long sendMonoNs = MonotonicNanos();

            var json = "{\n" +
                $"  \"ping_id\": {pingId},\n" +
                $"  \"quest_recv_mono_ns\": {recvMonoNs},\n" +
                $"  \"quest_send_mono_ns\": {sendMonoNs},\n" +
                $"  \"quest_utc_ns\": {midUtcNs},\n" +
                $"  \"host_send_utc_ns_echo\": {hostSendUtcNs}\n" +
                "}";
            return HttpResponse.Ok(json);
        }

        [Serializable]
        private class TimesyncPingPayload
        {
            public long ping_id;
            public long host_send_utc_ns;
        }

        // Monotonic nanosecond counter, safe to call from the HTTP worker thread.
        //
        // Earlier attempts used `android.os.SystemClock.elapsedRealtimeNanos` via Unity's
        // `AndroidJavaClass` wrapper. Even with `AndroidJNI.AttachCurrentThread()`, the wrapper
        // silently returned 0 on threadpool threads on Quest 3 (Horizon OS 79). The wrapper
        // calls into UnityEngine internals that aren't safe off-main-thread.
        //
        // The reliable path calls bionic clock_gettime(CLOCK_MONOTONIC) directly, without JNI or
        // Unity/IL2CPP Stopwatch scaling. It lives in RealityLog.Common.MonotonicClock so the
        // recording loggers stamp every row with the SAME counter this timesync endpoint measures
        // — a host maps each sample to its own clock via the episode's affine clock fit.
        private static long MonotonicNanos() => MonotonicClock.Nanos();

        // ── Helpers ──

        // Each eye uses a side-labeled output filename.
        private string? FindVideoFile(string dirName, string camera = "left")
        {
            var dirPath = Path.Combine(Application.persistentDataPath, dirName);
            if (!Directory.Exists(dirPath)) return null;

            var fileName = camera == "right" ? "right_camera.mp4" : "left_camera.mp4";
            var videoPath = Path.Combine(dirPath, fileName);
            return File.Exists(videoPath) ? videoPath : null;
        }

        private List<RecordingEntry> ScanRecordings(int limit, string? afterIso)
        {
            var results = new List<RecordingEntry>();
            var dataPath = Application.persistentDataPath;

            if (!Directory.Exists(dataPath)) return results;

            DateTimeOffset? afterTime = null;
            if (afterIso != null && DateTimeOffset.TryParse(afterIso, out var parsed))
                afterTime = parsed;

            var dirs = Directory.GetDirectories(dataPath)
                .Select(d => Path.GetFileName(d))
                .Where(d => RecordingDirPattern.IsMatch(d))
                .OrderByDescending(d => d)
                .ToList();

            foreach (var dirName in dirs)
            {
                if (results.Count >= limit) break;

                var fullPath = Path.Combine(dataPath, dirName);
                var creationTime = Directory.GetCreationTime(fullPath);

                if (afterTime.HasValue && creationTime <= afterTime.Value.LocalDateTime)
                    continue;

                long sizeBytes = 0;
                double durationSec = -1;

                try
                {
                    var files = Directory.GetFiles(fullPath, "*", SearchOption.AllDirectories);
                    foreach (var f in files)
                    {
                        try { sizeBytes += new FileInfo(f).Length; } catch { }
                    }

                    // Parse duration from the left camera metadata sidecar.
                    var metadataPath = Path.Combine(fullPath, "left_camera_metadata.json");
                    if (File.Exists(metadataPath))
                    {
                        var json = File.ReadAllText(metadataPath);
                        // Simple parse — avoid dependency on JsonUtility from background thread
                        var startMatch = Regex.Match(json, "\"recording_start_unix_ms\"\\s*:\\s*(\\d+)");
                        var stopMatch = Regex.Match(json, "\"recording_stop_unix_ms\"\\s*:\\s*(\\d+)");
                        if (startMatch.Success && stopMatch.Success)
                        {
                            long startMs = long.Parse(startMatch.Groups[1].Value);
                            long stopMs = long.Parse(stopMatch.Groups[1].Value);
                            if (stopMs > startMs)
                                durationSec = (stopMs - startMs) / 1000.0;
                        }
                    }
                }
                catch { }

                results.Add(new RecordingEntry
                {
                    DirectoryName = dirName,
                    SizeBytes = sizeBytes,
                    DurationSeconds = durationSec >= 0 ? durationSec : 0,
                    CreationTime = creationTime
                });
            }

            return results;
        }

        private int CountAllRecordings()
        {
            try
            {
                return Directory.GetDirectories(Application.persistentDataPath)
                    .Count(d => RecordingDirPattern.IsMatch(Path.GetFileName(d)));
            }
            catch { return 0; }
        }

        private void SaveSidecarMetadata(string dirName, string requestBody)
        {
            try
            {
                recordingMetadata[dirName] = requestBody;

                // Also write to disk as sidecar JSON
                var dirPath = Path.Combine(Application.persistentDataPath, dirName);
                Directory.CreateDirectory(dirPath);
                var metaPath = Path.Combine(dirPath, "fielddata_metadata.json");
                File.WriteAllText(metaPath, requestBody);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] HttpServerController: Failed to save sidecar metadata: {ex.Message}");
            }
        }

        private string? LoadSidecarMetadata(string dirName)
        {
            try
            {
                var metaPath = Path.Combine(Application.persistentDataPath, dirName, "fielddata_metadata.json");
                if (File.Exists(metaPath))
                    return File.ReadAllText(metaPath);
            }
            catch { }
            return null;
        }

        // ── Platform helpers ──

        private static int GetBatteryPercent()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                return (int)(SystemInfo.batteryLevel * 100);
            }
            catch { }
#endif
            return (int)(SystemInfo.batteryLevel >= 0 ? SystemInfo.batteryLevel * 100 : 100);
        }

        private long GetStorageFreeBytes()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // Try multiple paths — persistentDataPath may fail from background thread
            string[] paths = { cachedDataPath, "/storage/emulated/0", "/data" };
            foreach (var path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    using var statFs = new AndroidJavaObject("android.os.StatFs", path);
                    long blockSize = statFs.Call<long>("getBlockSizeLong");
                    long availBlocks = statFs.Call<long>("getAvailableBlocksLong");
                    long result = blockSize * availBlocks;
                    if (result > 0) return result;
                }
                catch { }
            }
#endif
            return long.MaxValue; // If we can't determine, assume plenty of space
        }

        private long GetStorageTotalBytes()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            string[] paths = { cachedDataPath, "/storage/emulated/0", "/data" };
            foreach (var path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    using var statFs = new AndroidJavaObject("android.os.StatFs", path);
                    long blockSize = statFs.Call<long>("getBlockSizeLong");
                    long totalBlocks = statFs.Call<long>("getBlockCountLong");
                    long result = blockSize * totalBlocks;
                    if (result > 0) return result;
                }
                catch { }
            }
#endif
            return 0;
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        // While the OS has the app paused the main thread runs nothing, so a request that needs
        // it is refused at once instead of timing out.
        private static HttpResponse AppPausedResponse() => ServiceUnavailable("app_paused",
            "The capture app is paused by the OS (system dialog, Guardian or headset removed); clear it and retry");

        /// <summary>
        /// False with the typed 400 invalid_body for a start body that is not a JSON object;
        /// an empty body is fine. An <c>operator_id</c> in it is ignored: the headset never
        /// names who recorded (the rig seals the Factory shift's collector).
        /// </summary>
        private static bool StartBodyIsObject(string body, out HttpResponse? error)
        {
            error = null;
            JObject? fields = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    fields = JToken.Parse(body) as JObject;
                }
                catch (JsonException)
                {
                }
                if (fields == null)
                {
                    error = TypedError(400, "invalid_body", "the start-recording body is not a JSON object");
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// The optional collection fields of a start body: task_assignment_id (a non-empty
        /// string) and mode ("directed" | "undirected"). False with a typed 400 when either is
        /// present and malformed. The body is already known to be a JSON object or empty.
        /// </summary>
        private static bool StartBodyCollection(string body, out string? taskAssignmentId,
            out string? mode, out HttpResponse? error)
        {
            taskAssignmentId = null;
            mode = null;
            error = null;
            if (string.IsNullOrWhiteSpace(body) || JToken.Parse(body) is not JObject fields)
            {
                return true;
            }
            if (fields["task_assignment_id"] is JToken task && task.Type != JTokenType.Null)
            {
                if (task.Type != JTokenType.String || ((string?)task)?.Trim() is not { Length: > 0 } id)
                {
                    error = TypedError(400, "invalid_body", "task_assignment_id must be a non-empty string");
                    return false;
                }
                taskAssignmentId = id;
            }
            if (fields["mode"] is JToken modeToken && modeToken.Type != JTokenType.Null)
            {
                var value = modeToken.Type == JTokenType.String ? (string?)modeToken : null;
                if (value != "directed" && value != "undirected")
                {
                    error = TypedError(400, "invalid_body", "mode must be \"directed\" or \"undirected\"");
                    return false;
                }
                mode = value;
            }
            return true;
        }

        // ── POST /api/command ──

        private static readonly HashSet<string> CollectorCommands = new()
        {
            "review_success", "review_failure", "end_collection", "finalize", "close_failed_collection",
        };

        /// <summary>
        /// A collector command on the open collection, passed to sx_rig_command as given after
        /// its name is checked: <c>{"command": "review_success" | "review_failure",
        /// "episode_id", "answers": [...], "failure_cause"?}</c> or <c>{"command": "end_collection"
        /// | "finalize" | "close_failed_collection"}</c>. Answers the rig's
        /// <c>{"answer", "floor"}</c>. A review before the Factory observed the attempt is
        /// 409 command_refused (reason state); retry it.
        /// </summary>
        private HttpResponse HandleCommand(HttpRequest request)
        {
            JObject? fields = null;
            try
            {
                fields = JToken.Parse(string.IsNullOrWhiteSpace(request.Body) ? "null" : request.Body) as JObject;
            }
            catch (JsonException)
            {
            }
            if (fields == null)
            {
                return TypedError(400, "invalid_body", "the command body is not a JSON object");
            }
            if (fields["command"] is not JValue { Type: JTokenType.String } name
                || !CollectorCommands.Contains((string)name!))
            {
                return TypedError(400, "unknown_command",
                    "command must be one of " + string.Join(", ", CollectorCommands));
            }
            // command_id is the command's idempotency key: the caller's, when it sends one (a
            // retry of the same command), else a fresh one; the library's buffer retry resends
            // these same bytes.
            if (fields["command_id"] is JToken id && id.Type != JTokenType.Null)
            {
                if (id.Type != JTokenType.String || !Guid.TryParse((string?)id, out _))
                {
                    return TypedError(400, "invalid_body", "command_id must be a UUID");
                }
            }
            else
            {
                fields["command_id"] = Guid.NewGuid().ToString();
            }
            if (RigForFloor(out var rig) is HttpResponse refused) return refused;
            try
            {
                return HttpResponse.Ok(rig!.Command(fields.ToString(Formatting.None)));
            }
            catch (SxRigException ex)
            {
                return RigCallError("command_refused", ex);
            }
        }

        /// <summary>The rig, open, for a floor call; else the typed refusal to answer.</summary>
        private static HttpResponse? RigForFloor(out RigCoordinator? rig)
        {
            rig = RigCoordinator.Instance;
            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }
            if (rig is null || !rig.IsOpen)
            {
                return TypedError(409, "not_enrolled",
                    "the headset is not enrolled as a pod (POST /api/enroll), or its rig is not open");
            }
            return null;
        }

        /// <summary>
        /// A failed libsx_rig floor call: 400 for a malformed argument, 409 for a call not
        /// valid now (not enrolled, no collection, attempt not yet observed), 503 otherwise.
        /// <c>reason</c> is the library's error code.
        /// </summary>
        private static HttpResponse RigCallError(string error, SxRigException ex)
        {
            string reason = "unknown";
            try
            {
                reason = (string?)JObject.Parse(ex.ErrorJson)["code"] ?? reason;
            }
            catch (JsonException)
            {
            }
            var status = ex.Error switch
            {
                SxRigError.Argument => 400,
                SxRigError.State => 409,
                _ => 503,
            };
            return TypedError(status, error, ex.Message, reason, ex.ErrorJson);
        }

        // ── POST /api/enroll ──

        /// <summary>
        /// Body <c>{"join_code": "sxj_...", "factory_url"?, "auth_url"?}</c> (the console's QR
        /// carries all three; the URLs default to production). Enrolls this headset as a Factory
        /// pod of kind headset through sx_rig_enroll_site (up to 60 s per request, on this worker
        /// thread) and answers <c>{"status": "enrolled", "enrollment": {"pod_id", "pod",
        /// "steps"}}</c>. Errors are <c>{"error", "reason"?, "message",
        /// "rig"?}</c>: 400 invalid_body / join_code_required / enroll_failed (argument), 409
        /// recording, 503 app_paused / enroll_failed (the steps in message, the error with its
        /// refusal {kind: enrollment_failed, steps} in rig).
        /// </summary>
        private HttpResponse HandleEnroll(HttpRequest request)
        {
            if (HeadTrackingMonitor.AppPaused)
            {
                return AppPausedResponse();
            }
            JObject? fields = null;
            try
            {
                fields = JToken.Parse(string.IsNullOrWhiteSpace(request.Body) ? "{}" : request.Body) as JObject;
            }
            catch (JsonException)
            {
            }
            if (fields == null)
            {
                return TypedError(400, "invalid_body", "the enroll body is not a JSON object");
            }
            if (fields["join_code"] is not JValue { Type: JTokenType.String } codeValue
                || ((string?)codeValue)?.Trim() is not { Length: > 0 } joinCode)
            {
                return TypedError(400, "join_code_required", "the body must carry join_code (an sxj_... string)");
            }
            // The site: factory_url and auth_url (the console's QR carries both), production
            // when absent.
            string Url(string key, string fallback) =>
                fields[key] is JValue { Type: JTokenType.String } v ? (string?)v ?? fallback : fallback;
            var (factoryUrl, factoryError) = PodSetupJson.NormalizeUrl(Url("factory_url", PodSetupJson.DefaultFactoryUrl), "factory_url");
            var (authUrl, authError) = PodSetupJson.NormalizeUrl(Url("auth_url", PodSetupJson.DefaultAuthUrl), "auth_url");
            if (factoryError != null || authError != null)
            {
                return TypedError(400, "invalid_body", factoryError ?? authError!);
            }
            var manager = recordingManager;
            if (manager is not null && manager.State != RecordingState.Idle)
            {
                return TypedError(409, "recording", "stop the recording before enrolling");
            }
            var rig = RigCoordinator.Instance;
            if (rig is null)
            {
                return TypedError(503, "enroll_failed", "the rig coordinator is not running", "rig_unavailable");
            }

            System.Threading.Tasks.Task<RigRefusal?>? prepare = null;
            var signal = server!.EnqueueOnMainThread(() => prepare = rig.BeginEnrollmentAsync());
            if (!signal.Wait(5000) || prepare == null)
            {
                return MainThreadTimeoutResponse("Main thread did not prepare the enrollment within 5 s; nothing was enrolled");
            }
            // The rig opens on its own lane (it may wait on the rig lock); this request thread waits.
            if (!prepare.Wait(TimeSpan.FromSeconds(30)))
            {
                return TypedError(503, "enroll_failed", "the rig did not open within 30 s; nothing was enrolled", "rig_open_failed");
            }
            var prepareRefusal = prepare.Result;
            if (prepareRefusal != null)
            {
                return TypedError(503,
                    "enroll_failed", prepareRefusal.Message, prepareRefusal.Code, prepareRefusal.DetailJson);
            }
            try
            {
                var enrollment = rig.Enroll(factoryUrl!, authUrl!, joinCode);
                server!.EnqueueOnMainThread(() => rig.FinishEnrollment(true));
                Debug.Log($"[{Constants.LOG_TAG}] HttpServerController: enrolled as a headset pod");
                return HttpResponse.Ok("{\"status\":\"enrolled\",\"enrollment\":" + enrollment + "}");
            }
            catch (SxRigException ex)
            {
                string reason = "unknown";
                try
                {
                    reason = (string?)JObject.Parse(ex.ErrorJson)["code"] ?? reason;
                }
                catch (JsonException)
                {
                }
                Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: {ex.Message}");
                // The error's refusal carries the steps (enrollment_failed); they are in rig.
                return TypedError(ex.Error == SxRigError.Argument ? 400 : 503,
                    "enroll_failed", PodSetupJson.Describe(PodSetupJson.Steps(ex.ErrorJson)) is { Length: > 0 } steps ? steps : ex.Message,
                    reason, ex.ErrorJson);
            }
        }

        /// <summary>
        /// 409 not_enrolled: the start of a headset not set up as a pod, refused before anything
        /// records. Its notice is the table's not_enrolled (libsx_rig refuses a start the same way).
        /// </summary>
        private static HttpResponse NotEnrolledResponse() => TypedError(409, "not_enrolled",
            "this headset is not set up as a pod and records nothing until it is; scan the setup QR code from the Console",
            "not_enrolled", "{\"notice\":{\"code\":\"not_enrolled\",\"who\":\"floor_manager\",\"args\":{}}}");

        private static HttpResponse TypedError(int status, string error, string message,
            string? reason = null, string? rigJson = null)
        {
            var body = new JObject { ["error"] = error, ["message"] = message };
            if (reason != null) body["reason"] = reason;
            if (rigJson != null) body["rig"] = JToken.Parse(rigJson);
            return HttpResponse.Json(status, body.ToString(Formatting.None));
        }

        /// <summary>
        /// A rig refusal as its typed response, with a refused cue for the operator: 507 for
        /// rig_storage_low (as the app's own storage refusal; the rig's numbers are under
        /// rig.refusal), 409 for a state the operator must change, 503 otherwise.
        /// </summary>
        private static HttpResponse RigRefusalResponse(RigCoordinator rig, RigRefusal refusal, string? session = null)
        {
            rig.QueueCue(RigCues.Cue.Refused, "rig refused: " + refusal.Code);
            var status = refusal.Code switch
            {
                "rig_storage_low" => 507,
                // The rig's devices are not as the check requires (rig = its report); fix them
                // and retry. 409 like the other refusals of a state the operator must change.
                "rig_check_failed" => 409,
                // The collector's hands, sides or body are not as the tracking law requires.
                _ when Array.IndexOf(RigStartGate.TrackingKinds, refusal.Code) >= 0 => 409,
                _ => 503,
            };
            return RigNotReadyResponse(refusal, status, session);
        }

        /// <summary>A JSON file the app wrote into a session (compact), or "null".</summary>
        private string SessionJsonOrNull(string session, string fileName)
        {
            try
            {
                var path = Path.Combine(cachedDataPath, session, fileName);
                return File.Exists(path) ? JToken.Parse(File.ReadAllText(path)).ToString(Formatting.None) : "null";
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                return "null";
            }
        }

        private void WriteSessionJson(string session, string fileName, string json)
        {
            try
            {
                var directory = Path.Combine(cachedDataPath, session);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, fileName), json);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] HttpServerController: write {fileName}: {ex.Message}");
            }
        }

        private HttpResponse AlreadyRecordingResponse() =>
            HttpResponse.Json(409,
                "{\n" +
                $"  \"error\": \"already_recording\",\n" +
                $"  \"message\": \"Recording is already in progress\",\n" +
                $"  \"currentFile\": \"{EscapeJson(currentRecordingFile ?? "unknown")}\"\n" +
                "}");

        // The rig (wrist cameras, gripper encoders) is configured or plugged in and not ready.
        // 503 like the other refusals of a not-ready headset; `error` is "rig_not_ready",
        // `reason` the closed RigRefusal code, `rig` the library's own error JSON.
        private static HttpResponse RigNotReadyResponse(RigRefusal refusal, int status = 503, string? session = null)
        {
            // file: the OQC session a refused arming left behind (stopped), when there is one.
            var file = session == null ? "" : $",\"file\":\"{EscapeJson(session)}\"";
            // notice: what the operator is told (sx_operator_notices.json), the rig's own or the code's.
            var notice = OperatorNotices.ForRefusal(refusal.Code, refusal.DetailJson).ToJson().ToString(Formatting.None);
            var response = HttpResponse.Json(status,
                $"{{\"error\":\"rig_not_ready\",\"reason\":\"{EscapeJson(refusal.Code)}\"," +
                $"\"message\":\"{EscapeJson(refusal.Message)}\",\"notice\":{notice},\"rig\":{refusal.DetailJson}{file}}}");
            if (status == 503) response.StatusText = "Service Unavailable";
            return response;
        }

        private static HttpResponse MainThreadTimeoutResponse(string message) =>
            ServiceUnavailable("main_thread_timeout", message);

        private static HttpResponse ServiceUnavailable(string error, string message)
        {
            var response = HttpResponse.Json(503,
                $"{{\"error\":\"{EscapeJson(error)}\",\"message\":\"{EscapeJson(message)}\"}}");
            response.StatusText = "Service Unavailable";
            return response;
        }

        private class RecordingEntry
        {
            public string DirectoryName { get; set; } = "";
            public long SizeBytes { get; set; }
            public double DurationSeconds { get; set; }
            public DateTime CreationTime { get; set; }
        }
    }
}
