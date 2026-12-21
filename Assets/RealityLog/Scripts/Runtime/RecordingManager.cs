# nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Events;
using RealityLog.Camera;
using RealityLog.Common;
using RealityLog.Depth;
using RealityLog.OVR;
using RealityLog.Rig;

namespace RealityLog
{
    /// <summary>
    /// Recording lifecycle as reported by <c>/api/status</c> (<c>recording.state</c>).
    /// <see cref="Stopping"/> covers the whole of <see cref="RecordingManager.StopRecording"/>,
    /// during which <see cref="RecordingManager.IsRecording"/> is still true.
    /// </summary>
    public enum RecordingState
    {
        Idle,
        Recording,
        Stopping,
    }

    /// <summary>
    /// Central coordinator for all recording subsystems.
    /// Handles proper sequencing and lifecycle management of depth, camera, and pose recording.
    /// </summary>
    public class RecordingManager : MonoBehaviour
    {
        [Header("Recording Components")]
        [Tooltip("Manages depth map export")]
        [SerializeField] private DepthMapExporter? depthMapExporter = default!;
        
        [Tooltip("Manages camera image capture (left, right, etc.)")]
        [SerializeField] private SurfaceProviderBase[] cameraProviders = default!;
        
        [Tooltip("Manages pose logging (HMD, controllers, etc.)")]
        [SerializeField] private PoseLogger[] poseLoggers = default!;
        
        [Tooltip("Manages IMU logging (accelerometer, gyroscope)")]
        [SerializeField] private IMULogger[] imuLoggers = default!;

        [Tooltip("Manages body tracking logging (full body skeleton)")]
        [SerializeField] private BodyTrackingLogger[] bodyTrackingLoggers = default!;

        [Tooltip("Manages FPS timing for synchronized capture")]
        [SerializeField] private CaptureTimer captureTimer = default!;

        [Header("Recording Settings")]
        [SerializeField] private bool generateTimestampedDirectories = true;
        [SerializeField] private bool recordDepthMaps = false;

        [Header("Events")]
        [Tooltip("Invoked when recording stops and files are saved. Passes the directory name where files were saved.")]
        [SerializeField] private UnityEvent<string> onRecordingSaved = default!;

        [Tooltip("Invoked when recording starts.")]
        [SerializeField] private UnityEvent onRecordingStarted = default!;

        private bool isRecording = false;
        private bool partialStart; // Keep retries on the cleanup path until the drain completes.
        private float recordingStartTime = 0f;
        private string? currentSessionDirectory = null;
        private Coroutine? stopCoroutine;
        private const long MinExpectedVideoBytes = 1024;
        private const long MinExpectedTimestampBytes = 128;
        private const string TrackingOriginFileName = "tracking_origin.json";
        private const string RigStopReceiptFileName = "rig_stop_receipt.json";
        private TrackingOriginSession? trackingOriginSession;
        private bool recenterEventSubscribed;

        // Grace period: don't stop recording on a brief OS pause (proximity sensor misfire,
        // system overlay, Guardian boundary glitch). Only stop if the pause lasts longer than
        // this threshold. If the app is killed while paused, OnDestroy handles the stop.
        private DateTime? recordingPauseStartTime;
        private const double PauseGraceSeconds = 8.0;

        private static readonly string[] MotionFileNames = new[]
        {
            "imu.csv",
            "hmd_poses.csv",
            "left_controller_poses.csv",
            "right_controller_poses.csv",
        };

        // Cached reference to InfoCanvas animator for hiding standby label during recording
        private Animator? infoCanvasAnimator;
        private static readonly int IsRunningParam = Animator.StringToHash("IsRunning");

        public bool IsRecording => isRecording;

        /// <summary>
        /// The rig's stop receipt from the last stop (a JSON object), or null when that
        /// recording ran without a rig. Written to the session as rig_stop_receipt.json.
        /// </summary>
        public string? LastRigStopReceiptJson { get; private set; }
        public string? CurrentSessionDirectory => currentSessionDirectory;

        // RecordingState as an int so the HTTP thread can read it and flip
        // Recording -> Stopping the moment it accepts a stop request.
        private int state = (int)RecordingState.Idle;
        private long lastStopDurationMs = -1;

        /// <summary>Current lifecycle state. Safe to read from any thread.</summary>
        public RecordingState State => (RecordingState)System.Threading.Volatile.Read(ref state);

        /// <summary>Wall time of the last completed <see cref="StopRecording"/>; -1 before the first.</summary>
        public long LastStopDurationMs => System.Threading.Interlocked.Read(ref lastStopDurationMs);

        /// <summary>
        /// Marks a recording as stopping before the main thread gets to it, so status shows
        /// the stop at once. Safe to call from any thread; does nothing unless recording.
        /// </summary>
        public void MarkStopRequested()
        {
            System.Threading.Interlocked.CompareExchange(
                ref state, (int)RecordingState.Stopping, (int)RecordingState.Recording);
        }
        
        /// <summary>
        /// Gets the elapsed recording time in seconds.
        /// Returns 0 if not currently recording.
        /// </summary>
        public float RecordingDuration => isRecording ? Time.time - recordingStartTime : 0f;

        // The headset's CPU and GPU levels: what the runtime chose at start while a take arms,
        // records or stops, and SustainedLow between takes, so a headset waiting on its charger
        // runs cooler (2026-11-27: plugged headsets fell 5-19 points in 15 min idle at night).
        // The OS still raises the clocks under real load; the display rate is not touched.
        private OVRManager.ProcessorPerformanceLevel? busyCpuLevel;
        private OVRManager.ProcessorPerformanceLevel? busyGpuLevel;
        private bool? perfBusy;
        private float perfBusyUntil;

        /// <summary>A start arms over the next seconds: hold the busy levels that long at least.</summary>
        private const float PerfArmSeconds = 10f;

        private void ApplyPerfLevels(bool busy)
        {
            if (perfBusy == busy || busyCpuLevel is not { } cpu || busyGpuLevel is not { } gpu) return;
            perfBusy = busy;
            var idle = OVRManager.ProcessorPerformanceLevel.SustainedLow;
            OVRManager.suggestedCpuPerfLevel = busy ? cpu : idle;
            OVRManager.suggestedGpuPerfLevel = busy ? gpu : idle;
            var said = busy ? cpu + "/" + gpu + " (recording)" : idle + " (between takes)";
            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: CPU/GPU level {said}");
        }

