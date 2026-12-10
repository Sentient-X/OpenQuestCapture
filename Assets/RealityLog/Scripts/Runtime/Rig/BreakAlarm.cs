#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using RealityLog.Common;
using Debug = UnityEngine.Debug;

namespace RealityLog.Rig
{
    /// <summary>
    /// Sounds from any running headset once the last take (good or failed) ended more than
    /// <see cref="BreakAlarmPolicy.GraceSeconds"/> ago, signed in or not, worn or not (the rule is
    /// <see cref="BreakAlarmPolicy"/>'s). Since build 133 (owner, 2026-12-10) it sounds exactly as
    /// build 99 did (OQC #67): a soft double beep every <see cref="SoftBeepEverySeconds"/> s, a loud
    /// one every <see cref="LoudBeepEverySeconds"/> s, then the harsh two-tone siren, the volume held
    /// at 70 % from the loud beep on. When the pod records for a named person (the floor's
    /// collector, else the paired phone's person) their first name, spoken by the headset's speech
    /// engine (<see cref="BreakAlarmNameVoice"/>), follows each beep, and at the siren alternates
    /// with its bursts (a <see cref="BurstSeconds"/> s burst, the name, a burst ...); with nobody
    /// named, or no engine, it is build 99's sound alone. Beside it, the hardware fault alarm
    /// (<see cref="HardwareAlarmPolicy"/>): a rising whoop while a rig device stands failed or missing or
    /// the rig cannot open, slowing to once every 5 s. The two never mix up: while the hardware is at
    /// fault the pod only beeps the fault tone and nobody is called, since the machine holds it;
    /// every other idle, an operator's delay included, sounds the break alarm. The volume
    /// (<see cref="AlarmVolumePolicy"/>) is held, and unmuted every quarter second, so the volume
    /// buttons cannot move it; the collector's volume is put back when every alarm stops. Only a take starting stops it, or the night
    /// with no shift (01:00–07:00 local, <see cref="BreakAlarmPolicy.Quiet"/>). Sound only: no controller vibration, so the gripper
    /// switch's hold pulse (RigCoordinator) still reads as itself. Every change logs one line,
    /// <c>[RealityLog] break alarm: ...</c>. Auto-bootstraps; no scene wiring.
    /// </summary>
    public sealed class BreakAlarm : MonoBehaviour
    {
        private const float LookIntervalSeconds = 0.25f;
        private const int StreamMusic = 3;      // android.media.AudioManager.STREAM_MUSIC (Unity's output)
        private const int AdjustUnmute = 100;   // android.media.AudioManager.ADJUST_UNMUTE
        private const int Rate = 44100;
        private const float SoftBeepEverySeconds = 5f;
        private const float LoudBeepEverySeconds = 2f;
        private const float SoftBeepVolume = 0.35f;
        /// <summary>The gap between a beep and the name after it.</summary>
        private const float NameAfterBeepSeconds = 0.1f;
        /// <summary>How often the rig's devices are read for a hardware fault.</summary>
        private const float FaultLookSeconds = 1f;
        /// <summary>One siren burst between two calls of the name: one cycle of the siren.</summary>
        private const float BurstSeconds = 1f;
        /// <summary>The breath after the name before the next burst.</summary>
        private const float AfterNameSeconds = 0.15f;

        private readonly BreakAlarmPolicy policy = new();
        private readonly HardwareAlarmPolicy hardware = new();
        private readonly AlarmVolumePolicy volume = new();
        private readonly StreamLiveness liveness = new();
        private AudioClip? faultTone;
        private bool faulted;
        private string faultWhat = "";
        private float lastFaultLook = float.NegativeInfinity;
        private BreakAlarmVerdict last = BreakAlarmVerdict.Off;
        private float lastLook = float.NegativeInfinity;
        private AudioSource? siren;
        private AudioClip? sirenClip;
        private AudioClip? beep;
        /// <summary>When the next beep, burst or name may start.</summary>
        private float nextSound = float.NegativeInfinity;
        /// <summary>When the name after the last beep is due; +inf when none is.</summary>
        private float nameAfterBeepAt = float.PositiveInfinity;
        private float nameAfterBeepVolume = 1f;
        private bool nameNext;
        /// <summary>The siren loops alone on the source (nobody to call).</summary>
        private bool looping;
        /// <summary>What the alarm says now, for the log: the name, or "" for the siren alone.</summary>
        private string calling = "";
        private readonly BreakAlarmNameVoice nameVoice = new();
        /// <summary>The first name the alarm calls out now; null when nobody is named.</summary>
        private string? speakFor;
        private RecordingManager? recorder;
        private string? collector;
        private int? volumeBefore;
        private bool volumeWarned;
#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject? audioManager;
#endif

