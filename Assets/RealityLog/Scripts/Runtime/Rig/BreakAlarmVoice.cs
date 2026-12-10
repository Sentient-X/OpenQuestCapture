#nullable enable

using System;

namespace RealityLog.Rig
{
    /// <summary>
    /// The name the break alarm calls between its siren bursts (owner, 2026-12-10, build 133): the
    /// first name of the person the pod records for (<see cref="FirstName"/>), spoken by the
    /// headset's own text-to-speech engine (BreakAlarmNameVoice; the Quest ships one, HzOS
    /// Text-to-Speech) and read back here (<see cref="ReadWav"/>). It replaced the recorded
    /// "Pod N, start now" of 2026-11-25. Pure, no UnityEngine (tools/sx-rig-stub/BreakAlarmHarness.cs).
    /// </summary>
    public static class BreakAlarmVoice
    {
        /// <summary>One spoken phrase: mono samples in -1..1 at <see cref="Rate"/> Hz.</summary>
        public readonly struct Phrase
        {
            public Phrase(float[] samples, int rate, string words)
            {
                Samples = samples;
                Rate = rate;
                Words = words;
            }

            public float[] Samples { get; }
            public int Rate { get; }
            public string Words { get; }
        }

        /// <summary>
        /// The name to call out: the first word of <paramref name="fullName"/> ("Rahul Kumar" is
        /// "Rahul"), letters with an inner ' or - only, 2 to 30 long. Null for no name and for what
        /// is not a name (the rig falls back to the collector's id when the name is empty), so the
        /// siren sounds alone.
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
        /// edges so the name carries over the room. Null for anything else, never a throw.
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
                    return new Phrase(samples, rate, words);
                }
                at = body + size + (size & 1);
            }
            return null;
        }

        private static uint U32(byte[] b, int at) =>
            (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));
    }
}