        private void Start()
        {
            busyCpuLevel = OVRManager.suggestedCpuPerfLevel;
            busyGpuLevel = OVRManager.suggestedGpuPerfLevel;
            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: the runtime started at CPU/GPU level {busyCpuLevel}/{busyGpuLevel}");
            HideSavedBoundary();
            // Auto-discover body tracking loggers if not assigned in Inspector
            if (bodyTrackingLoggers == null || bodyTrackingLoggers.Length == 0)
            {
                bodyTrackingLoggers = FindObjectsByType<BodyTrackingLogger>(FindObjectsSortMode.None);
                if (bodyTrackingLoggers.Length > 0)
                {
                    Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Auto-discovered {bodyTrackingLoggers.Length} BodyTrackingLogger(s)");
                }
            }

            if (depthMapExporter != null)
            {
                depthMapExporter.IsExportEnabled = recordDepthMaps;
            }

            // Find InfoCanvas animator so we can hide the standby label when recording
            // starts from any source (rig, HTTP, toggle, calibration)
            var infoCanvas = GameObject.Find("InfoCanvas");
            if (infoCanvas != null)
            {
                infoCanvasAnimator = infoCanvas.GetComponent<Animator>();
            }

            // The on-device gate's camera self-test, only when adb left its request (sx#4210).
            StartCoroutine(CameraSelfTest.RunIfRequested(
                cameraProviders.OfType<VideoRecorderSurfaceProvider>().ToList(),
                () => State == RecordingState.Idle));

            // After the body loggers are discovered: the close-out lists the stop's own streams.
            // Sessions a killed process left without stream_manifest.json are closed out as
            // interrupted, so the rig's seal can judge them instead of waiting forever. Off the
            // main thread (it counts CSV rows); no recording is running yet at launch.
            var dataPath = Application.persistentDataPath;
            var streamFiles = CurrentStreams().Select(e => e.File).ToList(); // the stop's own list
            System.Threading.Tasks.Task.Run(() =>
            {
                var closed = SessionRecovery.CloseOut(dataPath, currentSessionDirectory, streamFiles,
                    (session, ex) => Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: could not close out {session}: {ex.Message}"));
                foreach (var session in closed)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: closed out interrupted session {session} (no stream manifest)");
                }
            });
        }

        /// <summary>
        /// Starts recording from all subsystems in the proper order. Throws
        /// <see cref="InvalidOperationException"/> — before any subsystem starts or a
        /// session directory exists — when a video provider cannot record its eye
        /// (<see cref="VideoRecorderSurfaceProvider.StartRefusal"/>): a session must
        /// not start without head video, and every remote start path reports the
        /// exception's message to its caller.
        /// </summary>
        public void StartRecording()
        {
            if (isRecording)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: Already recording!");
                return;
            }
            perfBusyUntil = Time.unscaledTime + PerfArmSeconds;
            ApplyPerfLevels(busy: true);

            if (CameraSelfTest.Running)
            {
                const string busy = "RecordingManager: refusing to start — the camera self-test (adb, scripts/device_smoke.sh) is recording";
                Debug.LogError($"[{Constants.LOG_TAG}] {busy}");
                throw new InvalidOperationException(busy);
            }

            foreach (var provider in cameraProviders)
            {
                if (provider is VideoRecorderSurfaceProvider videoProvider
                    && videoProvider.StartRefusal is string refusal)
                {
                    var message =
                        $"RecordingManager: refusing to start — {videoProvider.OutputVideoFileName} " +
                        $"cannot be recorded: {refusal}";
                    Debug.LogError($"[{Constants.LOG_TAG}] {message}");
                    throw new InvalidOperationException(message);
                }
            }

            // Without live head poses the HMD, controller, IMU and body CSVs come out
            // header-only while both cameras record, and the session is unusable.
            // Sample now: the monitor's last Update may predate a long main-thread stall.
            HeadTrackingMonitor.RefreshNow();
            if (HeadTrackingMonitor.StartRefusal is string trackingRefusal)
            {
                var message = $"RecordingManager: refusing to start — {trackingRefusal}";
                Debug.LogError($"[{Constants.LOG_TAG}] {message}");
                throw new InvalidOperationException(message);
            }

            // The wrist cameras and gripper encoders, when configured or plugged in: a session
            // that expects them never starts without them. POST /api/start-recording checks the
            // rig and reserves this session's name (the rig's episode_id); once this start has
            // OQC recording, it arms the rig, which anchors the episode inside this recording.
            // Any other start path finds nothing reserved and is refused. With no rig expected,
            // rigSession is null and nothing here changes the laptop-pod flow.
            var rig = RigCoordinator.Instance;
            var rigSession = rig is null ? null : rig.ReservedSession;
            if (rigSession == null && rig is not null && rig.IsExpected)
            {
                var rigRefused = new RigRefusedException(new RigRefusal("rig_not_armed",
                    "the wrist rig is configured or plugged in; start recording through POST /api/start-recording, which arms it"));
                Debug.LogError($"[{Constants.LOG_TAG}] {rigRefused.Message}");
                throw rigRefused;
            }
            LastRigStopReceiptJson = null;

            // Generate session directory name if needed
            if (rigSession != null || generateTimestampedDirectories)
            {
                var timestamp = rigSession ?? DateTime.Now.ToString("yyyyMMdd_HHmmss");
                currentSessionDirectory = timestamp;
                if (recordDepthMaps && depthMapExporter != null)
                {
                    depthMapExporter.DirectoryName = timestamp;
                }
                foreach (var provider in cameraProviders)
                {
                    provider.SetDataDirectoryName(timestamp);
                }
                foreach (var logger in poseLoggers)
                {
                    logger.DirectoryName = timestamp;
                }
                foreach (var logger in imuLoggers)
                {
                    logger.DirectoryName = timestamp;
                }
                foreach (var logger in bodyTrackingLoggers)
                {
                    logger.DirectoryName = timestamp;
                }
            }
            else
            {
                currentSessionDirectory = recordDepthMaps && depthMapExporter != null && !string.IsNullOrEmpty(depthMapExporter.DirectoryName)
                    ? depthMapExporter.DirectoryName
                    : "manual_session";

                foreach (var provider in cameraProviders)
                {
                    provider.SetDataDirectoryName(currentSessionDirectory);
                }
                foreach (var logger in poseLoggers)
                {
                    logger.DirectoryName = currentSessionDirectory;
                }
                foreach (var logger in imuLoggers)
                {
                    logger.DirectoryName = currentSessionDirectory;
                }
                foreach (var logger in bodyTrackingLoggers)
                {
                    logger.DirectoryName = currentSessionDirectory;
                }
            }

            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Starting recording session '{currentSessionDirectory}' ({CaptureDisplayRate.Describe()})");
            MainThreadFrames.Watch("start", 5);

