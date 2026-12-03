using System;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;

namespace NeeView
{
    /// <summary>
    /// 起動中に UI スレッドが何の処理で塞がっているかを調べる計測。
    /// Dispatcher の処理 (レイアウト、描画、コマンド実行など) のうち、時間のかかったものを出力する。
    /// </summary>
    public static class StartupDispatcherProbe
    {
        /// <summary>
        /// この時間(ms)以上かかった処理だけ出力する
        /// </summary>
        private const double ThresholdMilliseconds = 8.0;

        private static readonly PropertyInfo? _nameProperty = typeof(DispatcherOperation).GetProperty("Name", BindingFlags.Instance | BindingFlags.NonPublic);

        private static Dispatcher? _dispatcher;
        private static long _startTimestamp;

        /// <summary>
        /// 計測開始。UI スレッドから呼ぶこと
        /// </summary>
        public static void Start()
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _dispatcher.Hooks.OperationStarted += OnOperationStarted;
            _dispatcher.Hooks.OperationCompleted += OnOperationEnded;
            _dispatcher.Hooks.OperationAborted += OnOperationEnded;
        }

        /// <summary>
        /// 計測終了
        /// </summary>
        public static void Stop()
        {
            if (_dispatcher is null) return;

            _dispatcher.Hooks.OperationStarted -= OnOperationStarted;
            _dispatcher.Hooks.OperationCompleted -= OnOperationEnded;
            _dispatcher.Hooks.OperationAborted -= OnOperationEnded;
            _dispatcher = null;
        }

        private static void OnOperationStarted(object? sender, DispatcherHookEventArgs e)
        {
            _startTimestamp = Stopwatch.GetTimestamp();
        }

        private static void OnOperationEnded(object? sender, DispatcherHookEventArgs e)
        {
            var elapsed = Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;
            if (elapsed < ThresholdMilliseconds) return;

            string? name = null;
            try
            {
                name = _nameProperty?.GetValue(e.Operation) as string;
            }
            catch
            {
                // 名前は取れなくてもよい
            }

            StartupLog.Mark($"Dispatcher: {elapsed,5:F0}ms priority={e.Operation.Priority} status={e.Operation.Status} op={name ?? "?"}");
        }
    }
}
