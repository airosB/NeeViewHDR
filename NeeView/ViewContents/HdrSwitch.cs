using System;

namespace NeeView
{
    /// <summary>
    /// HDR 表示の調査用のスイッチを読む。
    /// 環境変数が 1 か true のとき、または AppContext のスイッチが有効なときに有効になる。
    /// </summary>
    internal static class HdrSwitch
    {
        public static bool IsEnabled(string environmentVariable, string appContextSwitch)
        {
            var env = System.Environment.GetEnvironmentVariable(environmentVariable);
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return AppContext.TryGetSwitch(appContextSwitch, out var enabled) && enabled;
        }
    }
}