        /// <summary>The alarm is sounding now (main thread).</summary>
        public static bool Sounding { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var go = new GameObject(nameof(BreakAlarm));
            go.AddComponent<BreakAlarm>();
            DontDestroyOnLoad(go);
        }

        private void Update()
        {
            if (Time.unscaledTime - lastLook < LookIntervalSeconds) return;
            lastLook = Time.unscaledTime;
            var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

            var rig = RigCoordinator.Instance;
            var signedIn = rig != null && rig.Enrolled
                ? RigStatusJson.CollectorName(RigCoordinator.ParsedStatusOrDefault)
                : null;
            if (recorder == null) recorder = FindFirstObjectByType<RecordingManager>();
            var collecting = recorder != null && recorder.State != RecordingState.Idle;
            // Whom to call: the floor's collector, else the person whose phone is paired.
            var paired = PhoneCompanion.Instance?.OperatorName;
            speakFor = BreakAlarmVoice.FirstName(signedIn) ?? BreakAlarmVoice.FirstName(paired);
            // Written between takes, long before the alarm needs it; never while a take records.
            if (speakFor != null && !collecting) nameVoice.Clip(speakFor);

            var quiet = BreakAlarmPolicy.Quiet(DateTime.Now.Hour);
            LookForFault(rig != null && rig.Enrolled, quiet);
            // A hardware fault holds the pod, not the person: it beeps (below) and nobody is called.
            var verdict = policy.Observe(now, collecting, quiet, hardwareFault: faulted);
            if (verdict >= BreakAlarmVerdict.Soft)
            {
                if (verdict != last) Escalate(verdict, signedIn ?? collector ?? "nobody", policy.IdleSeconds(now) ?? 0);
                Play(verdict);
            }
            else if (last >= BreakAlarmVerdict.Soft)
            {
                StopSiren(collecting ? "a take started recording"
                    : faulted ? "a hardware fault holds the rig, it beeps instead: " + faultWhat
                    : "no shift runs now (01:00-07:00)");
            }
            // The hardware fault alarm fills whatever the break alarm leaves: an idle pod the fault
            // holds, and a take recording.
            if (hardware.Beep(now, faulted && verdict < BreakAlarmVerdict.Soft))
            {
                faultTone ??= BuildFaultTone();
                Source().PlayOneShot(faultTone, 1f);
            }
            // As build 99: the volume is taken over from the loud beep on, the soft beep plays at the collector's.
            var breakHeld = verdict >= BreakAlarmVerdict.Loud;
            if (volume.Fraction(now, breakHeld || faulted, breakHeld) is double fraction) HoldVolume((float)fraction);
            else RestoreVolume();
            if (signedIn != null) collector = signedIn;
            last = verdict;
        }

