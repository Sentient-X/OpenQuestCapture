#nullable enable

namespace RealityLog.Rig
{
    /// <summary>Where the break alarm stands after one look; it climbs as the idle time grows.</summary>
    public enum BreakAlarmVerdict
    {
        /// <summary>A take is recording or stopping, or it is outside the shifts: silent, no clock running.</summary>
        Off,
        /// <summary>Nothing records, for less than <see cref="BreakAlarmPolicy.GraceSeconds"/>: the clock runs, silent.</summary>
        Counting,
        /// <summary>From <see cref="BreakAlarmPolicy.GraceSeconds"/>: a soft beep every 5 s.</summary>
        Soft,
        /// <summary>From <see cref="BreakAlarmPolicy.LoudAfterSeconds"/>: a loud beep every 2 s, the volume held.</summary>
        Loud,
        /// <summary>From <see cref="BreakAlarmPolicy.SirenAfterSeconds"/>: the siren, the volume held.</summary>
        Siren,
    }

    /// <summary>
    /// The floor's rule (owner, 2026-11-24): any running headset with no take for more than
    /// <see cref="GraceSeconds"/> since the last one ended (good or failed) sounds, loud enough to hear
    /// from the corner of the room, and climbs at 45 s, 60 s and 90 s: a soft beep, a loud beep, the
    /// siren. Build 133 (owner, 2026-12-10) puts back exactly build 99's alarm (OQC #67), with the
    /// person's name after each beep and between the siren's bursts, and nobody named while a
    /// hardware fault holds the pod (what it sounds like is <see cref="BreakAlarm"/>'s). Nothing but a
    /// take silences it: not signing out, not taking the headset off (the presence sensor is held
    /// closed on the floor's keep-awake pods anyway), not a rig refusing Start or a hardware fault (a
    /// refusal is still time without recording; builds 90–96 stayed silent for all three, and Pod 1
    /// on 96 sat 89 s idle without a sound). A Start the rig refuses never left idle, so it does not
    /// reset the clock. With no take since the app started, the clock runs from the start. No shift
    /// runs from <see cref="QuietFromHour"/>:00 to <see cref="QuietUntilHour"/>:00 headset local time
    /// (owner, 2026-11-25: shifts 07–13, 13–19, 19–01), so it stays silent then and its clock starts
    /// again at 07:00. Pure, no UnityEngine (tools/sx-rig-stub/BreakAlarmHarness.cs). Main thread only.
    /// </summary>
    public sealed class BreakAlarmPolicy
    {
        public const double GraceSeconds = 45.0;
        public const double LoudAfterSeconds = 60.0;
        public const double SirenAfterSeconds = 90.0;
        /// <summary>The first local hour with no shift (the 19–01 shift's end).</summary>
        public const int QuietFromHour = 1;
        /// <summary>The first local hour of the morning shift.</summary>
        public const int QuietUntilHour = 7;

        /// <summary>Whether <paramref name="localHour"/> (0–23, the headset's clock) falls outside every shift.</summary>
        public static bool Quiet(int localHour) => localHour >= QuietFromHour && localHour < QuietUntilHour;

        private double? idleSince;

        /// <summary>
        /// One look. <paramref name="now"/> is a monotonic clock in seconds; <paramref name="collecting"/>
        /// a take is recording or stopping; <paramref name="quiet"/> it is outside the shifts (<see cref="Quiet"/>).
        /// </summary>
        public BreakAlarmVerdict Observe(double now, bool collecting, bool quiet = false)
        {
            if (collecting || quiet)
            {
                idleSince = null;
                return BreakAlarmVerdict.Off;
            }
            idleSince ??= now;
            var idle = now - idleSince.Value;
            return idle >= SirenAfterSeconds ? BreakAlarmVerdict.Siren
                : idle >= LoudAfterSeconds ? BreakAlarmVerdict.Loud
                : idle >= GraceSeconds ? BreakAlarmVerdict.Soft
                : BreakAlarmVerdict.Counting;
        }

        /// <summary>Seconds since the last take ended (or the app started); null while a take records.</summary>
        public double? IdleSeconds(double now) => idleSince is double since ? now - since : (double?)null;
    }
}