            try
            {
                // Step 1: Update camera paths for new session
                // This ensures format info and images are written to the new directory
                foreach (var provider in cameraProviders)
                {
                    provider.PrepareRecordingSession();
                }

                // Step 2: Setup file writers and directories
                // (Depth and camera systems are already initialized from app start)
                if (depthMapExporter != null)
                {
                    depthMapExporter.IsExportEnabled = recordDepthMaps;
                    if (recordDepthMaps)
                    {
                        depthMapExporter.StartExport();
                    }
                }
                foreach (var logger in poseLoggers)
                {
                    logger.StartLogging();
                }
                foreach (var logger in imuLoggers)
                {
                    logger.StartLogging();
                }
                foreach (var logger in bodyTrackingLoggers)
                {
                    logger.StartLogging();
                }

                foreach (var provider in cameraProviders)
                {
                    provider.StartRecordingSession();
                }
            
                // Optional: Reset camera base time to sync with depth timestamps
                // Currently commented out as both use system monotonic clock
                // Uncomment if timestamp alignment issues occur
                // foreach (var provider in cameraProviders)
                // {
                //     provider.ResetBaseTime();
                // }

                // Step 3: Start synchronized capture
                // This begins the actual frame capture loop
                captureTimer.StartCapture();

                isRecording = true;
                System.Threading.Volatile.Write(ref state, (int)RecordingState.Recording);
                recordingStartTime = Time.time;
                Frames.Begin(MonotonicClock.Nanos(), GC.CollectionCount(0));
                StartTrackingOriginRecord();
                HeadTrackingMonitor.BeginRecording();

                // Hide the standby label (green instruction box) regardless of how recording was started
                infoCanvasAnimator?.SetBool(IsRunningParam, true);

                WriteVideoStartTime();
                DeviceInfo.WriteToSession(Path.Combine(Application.persistentDataPath, currentSessionDirectory ?? ""));

                onRecordingStarted?.Invoke();

                Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Recording started successfully");
                StartCaptureFailureWatch(currentSessionDirectory ?? "");
            }
            catch
            {
                // A later camera or the timer can throw with writers already open.
                // Block another start until the usual encoder drain completes.
                if (!isRecording)
                {
                    isRecording = true;
                    partialStart = true;
                    try { _ = StopRecordingAsync(); }
                    catch (Exception cleanup) { Debug.LogException(cleanup); }
                }
                if (rigSession != null && rig is not null)
                {
                    rig.Unreserve(rigSession);
                }
                throw;
            }
        }

        /// <summary>
        /// Stops recording from all subsystems in the proper order, without blocking Unity's
        /// main thread on the parts that wait (sx#4210): the rig's cutoff on its own worker (never
        /// waiting on an arming; no sx_rig call runs on Unity's thread), then on the main thread the capture timer, both
        /// eyes' exposure freeze, the CSV loggers, the stream manifest and the tracking origin;
        /// then on a worker thread with the JVM attached each eye's encoder drain and file
        /// close (7.5 s for the right eye on pod5 2026-11-15, which froze every pose, controller
        /// and body stream) and the rig's stop (bounded 5 s; the seal reads this session, so it
        /// runs after every OQC file is final); then back on the main thread the state turns
        /// Idle. <see cref="State"/> reads Stopping and <see cref="IsRecording"/> true until then.
        /// Returns the stop's completion; <see cref="LastStopDurationMs"/>,
        /// <see cref="LastStreamManifestJson"/> and <see cref="LastRigStopReceiptJson"/> are this
        /// stop's once it completes. Main thread only.
        /// </summary>
        public void StopRecording() => StopRecordingAsync();

        /// <inheritdoc cref="StopRecording"/>
        public System.Threading.Tasks.Task StopRecordingAsync()
        {
            if (!isRecording)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: Not currently recording!");
                return System.Threading.Tasks.Task.CompletedTask;
            }
            if (stopInFlight is { } running)
            {
                return running.Task;
            }

            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Stopping recording session");
            System.Threading.Volatile.Write(ref state, (int)RecordingState.Stopping);
            System.Threading.Interlocked.Increment(ref captureWatchGeneration); // the stop reports its own failures
            MainThreadFrames.Watch("stop", 10);

            var stopTimer = System.Diagnostics.Stopwatch.StartNew();
            var phases = new List<string>();
            long phaseStartMs = 0;
            void EndPhase(string phase)
            {
                var nowMs = stopTimer.ElapsedMilliseconds;
                lock (phases) phases.Add($"{phase}={nowMs - phaseStartMs}");
                phaseStartMs = nowMs;
            }
            // A phase timed on its own thread, beside others: its own duration, not the gap
            // since the last phase ended.
            void AddPhase(string phase, long durationMs)
            {
                lock (phases) phases.Add($"{phase}={durationMs}");
            }

            // Store directory name before resetting state
            // An incomplete start has no episode to seal or announce.
            string savedDirectory = partialStart ? string.Empty : currentSessionDirectory ?? string.Empty;
            var completion = new System.Threading.Tasks.TaskCompletionSource<bool>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            stopInFlight = completion;

            // The actual end of acquisition, before any drain or flush: the rig's cutoff first,
            // taken on its own worker, since sx_rig_request_stop waits on the rig lock (a detach
            // joining an encoder stream or a check holds it) and this thread pumps every pose,
            // body and head-camera frame. OQC's capture ends right after it, on this thread, so
            // the rig's window still ends first, as when the cutoff ran here. A rig still arming
            // (sx_rig_start_armed, seconds) is never waited on: the worker's stop waits for it,
            // and sx_rig_stop then ends its capture.
            var rig = RigCoordinator.Instance;
            var cutoffTask = partialStart || rig is null ? System.Threading.Tasks.Task.FromResult(true) : rig.RequestStopCutoff();
            if (cutoffTask.IsCompleted)
            {
                FinishStop(cutoffTask.Result);
            }
            else
            {
                pendingStopCutoff = cutoffTask.ContinueWith(
                    taken => mainThreadWork.Enqueue(() => FinishStop(taken.Result)),
                    System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously);
            }
            return completion.Task;

