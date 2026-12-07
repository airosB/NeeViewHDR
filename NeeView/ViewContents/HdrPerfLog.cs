using System.Diagnostics;

namespace NeeView
{
    /// <summary>
    /// HDR 表示のコントロールを作り直すときの所要時間をログに出す。
    /// 行どうしを比べられるよう、どの行も同じ時計の経過時間（t=、ミリ秒）を先頭に付ける。
    /// 集計は tools/HdrDiag/Summarize-HdrPerf.ps1 で行う。
    /// </summary>
    internal static class HdrPerfLog
    {
        private static readonly long Origin = Stopwatch.GetTimestamp();

        // 静的コンストラクタを書いておくと、Origin はどのメンバーを最初に使ったときにも決まる。
        // 書かないと、Origin を読む Write を初めて呼ぶまで初期化が遅れることがある。
        static HdrPerfLog()
        {
        }

        /// <summary>
        /// 現在の時刻。区間の始まりを覚えておくのに使う。
        /// </summary>
        public static long Now => Stopwatch.GetTimestamp();

        /// <summary>
        /// from から to までのミリ秒。
        /// </summary>
        public static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

        /// <summary>
        /// from から現在までのミリ秒。
        /// </summary>
        public static double Since(long from) => Ms(from, Now);

        /// <summary>
        /// QueryPerformanceCounter の値（Stopwatch と同じ時計）を、t= と同じ経過時間に直す。
        /// DXGI が返す時刻（Desktop Duplication の LastPresentTime など）を、ログの時刻と並べるのに使う。
        /// </summary>
        public static double MsFromTimestamp(long timestamp) => Ms(Origin, timestamp);

        public static void Write(string message)
        {
            Trace.WriteLine($"HDRPERF: t={Ms(Origin, Now):0.0} {message}");
        }

        /// <summary>
        /// HDRPERF と同じ時計で、別の見出しの行を出す。集計スクリプトの対象には入らない。
        /// </summary>
        public static void WriteTagged(string tag, string message)
        {
            Trace.WriteLine($"{tag}: t={Ms(Origin, Now):0.0} {message}");
        }
    }
}
