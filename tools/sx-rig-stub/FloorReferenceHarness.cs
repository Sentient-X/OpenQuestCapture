// Host check of Assets/RealityLog/Scripts/Runtime/FloorReference.cs: a take over a saved room boundary
// raises no doubt for a seated or standing collector; a missing or stationary boundary and a head at no
// collector's height do. Run by test_binding.sh; not part of the Unity project.
using System;
using RealityLog;

static class FloorReferenceHarness
{
    static int failures;
    static void Expect(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }

    static int Main()
    {
        foreach (var head in new[] { 0.7f, 1.18f, 1.40f, 1.75f, 2.0f })
            Expect(new FloorReference(true, 3f, 2.5f, head).Doubt == null, $"a saved boundary and a head at {head} m raise no doubt");
        foreach (var head in new[] { -1.02f, 0.53f, 2.53f })
            Expect(new FloorReference(true, 3f, 2.5f, head).Doubt?.Contains("height") == true, $"a head at {head} m is doubted over a saved boundary");
        Expect(new FloorReference(false, 0f, 0f, 1.3f).Doubt?.Contains("guessing") == true, "no boundary is doubted at a plausible height");
        Expect(new FloorReference(true, 0f, 0f, 1.3f).Doubt?.Contains("guessing") == true, "a boundary with no play area is doubted");
        Expect(new FloorReference(false, 0f, 0f, 2.53f).Doubt?.Contains("height") == true, "an impossible height is named before a missing boundary");
        Expect(new FloorReference(true, 3f, 2.5f, null).Doubt == null, "an untracked head alone raises no doubt");
        Expect(new FloorReference(true, 3f, 2.5f, 1.234f).ToString() == "boundary=configured, play_area=3.00x2.50 m, head=1.23 m", "the log line");
        Expect(new FloorReference(false, 0f, 0f, null).ToString() == "boundary=none, play_area=0.00x0.00 m, head=not tracked", "the log line without a boundary or a tracked head");
        var broken = new FloorReference(true, float.NaN, float.PositiveInfinity, float.NaN);
        Expect(broken.HeadHeightMeters == null && broken.PlayAreaWidthMeters == 0f && broken.PlayAreaDepthMeters == 0f, "numbers JSON cannot hold are dropped");
        return failures == 0 ? 0 : 1;
    }
}