            // Main thread, once the rig's cutoff is taken: the rest of the stop.
            void FinishStop(bool cutoff)
            {
                pendingStopCutoff = null;
                var finishers = new List<(string name, Action finish)>();
                try
                {
                    EndPhase(cutoff ? "rig_cutoff" : "rig_cutoff_deferred");
                    captureTimer.StopCapture();
                    EndPhase("capture_timer");

                    // Freeze both camera exposure timelines before either encoder drains, so the
                    // second eye never records on while the first finalizes.
                    foreach (var provider in cameraProviders)
                    {
                        provider.RequestStopRecordingSession();
                        EndPhase($"request_stop:{provider.name}");
                    }
                    foreach (var provider in cameraProviders)
                    {
                        if (provider.BeginStopRecordingSession() is { } finish) finishers.Add((provider.name, finish));
                        EndPhase($"begin_stop:{provider.name}");
                    }

                    // Every CSV writer is closed first, then each is waited for: their drains run
                    // beside each other, so this thread waits for the slowest, not the sum.
                    if (recordDepthMaps && depthMapExporter != null) depthMapExporter.CloseWriters();
                    foreach (var logger in poseLoggers) logger.CloseWriter();
                    foreach (var logger in bodyTrackingLoggers) logger.CloseWriter();
                    EndPhase("close_writers");
                    if (recordDepthMaps && depthMapExporter != null)
                    {
                        depthMapExporter.StopExport();
                        EndPhase("depth");
                    }
                    foreach (var logger in poseLoggers)
                    {
                        logger.StopLogging();
                        EndPhase($"stop_logging:{logger.name}");
                    }
                    foreach (var logger in imuLoggers)
                    {
                        logger.StopLogging();
                        EndPhase($"stop_logging:{logger.name}");
                    }
                    foreach (var logger in bodyTrackingLoggers)
                    {
                        logger.StopLogging();
                        EndPhase($"stop_logging:{logger.name}");
                    }

                    if (!partialStart)
                    {
                        WriteStreamManifest(savedDirectory, Frames.End(GC.CollectionCount(0)));
                        EndPhase("stream_manifest");
                        WriteTrackingOriginRecord(savedDirectory);
                        EndPhase("tracking_origin");
                    }
                }
                catch (Exception ex)
                {
                    // A throw above leaves isRecording true; report "recording", not a stop that
                    // never finishes, so a retried stop is not mistaken for one in progress.
                    System.Threading.Volatile.Write(ref state, (int)RecordingState.Recording);
                    stopInFlight = null;
                    completion.TrySetException(ex);
                    throw;
                }
                var mainMs = stopTimer.ElapsedMilliseconds;
                EndPhase("main_thread");

                var dataPath = Application.persistentDataPath;
                var worker = new System.Threading.Thread(() =>
                {
                    string? receipt = null;
    #if UNITY_ANDROID && !UNITY_EDITOR
                    var attached = AndroidJNI.AttachCurrentThread() == 0;
    #endif
                    try
                    {
                        // The eyes are independent encoders with their own threads and files, so
                        // their finishers run beside each other, each on its own thread with the
                        // JVM attached (the Java stopRecording joins that eye's encoder output
                        // thread). In series they cost the sum: 2026-11-22, builds 76/77/84, each
                        // eye's stop_session median 5.5 s, the stop 11 s (OQC #44).
                        var finisherThreads = new List<System.Threading.Thread>(finishers.Count);
                        foreach (var (name, finish) in finishers)
                        {
                            var finisher = new System.Threading.Thread(() =>
                            {
    #if UNITY_ANDROID && !UNITY_EDITOR
                                var finisherAttached = AndroidJNI.AttachCurrentThread() == 0;
    #endif
                                var finisherTimer = System.Diagnostics.Stopwatch.StartNew();
                                try { finish(); }
                                catch (Exception ex) { Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: {name} stop failed: {ex}"); }
                                finally
                                {
                                    AddPhase($"stop_session:{name}", finisherTimer.ElapsedMilliseconds);
    #if UNITY_ANDROID && !UNITY_EDITOR
                                    if (finisherAttached) AndroidJNI.DetachCurrentThread();
    #endif
                                }
                            }) { IsBackground = true, Name = $"RecordingStop-{name}" };
                            finisherThreads.Add(finisher);
                            finisher.Start();
                        }
                        foreach (var finisher in finisherThreads) finisher.Join();
                        EndPhase("stop_sessions"); // wall time of all finishers together
                        // Last: the rig's seal reads this session, so every OQC file is final first.
                        if (!partialStart) receipt = StopRig(dataPath, savedDirectory);
                        EndPhase("rig");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: stop worker failed: {ex}");
                    }
                    finally
                    {
    #if UNITY_ANDROID && !UNITY_EDITOR
                        if (attached) AndroidJNI.DetachCurrentThread();
    #endif
                        mainThreadWork.Enqueue(() => CompleteStop(savedDirectory, receipt, stopTimer, mainMs, phases, completion));
                    }
                }) { IsBackground = true, Name = "RecordingStop" };
                stopWorker = worker;
                worker.Start();
            }
        }

        /// <summary>Main thread, once the stop worker is done: the recording reads Idle.</summary>
        private void CompleteStop(string savedDirectory, string? receipt, System.Diagnostics.Stopwatch stopTimer,
            long mainMs, List<string> phases, System.Threading.Tasks.TaskCompletionSource<bool> completion)
        {
            LastRigStopReceiptJson = receipt;
            // A failed rig episode, or a camera that failed mid-episode, already buzzed when it
            // failed; a clean one chimes stop.
            var cameraFailed = (CaptureFailed is { } failedCamera && failedCamera.session == savedDirectory)
                || (HeadVideoStalled is { } stalled && stalled.session == savedDirectory);
            if (receipt != null && RigCoordinator.Instance is { } rigForCue && !RigStatusJson.StopFailed(receipt) && !cameraFailed)
            {
                rigForCue.Cue(RigCues.Cue.Stop, "recording stopped");
            }

            HeadTrackingMonitor.EndRecording();
            partialStart = false;
            isRecording = false;
            recordingStartTime = 0f;
            currentSessionDirectory = null;
            stopInFlight = null;
            stopWorker = null;

            var stopMs = stopTimer.ElapsedMilliseconds;
            System.Threading.Interlocked.Exchange(ref lastStopDurationMs, stopMs);
            System.Threading.Volatile.Write(ref state, (int)RecordingState.Idle);
            string phaseList;
            lock (phases) phaseList = string.Join(", ", phases);
            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: StopRecording took {stopMs} ms, {mainMs} ms of it on the main thread ({phaseList})");

            // Show the standby label again now that recording has stopped
            infoCanvasAnimator?.SetBool(IsRunningParam, false);

            // Wait for video finalization on a background thread, then fire events
            if (!string.IsNullOrEmpty(savedDirectory))
            {
                if (stopCoroutine != null)
                    StopCoroutine(stopCoroutine);
                stopCoroutine = StartCoroutine(WaitForFinalizationThenNotify(savedDirectory));
            }
            else
            {
                Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Recording stopped (no session directory)");
            }
            completion.TrySetResult(true);
        }

        // ── A head camera failing mid-episode (sx#4210) ──

        // Bumped by every start and stop: a watch whose generation is gone exits.
        private int captureWatchGeneration;

        /// <summary>
        /// The session whose head camera failed mid-episode, with the failure, or null. Set on
        /// the main thread when the watch reports, before <see cref="CameraFailed"/> runs; kept
        /// until the next start.
        /// </summary>
        public (string session, CaptureFailure failure)? CaptureFailed { get; private set; }

        /// <summary>
        /// Main thread, once per recording whose head camera failed while it recorded (the
        /// recording is still running): the HTTP controller buzzes, shows the notice and stops it
        /// as failed through the stop path.
        /// </summary>
        public event Action<string, CaptureFailure>? CameraFailed;

        // This session's watch, polled from Update on the main thread; null while none records.
        private (CaptureFailureWatch watch, int generation, string session)? captureWatch;
        private float nextCaptureWatchPollAt;

        // ── A head camera stalling mid-episode (OQC#44) ──

        /// <summary>
        /// The session whose head camera stalled mid-episode (a gap the seal is certain to refuse),
        /// with the stall, or null. Set on the main thread when the watch reports, before
        /// <see cref="HeadVideoGapped"/> runs; kept until the next start.
        /// </summary>
        public (string session, HeadVideoGap gap)? HeadVideoStalled { get; private set; }

        /// <summary>
        /// Main thread, once per recording whose head camera stalled while it recorded (the recording
        /// is still running): the HTTP controller buzzes, shows the seal's notice now and stops it as
        /// failed through the stop path, instead of the collector recording on for minutes to a refusal.
        /// </summary>
        public event Action<string, HeadVideoGap>? HeadVideoGapped;

