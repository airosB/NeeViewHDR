using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;

namespace NeeView
{
    /// <summary>
    /// 起動時間の計測ログ。
    /// Release ビルドでも Trace 経由で出力する (LogFile 指定時に確認できる)。
    /// </summary>
    /// <remarks>
    /// ログファイルの出力先が決まる前に書いた行は手元にためておき、<see cref="AttachOutput"/> でまとめて出力する。
    /// 各行の末尾には、プロセス全体の JIT と GC の累計を付ける。
    /// 区間の差分が大きいのに JIT の増分が小さいときは、GC の停止時間 (pause) が増えていないかを見る。
    /// </remarks>
    public static class StartupLog
    {
        private const string Prefix = "[Startup]";

        private static readonly Stopwatch _sw = Stopwatch.StartNew();
        private static readonly long _processOffsetMs = GetProcessOffsetMs();
        private static readonly System.Threading.Lock _lock = new();
        private static List<string>? _pending = new();
        private static long _lastMs;
        private static volatile bool _isFinished;

        /// <summary>
        /// 起動完了。以降のログ出力を止める
        /// </summary>
        public static void Finish()
        {
            Mark("StartupLog.Finish");
            _isFinished = true;

            // 出力先が最後まで決まらなかったときは、ためていた行を捨てる
            lock (_lock)
            {
                _pending = null;
            }
        }

        /// <summary>
        /// 出力先 (Trace のリスナー) の準備ができたことを知らせる。ためていた行をここで出力する
        /// </summary>
        public static void AttachOutput()
        {
            lock (_lock)
            {
                if (_pending is null) return;
                foreach (var line in _pending)
                {
                    Trace.WriteLine(line);
                }
                _pending = null;
            }
        }

        /// <summary>
        /// プロセス開始からの経過時間(ms)。
        /// ランタイム初期化など Main に入る前の時間も含む。
        /// </summary>
        public static long ElapsedMilliseconds => _processOffsetMs + _sw.ElapsedMilliseconds;

        /// <summary>
        /// 現在の経過時間と、直前のログからの差分を出力する
        /// </summary>
        public static void Mark(string label)
        {
            if (_isFinished) return;

            var now = ElapsedMilliseconds;
            lock (_lock)
            {
                var delta = now - _lastMs;
                _lastMs = now;
                WriteLineCore($"{Prefix} {now,6}ms (+{delta,5}ms) {label} {GetRuntimeText()} t={System.Environment.CurrentManagedThreadId}");
            }
        }

        /// <summary>
        /// 区間の所要時間を計測する。Dispose 時に出力する
        /// </summary>
        public static IDisposable Span(string label)
        {
            return new SpanScope(label);
        }

        /// <summary>
        /// 計測済みの所要時間を出力する。
        /// <see cref="Mark"/> と違い、直前のログからの差分の基準は更新しない
        /// </summary>
        public static void WriteSpan(string label, double durationMilliseconds)
        {
            if (_isFinished) return;

            var now = ElapsedMilliseconds;
            lock (_lock)
            {
                WriteLineCore($"{Prefix} {now,6}ms (span {durationMilliseconds,5:F0}ms) {label} {GetRuntimeText()} t={System.Environment.CurrentManagedThreadId}");
            }
        }

        /// <summary>
        /// 1 行を出力する。_lock の中から呼ぶこと
        /// </summary>
        private static void WriteLineCore(string line)
        {
            if (_pending is not null)
            {
                _pending.Add(line);
            }
            else
            {
                Trace.WriteLine(line);
            }
        }

        /// <summary>
        /// JIT コンパイルと GC の累計 (プロセス全体)。起動時間のうち JIT と GC が占める割合の確認用。
        /// gc は世代 0/1/2 ごとの回数、pause は GC でスレッドが止まっていた時間の合計になる
        /// </summary>
        private static string GetRuntimeText()
        {
            return $"[jit={JitInfo.GetCompilationTime().TotalMilliseconds:F0}ms/{JitInfo.GetCompiledMethodCount()}m gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} pause={GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms]";
        }

        private static long GetProcessOffsetMs()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                return Math.Max(0, (long)(DateTime.Now - process.StartTime).TotalMilliseconds);
            }
            catch
            {
                return 0;
            }
        }

        private sealed class SpanScope : IDisposable
        {
            private readonly string _label;
            private readonly long _start = ElapsedMilliseconds;

            public SpanScope(string label)
            {
                _label = label;
            }

            public void Dispose()
            {
                WriteSpan(_label, ElapsedMilliseconds - _start);
            }
        }
    }
}
