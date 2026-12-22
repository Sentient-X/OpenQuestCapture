# nullable enable

using System.Collections.Generic;
using UnityEngine;
using RealityLog.Common;

namespace RealityLog.Camera
{
    public class CameraSessionManager : MonoBehaviour
    {
        private const string CAMEAR_SESSION_MANAGER_CLASS_NAME = "com.samusynth.questcamera.core.CameraSessionManager";

        private const string REGISTER_SURFACE_PROVIDER_METHOD_NAME = "registerSurfaceProvider";
        private const string SET_CAPTURE_TEMPLATE_METHOD_NAME = "setCaptureTemplateFromString";
        private const string OPEN_CAMERA_METHOD_NAME = "openCamera";
        private const string IS_OPEN_METHOD_NAME = "isOpen";
        private const string CLOSE_METHOD_NAME = "close";

        [SerializeField] private CameraPermissionManager cameraPermissionManager = default!;
        [SerializeField] private List<SurfaceProviderBase> surfaceProviders = new();
        [SerializeField] private CameraPosition cameraPosition = CameraPosition.Left;
        [SerializeField] private CameraUseCase useCase = CameraUseCase.STILL_CAPTURE;

        public AndroidJavaObject? SessionManagerJavaInstance { get; private set; }
        public bool IsSessionOpen
        {
            get
            {
#if UNITY_ANDROID
                return SessionManagerJavaInstance?.Call<bool>(IS_OPEN_METHOD_NAME) ?? false;
#else
                return false;
#endif
            }
        }
        
        private Coroutine? resumeCoroutine;
        private const float RESUME_DELAY = 0.5f; // Wait 0.5s before reopening to avoid rapid pause/resume cycles

        // A pause this short keeps the camera session open. Android pauses the activity for a
        // few milliseconds to hand it each USB_DEVICE_ATTACHED intent (the manifest's rig device
        // filter), so a gripper encoder or wrist camera re-enumerating mid-take used to close
        // both head cameras and reopen them after RESUME_DELAY: both eyes dark for 0.5-0.9 s
        // (65 of 3,008 floor takes, 21-22 Dec 2026, 3x as often while the headset charged).
        // A longer pause (headset off, app switch) still closes and reopens as before, and a
        // session the OS disconnected during a short pause (IsSessionOpen false) is reopened.
        private const double SHORT_PAUSE_SECONDS = 2.0;
        private readonly System.Diagnostics.Stopwatch pauseClock = new();
        private bool pausedWithSessionOpen;

        public void ReopenSession()
        {
#if UNITY_ANDROID
            DestroyInstance();
            var cameraManagerJavaInstance = cameraPermissionManager.CameraManagerJavaInstance;
            if (cameraManagerJavaInstance != null)
            {
                Instantiate(cameraManagerJavaInstance);
            }
            else
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] Cannot reopen camera -- CameraManager not available");
            }
#else
            Debug.Log($"[{Constants.LOG_TAG}] ReopenSession is only available on Android runtime.");
#endif
        }

