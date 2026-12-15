using System;
using System.Collections.Generic;
using System.Windows;

namespace NeeView
{
    /// <summary>
    /// HDR 表示の子ウィンドウ（HdrViewPresenter）の上に見せたい WPF の部品に付ける印。
    /// 子ウィンドウは WPF の絵より必ず上に合成されるので、表示エリアに重なって出てくる部品は、そのままでは子ウィンドウの下に隠れる。
    /// 印の付いた部品が見えていて子ウィンドウと重なるときは、その四角を子ウィンドウの形から切り抜き、下の WPF の絵を見せる。
    /// 自動で隠れるメニュー、スライダー、フィルムストリップ、サイドパネル、通知など、表示エリアの上に出てくる部品に付ける。
    /// </summary>
    /// <remarks>
    /// 部品自身か先祖の不透明度が 0 のときは、見えていないものとして切り抜かない。
    /// 不透明度のアニメーションではレイアウトが変わらず、子ウィンドウが気づけないので、
    /// 不透明度を動かす側（AutoFadeTriggerAction など）が、始めと終わりに Invalidate を呼ぶ。
    /// </remarks>
    public static class HdrViewOverlay
    {
        // 部品は弱い参照で持つ。別ウィンドウ化した表示エリアのウィンドウを閉じたときに、部品が残らないようにするため。
        private static readonly List<WeakReference<FrameworkElement>> _elements = new();

        /// <summary>
        /// 部品の見え方が、レイアウトの変化を伴わずに変わったときに呼ばれる。
        /// </summary>
        internal static event EventHandler? Invalidated;

        public static bool GetIsEnabled(DependencyObject obj)
        {
            return (bool)obj.GetValue(IsEnabledProperty);
        }

        public static void SetIsEnabled(DependencyObject obj, bool value)
        {
            obj.SetValue(IsEnabledProperty, value);
        }

        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(HdrViewOverlay), new PropertyMetadata(false, OnIsEnabledChanged));

        /// <summary>
        /// 切り抜く四角の角の丸み（WPF の単位）。角丸の枠の部品で、角の外まで切り抜かないようにする。
        /// </summary>
        public static double GetCornerRadius(DependencyObject obj)
        {
            return (double)obj.GetValue(CornerRadiusProperty);
        }

        public static void SetCornerRadius(DependencyObject obj, double value)
        {
            obj.SetValue(CornerRadiusProperty, value);
        }

        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.RegisterAttached("CornerRadius", typeof(double), typeof(HdrViewOverlay), new PropertyMetadata(0.0));

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement element)
            {
                return;
            }

            _elements.RemoveAll(x => !x.TryGetTarget(out var target) || ReferenceEquals(target, element));
            if ((bool)e.NewValue)
            {
                _elements.Add(new WeakReference<FrameworkElement>(element));
            }
        }

        /// <summary>
        /// 部品の見え方が変わったことを子ウィンドウに伝え、切り抜きを確かめ直してもらう。UI スレッドから呼ぶ。
        /// </summary>
        public static void Invalidate()
        {
            Invalidated?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>
        /// 印の付いた部品。UI スレッドから呼ぶ。
        /// </summary>
        internal static List<FrameworkElement> GetElements()
        {
            var list = new List<FrameworkElement>(_elements.Count);
            _elements.RemoveAll(x => !x.TryGetTarget(out _));
            foreach (var reference in _elements)
            {
                if (reference.TryGetTarget(out var element))
                {
                    list.Add(element);
                }
            }

            return list;
        }
    }
}