        // This session's stall watch, polled with the failure watch; null while none records.
        private (HeadVideoGapWatch watch, int generation, string session)? gapWatch;
        private readonly System.Diagnostics.Stopwatch recordingClock = new();

        /// <summary>
        /// Arms the poll of both eyes' recorders for their first failure (<see cref="CaptureFailureWatch"/>),
        /// at ~4 Hz from <see cref="Update"/>, on Unity's main thread: one JNI call per eye
        /// (sx#4210). Build 75 polled from a worker thread; the JNI objects are touched only from
        /// the main thread, or through <see cref="JniObject"/> on a thread attached to the JVM.
        /// </summary>
        private void StartCaptureFailureWatch(string session)
        {
            CaptureFailed = null;
            HeadVideoStalled = null;
            var generation = System.Threading.Interlocked.Increment(ref captureWatchGeneration);
            var providers = cameraProviders.OfType<VideoRecorderSurfaceProvider>().ToArray();
            var eyes = providers
                .Select(p => (p.OutputVideoFileName, (Func<string?>)p.PollCaptureError)).ToArray();
            captureWatch = eyes.Length == 0 ? null : (new CaptureFailureWatch(eyes), generation, session);
            recordingClock.Restart();
            var counters = providers
                .Select(p => (p.OutputVideoFileName, (Func<HeadVideoSample?>)(() => p.PollHeadVideo(recordingClock.ElapsedMilliseconds)))).ToArray();
            gapWatch = counters.Length == 0 ? null : (new HeadVideoGapWatch(counters), generation, session);
            nextCaptureWatchPollAt = Time.realtimeSinceStartup + CaptureFailureWatch.PollIntervalMs / 1000f;
        }

        /// <summary>Main thread, from Update: one poll when due; the watch ends with its generation.</summary>
        private void PollCaptureWatch()
        {
            if (captureWatch is not { } armed)
            {
                gapWatch = null;
                return;
            }
            if (System.Threading.Volatile.Read(ref captureWatchGeneration) != armed.generation
                || State != RecordingState.Recording)
            {
                captureWatch = null;
                gapWatch = null;
                return;
            }
            if (Time.realtimeSinceStartup < nextCaptureWatchPollAt) return;
            nextCaptureWatchPollAt = Time.realtimeSinceStartup + CaptureFailureWatch.PollIntervalMs / 1000f;
            if (armed.watch.Poll() is { } failure)
            {
                captureWatch = null;
                gapWatch = null;
                Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: {failure.Describe()}");
                OnCaptureFailure(armed.generation, armed.session, failure);
                return;
            }
            if (gapWatch is { } stalls && stalls.generation == armed.generation && stalls.watch.Poll() is { } gap)
            {
                gapWatch = null;
                Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: {gap.Describe()}");
                if (System.Threading.Volatile.Read(ref captureWatchGeneration) != stalls.generation
                    || State != RecordingState.Recording || currentSessionDirectory != stalls.session)
                {
                    return;
                }
                HeadVideoStalled = (stalls.session, gap);
                HeadVideoGapped?.Invoke(stalls.session, gap);
            }
        }

        private void OnCaptureFailure(int generation, string session, CaptureFailure failure)
        {
            if (System.Threading.Volatile.Read(ref captureWatchGeneration) != generation
                || State != RecordingState.Recording || currentSessionDirectory != session)
            {
                Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: {failure.Eye} failure arrived after '{session}' stopped; the stop reports it");
                return;
            }
            CaptureFailed = (session, failure);
            CameraFailed?.Invoke(session, failure);
        }

        // The stop that runs (worker started, completion not yet applied); null otherwise.
        private System.Threading.Tasks.TaskCompletionSource<bool>? stopInFlight;
        private System.Threading.Thread? stopWorker;
        // The stop waiting for the rig's cutoff (its main-thread half queued once taken), or null.
        private System.Threading.Tasks.Task? pendingStopCutoff;
        // Work a worker hands back to Unity's main thread, run in Update.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> mainThreadWork = new();

        private void Update()
        {
            while (mainThreadWork.TryDequeue(out var work))
            {
                try { work(); }
                catch (Exception ex) { Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: main-thread work failed: {ex}"); }
            }
            PollCaptureWatch();
            ApplyPerfLevels(isRecording || Time.unscaledTime < perfBusyUntil);
            MainThreadFrames.Frame(Time.unscaledDeltaTime);
            if (Frames.Frame(MonotonicClock.Nanos(), GC.CollectionCount(0)) is string slow)
                Debug.LogWarning($"[{Constants.LOG_TAG}] {slow}");
        }

        /// <summary>The take's main-thread watchdog (every frame over 100 ms, into the stream manifest).</summary>
        public static readonly FrameWatchdog Frames = new();

        private IEnumerator WaitForFinalizationThenNotify(string savedDirectory)
        {
            // Yield until all video providers finish background finalization
            bool anyFinalizing = true;
            while (anyFinalizing)
            {
                anyFinalizing = false;
                foreach (var provider in cameraProviders)
                {
                    if (provider is VideoRecorderSurfaceProvider vp && vp.IsFinalizingVideo)
                    {
                        anyFinalizing = true;
                        break;
                    }
                }
                if (anyFinalizing)
                    yield return null;
            }

            onRecordingSaved?.Invoke(savedDirectory);
            ValidateSavedSession(savedDirectory);

            Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: Recording stopped successfully. Files saved to '{savedDirectory}'");
            stopCoroutine = null;
        }

        /// <summary>
        /// Toggle recording on/off. Useful for UI buttons.
        /// </summary>
        public void ToggleRecording()
        {
            if (isRecording)
                StopRecording();
            else
                StartRecording();
        }

        private void OnValidate()
        {
            // Validate required references in editor
            if (recordDepthMaps && depthMapExporter == null)
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: recordDepthMaps is enabled but DepthMapExporter is missing!");
            
            if (cameraProviders == null || cameraProviders.Length == 0)
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: No camera surface providers assigned!");
            
            if (poseLoggers == null || poseLoggers.Length == 0)
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: No PoseLoggers assigned! Add HMD, controllers, etc.");
            
            if (captureTimer == null)
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: Missing CaptureTimer reference!");
        }

        private void OnApplicationQuit()
        {
            // Unity calls this on every object before destroying any, so the stop below still
            // sees every logger alive; OnDestroy's stop is the fallback when it is skipped.
            recordingPauseStartTime = null;
            StopForTeardown("OnApplicationQuit");
        }

        /// <summary>
        /// Contextual boundaryless (sx#7274): the app runs over the room-scale boundary saved once per
        /// headset and room, so its floor is the one a technician confirmed, and asks Horizon OS to hide
        /// that boundary's walls. Passthrough is always on in this app, which the OS requires before it
        /// hides them; OVRManager repeats the request every frame until the OS agrees.
        /// </summary>
        private void HideSavedBoundary()
        {
            var manager = OVRManager.instance;
            if (manager == null)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: no OVRManager, so the boundary stays visible");
                return;
            }

            manager.shouldBoundaryVisibilityBeSuppressed = true;
            OVRManager.BoundaryVisibilityChanged += OnBoundaryVisibilityChanged;
        }

