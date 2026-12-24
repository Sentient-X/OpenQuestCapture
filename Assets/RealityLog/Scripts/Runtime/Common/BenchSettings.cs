#nullable enable

using System.Threading;

namespace RealityLog.Common
{
    /// <summary>
    /// A development headset's bench settings for the next take, published by BenchProbe (only under
    /// pod_config.json's dev_offline, from files/bench_probe.json) and read where the take starts. On
    /// every other headset nothing sets them and each reads as its default.
    /// </summary>
    public static class BenchSettings
    {
        private static long poseGridTicks;

        /// <summary>
        /// The pose sampling grid in seconds for takes that start now, or 0 for the logger's own
        /// (20 ms): OQC#142's higher-rate benchmark (e.g. 0.005, 0.0034, 0.0017). Any thread.
        /// </summary>
        public static double PoseGridSeconds
        {
            get => Interlocked.Read(ref poseGridTicks) / 1e7;
            set => Interlocked.Exchange(ref poseGridTicks, (long)(value * 1e7));
        }
    }
}
