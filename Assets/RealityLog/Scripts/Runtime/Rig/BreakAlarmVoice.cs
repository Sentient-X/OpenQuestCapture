#nullable enable

using System;

namespace RealityLog.Rig
{
    /// <summary>
    /// What the break alarm says: "Pod N, start now." for the pod number in the headset's pod name,
    /// or "Start now." when the name carries none (owner, 2026-11-25: a beep says nothing; the room
    /// should hear which pod is idle and what to do). The phrases ship recorded in
    /// <c>Resources/sx_break_alarm_voice.bytes</c> (tools/break-alarm-voice/build_voice.py: the Quest
    /// has no speech engine of its own to ask). <see cref="Loudest"/> drives a phrase as loud as its
    /// samples can carry (owner, 2026-11-29: the room could not hear it). Pure, no UnityEngine
    /// (tools/sx-rig-stub/BreakAlarmHarness.cs).
    /// </summary>
    public static class BreakAlarmVoice
    {
        /// <summary>The Resources name of the recorded phrases.</summary>
        public const string ResourceName = "sx_break_alarm_voice";

        /// <summary>One phrase: mono samples in -1..1 at <see cref="Rate"/> Hz.</summary>
        public readonly struct Phrase
        {
            public Phrase(float[] samples, int rate, int? pod)
            {
                Samples = samples;
                Rate = rate;
                Pod = pod;
            }

            public float[] Samples { get; }
            public int Rate { get; }
            /// <summary>The pod number the phrase names; null for the one that only says "Start now."</summary>
            public int? Pod { get; }
            public string Words => Pod is int pod ? $"Pod {pod}, start now" : "Start now";
        }

        /// <summary>
        /// The pod number in a pod name: the digits right after the word "pod" ("Pod 11", "pod4-quest",
        /// "pod5-quest-3" is 5, "Pod 6 (Pi)"). Null when the name has no "pod" followed by a number
        /// from 1 to 99.
        /// </summary>
        public static int? PodNumber(string? podName)
        {
            if (string.IsNullOrEmpty(podName)) return null;
            var name = podName!;
            for (var at = name.IndexOf("pod", StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = name.IndexOf("pod", at + 3, StringComparison.OrdinalIgnoreCase))
            {
                var i = at + 3;
                while (i < name.Length && (name[i] == ' ' || name[i] == '-' || name[i] == '_' || name[i] == '#')) i++;
                var start = i;
                var number = 0;
                while (i < name.Length && name[i] >= '0' && name[i] <= '9' && i - start < 4) number = number * 10 + (name[i++] - '0');
                if (i > start && number >= 1 && number <= 99) return number;
            }
            return null;
        }

        /// <summary>
        /// The phrase for <paramref name="podName"/> out of the recorded file: the pod's own, else the
        /// one with no number. Null when the file is not the recorded phrases or holds neither.
        /// Layout, little-endian: "SXBV", u32 version (1), u32 sample rate, u32 count, then per phrase
        /// i32 pod number (0 = no number), u32 first sample, u32 sample count; then 16-bit samples.
        /// </summary>
        public static Phrase? Read(byte[]? file, string? podName)
        {
            const int Header = 16;
            if (file == null || file.Length < Header) return null;
            if (file[0] != 'S' || file[1] != 'X' || file[2] != 'B' || file[3] != 'V') return null;
            if (U32(file, 4) != 1) return null;
            var rate = U32(file, 8);
            var count = U32(file, 12);
            if (rate < 8000 || rate > 48000 || count == 0 || count > 1000) return null;
            var body = Header + (long)count * 12;
            if (body > file.Length) return null;

            var wanted = PodNumber(podName) ?? 0;
            var found = Row(file, (int)count, wanted);
            if (found < 0 && wanted != 0)
            {
                wanted = 0;
                found = Row(file, (int)count, 0);
            }
            if (found < 0) return null;
            long first = U32(file, found + 4);
            long length = U32(file, found + 8);
            if (length == 0 || body + (first + length) * 2 > file.Length) return null;

            var samples = new float[length];
            var at = (int)(body + first * 2);
            for (var i = 0; i < samples.Length; i++, at += 2)
                samples[i] = (short)(file[at] | (file[at + 1] << 8)) / 32768f;
            return new Phrase(samples, (int)rate, wanted == 0 ? (int?)null : wanted);
        }

        /// <summary>
        /// The level <see cref="Loudest"/> drives a phrase to (root mean square, full scale = 1): 6 dB
        /// under a full-scale square wave. The recorded phrases sit near 0.2, so this is about 8 dB up.
        /// </summary>
        public const double LoudestRms = 0.5;

        /// <summary>The most a phrase is driven; a recording too faint to reach the level stops here.</summary>
        private const double MostDrive = 64.0;

        /// <summary>
        /// <paramref name="samples"/> as loud as they can be said (owner, 2026-11-29: at the recorded
        /// level the room could not hear "start now"; speech peaks at full scale while most of it sits
        /// far below, which is why it was so much quieter than the old siren). Each sample goes through
        /// one soft limiter, tanh(drive x sample), with the drive chosen so the whole phrase reaches
        /// <see cref="LoudestRms"/>: the quiet parts come up, the peaks flatten against full scale, the
        /// words stay clear (a megaphone's sound). Every pod's phrase ends at the same level. Never
        /// leaves -1..1; a sound already at the level or above is returned as recorded. A new array.
        /// </summary>
        public static float[] Loudest(float[] samples)
        {
            var driven = (float[])samples.Clone();
            if (driven.Length == 0 || Level(samples, 1.0, limited: false) >= LoudestRms) return driven;
            if (Level(samples, MostDrive, limited: true) <= 0) return driven;
            double low = 1.0, high = MostDrive;
            for (var step = 0; step < 40; step++)
            {
                var middle = 0.5 * (low + high);
                if (Level(samples, middle, limited: true) < LoudestRms) low = middle;
                else high = middle;
            }
            for (var i = 0; i < driven.Length; i++) driven[i] = (float)Math.Tanh(high * samples[i]);
            return driven;
        }

        /// <summary>The root mean square of the samples times <paramref name="drive"/>, through the limiter or not.</summary>
        private static double Level(float[] samples, double drive, bool limited)
        {
            double sum = 0;
            foreach (var sample in samples)
            {
                var x = limited ? Math.Tanh(drive * sample) : drive * sample;
                sum += x * x;
            }
            return Math.Sqrt(sum / samples.Length);
        }

        /// <summary>Where the row for <paramref name="pod"/> starts in the file; -1 when there is none.</summary>
        private static int Row(byte[] file, int count, int pod)
        {
            for (var k = 0; k < count; k++)
            {
                var row = 16 + k * 12;
                if ((int)U32(file, row) == pod) return row;
            }
            return -1;
        }

        private static uint U32(byte[] b, int at) =>
            (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));
    }
}
