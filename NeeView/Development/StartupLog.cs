using System;
using System.Diagnostics;
using System.Runtime;

namespace NeeView
{
    /// <summary>
    /// 起動時間の計測ログ。
    /// Release ビルドでも Trace 経由で出力する (LogFile 指定時に確認できる)。
    /// </summary>
    public static class StartupLog
    {
        private const string Prefix = "[Startup]";

        private static readonly Stopwatch _sw = Stopwatch.StartNew();
        private static readonly long _processOffsetMs = GetProcessOffsetMs();
        private static long _lastMs;
        private static volatile bool _isFinished;

        /// <summary>
        /// 起動完了。以降のログ出力を止める
        /// </summary>
        public static void Finish()
        {
            Mark("StartupLog.Finish");
            _isFinished = true;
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
            long delta;
            lock (_sw)
            {
                delta = now - _lastMs;
                _lastMs = now;
            }
            Trace.WriteLine($"{Prefix} {now,6}ms (+{delta,5}ms) {label} {GetJitText()} t={System.Environment.CurrentManagedThreadId}");
        }

        /// <summary>
        /// 区間の所要時間を計測する。Dispose 時に出力する
        /// </summary>
        public static IDisposable Span(string label)
        {
            return new SpanScope(label);
        }

        /// <summary>
        /// JIT コンパイルの累計 (プロセス全体)。起動時間のうち JIT が占める割合の確認用
        /// </summary>
        private static string GetJitText()
        {
            return $"[jit={JitInfo.GetCompilationTime().TotalMilliseconds:F0}ms/{JitInfo.GetCompiledMethodCount()}m]";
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
                if (_isFinished) return;

                var now = ElapsedMilliseconds;
                Trace.WriteLine($"{Prefix} {now,6}ms (span {now - _start,5}ms) {_label} {GetJitText()} t={System.Environment.CurrentManagedThreadId}");
            }
        }
    }
}
