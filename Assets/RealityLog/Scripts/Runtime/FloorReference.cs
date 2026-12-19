# nullable enable

using System.Globalization;

namespace RealityLog
{
    /// <summary>
    /// What a take's heights stand on (Sentient-X/sx#7274). Poses are recorded over the headset's floor
    /// (tracking origin FloorLevel). Horizon OS takes that floor from the boundary saved in the room;
    /// with none it guesses one 1.22 m below the headset, and the guess moves between takes. Read once at
    /// the start of each take. Advisory: it names a floor that looks wrong and never refuses a take.
    /// </summary>
    public readonly struct FloorReference
    {
        /// <summary>A head outside this is no collector's, seated or standing (a seated one on a right
        /// floor read 1.18-1.40 m). A head inside it can still be over a wrong floor.</summary>
        public const float LowestHeadMeters = 0.7f;
        public const float HighestHeadMeters = 2.0f;

        /// <summary>The runtime reports a boundary. Whether it also says so for the stationary boundary
        /// it makes by itself is not established, so read it with the play area.</summary>
        public readonly bool BoundaryConfigured;

        /// <summary>The saved boundary's play area; 0 by 0 when the runtime gives none.</summary>
        public readonly float PlayAreaWidthMeters;
        public readonly float PlayAreaDepthMeters;

        /// <summary>The head over the runtime's floor; null when its position was not tracked.</summary>
        public readonly float? HeadHeightMeters;

        /// <summary>A number that is not finite is dropped: tracking_origin.json is JSON the seal reads.</summary>
        public FloorReference(bool boundaryConfigured, float playAreaWidthMeters,
            float playAreaDepthMeters, float? headHeightMeters)
        {
            BoundaryConfigured = boundaryConfigured;
            PlayAreaWidthMeters = float.IsFinite(playAreaWidthMeters) ? playAreaWidthMeters : 0f;
            PlayAreaDepthMeters = float.IsFinite(playAreaDepthMeters) ? playAreaDepthMeters : 0f;
            HeadHeightMeters = headHeightMeters is float head && float.IsFinite(head) ? head : (float?)null;
        }

        /// <summary>A room-scale boundary is saved, so the floor is one a person confirmed.</summary>
        public bool HasSavedBoundary =>
            BoundaryConfigured && PlayAreaWidthMeters > 0f && PlayAreaDepthMeters > 0f;

        /// <summary>Why the floor may be wrong, or null when nothing says so.</summary>
        public string? Doubt
        {
            get
            {
                if (HeadHeightMeters is float head && (head < LowestHeadMeters || head > HighestHeadMeters))
                {
                    return "the head is at no collector's height: set the floor in the headset's boundary settings";
                }

                return HasSavedBoundary
                    ? null
                    : "no saved room boundary: the headset is guessing its floor";
            }
        }

        public override string ToString() => string.Format(
            CultureInfo.InvariantCulture,
            "boundary={0}, play_area={1:0.00}x{2:0.00} m, head={3}",
            BoundaryConfigured ? "configured" : "none",
            PlayAreaWidthMeters,
            PlayAreaDepthMeters,
            HeadHeightMeters is float head
                ? head.ToString("0.00", CultureInfo.InvariantCulture) + " m"
                : "not tracked");
    }
}
