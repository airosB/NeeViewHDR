using System;
using System.Runtime;

namespace NeeView
{
    /// <summary>
    /// 起動のあいだ GC を止めて、起動を速くする。
    /// </summary>
    /// <remarks>
    /// 決めた量を確保し終えると、GC を止める状態は自動で解除され、普段どおり GC が動く。
    /// </remarks>
    internal static class StartupGCSuppressor
    {
        /// <summary>
        /// GC を止めておく確保の量。起動中の確保 (40MB ほど) に余裕を持たせた量にする
        /// </summary>
        private const long TotalSize = 96L * 1024 * 1024;

        private static bool _isStarted;

        public static void Start()
        {
            try
            {
                _isStarted = GC.TryStartNoGCRegion(TotalSize);
                StartupLog.Mark($"StartupGCSuppressor.Start: {_isStarted}");
            }
            catch (Exception ex)
            {
                StartupLog.Mark($"StartupGCSuppressor.Start failed: {ex.Message}");
            }
        }

        public static void Stop()
        {
            if (!_isStarted) return;
            _isStarted = false;

            // 確保が決めた量を超えたときは、すでに解除されている
            if (GCSettings.LatencyMode != GCLatencyMode.NoGCRegion)
            {
                StartupLog.Mark("StartupGCSuppressor.Stop: already ended");
                return;
            }

            try
            {
                GC.EndNoGCRegion();
                StartupLog.Mark("StartupGCSuppressor.Stop: ended");
            }
            catch (InvalidOperationException ex)
            {
                StartupLog.Mark($"StartupGCSuppressor.Stop failed: {ex.Message}");
            }
        }
    }
}
