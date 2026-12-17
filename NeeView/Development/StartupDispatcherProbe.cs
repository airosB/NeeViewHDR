using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;

namespace NeeView
{
    /// <summary>
    /// 起動中に UI スレッドが何の処理で塞がっているかを調べる計測。
    /// Dispatcher の処理 (レイアウト、描画、コマンド実行など) のうち、時間のかかったものを出力する。
    /// </summary>
    /// <remarks>
    /// 処理の中で別の処理が実行されることがあるので (Show の中でのレイアウトや描画など)、実行中の処理を積んで管理する。
    /// 出力の depth は入れ子の深さで、0 がいちばん外側になる。入れ子の内側の時間は外側の時間にも含まれる。
    /// 実行前に取り消された処理 (Aborted) は所要時間が無いので出力しない。
    /// </remarks>
    public static class StartupDispatcherProbe
    {
        /// <summary>
        /// この時間(ms)以上かかった処理だけ出力する
        /// </summary>
        private const double ThresholdMilliseconds = 8.0;

        private static readonly PropertyInfo? _nameProperty = typeof(DispatcherOperation).GetProperty("Name", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly Stack<(DispatcherOperation Operation, long Timestamp)> _running = new();
        private static Dispatcher? _dispatcher;

        /// <summary>
        /// 計測開始。UI スレッドから呼ぶこと
        /// </summary>
        public static void Start()
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _dispatcher.Hooks.OperationStarted += OnOperationStarted;
            _dispatcher.Hooks.OperationCompleted += OnOperationCompleted;
        }

        /// <summary>
        /// 計測終了
        /// </summary>
        public static void Stop()
        {
            if (_dispatcher is null) return;

            _dispatcher.Hooks.OperationStarted -= OnOperationStarted;
            _dispatcher.Hooks.OperationCompleted -= OnOperationCompleted;
            _dispatcher = null;
            _running.Clear();
        }

        private static void OnOperationStarted(object? sender, DispatcherHookEventArgs e)
        {
            _running.Push((e.Operation, Stopwatch.GetTimestamp()));
        }

        private static void OnOperationCompleted(object? sender, DispatcherHookEventArgs e)
        {
            // 例外などで完了の通知が来なかった内側の処理は、ここで一緒に取り除く
            while (_running.Count > 0)
            {
                var (operation, timestamp) = _running.Pop();
                if (operation != e.Operation) continue;

                var elapsed = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                if (elapsed >= ThresholdMilliseconds)
                {
                    StartupLog.WriteSpan($"Dispatcher[depth={_running.Count}] priority={e.Operation.Priority} op={GetOperationName(e.Operation) ?? "?"}", elapsed);
                }
                return;
            }
        }

        private static string? GetOperationName(DispatcherOperation operation)
        {
            try
            {
                return _nameProperty?.GetValue(operation) as string;
            }
            catch
            {
                // 名前は取れなくてもよい
                return null;
            }
        }
    }
}