# if UNITY_ANDROID
        private void OnEnable()
        {
            var cameraManagerJavaInstance = cameraPermissionManager.CameraManagerJavaInstance;

            if (cameraManagerJavaInstance == null)
            {
                Debug.Log($"[{Constants.LOG_TAG}] CameraManager not instantiated. Waiting for initialization...");
                cameraPermissionManager.CameraManagerInstantiated += OnCameraManagerInstantiated;
            }
            else
            {
                Instantiate(cameraManagerJavaInstance);
            }
        }

        private void OnDisable()
        {
            DestroyInstance();
            cameraPermissionManager.CameraManagerInstantiated -= OnCameraManagerInstantiated;
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            if (pauseStatus)
            {
                // Cancel any pending resume operations.
                if (resumeCoroutine != null)
                {
                    StopCoroutine(resumeCoroutine);
                    resumeCoroutine = null;
                }

                // Keep the session for now: Unity runs nothing while paused, so the decision
                // is made on resume, from how long the pause lasted.
                pausedWithSessionOpen = SessionManagerJavaInstance != null;
                pauseClock.Restart();
                Debug.Log($"[{Constants.LOG_TAG}] App pausing - camera session kept until resume");
            }
            else
            {
                var away = pauseClock.IsRunning ? pauseClock.Elapsed.TotalSeconds : double.MaxValue;
                pauseClock.Reset();
                if (pausedWithSessionOpen && away <= SHORT_PAUSE_SECONDS && IsSessionOpen)
                {
                    Debug.Log($"[{Constants.LOG_TAG}] App resumed after {away * 1000:F0} ms - camera session kept open");
                    return;
                }

                // Release both Camera2 sessions symmetrically. The surface providers remain
                // alive, so an active encoder is neither finalized nor pointed at a new output
                // file; the reopen re-registers the same persistent surfaces.
                Debug.Log($"[{Constants.LOG_TAG}] App resumed after {(away == double.MaxValue ? "an unknown time" : $"{away:F1} s")} - closing camera session to reopen it");
                DestroyInstance();
                if (resumeCoroutine != null)
                {
                    StopCoroutine(resumeCoroutine);
                }
                resumeCoroutine = StartCoroutine(DelayedResume());
            }
        }

        private System.Collections.IEnumerator DelayedResume()
        {
            Debug.Log($"[{Constants.LOG_TAG}] App resuming - waiting {RESUME_DELAY}s before reopening camera...");
            yield return new WaitForSeconds(RESUME_DELAY);

            Debug.Log($"[{Constants.LOG_TAG}] Reopening camera session");
            ReopenSession();

            resumeCoroutine = null;
        }

        private void OnCameraManagerInstantiated(AndroidJavaObject cameraManagerJavaInstance)
        {
            Debug.Log($"[{Constants.LOG_TAG}] OnCameraManagerInstantiated");
            Instantiate(cameraManagerJavaInstance);
        }

        private void Instantiate(AndroidJavaObject cameraManagerJavaInstance)
        {
            if (SessionManagerJavaInstance != null)
                return;

            if (surfaceProviders.Count == 0)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] No Surface Provider registered.");
                return;
            }

            var metaData = cameraPosition switch
            {
                CameraPosition.Left => cameraPermissionManager.LeftCameraMetaData,
                CameraPosition.Right => cameraPermissionManager.RightCameraMetaData,
                _ => null
            };

            if (metaData == null)
            {
                return;
            }

            Debug.Log($"[{Constants.LOG_TAG}] {metaData}");

            SessionManagerJavaInstance = new AndroidJavaObject(CAMEAR_SESSION_MANAGER_CLASS_NAME);

            foreach (ISurfaceProvider provider in surfaceProviders)
            {
                var providerJavaInstance = provider.GetJavaInstance(metaData);

                if (providerJavaInstance == null)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] Failed to create Surface Provider AndroidJavaObject.");
                    continue;
                }

                SessionManagerJavaInstance.Call(REGISTER_SURFACE_PROVIDER_METHOD_NAME, providerJavaInstance);
            }
            SessionManagerJavaInstance.Call(SET_CAPTURE_TEMPLATE_METHOD_NAME, useCase.ToString());
            
            using (AndroidJavaClass unityPlayerClazz = new AndroidJavaClass(Constants.UNITY_PLAYER_CLASS_NAME))
            using (AndroidJavaObject currentActivity = unityPlayerClazz.GetStatic<AndroidJavaObject>(Constants.UNITY_PLAYER_CURRENT_ACTIVITY_VARIABLE_NAME))
            {
                SessionManagerJavaInstance.Call(
                    OPEN_CAMERA_METHOD_NAME,
                    currentActivity,
                    cameraManagerJavaInstance,
                    metaData.cameraId
                );
            }

            Debug.Log($"[{Constants.LOG_TAG}] Camera Session ID={metaData.cameraId} started.");
        }

        private void DestroyInstance()
        {
            SessionManagerJavaInstance?.Call(CLOSE_METHOD_NAME);
            SessionManagerJavaInstance?.Dispose();
            SessionManagerJavaInstance = null;
        }
# endif

        enum CameraPosition
        {
            Left,
            Right
        }

        enum CameraUseCase
        {
            PREVIEW,
            STILL_CAPTURE,
            RECORD,
            VIDEO_SNAPSHOT,
            ZERO_SHUTTER_LAG,
            MANUAL,
        }
    }
}
