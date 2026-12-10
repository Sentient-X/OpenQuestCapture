// Host check of Assets/RealityLog/Scripts/Runtime/Rig/BreakAlarmPolicy.cs: any running headset with no
// take for 45 s since the last one ended (good or failed) beeps softly, loudly from 60 s and sounds the
// siren from 90 s (build 99, OQC #67), until a take records; a hardware fault holds it silent (the fault tone beeps instead). Signing in or
// out, the headset on or off and a rig refusing Start change nothing. And of BreakAlarmVoice.cs: the
// first name it calls between the siren's bursts, and the speech engine's WAV it reads the name from.
// Run by test_binding.sh; not part of the Unity project.
using System;
using RealityLog.Rig;

static class BreakAlarmHarness
{
    static int failures;

    static void Expect(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }

    static int Main()
    {
        var p = new BreakAlarmPolicy();
        BreakAlarmVerdict Look(double t, bool collecting = false) => p.Observe(t, collecting);

        Expect(BreakAlarmPolicy.GraceSeconds == 45.0, "the grace is 45 s (build 99, OQC #67)");
        Expect(BreakAlarmPolicy.LoudAfterSeconds == 60.0 && BreakAlarmPolicy.SirenAfterSeconds == 90.0, "loud beep from 60 s, siren from 90 s");

        Expect(Look(0) == BreakAlarmVerdict.Counting, "the app starts with no take: the clock starts, nobody signed in or not");
        Expect(Look(44.9) == BreakAlarmVerdict.Counting, "44.9 s: quiet");
        Expect(Look(45) == BreakAlarmVerdict.Soft, "45 s with no take since the app started: soft beep");
        Expect(Look(60) == BreakAlarmVerdict.Loud, "60 s: loud beep");
        Expect(Look(90) == BreakAlarmVerdict.Siren, "90 s: siren");
        Expect(Look(600) == BreakAlarmVerdict.Siren, "it keeps sounding the siren while nothing records");
        Expect(Look(601, collecting: true) == BreakAlarmVerdict.Off, "a take starts: silent");
        Expect(p.IdleSeconds(601) == null, "recording: no clock");
        Expect(Look(2000, collecting: true) == BreakAlarmVerdict.Off, "a long take never alarms");

        Expect(Look(2001) == BreakAlarmVerdict.Counting, "the take ends (good or failed): the clock starts from its end");
        Expect(Look(2030) == BreakAlarmVerdict.Counting, "29 s between takes: quiet");
        Expect(Math.Abs(p.IdleSeconds(2030)!.Value - 29) < 1e-9, "the idle seconds count from the take's end");
        Expect(Look(2035, collecting: true) == BreakAlarmVerdict.Off, "next take within the grace: never sounded");

        // A refused Start never leaves idle: the clock keeps the last take's end (Pod 1, 2026-11-24:
        // 89 s idle with refusals and no sound on build 96).
        Expect(Look(2100) == BreakAlarmVerdict.Counting, "a fresh idle spell starts at the take's end");
        Expect(Look(2120) == BreakAlarmVerdict.Counting, "refused starts in between change nothing");
        Expect(Look(2145) == BreakAlarmVerdict.Soft, "45 s after the last take: soft beep, whatever was refused");
        Expect(Look(2160) == BreakAlarmVerdict.Loud, "60 s: loud beep");
        Expect(Look(2189.9) == BreakAlarmVerdict.Loud, "89.9 s: still the loud beep");
        Expect(Look(2190) == BreakAlarmVerdict.Siren, "90 s: siren");
        Expect(Look(2191, collecting: true) == BreakAlarmVerdict.Off, "only a take silences it");

        // No shift from 01:00 to 07:00 (owner, 2026-11-25): silent, and the clock starts again at 07:00.
        Expect(!BreakAlarmPolicy.Quiet(0) && BreakAlarmPolicy.Quiet(1) && BreakAlarmPolicy.Quiet(6) && !BreakAlarmPolicy.Quiet(7), "quiet from 01:00 until 07:00");
        Expect(!BreakAlarmPolicy.Quiet(13) && !BreakAlarmPolicy.Quiet(19) && !BreakAlarmPolicy.Quiet(23), "every shift hour can sound");
        Expect(p.Observe(3000, false, quiet: false) == BreakAlarmVerdict.Counting, "00:59, idle: counting");
        Expect(p.Observe(3100, false, quiet: false) == BreakAlarmVerdict.Siren, "idle 100 s at 00:59: siren");
        Expect(p.Observe(3101, false, quiet: true) == BreakAlarmVerdict.Off, "01:00: silent at once");
        Expect(p.IdleSeconds(3101) == null, "the night keeps no clock");
        Expect(p.Observe(9000, false, quiet: true) == BreakAlarmVerdict.Off, "all night: silent");
        Expect(p.Observe(9001, false, quiet: false) == BreakAlarmVerdict.Counting, "07:00: the clock starts again");
        Expect(p.Observe(9046, false, quiet: false) == BreakAlarmVerdict.Soft, "45 s after 07:00 with no take: the soft beep");

        // A hardware fault holds the pod, not the person (owner, 2026-12-10): no break alarm or name, only the fault beep.
        var f = new BreakAlarmPolicy();
        Expect(f.Observe(0, false) == BreakAlarmVerdict.Counting && f.Observe(95, false) == BreakAlarmVerdict.Siren, "an idle pod with healthy hardware reaches the siren");
        Expect(f.Observe(96, false, hardwareFault: true) == BreakAlarmVerdict.Off, "a device fails: the siren and name stop at once (the fault alarm beeps)");
        Expect(f.Observe(600, false, hardwareFault: true) == BreakAlarmVerdict.Off && f.IdleSeconds(600) == null, "however long the fault holds it, nobody is called and no clock runs");
        Expect(f.Observe(601, false) == BreakAlarmVerdict.Counting, "the fault clears: the clock starts again");
        Expect(f.Observe(645.9, false) == BreakAlarmVerdict.Counting && f.Observe(646, false) == BreakAlarmVerdict.Soft, "the collector has the whole 45 s grace before the first beep");
        Expect(f.Observe(700, true, hardwareFault: true) == BreakAlarmVerdict.Off, "a fault during a take: no siren either");

        // The hardware fault alarm (owner, 2026-11-26): a middling rate slowing to once every 5 s.
        var h = new HardwareAlarmPolicy();
        Expect(!h.Beep(0, faulted: false), "no fault: silent");
        var beeps = new System.Collections.Generic.List<double>();
        for (var t = 100.0; t < 160.0; t += 0.25) if (h.Beep(t, faulted: true)) beeps.Add(t);
        Expect(beeps.Count > 0 && beeps[0] == 100.0, "a fault beeps at once");
        Expect(Math.Abs(beeps[1] - beeps[0] - HardwareAlarmPolicy.FirstEverySeconds) < 0.26, "first wait about 1 s: " + (beeps[1] - beeps[0]));
        var gaps = new System.Collections.Generic.List<double>();
        for (var i = 1; i < beeps.Count; i++) gaps.Add(beeps[i] - beeps[i - 1]);
        var slowing = true;
        for (var i = 1; i < gaps.Count; i++) if (gaps[i] < gaps[i - 1] - 1e-9) slowing = false;
        Expect(slowing, "it only slows down: " + string.Join(", ", gaps));
        Expect(Math.Abs(gaps[gaps.Count - 1] - 5.0) < 0.26, "it settles at once every 5 s: " + gaps[gaps.Count - 1]);
        Expect(!h.Beep(160.1, faulted: false), "the fault clears: silent");
        Expect(h.Beep(170, faulted: true) && !h.Beep(170.5, faulted: true) && h.Beep(171, faulted: true), "a new fault starts again at the middling rate");

        // The volume: the break alarm at 70 % from its loud beep on, as build 99 held it; the fault
        // tone at 70 %, 50 % after five minutes ringing (owner, 2026-11-26).
        var v = new AlarmVolumePolicy();
        Expect(v.Fraction(0, sounding: false) == null, "no alarm: the collector's volume");
        Expect(v.Fraction(10, sounding: true, breakAlarm: true) == 0.7, "the break alarm holds 70 %");
        Expect(v.Fraction(400, sounding: true, breakAlarm: true) == 0.7, "and keeps 70 % however long it sounds");
        var w = new AlarmVolumePolicy();
        Expect(w.Fraction(10, sounding: true) == 0.7, "the fault tone starts at 70 %");
        Expect(w.Fraction(309.9, sounding: true) == 0.7, "still 70 % at 4:59");
        Expect(w.Fraction(310, sounding: true) == 0.5, "50 % from five minutes ringing");
        Expect(w.Fraction(311, sounding: false) == null && w.Fraction(312, sounding: true) == 0.7, "a break in the ringing starts again at 70 %");

        // It calls the person by first name: the floor's collector, else the paired phone's.
        Expect(BreakAlarmVoice.FirstName("Rahul Kumar") == "Rahul" && BreakAlarmVoice.FirstName("  priya ") == "priya", "\"Rahul Kumar\" is called \"Rahul\"");
        Expect(BreakAlarmVoice.FirstName("Md. Arif") == "Md" && BreakAlarmVoice.FirstName("Anne-Marie D'Souza") == "Anne-Marie", "a dotted or hyphenated first word is kept as a word");
        Expect(BreakAlarmVoice.FirstName(null) == null && BreakAlarmVoice.FirstName("") == null && BreakAlarmVoice.FirstName("   ") == null, "nobody named: no name, the siren alone");
        Expect(BreakAlarmVoice.FirstName("usr_01HZX9") == null && BreakAlarmVoice.FirstName("3f2a9c1e-77b0") == null
            && BreakAlarmVoice.FirstName("prince@sentientx.io") == null, "a collector id in place of a name is not called out");
        Expect(BreakAlarmVoice.FirstName("A") == null && BreakAlarmVoice.FirstName("-Ravi") == null, "one letter, or a word that starts with a mark, is not a name");

        byte[] Wav(short[] samples, int rate, int channels, bool complete = true)
        {
            var data = samples.Length * 2;
            var b = new byte[44 + data];
            void Put(int at, string s) { for (var i = 0; i < 4; i++) b[at + i] = (byte)s[i]; }
            void U32(int at, int x) { b[at] = (byte)x; b[at + 1] = (byte)(x >> 8); b[at + 2] = (byte)(x >> 16); b[at + 3] = (byte)(x >> 24); }
            Put(0, "RIFF"); U32(4, 36 + data); Put(8, "WAVE"); Put(12, "fmt "); U32(16, 16);
            b[20] = 1; b[22] = (byte)channels; U32(24, rate); U32(28, rate * 2 * channels); b[32] = (byte)(2 * channels); b[34] = 16;
            Put(36, "data"); U32(40, complete ? data : data * 2);
            for (var i = 0; i < samples.Length; i++) { b[44 + 2 * i] = (byte)samples[i]; b[45 + 2 * i] = (byte)(samples[i] >> 8); }
            return b;
        }
        var tone = new short[22050];
        for (var i = 0; i < tone.Length; i++) tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * 300 * i / 22050.0));
        var spoken = BreakAlarmVoice.ReadWav(Wav(tone, 22050, 1), "Rahul");
        Expect(spoken is BreakAlarmVoice.Phrase sp && sp.Rate == 22050 && sp.Samples.Length == 22050 && sp.Words == "Rahul",
            "the engine's 22.05 kHz mono WAV reads as a 1 s phrase that says \"Rahul\"");
        var peak = 0f;
        if (spoken is BreakAlarmVoice.Phrase lifted) foreach (var x in lifted.Samples) peak = Math.Max(peak, Math.Abs(x));
        Expect(peak > 0.9f && peak <= 0.971f, "a quiet engine voice is lifted to a 0.97 peak");
        var stereo = BreakAlarmVoice.ReadWav(Wav(tone, 24000, 2), "Rahul");
        Expect(stereo is BreakAlarmVoice.Phrase st && st.Samples.Length == tone.Length / 2 && st.Rate == 24000, "stereo is mixed down to mono");
        Expect(BreakAlarmVoice.ReadWav(Wav(tone, 22050, 1, complete: false), "Rahul") == null, "a WAV still being written (data longer than the file) is not ready");
        Expect(BreakAlarmVoice.ReadWav(Wav(new short[4000], 22050, 1), "Rahul") == null, "a silent WAV is no phrase");
        Expect(BreakAlarmVoice.ReadWav(new byte[44], "Rahul") == null && BreakAlarmVoice.ReadWav(null, "Rahul") == null
            && BreakAlarmVoice.ReadWav(new byte[4096], "Rahul") == null, "not a WAV (empty, none, zeros): no phrase");

        Console.WriteLine(failures == 0 ? "ALL PASS break alarm" : failures + " FAILED break alarm");
        return failures == 0 ? 0 : 1;
    }
}
