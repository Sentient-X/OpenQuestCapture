#nullable enable

using System;
using System.IO;
using System.Threading;
using UnityEngine;
using RealityLog.Common;

namespace RealityLog.Rig
{
    /// <summary>
    /// The break alarm's spoken name (owner, 2026-12-10: say the person, not "start now"): the
    /// headset's own text-to-speech engine (android.speech.tts; on the Quest, HzOS Text-to-Speech)
    /// writes the first name once to a WAV under the app's files, and <see cref="BreakAlarmVoice.ReadWav"/>
    /// reads it back into a clip the alarm plays like its recorded phrases, on the same source at the
    /// same held volume. Never blocks: <see cref="Clip"/> answers null until the clip is ready, and
    /// for good once the engine or the name fails, so the alarm says the pod phrase. Only the current
    /// name's file is kept; a new name deletes the others. Main thread only.
    /// </summary>
    public sealed class BreakAlarmNameVoice : IDisposable
    {
        private const string Folder = "break-alarm-name";
        /// <summary>How long a name may take to be written before the engine is taken as failed for it.</summary>
        private const float SynthesisSeconds = 20f;
        private const int Pending = int.MinValue;
        private const int Success = 0; // TextToSpeech.SUCCESS

        private string? name;
        private AudioClip? clip;
        private bool requested;
        private bool failed;
        private float requestedAt;
        private bool engineDead;
#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject? tts;
        private int initStatus = Pending;
#endif

        /// <summary>What <see cref="Clip"/> says, for the log; "" until a name is spoken.</summary>
        public string Words => clip != null ? name ?? "" : "";

        /// <summary>
        /// The spoken <paramref name="firstName"/> once written, else null (asked for, being written,
        /// or failed). Call it every look: the first call for a name starts the engine writing it.
        /// </summary>
        public AudioClip? Clip(string firstName)
        {
            if (firstName != name)
            {
                if (clip != null) UnityEngine.Object.Destroy(clip);
                clip = null;
                name = firstName;
                requested = false;
                failed = false;
            }
            if (clip != null) return clip;
            if (failed || engineDead) return null;
#if UNITY_ANDROID && !UNITY_EDITOR
            var path = Path.Combine(Application.persistentDataPath, Folder, firstName.ToLowerInvariant() + ".wav");
            if (!requested)
            {
                if (Load(path) || !Engine()) return clip;
                Synthesize(path);
                return null;
            }
            if (Load(path)) return clip;
            if (Time.unscaledTime - requestedAt > SynthesisSeconds)
            {
                failed = true;
                Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: the speech engine wrote no \"{firstName}\" in {SynthesisSeconds:F0} s; it says the pod phrase");
            }
#endif
            return null;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        /// <summary>The engine is ready; starts it on the first call. False while it starts or once it failed.</summary>
        private bool Engine()
        {
            if (tts == null)
            {
                try
                {
                    using var player = new AndroidJavaClass(Constants.UNITY_PLAYER_CLASS_NAME);
                    using var activity = player.GetStatic<AndroidJavaObject>(Constants.UNITY_PLAYER_CURRENT_ACTIVITY_VARIABLE_NAME);
                    tts = new AndroidJavaObject("android.speech.tts.TextToSpeech", activity, new InitListener(this));
                }
                catch (Exception ex)
                {
                    Dead($"the speech engine did not start: {ex.Message}");
                }
                return false;
            }
            var status = Volatile.Read(ref initStatus);
            if (status == Pending) return false;
            if (status != Success)
            {
                Dead($"the speech engine refused to start (status {status})");
                return false;
            }
            return true;
        }

        /// <summary>Asks the engine to write the name to <paramref name="path"/>, deleting any other name's file.</summary>
        private void Synthesize(string path)
        {
            requested = true;
            requestedAt = Time.unscaledTime;
            try
            {
                var folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                foreach (var old in Directory.GetFiles(folder))
                    if (old != path) File.Delete(old);
                using (var india = new AndroidJavaObject("java.util.Locale", "en", "IN"))
                {
                    // An Indian English voice says Indian names best; the engine's default otherwise.
                    if (tts!.Call<int>("isLanguageAvailable", india) >= 0) tts.Call<int>("setLanguage", india);
                }
                using var bundle = new AndroidJavaObject("android.os.Bundle");
                using var file = new AndroidJavaObject("java.io.File", path);
                var asked = tts.Call<int>("synthesizeToFile", name, bundle, file, "sx-break-alarm-name");
                if (asked != Success)
                {
                    failed = true;
                    Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: the speech engine refused to say \"{name}\" ({asked}); it says the pod phrase");
                }
            }
            catch (Exception ex)
            {
                failed = true;
                Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: cannot ask the speech engine for \"{name}\": {ex.Message}; it says the pod phrase");
            }
        }

        /// <summary>The written name into <see cref="clip"/>; false while the file is missing or not complete.</summary>
        private bool Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                if (BreakAlarmVoice.ReadWav(File.ReadAllBytes(path), name!) is not BreakAlarmVoice.Phrase said) return false;
                clip = AudioClip.Create("BreakAlarmName", said.Samples.Length, 1, said.Rate, false);
                clip.SetData(said.Samples, 0);
                Debug.Log($"[{Constants.LOG_TAG}] break alarm: will say \"{name}\" ({said.Samples.Length / (float)said.Rate:F2} s, {said.Rate} Hz)");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: cannot read the spoken \"{name}\": {ex.Message}");
                return false;
            }
        }

        private void Dead(string why)
        {
            engineDead = true;
            Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: {why}; it says the pod phrase");
        }

        /// <summary>TextToSpeech.OnInitListener: called on the Android main thread.</summary>
        private sealed class InitListener : AndroidJavaProxy
        {
            private readonly BreakAlarmNameVoice owner;

            public InitListener(BreakAlarmNameVoice owner) : base("android.speech.tts.TextToSpeech$OnInitListener") => this.owner = owner;

            public void onInit(int status) => Volatile.Write(ref owner.initStatus, status);
        }
#endif

        public void Dispose()
        {
            if (clip != null) UnityEngine.Object.Destroy(clip);
            clip = null;
#if UNITY_ANDROID && !UNITY_EDITOR
            try { tts?.Call("shutdown"); }
            catch (Exception ex) { Debug.LogWarning($"[{Constants.LOG_TAG}] break alarm: speech engine shutdown: {ex.Message}"); }
            tts?.Dispose();
            tts = null;
#endif
        }
    }
}
