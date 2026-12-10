#nullable enable

using System;

namespace RealityLog.Rig
{
    /// <summary>
    /// What the break alarm says. Since build 133 (owner, 2026-12-10): the first name of the person
    /// the pod records for (<see cref="FirstName"/>), spoken by the headset's own text-to-speech
    /// engine (BreakAlarmNameVoice; the Quest ships one, HzOS Text-to-Speech) and read back here
    /// (<see cref="ReadWav"/>). With nobody on the pod, or no engine, what it said from 2026-11-25:
    /// "Pod N, start now." for the pod number in the headset's pod name, or "Start now." when the
    /// name carries none, recorded in <c>Resources/sx_break_alarm_voice.bytes</c>
    /// (tools/break-alarm-voice/build_voice.py). Pure, no UnityEngine
    /// (tools/sx-rig-stub/BreakAlarmHarness.cs).
    /// </summary>
    public static class BreakAlarmVoice
    {
        /// <summary>The Resources name of the recorded phrases.</summary>
        public const string ResourceName = "sx_break_alarm_voice";

        /// <summary>One phrase: mono samples in -1..1 at <see cref="Rate"/> Hz.</summary>
        public readonly struct Phrase
        {
            public Phrase(float[] samples, int rate, int? pod, string? words = null)
            {
                Samples = samples;
                Rate = rate;
                Pod = pod;
                spoken = words;
            }

            private readonly string? spoken;

            public float[] Samples { get; }
            public int Rate { get; }
            /// <summary>The pod number the phrase names; null for the one that only says "Start now" and for a name.</summary>
            public int? Pod { get; }
            public string Words => spoken ?? (Pod is int pod ? $"Pod {pod}, start now" : "Start now");
        }

        /// <summary>
        /// The name to call out: the first word of <paramref name="fullName"/> ("Rahul Kumar" is
        /// "Rahul"), letters with an inner ' or - only, 2 to 30 long. Null for no name and for what
        /// is not a name (the rig falls back to the collector's id when the name is empty), so the
        /// alarm says the pod phrase instead.
        /// </summary>
        public static string? FirstName(string? fullName)
        {
            if (fullName == null) return null;
            var words = fullName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return null;
            var word = words[0].TrimEnd('.', ',');
            if (word.Length < 2 || word.Length > 30) return null;
            foreach (var c in word)
                if (!char.IsLetter(c) && c != '\'' && c != '-') return null;
            return char.IsLetter(word[0]) && char.IsLetter(word[word.Length - 1]) ? word : null;
        }

        /// <summary>
        /// A spoken name out of the WAV the text-to-speech engine wrote: 16-bit PCM, mono or stereo
        /// (mixed down), 8 to 48 kHz, its data chunk complete. The engine writes the header last, so
        /// a file still being written reads as null. The samples are lifted to a 0.97 peak with 5 ms
        /// edges, as the recorded phrases are. Null for anything else, never a throw.
        /// </summary>
        public static Phrase? ReadWav(byte[]? file, string words)
        {
            if (file == null || file.Length < 44) return null;
            if (file[0] != 'R' || file[1] != 'I' || file[2] != 'F' || file[3] != 'F') return null;
            if (file[8] != 'W' || file[9] != 'A' || file[10] != 'V' || file[11] != 'E') return null;
            int channels = 0, rate = 0, bits = 0;
            long at = 12;
            while (at + 8 <= file.Length)
            {
                var i0 = (int)at;
                var id = new string(new[] { (char)file[i0], (char)file[i0 + 1], (char)file[i0 + 2], (char)file[i0 + 3] });
                long size = U32(file, i0 + 4);
                var body = i0 + 8;
                if (id == "fmt " && size >= 16 && body + 16 <= file.Length)
                {
                    if ((file[body] | (file[body + 1] << 8)) != 1) return null; // PCM only
                    channels = file[body + 2] | (file[body + 3] << 8);
                    rate = (int)U32(file, body + 4);
                    bits = file[body + 14] | (file[body + 15] << 8);
                }
                else if (id == "data")
                {
                    if (channels < 1 || channels > 2 || bits != 16 || rate < 8000 || rate > 48000) return null;
                    var frame = 2 * channels;
                    if (size < frame || body + size > file.Length) return null;
                    var samples = new float[size / frame];
                    var peak = 0f;
                    for (var i = 0; i < samples.Length; i++)
                    {
                        var sum = 0f;
                        for (var c = 0; c < channels; c++)
                        {
                            var b = body + i * frame + c * 2;
                            sum += (short)(file[b] | (file[b + 1] << 8)) / 32768f;
                        }
                        samples[i] = sum / channels;
                        peak = Math.Max(peak, Math.Abs(samples[i]));
                    }
                    if (peak < 0.01f) return null; // silence: the engine said nothing
                    var gain = 0.97f / peak;
                    var edge = Math.Max(1, rate / 200);
                    for (var i = 0; i < samples.Length; i++)
                        samples[i] *= gain * Math.Min(1f, Math.Min(i, samples.Length - 1 - i) / (float)edge);
                    return new Phrase(samples, rate, null, words);
                }
                at = body + size + (size & 1);
            }
            return null;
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