        private void OnBoundaryVisibilityChanged(OVRPlugin.BoundaryVisibility visibility)
        {
            var line = $"[{Constants.LOG_TAG}] RecordingManager: boundary {visibility}";
            if (visibility == OVRPlugin.BoundaryVisibility.Suppressed)
            {
                Debug.Log(line);
            }
            else
            {
                Debug.LogWarning($"{line}; the OS shows the boundary walls again");
            }
        }

        private void OnDestroy()
        {
            OVRManager.BoundaryVisibilityChanged -= OnBoundaryVisibilityChanged;
            recordingPauseStartTime = null; // Clear any pending grace period on destroy.

            if (isRecording)
            {
                StopForTeardown("OnDestroy");
            }
            else if (stopCoroutine != null)
            {
                // A finalization coroutine from a prior StopRecording() is still waiting.
                // The bg thread will finish on its own; fire the events synchronously now
                // since the coroutine won't survive OnDestroy.
                // (savedDirectory was already cleared, so nothing further to do — the bg
                //  thread's PollVideoFinalization will still log its result.)
                stopCoroutine = null;
            }
        }

        /// <summary>
        /// Safety: ensure recording stops on teardown. Can't rely on the coroutine since
        /// Unity is tearing down — do a synchronous stop and validate immediately. Native
        /// encoder stop/finalization is synchronous, and the bg poll is just a verification
        /// safety net, so skipping it here is fine.
        /// </summary>
        private void DrainTeardownWork()
        {
            while (mainThreadWork.TryDequeue(out var work))
            {
                try { work(); }
                catch (Exception ex) { Debug.LogError($"[{Constants.LOG_TAG}] RecordingManager: teardown work failed: {ex}"); }
            }
        }

        /// <summary>
        /// The longest Unity's thread waits for a stop at quit or destroy. Android counts a main
        /// thread held 5 s as an ANR; the waits here were 3 s, 22 s and 8 s in series, and the
        /// camera's Java stop ran on this thread too. The stop runs as a press's does (the
        /// cutoff and the encoder drains and the rig's stop on workers, which go on after this
        /// returns while the process lives); a rig stop that never lands is settled as an
        /// interrupted attempt when the rig next opens.
        /// </summary>
        internal static readonly TimeSpan TeardownBound = TimeSpan.FromSeconds(1);

        private void StopForTeardown(string reason)
        {
            var until = DateTime.UtcNow + TeardownBound;
            TimeSpan Left()
            {
                var left = until - DateTime.UtcNow;
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
            if (stopInFlight == null && isRecording)
            {
                Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: {reason} while recording; stopping as a press does, waiting at most {TeardownBound.TotalSeconds:F0} s.");
                // The same stop as a press: the rig's cutoff on its worker, then this thread's
                // part (capture timer, exposure freeze, loggers, manifest, tracking origin),
                // then the encoder drains and the rig's stop on a worker.
                StopRecordingAsync();
            }
            else if (stopInFlight != null)
            {
                Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: {reason} while a stop runs; waiting at most {TeardownBound.TotalSeconds:F0} s.");
            }
            else
            {
                return;
            }
            // Update will not run again: apply what is queued here. A cutoff still waiting
            // gets the bound, then the main-thread half runs and starts its worker.
            pendingStopCutoff?.Wait(Left());
            DrainTeardownWork();
            if (stopWorker is { } worker && !worker.Join(Left()))
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: {reason}: the stop's worker still drains the encoders and stops the rig after {TeardownBound.TotalSeconds:F0} s; quitting on");
            }
            DrainTeardownWork();
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            if (pauseStatus)
            {
                // App is pausing. Don't stop immediately — brief pauses (proximity sensor
                // misfire, system overlay, Guardian glitch) should not kill the recording.
                // Record the real-world timestamp and decide on resume.
                if (isRecording)
                {
                    recordingPauseStartTime = DateTime.UtcNow;
                    Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: App paused during recording — grace period is {PauseGraceSeconds}s.");
                }
            }
            else
            {
                // App is resuming. Decide whether the pause was long enough to warrant stopping.
                if (recordingPauseStartTime.HasValue)
                {
                    var elapsed = (DateTime.UtcNow - recordingPauseStartTime.Value).TotalSeconds;
                    recordingPauseStartTime = null;

                    if (!isRecording)
                    {
                        // Recording was stopped by another path (e.g., the rig or the HTTP server stopped it).
                        return;
                    }

                    if (elapsed > PauseGraceSeconds)
                    {
                        Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: App was paused for {elapsed:F1}s (> {PauseGraceSeconds}s grace) — stopping recording.");
                        StopRecordingForInterruption("extended_pause");
                    }
                    else
                    {
                        Debug.Log($"[{Constants.LOG_TAG}] RecordingManager: App resumed after {elapsed:F1}s (within grace period) — recording continues.");
                    }
                }
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            // Do NOT stop recording on focus loss. On Quest, focus loss is frequent
            // (guardian boundary, quick settings, notifications) and the camera keeps
            // delivering frames. Only OnApplicationPause (headset removal, app switch)
            // requires stopping the recording.
        }

        private void StopRecordingForInterruption(string reason)
        {
            if (!isRecording)
            {
                return;
            }

            Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: App interruption ({reason}) during recording; forcing stop to finalize files.");
            StopRecording();
        }

        /// <summary>
        /// Stops the rig's episode, if one ran, and writes its receipt into the session.
        /// Never throws: a rig that fails to stop reports it in the receipt. Returns the
        /// receipt (null when no rig episode ran). Any thread.
        /// </summary>
        private static string? StopRig(string dataPath, string sessionDirectoryName)
        {
            var rig = RigCoordinator.Instance;
            var receipt = rig is null ? null : rig.StopEpisode(sessionDirectoryName);
            if (receipt == null || string.IsNullOrEmpty(sessionDirectoryName))
            {
                return receipt;
            }
            try
            {
                var sessionDir = Path.Join(dataPath, sessionDirectoryName);
                Directory.CreateDirectory(sessionDir);
                File.WriteAllText(Path.Join(sessionDir, RigStopReceiptFileName), receipt);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{Constants.LOG_TAG}] Failed to write {RigStopReceiptFileName}: {ex.Message}");
            }
            return receipt;
        }