        /// <summary>
        /// Once a second: whether the rig's hardware is at fault: any rig device stands failed or
        /// missing on the pod card's own rows (a camera, a gripper sensor recording on its wrist tags),
        /// or the rig could not open (PodScreenBoard's rig_open_failed). Anything else that keeps a
        /// pod idle, a refusal from the Factory or a USB prompt included, is the person's to act on and
        /// calls them by name. Logs each change once.
        /// </summary>
        private void LookForFault(bool enrolled, bool quiet)
        {
            if (Time.unscaledTime - lastFaultLook < FaultLookSeconds) return;
            lastFaultLook = Time.unscaledTime;
            var now = faulted;
            var what = "";
            if (enrolled && !quiet)
            {
                try
                {
                    var status = RigCoordinator.ParsedStatusOrDefault;
                    var screen = PodScreenBoard.Build(status, null, false, liveness, DateTime.UtcNow);
                    var failing = screen.Devices.Where(d => d.State is PodDeviceState.Failed or PodDeviceState.Missing)
                        .Select(d => d.Name + " " + d.Pill).ToList();
                    if (status?["expected"] is JValue { Type: JTokenType.Boolean } expected && (bool)expected
                        && !(status["open"] is JValue { Type: JTokenType.Boolean } open && (bool)open)
                        && status["openError"] is JObject)
                        failing.Add("rig did not open");
                    now = failing.Count > 0;
                    what = string.Join(", ", failing);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[{Constants.LOG_TAG}] hardware alarm: cannot read the devices: {ex.Message}");
                }
            }
            else now = false;
            if (now != faulted || what != faultWhat)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] hardware alarm: " + (now ? "on; " + what : "off"));
            }
            faulted = now;
            faultWhat = what;
        }

        /// <summary>The alarm starts or climbs a level: one log line; the new level's sound starts at once.</summary>
        private void Escalate(BreakAlarmVerdict level, string who, double idle)
        {
            Sounding = true;
            nameNext = false;
            nextSound = float.NegativeInfinity;
            nameAfterBeepAt = float.PositiveInfinity;
            if (level != BreakAlarmVerdict.Siren && looping)
            {
                Source().Stop();
                looping = false;
            }
            Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: {level.ToString().ToLowerInvariant()}; no take for {idle:F0} s " +
                $"since the last one ended (collector {who}); " + (Name() is null ? "nobody to call" : $"calling \"{calling}\""));
        }

        /// <summary>
        /// Every look while alarming: build 99's sound for the level, and the name when there is one.
        /// Soft and loud: the beep at the level's pace, the name right after it. Siren: with a name, a
        /// siren burst, the name, a burst, the name, back to back, never over each other so the name
        /// stays clear; without one, the siren loops. Update holds the volume (<see cref="AlarmVolumePolicy"/>).
        /// </summary>
        private void Play(BreakAlarmVerdict level)
        {
            var source = Source();
            var name = Name();
            if (level != BreakAlarmVerdict.Siren)
            {
                if (name != null && Time.unscaledTime >= nameAfterBeepAt)
                {
                    source.PlayOneShot(name, nameAfterBeepVolume);
                    nameAfterBeepAt = float.PositiveInfinity;
                }
                if (Time.unscaledTime < nextSound) return;
                beep ??= BuildBeep();
                var loud = level == BreakAlarmVerdict.Loud;
                nameAfterBeepVolume = loud ? 1f : SoftBeepVolume;
                source.PlayOneShot(beep, nameAfterBeepVolume);
                var every = loud ? LoudBeepEverySeconds : SoftBeepEverySeconds;
                nextSound = Time.unscaledTime + every;
                if (name != null)
                {
                    nameAfterBeepAt = Time.unscaledTime + beep.length + NameAfterBeepSeconds;
                    // A long name pushes the next beep out rather than talking over it.
                    nextSound = Mathf.Max(nextSound, nameAfterBeepAt + name.length + NameAfterBeepSeconds);
                }
                return;
            }
            sirenClip ??= BuildSiren();
            if (name == null)
            {
                if (!looping)
                {
                    source.clip = sirenClip;
                    source.Play();
                    looping = true;
                }
                return;
            }
            if (looping)
            {
                // A name became available while the siren looped alone: the loop ends, the name comes next.
                source.Stop();
                looping = false;
                nameNext = true;
                nextSound = float.NegativeInfinity;
            }
            if (Time.unscaledTime < nextSound) return;
            if (nameNext)
            {
                source.PlayOneShot(name, 1f);
                nextSound = Time.unscaledTime + name.length + AfterNameSeconds;
            }
            else
            {
                source.PlayOneShot(sirenClip, 1f);
                nextSound = Time.unscaledTime + BurstSeconds;
            }
            nameNext = !nameNext;
        }

        /// <summary>The spoken first name to call now, once the speech engine has written it; null for none.</summary>
        private AudioClip? Name()
        {
            var name = speakFor != null ? nameVoice.Clip(speakFor) : null;
            var words = name != null ? nameVoice.Words : "";
            if (words != calling)
            {
                Debug.Log($"[{Constants.LOG_TAG}] break alarm: " + (words.Length > 0 ? $"calls \"{words}\"" : "calls nobody, the siren alone"));
                calling = words;
            }
            return name;
        }

        private AudioSource Source()
        {
            if (siren != null) return siren;
            siren = gameObject.AddComponent<AudioSource>();
            siren.loop = true;
            siren.spatialBlend = 0f;
            siren.playOnAwake = false;
            siren.priority = 0;
            siren.volume = 1f;
            siren.ignoreListenerPause = true;
            siren.ignoreListenerVolume = true;
            siren.bypassEffects = true;
            siren.bypassListenerEffects = true;
            return siren;
        }

        private void StopSiren(string why)
        {
            Sounding = false;
            if (siren != null) siren.Stop();
            looping = false;
            nextSound = float.NegativeInfinity;
            nameAfterBeepAt = float.PositiveInfinity;
            Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: off; {why} (collector {collector ?? "unknown"})");
        }

        private void OnDestroy()
        {
            RestoreVolume();
            Sounding = false;
            nameVoice.Dispose();
#if UNITY_ANDROID && !UNITY_EDITOR
            audioManager?.Dispose();
            audioManager = null;
#endif
        }

        /// <summary>
        /// Media volume to <paramref name="fraction"/> of its maximum and unmuted, every look while any
        /// alarm sounds (<see cref="AlarmVolumePolicy"/>: 70 %, then 50 % after five minutes); the
        /// collector's volume is kept at the first sound and put back when every alarm stops.
        /// </summary>
        private void HoldVolume(float fraction)
        {
            if (volumeBefore == null) volumeBefore = ReadVolume();
            AudioListener.pause = false;
            AudioListener.volume = 1f;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                var audio = Audio();
                if (audio.Call<bool>("isStreamMute", StreamMusic)) audio.Call("adjustStreamVolume", StreamMusic, AdjustUnmute, 0);
                var max = audio.Call<int>("getStreamMaxVolume", StreamMusic);
                var held = Mathf.Max(1, Mathf.RoundToInt(max * fraction));
                if (audio.Call<int>("getStreamVolume", StreamMusic) != held) audio.Call("setStreamVolume", StreamMusic, held, 0);
            }
            catch (Exception ex)
            {
                if (!volumeWarned) Debug.LogWarning($"[{Constants.LOG_TAG}] alarm: cannot hold the volume at {fraction:P0}: {ex.Message}");
                volumeWarned = true;
            }
