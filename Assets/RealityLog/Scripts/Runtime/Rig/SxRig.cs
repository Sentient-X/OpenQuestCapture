# nullable enable

using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RealityLog.Rig
{
    /// <summary>
    /// Optional Android system-trace sections. No log or recording output is produced.
    /// Scope must begin and end on the same thread; it is inactive outside a system trace.
    /// </summary>
    public static class RigTrace
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        private static volatile bool unavailable;
        [DllImport("android", EntryPoint = "ATrace_isEnabled")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool IsEnabled();
        [DllImport("android", EntryPoint = "ATrace_beginSection")]
        private static extern void Begin([MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport("android", EntryPoint = "ATrace_endSection")]
        private static extern void End();
#endif

        public static Scope Enter(string name)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!unavailable)
            {
                try
                {
                    if (IsEnabled())
                    {
                        Begin(name);
                        return new Scope(true);
                    }
                }
                catch (DllNotFoundException) { unavailable = true; }
                catch (EntryPointNotFoundException) { unavailable = true; }
            }
#endif
            return default;
        }

        public readonly struct Scope : IDisposable
        {
            private readonly bool active;
            internal Scope(bool active) => this.active = active;
            public void Dispose()
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                if (!active) return;
                try { End(); }
                catch (DllNotFoundException) { unavailable = true; }
                catch (EntryPointNotFoundException) { unavailable = true; }
#endif
            }
        }
    }

    /// <summary>
    /// Return codes of <c>sx_rig.h</c> (the C ABI of libsx_rig.so). Values are the ABI's.
    /// </summary>
    public enum SxRigError
    {
        Ok = 0,
        Argument = -1,
        State = -2,
        Device = -3,
        Storage = -4,
        Buffer = -5,
        Internal = -6,
    }

    /// <summary>
    /// A failed libsx_rig call: the ABI return code plus the library's
    /// <c>sx_rig_last_error</c> JSON (<c>{"code": "...", "detail": "..."}</c>), verbatim.
    /// </summary>
    public class SxRigException : Exception
    {
        public SxRigError Error { get; }
        public string Function { get; }
        public string ErrorJson { get; }

        public SxRigException(string function, SxRigError error, string errorJson)
            : base($"{function} failed: {error} {errorJson}")
        {
            Function = function;
            Error = error;
            ErrorJson = errorJson;
        }
    }

    /// <summary>libsx_rig.so is not in this build (or not loadable on this platform).</summary>
    public sealed class SxRigLibraryMissingException : SxRigException
    {
        public SxRigLibraryMissingException(string function, string cause)
            : base(function, SxRigError.Internal,
                "{\"code\":\"library_missing\",\"detail\":\"" + JsonEscape(cause) + "\"}")
        {
        }

        private static string JsonEscape(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }

    /// <summary>
    /// The one binding of <c>sx_rig.h</c>
    /// (sx: <c>experience/data-factory/quest-rig/include/sx_rig.h</c>). Every ABI change is an
    /// edit to this file only. JSON goes in and out as strings; strings cross as NUL-terminated
    /// UTF-8; an out-buffer call retries once at the size the library asks for.
    /// Thread-safe as the ABI is: every call may come from any thread.
    /// No UnityEngine dependency, so the binding is exercised on the host against the stub
    /// (compile with <c>SX_RIG_HOST_TEST</c>).
    /// </summary>
    public static class SxRig
    {
        private const string Library = "sx_rig"; // libsx_rig.so in Plugins/Android/libs/arm64-v8a
        private const int InitialBufferBytes = 4096;
        private const int EnrollBufferBytes = 65536; // a Factory pod record; avoids a second network call

#if (UNITY_ANDROID && !UNITY_EDITOR) || SX_RIG_HOST_TEST
        /// <summary>True on platforms where libsx_rig.so can exist (the headset).</summary>
        public const bool PlatformSupported = true;

        [DllImport(Library, EntryPoint = "sx_rig_open")]
        private static extern int NativeOpen(byte[] configJson);

        [DllImport(Library, EntryPoint = "sx_rig_enroll")]
        private static extern int NativeEnroll(byte[] joinCode, byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_enroll_site")]
        private static extern int NativeEnrollSite(byte[] requestJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_api_token")]
        private static extern int NativeApiToken(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_command")]
        private static extern int NativeCommand(byte[] commandJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_report_device")]
        private static extern int NativeReportDevice(byte[] deviceJson);

        [DllImport(Library, EntryPoint = "sx_rig_offline_scan")]
        private static extern int NativeOfflineScan(byte[] proofJson);

        [DllImport(Library, EntryPoint = "sx_rig_phone_link")]
        private static extern int NativePhoneLink(byte[] phoneJson);

        [DllImport(Library, EntryPoint = "sx_rig_observe_tracking")]
        private static extern int NativeObserveTracking(byte[] trackingJson);

        [DllImport(Library, EntryPoint = "sx_rig_check_tracking")]
        private static extern int NativeCheckTracking(byte[] trackingJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_attach_usb")]
        private static extern int NativeAttachUsb(int fd, ushort vendorId, ushort productId, byte[] deviceName);

        [DllImport(Library, EntryPoint = "sx_rig_detach_usb")]
        private static extern int NativeDetachUsb(byte[] deviceName);

        [DllImport(Library, EntryPoint = "sx_rig_check")]
        private static extern int NativeCheck(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_start")]
        private static extern int NativeStart(byte[] episodeJson, long monotonicAnchorNs, long utcAnchorNs);

        [DllImport(Library, EntryPoint = "sx_rig_start_armed")]
        private static extern int NativeStartArmed(byte[] episodeJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_request_stop")]
        private static extern int NativeRequestStop();

        [DllImport(Library, EntryPoint = "sx_rig_stop")]
        private static extern int NativeStop(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_status")]
        private static extern int NativeStatus(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_last_error")]
        private static extern int NativeLastError(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        [DllImport(Library, EntryPoint = "sx_rig_close")]
        private static extern void NativeClose();
#else
        public const bool PlatformSupported = false;

        private const string NotOnThisPlatform = "libsx_rig.so exists only in the Android player";
        private static int NativeOpen(byte[] configJson) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeEnroll(byte[] joinCode, byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeEnrollSite(byte[] requestJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeApiToken(byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeCommand(byte[] commandJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeReportDevice(byte[] deviceJson) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeObserveTracking(byte[] trackingJson) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeCheckTracking(byte[] trackingJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeOfflineScan(byte[] proofJson) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativePhoneLink(byte[] phoneJson) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeAttachUsb(int fd, ushort vendorId, ushort productId, byte[] deviceName) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeDetachUsb(byte[] deviceName) => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeCheck(byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeStart(byte[] episodeJson, long monotonicAnchorNs, long utcAnchorNs) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeStartArmed(byte[] episodeJson, byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeRequestStop() => throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeStop(byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeStatus(byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static int NativeLastError(byte[]? outJson, UIntPtr cap, out UIntPtr needed) =>
            throw new DllNotFoundException(NotOnThisPlatform);
        private static void NativeClose() => throw new DllNotFoundException(NotOnThisPlatform);
#endif

        private delegate int JsonOut(byte[]? outJson, UIntPtr cap, out UIntPtr needed);

        // Unity's main thread, once marked; 0 = unmarked (a managed thread id is never 0).
        private static int mainThreadId;
        private static long mainThreadCalls;

        /// <summary>
        /// Marks the calling thread as Unity's main thread. No sx_rig call may run on it: each one
        /// takes the library's rig lock, which a check, start, stop or detach holds for seconds,
        /// and that wait starves FixedUpdate and the head-camera frame pump (OQC build 107).
        /// </summary>
        public static void MarkMainThread() => Volatile.Write(ref mainThreadId, Thread.CurrentThread.ManagedThreadId);

        /// <summary>How many sx_rig calls ran on the marked main thread; 0 is the law.</summary>
        public static long MainThreadCalls => Interlocked.Read(ref mainThreadCalls);

        /// <summary>Raised (on the main thread) with the function name for each such call.</summary>
        public static event Action<string>? CalledOnMainThread;

        private static void OffMain(string function)
        {
            var main = Volatile.Read(ref mainThreadId);
            if (main == 0 || Thread.CurrentThread.ManagedThreadId != main) return;
            Interlocked.Increment(ref mainThreadCalls);
            try { CalledOnMainThread?.Invoke(function); }
            catch (Exception) { }
        }

        /// <summary><c>sx_rig_open</c>: <c>{"staging_dir": "...", "rig": {...}}</c>.</summary>
        public static void Open(string configJson) =>
            Check("sx_rig_open", () => NativeOpen(Utf8(configJson)));

        /// <summary>
        /// <c>sx_rig_enroll</c>: redeem a join code (<c>sxj_...</c>) and commission this headset
        /// as a Factory pod; with a credential already held, re-assert the commission and ignore
        /// the code. Returns <c>{"pod_id": ..., "pod": {...}}</c>. Network-bound, up to 60 s;
        /// never call it on Unity's main thread. A retry (undersized buffer) only re-asserts.
        /// </summary>
        public static string Enroll(string joinCode)
        {
            var code = Utf8(joinCode);
            return CallJson("sx_rig_enroll",
                (byte[]? outJson, UIntPtr cap, out UIntPtr needed) => NativeEnroll(code, outJson, cap, out needed),
                EnrollBufferBytes);
        }

        /// <summary>
        /// <c>sx_rig_enroll_site</c>: enroll at a scanned site.
        /// <c>{"factory_url", "auth_url", "join_code": "sxj_...", "rig_type_id"?}</c> →
        /// <c>{"pod_id", "pod", "steps": [{"step", "state", "detail"}]}</c>. A failed join or
        /// commission throws (SX_RIG_E_DEVICE; the error's refusal
        /// <c>{"kind": "enrollment_failed", "steps"}</c>). Network-bound: never on Unity's main
        /// thread. A buffer retry repeats nothing the rig did not already keep.
        /// </summary>
        public static string EnrollSite(string requestJson)
        {
            var request = Utf8(requestJson);
            return CallJson("sx_rig_enroll_site",
                (byte[]? outJson, UIntPtr cap, out UIntPtr needed) => NativeEnrollSite(request, outJson, cap, out needed),
                EnrollBufferBytes);
        }

        /// <summary>
        /// <c>sx_rig_api_token</c>: <c>{"token": "<64 hex>"}</c>, derived from the machine
        /// credential; throws (SX_RIG_E_STATE) before enrollment. Never log it.
        /// </summary>
        public static string ApiToken() => CallJson("sx_rig_api_token", NativeApiToken);

        /// <summary>
        /// <c>sx_rig_command</c>: a collector command on the open collection
        /// (<c>review_success</c>, <c>review_failure</c>, <c>end_collection</c>, <c>finalize</c>,
        /// <c>close_failed_collection</c>). Returns <c>{"answer", "floor"}</c>. Network-bound.
        /// The JSON should carry a <c>command_id</c> (UUID, the idempotency key): the buffer
        /// retry resends the same bytes, so it is the same command.
        /// </summary>
        public static string Command(string commandJson)
        {
            var command = Utf8(commandJson);
            return CallJson("sx_rig_command",
                (byte[]? outJson, UIntPtr cap, out UIntPtr needed) => NativeCommand(command, outJson, cap, out needed),
                EnrollBufferBytes);
        }

        /// <summary>
        /// <c>sx_rig_report_device</c>: <c>{"battery_percent": 0-100, "charging": bool,
        /// "network_time_synchronized": bool}</c>. The heartbeat trusts it for 60 s.
        /// </summary>
        public static void ReportDevice(string deviceJson) =>
            Check("sx_rig_report_device", () => NativeReportDevice(Utf8(deviceJson)));

        /// <summary>
        /// <c>sx_rig_offline_scan</c>: a collector's signed table scan, relayed from the paired
        /// phone, answering the rig's offline check-in challenge. Throws when the rig refuses it.
        /// </summary>
        public static void OfflineScan(string proofJson) =>
            Check("sx_rig_offline_scan", () => NativeOfflineScan(Utf8(proofJson)));

        /// <summary>
        /// <c>sx_rig_phone_link</c>: the paired phone, <c>{}</c> while none is paired, else
        /// <c>{"collector_id": "&lt;principal id&gt;", "connected": bool}</c> (<c>""</c> from a phone
        /// paired before it named its person). Taken before <see cref="Open"/> too; the heartbeat
        /// carries it as <c>paired_phone</c> and a change beats at once (PhoneLinkReport, Companion.cs).
        /// </summary>
        public static void PhoneLink(string phoneJson) =>
            Check("sx_rig_phone_link", () => NativePhoneLink(Utf8(phoneJson)));

        /// <summary>
        /// <c>sx_rig_observe_tracking</c>: the app's <c>controllers</c> block, exactly as
        /// <c>/api/status</c> carries it (<c>HeadTrackingMonitor.ControllersJson</c>). Every 250 ms
        /// or so from any thread and once more right before <see cref="StartArmed"/>: a Quest start
        /// is judged by the latest one (controllers in hand, on their sides, the body placed), and
        /// while recording it feeds the 3 s controller-lost watch (status <c>tracking</c>).
        /// </summary>
        public static void ObserveTracking(string trackingJson) =>
            Check("sx_rig_observe_tracking", () => NativeObserveTracking(Utf8(trackingJson)));

        /// <summary>Observe this sample and return its tracking block without reading recording history.</summary>
        public static string CheckTracking(string trackingJson)
        {
            var sample = Utf8(trackingJson);
            return CallJson("sx_rig_check_tracking",
                (byte[]? outJson, UIntPtr cap, out UIntPtr needed) => NativeCheckTracking(sample, outJson, cap, out needed));
        }

        /// <summary>
        /// <c>sx_rig_attach_usb</c>. The fd stays owned by the caller (Kotlin's
        /// UsbDeviceConnection) until <see cref="DetachUsb"/> returns.
        /// </summary>
        public static void AttachUsb(int fd, ushort vendorId, ushort productId, string deviceName) =>
            Check("sx_rig_attach_usb", () => NativeAttachUsb(fd, vendorId, productId, Utf8(deviceName)));

        /// <summary><c>sx_rig_detach_usb</c> by the device name given at attach.</summary>
        public static void DetachUsb(string deviceName) =>
            Check("sx_rig_detach_usb", () => NativeDetachUsb(Utf8(deviceName)));

        /// <summary><c>sx_rig_check</c>: the device check report. Bounded about 16 s on a Factory (the device reads 5 s, the Factory's rig 5 s, then each bound device opened for live data in the arm's 2 s window: about 6 s at worst, under a second when all deliver), else about 11 s.</summary>
        public static string RunCheck() => CallJson("sx_rig_check", NativeCheck);

        /// <summary>
        /// <c>sx_rig_start</c>. The two anchors must be read back to back
        /// (<see cref="ReadAnchors"/>).
        /// </summary>
        public static void Start(string episodeJson, long monotonicAnchorNs, long utcAnchorNs) =>
            Check("sx_rig_start", () => NativeStart(Utf8(episodeJson), monotonicAnchorNs, utcAnchorNs));

        /// <summary>
        /// <c>sx_rig_start_armed</c>: arm every stream, then anchor the episode once all deliver
        /// (the rig reads CLOCK_MONOTONIC and UTC itself). Returns <c>{"episode_id",
        /// "monotonic_anchor_ns", "utc_anchor_ns", "arm_utc_anchor": {...}, "arming_ms"}</c>.
        /// Blocks for the arming (seconds): never on Unity's main thread. An undersized buffer
        /// keeps the answer, so the retry does not re-arm.
        /// </summary>
        public static string StartArmed(string episodeJson)
        {
            var episode = Utf8(episodeJson);
            return CallJson("sx_rig_start_armed",
                (byte[]? outJson, UIntPtr cap, out UIntPtr needed) => NativeStartArmed(episode, outJson, cap, out needed));
        }

        /// <summary>Freeze capture's end timestamp and signal native producers. Does not seal.</summary>
        public static void RequestStop() => Check("sx_rig_request_stop", NativeRequestStop);

        /// <summary><c>sx_rig_stop</c>: the stop receipt. Bounded 5 s.</summary>
        public static string Stop() => CallJson("sx_rig_stop", NativeStop);

        /// <summary><c>sx_rig_status</c>.</summary>
        public static string Status() => CallJson("sx_rig_status", NativeStatus);

        /// <summary><c>sx_rig_close</c>. Never throws; a missing library is already closed.</summary>
        public static void Close()
        {
            OffMain("sx_rig_close");
            try
            {
                NativeClose();
            }
            catch (Exception ex) when (IsMissingLibrary(ex))
            {
            }
        }

        /// <summary>
        /// CLOCK_MONOTONIC and UTC nanoseconds, read back to back (monotonic first), for
        /// <see cref="Start"/>. <paramref name="monotonicNanos"/> is the process's one
        /// monotonic clock (RealityLog.Common.MonotonicClock.Nanos on the headset).
        /// </summary>
        public static (long monotonicNs, long utcNs) ReadAnchors(Func<long> monotonicNanos)
        {
            var mono = monotonicNanos();
            var utcTicks = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
            return (mono, checked(utcTicks * 100L));
        }

        private static void Check(string function, Func<int> call)
        {
            OffMain(function);
            int code;
            try
            {
                code = call();
            }
            catch (Exception ex) when (IsMissingLibrary(ex))
            {
                throw new SxRigLibraryMissingException(function, ex.Message);
            }
            if (code != 0)
            {
                throw new SxRigException(function, ToError(code), LastErrorJson());
            }
        }

        private static string CallJson(string function, JsonOut call, int initialBytes = InitialBufferBytes)
        {
            OffMain(function);
            try
            {
                var buffer = new byte[initialBytes];
                var code = call(buffer, (UIntPtr)buffer.Length, out var needed);
                if (code == (int)SxRigError.Buffer && (ulong)needed > (ulong)buffer.Length)
                {
                    buffer = new byte[checked((int)(ulong)needed)];
                    code = call(buffer, (UIntPtr)buffer.Length, out needed);
                }
                if (code != 0)
                {
                    throw new SxRigException(function, ToError(code), LastErrorJson());
                }
                return FromUtf8(buffer);
            }
            catch (Exception ex) when (IsMissingLibrary(ex))
            {
                throw new SxRigLibraryMissingException(function, ex.Message);
            }
        }

        /// <summary>The library's last error JSON, or a synthesized one if even that fails.</summary>
        private static string LastErrorJson()
        {
            try
            {
                var buffer = new byte[1024];
                var code = NativeLastError(buffer, (UIntPtr)buffer.Length, out var needed);
                if (code == (int)SxRigError.Buffer && (ulong)needed > (ulong)buffer.Length)
                {
                    buffer = new byte[checked((int)(ulong)needed)];
                    code = NativeLastError(buffer, (UIntPtr)buffer.Length, out needed);
                }
                if (code == 0)
                {
                    return FromUtf8(buffer);
                }
                return "{\"code\":\"unknown\",\"detail\":\"sx_rig_last_error returned " + code + "\"}";
            }
            catch (Exception ex) when (IsMissingLibrary(ex))
            {
                return "{\"code\":\"library_missing\",\"detail\":\"\"}";
            }
        }

        private static SxRigError ToError(int code) =>
            Enum.IsDefined(typeof(SxRigError), code) ? (SxRigError)code : SxRigError.Internal;

        private static bool IsMissingLibrary(Exception ex) =>
            ex is DllNotFoundException || ex is EntryPointNotFoundException;

        private static byte[] Utf8(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Array.Resize(ref bytes, bytes.Length + 1); // NUL
            return bytes;
        }

        private static string FromUtf8(byte[] buffer)
        {
            var end = Array.IndexOf(buffer, (byte)0);
            return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
        }
    }
}