        private void WriteVideoStartTime()
        {
            // Back-compat anchor for the primary stream (the first video provider in
            // `cameraProviders`). Per-stream start/stop stamps — including the monotonic
            // ones used for cross-stream alignment — live in each provider's own metadata
            // JSON, which is the file to read when more than one camera is recording.
            long videoStartMs = 0;
            foreach (var provider in cameraProviders)
            {
                if (provider is VideoRecorderSurfaceProvider videoProvider
                    && videoProvider.VideoStartUnixTimeMs > 0)
                {
                    videoStartMs = videoProvider.VideoStartUnixTimeMs;
                    break;
                }
            }

            if (videoStartMs <= 0)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] No video start timestamp available");
                return;
            }

            var filePath = Path.Combine(
                Application.persistentDataPath,
                currentSessionDirectory ?? "",
                "video_start_time.txt"
            );
            // On the pool: this runs right after the capture starts, and a main thread held on
            // the disk then stalls the first camera and body frames.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    File.WriteAllText(filePath, videoStartMs.ToString());
                    Debug.Log($"[{Constants.LOG_TAG}] Wrote video_start_time.txt: {videoStartMs}ms");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[{Constants.LOG_TAG}] Failed to write video_start_time.txt: {ex.Message}");
                }
            });
        }

        private void ValidateSavedSession(string sessionDirectoryName)
        {
            try
            {
                var sessionDir = Path.Join(Application.persistentDataPath, sessionDirectoryName);

                // Every video provider in the session must have produced a usable file —
                // with more than one camera stream recording, a single healthy MP4 is not
                // enough to call the session good.
                var videoOk = true;
                var videoReport = string.Empty;
                foreach (var provider in cameraProviders)
                {
                    if (provider is VideoRecorderSurfaceProvider videoProvider)
                    {
                        var videoPath = Path.Join(sessionDir, videoProvider.OutputVideoFileName);
                        var timestampPath = Path.Join(
                            sessionDir,
                            videoProvider.FrameTimestampsFileName
                        );
                        var videoBytes = File.Exists(videoPath) ? new FileInfo(videoPath).Length : 0L;
                        var timestampBytes = File.Exists(timestampPath)
                            ? new FileInfo(timestampPath).Length
                            : 0L;
                        if (
                            videoBytes < MinExpectedVideoBytes
                            || timestampBytes < MinExpectedTimestampBytes
                        )
                        {
                            videoOk = false;
                        }

                        videoReport +=
                            $" {videoProvider.OutputVideoFileName}={videoBytes}B" +
                            $" {videoProvider.FrameTimestampsFileName}={timestampBytes}B";
                    }
                }

                var trackingOriginPath = Path.Join(sessionDir, TrackingOriginFileName);
                var trackingOriginOk =
                    File.Exists(trackingOriginPath)
                    && new FileInfo(trackingOriginPath).Length > 0;

                var motionOk = false;
                foreach (var fileName in MotionFileNames)
                {
                    var motionPath = Path.Join(sessionDir, fileName);
                    if (!File.Exists(motionPath))
                    {
                        continue;
                    }

                    if (new FileInfo(motionPath).Length > 0)
                    {
                        motionOk = true;
                        break;
                    }
                }

                if (videoOk && motionOk && trackingOriginOk)
                {
                    return;
                }

                Debug.LogWarning(
                    $"[{Constants.LOG_TAG}] RecordingManager: Session integrity warning for '{sessionDirectoryName}'. " +
                    $"videos:{videoReport}, has_motion_stream={motionOk}, " +
                    $"has_tracking_origin={trackingOriginOk}"
                );
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] RecordingManager: Failed to validate session '{sessionDirectoryName}': {ex.Message}");
            }
        }

        private void StartTrackingOriginRecord()
        {
            TrySubscribeToRecenterEvents();
            var manager = OVRManager.instance;
            var runtimeOrigin = OVRPlugin.GetTrackingOriginType().ToString();
            var floor = ReadFloorReference();
            var floorLine = $"[{Constants.LOG_TAG}] RecordingManager: floor for '{currentSessionDirectory}': {floor}";
            if (floor.Doubt is string doubt)
            {
                Debug.LogWarning($"{floorLine}; {doubt}");
            }
            else
            {
                Debug.Log(floorLine);
            }

            trackingOriginSession = new TrackingOriginSession
            {
                schema = "openquest.tracking_origin/v1",
                configured_origin = manager != null
                    ? manager.trackingOriginType.ToString()
                    : "Unknown",
                runtime_origin_at_start = runtimeOrigin,
                runtime_origin_at_stop = runtimeOrigin,
                allow_recenter = manager != null && manager.AllowRecenter,
                floor_height_reference = IsFloorReferenced(runtimeOrigin)
                    ? "quest_runtime_calibrated_floor"
                    : "not_floor_referenced",
                recording_start_unix_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                recording_start_mono_ns = MonotonicClock.Nanos(),
                recenter_count_at_start = OVRPlugin.GetLocalTrackingSpaceRecenterCount(),
                recenter_count_at_stop = OVRPlugin.GetLocalTrackingSpaceRecenterCount(),
                recenter_events = new List<TrackingOriginRecenterEvent>(),
                boundary_configured = floor.BoundaryConfigured,
                play_area_width_m = floor.PlayAreaWidthMeters,
                play_area_depth_m = floor.PlayAreaDepthMeters,
                head_height_tracked = floor.HeadHeightMeters.HasValue,
                head_height_at_start_m = floor.HeadHeightMeters ?? 0f,
                boundary_hidden = manager != null && manager.isBoundaryVisibilitySuppressed,
            };
        }

        /// <summary>The boundary and the head's height, read as PoseLogger reads hmd_poses.csv.</summary>
        private static FloorReference ReadFloorReference()
        {
            var playArea = OVRPlugin.GetBoundaryDimensions(OVRPlugin.BoundaryType.PlayArea);
            return new FloorReference(
                OVRPlugin.GetBoundaryConfigured(),
                playArea.x,
                playArea.z,
                OVRPlugin.GetNodePositionTracked(OVRPlugin.Node.Head)
                    ? OVRPlugin.GetNodePoseStateImmediate(OVRPlugin.Node.Head).Pose.Position.y
                    : (float?)null
            );
        }

        private void OnTrackingOriginRecentered()
        {
            if (!isRecording || trackingOriginSession == null)
            {
                return;
            }

            trackingOriginSession.recenter_events.Add(
                new TrackingOriginRecenterEvent
                {
                    unix_time_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    mono_time_ns = MonotonicClock.Nanos(),
                    recenter_count = OVRPlugin.GetLocalTrackingSpaceRecenterCount(),
                    runtime_origin = OVRPlugin.GetTrackingOriginType().ToString(),
                }
            );
        }

        private const string StreamManifestFileName = "stream_manifest.json";

        /// <summary>
        /// JSON array of per-stream entries ({"file","rows","stats"}) from the last stop,
        /// the same array written as "streams" in stream_manifest.json. Null until a stop
        /// produced one.
        /// </summary>
        public string? LastStreamManifestJson { get; private set; }

        /// <summary>
        /// Writes stream_manifest.json with the row count of every CSV stream. Must run after
        /// the loggers are stopped so the counts are final. A stream with 0 rows means the
        /// source never produced data (e.g. a frozen OVR pose stream). Never throws.
        /// Loggers are tested with <c>is null</c>, not Unity's <c>== null</c>: on an app exit
        /// (HOME, then the OS ends the activity) Unity may destroy a logger before this
        /// manager's OnDestroy writes the manifest, and a destroyed component compares equal
        /// to null although its stopped row count and stats are still readable — which is
        /// how imu.csv went missing from the manifest.
        /// </summary>
        private void WriteStreamManifest(string sessionDirectoryName, string? mainThreadJson)
        {
            LastStreamManifestJson = null;
            try
            {
                var entries = CurrentStreams();
                var emptyStreams = entries.Where(e => e.Rows == 0).Select(e => e.File).ToList();
                var streamsJson = StreamManifest.StreamsJson(entries);
                LastStreamManifestJson = streamsJson;

                if (emptyStreams.Count > 0)
                {
                    Debug.LogWarning(
                        $"[{Constants.LOG_TAG}] RecordingManager: stream(s) wrote 0 rows: {string.Join(", ", emptyStreams)}. " +
                        "The tracking source produced no new samples during the recording."
                    );
                }

                if (string.IsNullOrEmpty(sessionDirectoryName))
                {
                    return;
                }

                var sessionDir = Path.Join(Application.persistentDataPath, sessionDirectoryName);
                Directory.CreateDirectory(sessionDir);
                File.WriteAllText(
                    Path.Join(sessionDir, StreamManifestFileName),
                    StreamManifest.Document(streamsJson, null, mainThreadJson)
                );
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"[{Constants.LOG_TAG}] Failed to write {StreamManifestFileName}: {ex.Message}"
                );
            }
        }

        /// <summary>
        /// Every CSV stream a stop lists, in the manifest's order: pose loggers, IMU loggers,
        /// body loggers. Loggers are tested with <c>is null</c>, not Unity's <c>== null</c> (see
        /// <see cref="WriteStreamManifest"/>). The launch close-out lists the same files.
        /// </summary>
        private List<StreamEntry> CurrentStreams()
        {
            var entries = new List<StreamEntry>();
            foreach (var logger in poseLoggers ?? Array.Empty<PoseLogger>())
                if (logger is not null) entries.Add(new StreamEntry(logger.FileName, logger.RowsWritten, logger.StatsJson()));
            foreach (var logger in imuLoggers ?? Array.Empty<IMULogger>())
                if (logger is not null) entries.Add(new StreamEntry(logger.FileName, logger.RowsWritten, logger.StatsJson()));
            foreach (var logger in bodyTrackingLoggers ?? Array.Empty<BodyTrackingLogger>())
                if (logger is not null) entries.Add(new StreamEntry(logger.FileName, logger.RowsWritten, logger.StatsJson()));
            return entries;
        }

        private static string EscapeJson(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private void WriteTrackingOriginRecord(string sessionDirectoryName)
        {
            try
            {
                if (trackingOriginSession == null || string.IsNullOrEmpty(sessionDirectoryName))
                {
                    return;
                }

                trackingOriginSession.recording_stop_unix_ms =
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                trackingOriginSession.recording_stop_mono_ns = MonotonicClock.Nanos();
                trackingOriginSession.runtime_origin_at_stop =
                    OVRPlugin.GetTrackingOriginType().ToString();
                trackingOriginSession.recenter_count_at_stop =
                    OVRPlugin.GetLocalTrackingSpaceRecenterCount();

                var sessionDir = Path.Join(
                    Application.persistentDataPath,
                    sessionDirectoryName
                );
                Directory.CreateDirectory(sessionDir);
                File.WriteAllText(
                    Path.Join(sessionDir, TrackingOriginFileName),
                    JsonUtility.ToJson(trackingOriginSession, true)
                );
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"[{Constants.LOG_TAG}] Failed to write {TrackingOriginFileName}: {ex.Message}"
                );
            }
            finally
            {
                trackingOriginSession = null;
                UnsubscribeFromRecenterEvents();
            }
        }

        private void TrySubscribeToRecenterEvents()
        {
            if (recenterEventSubscribed || OVRManager.display == null)
            {
                return;
            }
            OVRManager.display.RecenteredPose += OnTrackingOriginRecentered;
            recenterEventSubscribed = true;
        }

        private void UnsubscribeFromRecenterEvents()
        {
            if (!recenterEventSubscribed || OVRManager.display == null)
            {
                return;
            }
            OVRManager.display.RecenteredPose -= OnTrackingOriginRecentered;
            recenterEventSubscribed = false;
        }

        private static bool IsFloorReferenced(string origin)
        {
            return origin == "FloorLevel" || origin == "Stage";
        }

        [Serializable]
        private sealed class TrackingOriginSession
        {
            public string schema = string.Empty;
            public string configured_origin = string.Empty;
            public string runtime_origin_at_start = string.Empty;
            public string runtime_origin_at_stop = string.Empty;
            public bool allow_recenter;
            public string floor_height_reference = string.Empty;
            public long recording_start_unix_ms;
            public long recording_stop_unix_ms;
            public long recording_start_mono_ns;
            public long recording_stop_mono_ns;
            public int recenter_count_at_start;
            public int recenter_count_at_stop;
            public List<TrackingOriginRecenterEvent> recenter_events = new();
            public bool boundary_configured;
            public float play_area_width_m;
            public float play_area_depth_m;
            public bool head_height_tracked;
            public float head_height_at_start_m;
            public bool boundary_hidden;
        }

        [Serializable]
        private sealed class TrackingOriginRecenterEvent
        {
            public long unix_time_ms;
            public long mono_time_ns;
            public int recenter_count;
            public string runtime_origin = string.Empty;
        }
    }

    /// <summary>
    /// The longest Unity main-thread frame over a window opened by a start or a stop, logged
    /// once when the window closes ("main thread: longest frame N ms ..."). A blocked main
    /// thread stops every pose, controller and body stream and ages the tracking sample the rig
    /// judges a start by (sx#4210), so each start and stop says how long its worst frame was.
    /// <see cref="Watch"/> from any thread; <see cref="Frame"/> from RecordingManager.Update.
    /// </summary>
    public static class MainThreadFrames
    {
        private static readonly object Gate = new();
        private static string? label;
        private static long sinceTicks;
        private static long untilTicks;
        private static double longestMs;
        private static int frames;

        /// <summary>Opens (or widens) the window for <paramref name="seconds"/> from now.</summary>
        public static void Watch(string what, double seconds)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var until = now + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);
            lock (Gate)
            {
                if (label == null)
                {
                    label = what;
                    sinceTicks = now;
                    longestMs = 0;
                    frames = 0;
                }
                else if (!label.EndsWith(what, StringComparison.Ordinal))
                {
                    label += " + " + what;
                }
                if (until > untilTicks) untilTicks = until;
            }
        }

        /// <summary>One main-thread frame of <paramref name="deltaSeconds"/> (unscaled).</summary>
        public static void Frame(float deltaSeconds)
        {
            string? done = null;
            lock (Gate)
            {
                if (label == null) return;
                frames++;
                if (deltaSeconds * 1000.0 > longestMs) longestMs = deltaSeconds * 1000.0;
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now < untilTicks) return;
                done = $"main thread: longest frame {longestMs:F0} ms over {frames} frames in the " +
                    $"{(now - sinceTicks) / (double)System.Diagnostics.Stopwatch.Frequency:F1} s from {label}";
                label = null;
                untilTicks = 0;
            }
            Debug.Log($"[{Constants.LOG_TAG}] {done}");
        }
    }
}