#endif
        }

        private int? ReadVolume()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try { return Audio().Call<int>("getStreamVolume", StreamMusic); }
            catch (Exception ex) { Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: cannot read the volume: {ex.Message}"); }
#endif
            return null;
        }

        private void RestoreVolume()
        {
            if (volumeBefore is not int before) return;
            volumeBefore = null;
#if UNITY_ANDROID && !UNITY_EDITOR
            try { Audio().Call("setStreamVolume", StreamMusic, before, 0); }
            catch (Exception ex) { Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: cannot put the volume back: {ex.Message}"); }
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject Audio()
        {
            if (audioManager != null) return audioManager;
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
            audioManager = activity.Call<AndroidJavaObject>("getSystemService", "audio");
            return audioManager;
        }
#endif

        /// <summary>
        /// One beep: two short 1200 Hz pips (0.12 s each, 0.08 s apart), softer-edged than the siren and
        /// unlike any rig cue.
        /// </summary>
        private static AudioClip BuildBeep()
        {
            var pip = (int)(0.12f * Rate);
            var gap = (int)(0.08f * Rate);
            var samples = new float[pip * 2 + gap];
            for (var k = 0; k < 2; k++)
            {
                var at = k * (pip + gap);
                for (var i = 0; i < pip; i++)
                {
                    var envelope = Mathf.Min(1f, Mathf.Min(i, pip - i) / (Rate * 0.005f));
                    samples[at + i] = 0.9f * envelope * Mathf.Sin(2f * Mathf.PI * 1200f * i / Rate);
                }
            }
            var clip = AudioClip.Create("BreakAlarmBeep", samples.Length, 1, Rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        /// <summary>
        /// The hardware fault tone (owner, 2026-12-10, chosen by ear over a 3.1 kHz chirp, a
        /// two-tone, a sine whoop and a 70 Hz-rough whoop; it must be past comfortable): a rising
        /// whoop, a 0.35 s square-wave sweep from 2.2 to 3.6 kHz with 3 ms edges. It sits above the
        /// voices of a busy floor, where the ear is keenest, and its square overtones make it buzz and
        /// pierce, so it comes through a room of people where the 420 Hz hum it replaced was lost; its
        /// moving pitch never reads as the break alarm's pips or siren.
        /// </summary>
        private static AudioClip BuildFaultTone()
        {
            var n = (int)(0.35f * Rate);
            var samples = new float[n];
            var edge = Rate * 0.003f;
            var phase = 0.0;
            for (var i = 0; i < n; i++)
            {
                var hz = 2200.0 + (3600.0 - 2200.0) * i / n;
                phase += 2.0 * Math.PI * hz / Rate;
                var envelope = Mathf.Min(1f, Mathf.Min(i, n - i) / edge);
                // A square wave at 0.6 is about as loud as a full sine and carries the odd overtones.
                samples[i] = 0.9f * envelope * (Math.Sin(phase) >= 0 ? 0.6f : -0.6f);
            }
            var clip = AudioClip.Create("HardwareAlarmTone", n, 1, Rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        /// <summary>
        /// One second of siren, looped: a harsh square-wave two-tone (960 Hz / 640 Hz, a quarter
        /// second each), near full scale, so it cannot be mistaken for any rig cue.
        /// </summary>
        private static AudioClip BuildSiren()
        {
            (float hz, float s)[] notes = { (960f, 0.25f), (640f, 0.25f), (960f, 0.25f), (640f, 0.25f) };
            var total = 0;
            foreach (var (_, s) in notes) total += (int)(s * Rate);
            var samples = new float[total];
            var at = 0;
            foreach (var (hz, s) in notes)
            {
                var n = (int)(s * Rate);
                for (var i = 0; i < n; i++)
                {
                    var envelope = Mathf.Min(1f, Mathf.Min(i, n - i) / (Rate * 0.003f));
                    var wave = Mathf.Sin(2f * Mathf.PI * hz * i / Rate) >= 0f ? 1f : -1f;
                    samples[at + i] = 0.95f * envelope * wave;
                }
                at += n;
            }
            var clip = AudioClip.Create("BreakAlarmSiren", samples.Length, 1, Rate, false);
            clip.SetData(samples, 0);
            return clip;
        }
    }
}
