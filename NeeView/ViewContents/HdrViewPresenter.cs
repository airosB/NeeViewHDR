using NeeLaboratory.ComponentModel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Color = System.Windows.Media.Color;
using Rect = System.Windows.Rect;
using Vector = System.Windows.Vector;

namespace NeeView
{
    /// <summary>
    /// 表示エリア全体を覆う、HDR 表示用の子ウィンドウ。
    /// ページ送りでは子ウィンドウを作り直したり、出し入れしたりせず、同じスワップチェーンに次の絵を Present するだけにする。
    /// 子ウィンドウの表示、非表示、重なり順を変えると、DWM がその変化とスワップチェーンの絵を同じ更新にそろえられず、
    /// どの絵も映っていない更新（黒い画面）が挟まることがあるため。
    /// 次のページの画像の準備ができるまでは Present せず、前の絵をそのまま出しておく。
    /// NEEVIEW_HDR_VIEW_PRESENTER=1（AppContext: NeeView.HdrViewPresenter）のときだけ使う。
    /// ログは HDRVIEW と HDRTEX で始まり、HDRPERF と同じ時計（t=）を使う。
    /// </summary>
    internal sealed class HdrViewPresenter : HwndHost
    {
        public static readonly bool IsSwitchOn = HdrSwapChainHost.IsSwitchEnabled("NEEVIEW_HDR_VIEW_PRESENTER", "NeeView.HdrViewPresenter");

        // 描き直しの要求が止まってから、毎フレームの確認をやめるまでのフレーム数
        private const int IdleTicks = 8;

        private const int MaxSwapChainDimension = 16384;

        private readonly FrameworkElement _scanRoot;
        private readonly Func<Brush?> _backgroundProvider;
        private readonly HdrViewTextureCache _textureCache = new();
        private readonly List<IDisposable> _subscriptions = new();

        private IntPtr _hwnd;
        private IntPtr _parentHwnd;
        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private IDXGISwapChain1? _swapChain;
        private ID3D11VertexShader? _vertexShader;
        private ID3D11PixelShader? _pixelShader;
        private ID3D11Buffer? _constantBuffer;
        private ID3D11SamplerState? _linearSampler;
        private ID3D11SamplerState? _pointSampler;
        private ID3D11RasterizerState? _rasterizerState;

        private OutputMode _outputMode = OutputMode.None;
        private float _paperWhiteNits = 80.0f;

        private bool _isRenderingHooked;
        private int _idleTicks;
        private string? _pendingReason;
        private bool _isHidden;
        private string? _hiddenReason;
        private int _forcePresentTicks;
        private string? _lastDescription;
        private string? _lastItemIds;
        private string? _lastHoldDescription;
        private long _generation;
        private bool _disposed;

        private enum OutputMode
        {
            None,
            Sdr,
            ScRgb,
            Hdr10,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ItemConstants
        {
            public Vector4 UvRect;
            public Vector4 MapOrigin;
            public Vector4 MapAxisY;
            public Vector4 OutputParams;
            public Vector4 GainParams0;
            public Vector4 GainParams1;
            public Vector4 BackgroundSrgb;
        }

        private readonly record struct SceneItem(HdrViewImageContentControl Control, HdrViewItemGeometry Geometry);

        public HdrViewPresenter(FrameworkElement scanRoot, Func<Brush?> backgroundProvider)
        {
            _scanRoot = scanRoot;
            _backgroundProvider = backgroundProvider;

            // マウスとキーボードの操作は、下にある WPF の要素で受け取る。
            Focusable = false;
            IsHitTestVisible = false;

            Current = this;

            _scanRoot.LayoutUpdated += ScanRoot_LayoutUpdated;
            _textureCache.Uploaded += TextureCache_Uploaded;
            _subscriptions.Add(Config.Current.ImageEffect.SubscribePropertyChanged(nameof(ImageEffectConfig.IsEnabled), (s, e) => RequestRender("effect-changed")));
            _subscriptions.Add(Config.Current.Image.Standard.SubscribePropertyChanged(nameof(ImageStandardConfig.IsHdrDisplayEnabled), (s, e) => RequestRender("hdr-toggle")));
        }

        /// <summary>
        /// いま使われている子ウィンドウ。無ければ null。
        /// </summary>
        public static HdrViewPresenter? Current { get; private set; }

        /// <summary>
        /// 画像のページを、この子ウィンドウで描くか。
        /// </summary>
        public static bool IsPresenterModeActive =>
            Current is not null
            && IsSwitchOn
            && Config.Current.Image.Standard.IsHdrDisplayEnabled
            && TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath
            && HdrSwapChainHost.EnableExperimentalShaderPath;

        #region 子ウィンドウ

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            _parentHwnd = hwndParent.Handle;
            _hwnd = HdrSwapChainHost.CreatePresenterChildWindow(_parentHwnd);

            // 子ウィンドウを隠したときに、その下を WPF が描くようにする。
            if (HdrSwapChainHost.IsParentClipChildrenDisabled)
            {
                HdrSwapChainHost.DisableParentClipChildren(_parentHwnd);
            }

            if (HdrSwapChainHost.TryAcquireSharedDevice(out var device, out var context))
            {
                _device = device;
                _context = context;
                CreatePipeline();
                _textureCache.SetDevice(_device);
            }

            Write($"window build hwnd=0x{_hwnd.ToInt64():X} parent=0x{_parentHwnd.ToInt64():X} device={_device is not null} pipeline={_pixelShader is not null}");
            HdrOutputProbe.EnsureStarted(_parentHwnd);
            RequestRender("build");
            return new HandleRef(this, _hwnd);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Write($"window destroy hwnd=0x{hwnd.Handle.ToInt64():X}");
            StopRendering();
            ReleaseGraphics();
            HdrSwapChainHost.DestroyPresenterChildWindow(hwnd.Handle);
            _hwnd = IntPtr.Zero;
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            RequestRender("window-pos");
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                _scanRoot.LayoutUpdated -= ScanRoot_LayoutUpdated;
                foreach (var subscription in _subscriptions)
                {
                    subscription.Dispose();
                }
                _subscriptions.Clear();
                StopRendering();
                if (ReferenceEquals(Current, this))
                {
                    Current = null;
                }
            }

            base.Dispose(disposing);
        }

        private void ReleaseGraphics()
        {
            _textureCache.SetDevice(null);
            _textureCache.Clear();
            _swapChain?.Dispose();
            _swapChain = null;
            _outputMode = OutputMode.None;
            _constantBuffer?.Dispose();
            _constantBuffer = null;
            _vertexShader?.Dispose();
            _vertexShader = null;
            _pixelShader?.Dispose();
            _pixelShader = null;
            _linearSampler?.Dispose();
            _linearSampler = null;
            _pointSampler?.Dispose();
            _pointSampler = null;
            _rasterizerState?.Dispose();
            _rasterizerState = null;
            _lastDescription = null;

            if (_device is not null)
            {
                _device = null;
                _context = null;
                HdrSwapChainHost.ReleaseSharedDeviceReference();
            }
        }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        #endregion

        #region テクスチャの先読み

        /// <summary>
        /// 画像のテクスチャを先に作っておくよう頼む。どのスレッドから呼んでもよい。
        /// 画像のデコードが終わったところで呼ぶと、ページが表示されるときには用意できている。
        /// </summary>
        public static void RequestPrefetch(BitmapSource bitmap, string? payloadKey, string label)
        {
            if (!IsPresenterModeActive)
            {
                return;
            }

            Current?._textureCache.Request(bitmap, payloadKey, label, demand: false);
        }

        /// <summary>
        /// 表示に使う画像のテクスチャを作るよう頼む。先読みより先に作る。
        /// </summary>
        public void RequestTexture(BitmapSource bitmap, string? payloadKey, string label)
        {
            _textureCache.Request(bitmap, payloadKey, label, demand: true);
        }

        private void TextureCache_Uploaded()
        {
            // 作業用のスレッドから呼ばれる。テクスチャを捨てるのも描くのも UI スレッドで行う。
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _textureCache.Trim();
                RequestRender("upload");
            });
        }

        #endregion

        #region 描き直しの要求

        /// <summary>
        /// 描き直しを求める。次のフレームから、変化が止まるまで毎フレーム確かめる。
        /// </summary>
        public void RequestRender(string reason)
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            _idleTicks = 0;
            _pendingReason ??= reason;
            if (!_isRenderingHooked)
            {
                CompositionTarget.Rendering += OnRendering;
                _isRenderingHooked = true;
            }
        }

        private void StopRendering()
        {
            if (_isRenderingHooked)
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderingHooked = false;
            }
        }

        private void ScanRoot_LayoutUpdated(object? sender, EventArgs e)
        {
            RequestRender("layout");
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            var reason = _pendingReason ?? "tick";
            _pendingReason = null;

            bool changed;
            try
            {
                changed = Evaluate(reason);
            }
            catch (Exception ex)
            {
                Write($"error {ex.GetType().Name}: {ex.Message}");
                changed = false;
            }

            if (changed || _forcePresentTicks > 0)
            {
                _idleTicks = 0;
                return;
            }

            if (++_idleTicks >= IdleTicks)
            {
                StopRendering();
            }
        }

        #endregion

        #region 画面の組み立て

        /// <summary>
        /// 表示中のページを集めて、子ウィンドウに描くか、前の絵を保つか、子ウィンドウを隠すかを決める。
        /// </summary>
        /// <returns>表示が変わったとき true</returns>
        private bool Evaluate(string reason)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return false;
            }

            var items = new List<HdrViewImageContentControl>();
            var pending = new List<string>();
            string? nonPresentable = null;
            var visibleCount = CollectScene(items, pending, ref nonPresentable);

            string? hideReason = null;
            if (!IsPresenterModeActive)
            {
                hideReason = "inactive";
            }
            else if (_device is null || _pixelShader is null)
            {
                hideReason = "no-pipeline";
            }
            else if (Config.Current.ImageEffect.IsEnabled)
            {
                hideReason = "effect";
            }
            else if (nonPresentable is not null)
            {
                hideReason = $"nonpresentable({nonPresentable})";
            }
            else if (visibleCount == 0)
            {
                hideReason = "empty";
            }

            if (hideReason is not null)
            {
                return SetHidden(hideReason);
            }

            // 準備中のページがあるあいだは、前の絵をそのまま出しておく。
            if (pending.Count > 0)
            {
                var holdDescription = string.Join(",", pending);
                if (!string.Equals(holdDescription, _lastHoldDescription, StringComparison.Ordinal))
                {
                    _lastHoldDescription = holdDescription;
                    Write($"hold gen={_generation} reason={reason} pending=[{holdDescription}]");
                }

                return false;
            }

            _lastHoldDescription = null;

            if (!GetClientRect(_hwnd, out var client))
            {
                return false;
            }

            var width = client.right - client.left;
            var height = client.bottom - client.top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            var dpiScale = new Vector(dpi.DpiScaleX, dpi.DpiScaleY);
            var stopAt = VisualTreeHelper.GetParent(this) ?? _scanRoot;

            var scene = new List<SceneItem>();
            foreach (var item in items)
            {
                if (item.TryGetGeometry(this, stopAt, dpiScale, out var geometry))
                {
                    scene.Add(new SceneItem(item, geometry));
                }
            }

            var background = GetBackgroundColor();
            var description = Describe(width, height, background, scene);
            if (!_isHidden && _forcePresentTicks <= 0 && string.Equals(description, _lastDescription, StringComparison.Ordinal))
            {
                return false;
            }

            // テクスチャを用意する。まだできていなければ、前の絵を出したままできるのを待つ。
            var perfStart = HdrPerfLog.Now;
            var textures = new List<HdrViewTexture>();
            var waiting = new List<string>();
            foreach (var item in scene)
            {
                var texture = _textureCache.TryGet(item.Control.Bitmap, item.Control.PayloadKey, item.Control.PageName, out var failed);
                if (failed)
                {
                    return SetHidden("upload-failed");
                }

                if (texture is null)
                {
                    waiting.Add(item.Control.PageName);
                    continue;
                }

                textures.Add(texture);
            }

            if (waiting.Count > 0)
            {
                var holdDescription = "texture:" + string.Join(",", waiting);
                if (!string.Equals(holdDescription, _lastHoldDescription, StringComparison.Ordinal))
                {
                    _lastHoldDescription = holdDescription;
                    Write($"hold gen={_generation} reason={reason} pending=[{holdDescription}]");
                }

                return false;
            }

            // 表示中の絵が使っているテクスチャは捨てない。
            _textureCache.Pin(textures);
            _textureCache.Trim();
            var perfTexture = HdrPerfLog.Now;

            if (!Render(width, height, background, scene, textures))
            {
                return SetHidden("render-failed");
            }

            var itemIds = string.Join(",", scene.Select(e => RuntimeHelpers.GetHashCode(e.Control)));
            var isNewItemSet = !string.Equals(itemIds, _lastItemIds, StringComparison.Ordinal);
            var perfRender = HdrPerfLog.Now;
            var present = _swapChain!.Present(isNewItemSet ? 1u : 0u, PresentFlags.None);
            var perfPresent = HdrPerfLog.Now;

            if (isNewItemSet)
            {
                _generation++;
                var itemText = string.Join(",", scene.Zip(textures, (e, t) => $"{RuntimeHelpers.GetHashCode(e.Control)}:{e.Control.PageName}:{t.Kind}:{t.Width}x{t.Height}"));
                Write($"present gen={_generation} reason={reason} items=[{itemText}] out={_outputMode} size={width}x{height} texture={HdrPerfLog.Ms(perfStart, perfTexture):0.0} render={HdrPerfLog.Ms(perfTexture, perfRender):0.0} present={HdrPerfLog.Ms(perfRender, perfPresent):0.0} hr=0x{present.Code:X8}");
                HdrPerfLog.Write($"view-present gen={_generation} items={scene.Count}");
            }

            _lastDescription = description;
            _lastItemIds = itemIds;

            if (_forcePresentTicks > 0)
            {
                _forcePresentTicks--;
            }

            if (_isHidden)
            {
                // 隠しているあいだに次の絵を出してから、子ウィンドウを表示する。
                // 隠れている子ウィンドウの絵は DWM が合成しないので、表示したあと数フレームは Present し直す。
                _isHidden = false;
                _hiddenReason = null;
                _forcePresentTicks = 2;
                Visibility = Visibility.Visible;
                Write($"mode visible gen={_generation}");
            }

            return true;
        }

        /// <summary>
        /// 表示中のページの中身を集める。
        /// </summary>
        /// <returns>表示中のページの数</returns>
        private int CollectScene(List<HdrViewImageContentControl> items, List<string> pending, ref string? nonPresentable)
        {
            var count = 0;
            var stack = new Stack<DependencyObject>();
            stack.Push(_scanRoot);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is UIElement element && !element.IsVisible)
                {
                    continue;
                }

                if (current is ViewContent viewContent)
                {
                    if (viewContent.Element.IsDummy)
                    {
                        continue;
                    }

                    count++;
                    if (viewContent.State == ViewContentState.Loading || viewContent.State == ViewContentState.None)
                    {
                        pending.Add(viewContent.Page?.ToString() ?? "?");
                    }
                    else if (viewContent.Content is HdrViewImageContentControl control)
                    {
                        items.Add(control);
                    }
                    else
                    {
                        nonPresentable ??= viewContent.Content?.GetType().Name ?? "null";
                    }

                    continue;
                }

                var childCount = VisualTreeHelper.GetChildrenCount(current);
                for (var i = childCount - 1; i >= 0; i--)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            return count;
        }

        private bool SetHidden(string reason)
        {
            if (_isHidden && string.Equals(_hiddenReason, reason, StringComparison.Ordinal))
            {
                return false;
            }

            var wasHidden = _isHidden;
            _isHidden = true;
            _hiddenReason = reason;
            _lastDescription = null;
            _lastItemIds = null;
            _forcePresentTicks = 0;
            if (!wasHidden)
            {
                Visibility = Visibility.Hidden;
            }

            Write($"mode hidden reason={reason}");

            // HDR 表示をやめたときは、テクスチャとスワップチェーンを捨てる。
            if (reason == "inactive")
            {
                _textureCache.Clear();
                _swapChain?.Dispose();
                _swapChain = null;
                _outputMode = OutputMode.None;
            }

            return true;
        }

        private Color GetBackgroundColor()
        {
            // 単色でない背景（市松模様、画像など）は、いまは黒で代用する。
            return _backgroundProvider() is SolidColorBrush brush ? brush.Color : System.Windows.Media.Colors.Black;
        }

        private static string Describe(int width, int height, Color background, List<SceneItem> scene)
        {
            var builder = new StringBuilder();
            builder.Append(width).Append('x').Append(height).Append('|').Append(background.ToString());
            foreach (var item in scene)
            {
                var g = item.Geometry;
                builder.Append('|').Append(RuntimeHelpers.GetHashCode(item.Control)).Append(':')
                    .Append(g.TopLeft.X.ToString("0.00")).Append(',').Append(g.TopLeft.Y.ToString("0.00")).Append(':')
                    .Append(g.TopRight.X.ToString("0.00")).Append(',').Append(g.TopRight.Y.ToString("0.00")).Append(':')
                    .Append(g.BottomLeft.X.ToString("0.00")).Append(',').Append(g.BottomLeft.Y.ToString("0.00")).Append(':')
                    .Append(g.Clip.IsEmpty ? "empty" : $"{g.Clip.X:0},{g.Clip.Y:0},{g.Clip.Width:0},{g.Clip.Height:0}")
                    .Append(':').Append(item.Control.IsNearestNeighbor ? 'p' : 'l');
            }

            return builder.ToString();
        }

        #endregion

        #region 描画

        private bool Render(int width, int height, Color background, List<SceneItem> scene, List<HdrViewTexture> textures)
        {
            if (_device is null || _context is null)
            {
                return false;
            }

            EnsureSwapChain(width, height);
            if (_swapChain is null)
            {
                return false;
            }

            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            using var rtv = _device.CreateRenderTargetView(backBuffer, null);
            _context.OMSetRenderTargets(rtv, null);
            _context.ClearRenderTargetView(rtv, EncodeBackground(background));
            _context.RSSetViewports(new[] { new Viewport(0.0f, 0.0f, width, height, 0.0f, 1.0f) });
            _context.RSSetState(_rasterizerState);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetSamplers(0, new[] { _linearSampler!, _pointSampler! });

            var backgroundSrgb = new Vector4(background.R / 255.0f, background.G / 255.0f, background.B / 255.0f, 1.0f);

            for (var i = 0; i < scene.Count; i++)
            {
                var item = scene[i];
                var texture = textures[i];
                var g = item.Geometry;

                var clip = g.Clip;
                clip.Intersect(new Rect(0, 0, width, height));
                if (clip.IsEmpty || clip.Width < 0.5 || clip.Height < 0.5)
                {
                    continue;
                }

                var left = (int)Math.Floor(clip.Left);
                var top = (int)Math.Floor(clip.Top);
                var right = (int)Math.Ceiling(clip.Right);
                var bottom = (int)Math.Ceiling(clip.Bottom);
                _context.RSSetScissorRect(new Vortice.RawRect(left, top, right, bottom));

                if (!TryCreateMapping(g, width, height, out var mapOrigin, out var mapAxisY))
                {
                    continue;
                }

                var sourceRect = item.Control.SourceRect;
                var uvRect = sourceRect is Int32Rect r
                    ? new Vector4(r.X / (float)texture.Width, r.Y / (float)texture.Height, (r.X + r.Width) / (float)texture.Width, (r.Y + r.Height) / (float)texture.Height)
                    : new Vector4(0.0f, 0.0f, 1.0f, 1.0f);

                var payload = texture.Payload;
                var constants = new ItemConstants()
                {
                    UvRect = uvRect,
                    MapOrigin = mapOrigin,
                    MapAxisY = mapAxisY,
                    OutputParams = new Vector4((float)_outputMode, _paperWhiteNits, 0.0f, texture.Kind),
                    GainParams0 = payload is null
                        ? Vector4.Zero
                        : new Vector4((float)payload.GainMapMin, (float)payload.GainMapMax, (float)Math.Max(payload.Gamma, 0.0001), (float)payload.OffsetSdr),
                    GainParams1 = new Vector4(
                        payload is null ? 0.0f : (float)payload.OffsetHdr,
                        item.Control.IsNearestNeighbor ? 1.0f : 0.0f,
                        item.Control.HasAlpha ? 1.0f : 0.0f,
                        0.0f),
                    BackgroundSrgb = backgroundSrgb,
                };

                _context.UpdateSubresource(in constants, _constantBuffer!, 0, 0, 0, null);
                _context.PSSetConstantBuffer(0, _constantBuffer);
                _context.PSSetShaderResource(0, texture.BaseView);
                _context.PSSetShaderResource(1, texture.GainView ?? texture.BaseView);
                _context.Draw(3, 0);
            }

            return true;
        }

        /// <summary>
        /// 子ウィンドウ内の位置 (0〜1) から、画像内の位置 (0〜1) への対応を求める。
        /// 画像の角の座標から逆算するので、回転や反転があっても正しく描ける。
        /// </summary>
        private static bool TryCreateMapping(HdrViewItemGeometry g, int viewportWidth, int viewportHeight, out Vector4 mapOrigin, out Vector4 mapAxisY)
        {
            mapOrigin = default;
            mapAxisY = default;

            var axisX = g.TopRight - g.TopLeft;
            var axisY = g.BottomLeft - g.TopLeft;
            var det = axisX.X * axisY.Y - axisX.Y * axisY.X;
            if (Math.Abs(det) <= 1e-9)
            {
                return false;
            }

            var tlx = g.TopLeft.X;
            var tly = g.TopLeft.Y;
            var s0 = (axisY.Y * -tlx - axisY.X * -tly) / det;
            var t0 = (-axisX.Y * -tlx + axisX.X * -tly) / det;
            var dsdx = viewportWidth * axisY.Y / det;
            var dtdx = viewportWidth * -axisX.Y / det;
            var dsdy = viewportHeight * -axisY.X / det;
            var dtdy = viewportHeight * axisX.X / det;
            mapOrigin = new Vector4((float)s0, (float)t0, (float)dsdx, (float)dtdx);
            mapAxisY = new Vector4((float)dsdy, (float)dtdy, 0.0f, 0.0f);
            return true;
        }

        /// <summary>
        /// 背景色を、出力の形式（HDR10 の PQ、scRGB、SDR）に合わせた値にする。
        /// 画像の SDR の白と同じ明るさ（_paperWhiteNits）を、背景の白にする。
        /// </summary>
        private Color4 EncodeBackground(Color color)
        {
            var srgb = new Vector3(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f);
            var linear = new Vector3(SrgbToLinear(srgb.X), SrgbToLinear(srgb.Y), SrgbToLinear(srgb.Z));
            switch (_outputMode)
            {
                case OutputMode.Hdr10:
                    var r2020 = 0.6274f * linear.X + 0.3293f * linear.Y + 0.0433f * linear.Z;
                    var g2020 = 0.0691f * linear.X + 0.9195f * linear.Y + 0.0114f * linear.Z;
                    var b2020 = 0.0164f * linear.X + 0.0880f * linear.Y + 0.8956f * linear.Z;
                    return new Color4(LinearNitsToPq(r2020 * _paperWhiteNits), LinearNitsToPq(g2020 * _paperWhiteNits), LinearNitsToPq(b2020 * _paperWhiteNits), 1.0f);

                case OutputMode.ScRgb:
                    var scale = _paperWhiteNits / 80.0f;
                    return new Color4(linear.X * scale, linear.Y * scale, linear.Z * scale, 1.0f);

                default:
                    return new Color4(srgb.X, srgb.Y, srgb.Z, 1.0f);
            }
        }

        private static float SrgbToLinear(float c)
        {
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        private static float LinearNitsToPq(float nits)
        {
            const float m1 = 2610.0f / 16384.0f;
            const float m2 = 2523.0f / 32.0f;
            const float c1 = 3424.0f / 4096.0f;
            const float c2 = 2413.0f / 128.0f;
            const float c3 = 2392.0f / 128.0f;
            var x = Math.Clamp(nits / 10000.0f, 0.0f, 1.0f);
            var xm1 = MathF.Pow(x, m1);
            return MathF.Pow((c1 + c2 * xm1) / (1.0f + c3 * xm1), m2);
        }

        #endregion

        #region スワップチェーン

        /// <summary>
        /// スワップチェーンを用意する。
        /// バッファは子ウィンドウの左上に合わせて表示され、拡大縮小はされない (Scaling.None)。
        /// そのためバッファは子ウィンドウ以上の大きさがあればよく、足りないときだけ大きくする。
        /// </summary>
        private void EnsureSwapChain(int width, int height)
        {
            if (_device is null || _context is null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (_swapChain is not null)
            {
                var desc = _swapChain.Description1;
                if (desc.Width >= (uint)width && desc.Height >= (uint)height)
                {
                    return;
                }

                // ResizeBuffers の前に、バッファへの参照をすべて外しておく。
                _context.ClearState();
                _context.Flush();
                var newWidth = Math.Min(MaxSwapChainDimension, Math.Max(width, (int)desc.Width));
                var newHeight = Math.Min(MaxSwapChainDimension, Math.Max(height, (int)desc.Height));
                var result = _swapChain.ResizeBuffers(0, (uint)newWidth, (uint)newHeight, Format.Unknown, SwapChainFlags.None);
                if (result.Success)
                {
                    Write($"swapchain resized {desc.Width}x{desc.Height} -> {newWidth}x{newHeight}");
                    _outputMode = ApplyColorSpace(_swapChain);
                    return;
                }

                Write($"swapchain resize failed hr=0x{result.Code:X8}");
                _swapChain.Dispose();
                _swapChain = null;
            }

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();

            var profile = HdrDisplayEnvironment.GetCurrentProfile();
            var swapChainDesc = new SwapChainDescription1()
            {
                Width = (uint)Math.Min(MaxSwapChainDimension, width),
                Height = (uint)Math.Min(MaxSwapChainDimension, height),
                Format = profile.IsAdvancedColorEnabled ? Format.R10G10B10A2_UNorm : Format.R16G16B16A16_Float,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.None,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None,
            };

            _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, swapChainDesc);
            _outputMode = ApplyColorSpace(_swapChain);
            if (swapChainDesc.Format == Format.R10G10B10A2_UNorm && _outputMode != OutputMode.Hdr10)
            {
                // HDR10 にできなかったときは、浮動小数点のバッファで scRGB を試す。
                _swapChain.Dispose();
                swapChainDesc.Format = Format.R16G16B16A16_Float;
                _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, swapChainDesc);
                _outputMode = ApplyColorSpace(_swapChain);
            }

            Write($"swapchain created format={swapChainDesc.Format} size={swapChainDesc.Width}x{swapChainDesc.Height} out={_outputMode} paperWhite={_paperWhiteNits:0.0}");
        }

        private OutputMode ApplyColorSpace(IDXGISwapChain1 swapChain)
        {
            try
            {
                using var swapChain3 = swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
                if (swapChain3 is null)
                {
                    return OutputMode.None;
                }

                var profile = HdrDisplayEnvironment.GetCurrentProfile();
                _paperWhiteNits = MathF.Max(profile.PaperWhiteNits, 80.0f);
                var outputIsHdr = profile.IsAdvancedColorEnabled;
                if (HdrSwapChainHost.TryGetOutputDescription(swapChain, out var outputDescription))
                {
                    outputIsHdr = HdrSwapChainHost.IsHdrOutputColorSpace(outputDescription.ColorSpace);
                }

                var format = swapChain.Description1.Format;
                using var swapChain4 = swapChain.QueryInterfaceOrNull<IDXGISwapChain4>();

                if (outputIsHdr && format == Format.R10G10B10A2_UNorm)
                {
                    var hdr10 = ColorSpaceType.RgbFullG2084NoneP2020;
                    if ((swapChain3.CheckColorSpaceSupport(hdr10) & SwapChainColorSpaceSupportFlags.Present) != 0)
                    {
                        swapChain3.SetColorSpace1(hdr10);
                        if (swapChain4 is not null)
                        {
                            if (HdrSwapChainHost.IsHdr10MetadataSkipped)
                            {
                                HdrSwapChainHost.ClearHdrMetadata(swapChain4);
                            }
                            else
                            {
                                var metadata = HdrSwapChainHost.CreateHdr10Metadata(profile);
                                swapChain4.SetHDRMetaData(HdrMetadataType.Hdr10, in metadata);
                            }
                        }

                        return OutputMode.Hdr10;
                    }
                }

                var scrgb = outputIsHdr ? ColorSpaceType.RgbFullG10NoneP709 : ColorSpaceType.RgbFullG22NoneP709;
                if ((swapChain3.CheckColorSpaceSupport(scrgb) & SwapChainColorSpaceSupportFlags.Present) != 0)
                {
                    swapChain3.SetColorSpace1(scrgb);
                    HdrSwapChainHost.ClearHdrMetadata(swapChain4);
                    return outputIsHdr && format == Format.R16G16B16A16_Float ? OutputMode.ScRgb : OutputMode.Sdr;
                }
            }
            catch (Exception ex)
            {
                Write($"colorspace failed {ex.Message}");
            }

            return OutputMode.Sdr;
        }

        #endregion

        #region シェーダー

        private void CreatePipeline()
        {
            if (_device is null)
            {
                return;
            }

            try
            {
                var vsByteCode = Compiler.Compile(VertexShaderSource, "main", "HdrViewPresenter_VS", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
                var psByteCode = Compiler.Compile(PixelShaderSource, "main", "HdrViewPresenter_PS", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
                _vertexShader = _device.CreateVertexShader(vsByteCode, null);
                _pixelShader = _device.CreatePixelShader(psByteCode, null);
                _linearSampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
                _pointSampler = _device.CreateSamplerState(SamplerDescription.PointClamp);
                _rasterizerState = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid) { ScissorEnable = true });
                _constantBuffer = _device.CreateBuffer(new BufferDescription(
                    (uint)Marshal.SizeOf<ItemConstants>(),
                    BindFlags.ConstantBuffer,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.None,
                    0));
            }
            catch (Exception ex)
            {
                Write($"pipeline failed {ex.Message}");
                _vertexShader?.Dispose();
                _vertexShader = null;
                _pixelShader?.Dispose();
                _pixelShader = null;
            }
        }

        private const string VertexShaderSource = @"
struct PS_INPUT
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

PS_INPUT main(uint vertexId : SV_VertexID)
{
    float2 pos;
    if (vertexId == 0)
    {
        pos = float2(-1.0, -1.0);
    }
    else if (vertexId == 1)
    {
        pos = float2(-1.0, 3.0);
    }
    else
    {
        pos = float2(3.0, -1.0);
    }

    PS_INPUT output;
    output.pos = float4(pos, 0.0, 1.0);
    output.uv = float2((pos.x + 1.0) * 0.5, 1.0 - (pos.y + 1.0) * 0.5);
    return output;
}";

        // シェーダーのソースには ASCII 以外の文字を入れない。
        // 日本語のコメントがあるとコンパイラに渡る長さがずれ、ソースの末尾が切れてコンパイルに失敗する。
        // outputParams.x: 0 None, 1 Sdr, 2 ScRgb, 3 Hdr10 (OutputMode)
        // outputParams.w: 0 linear float, 1 sRGB 8bit, 2 Ultra HDR (sRGB 8bit + gain map) (HdrViewTexture.Kind)
        private const string PixelShaderSource = @"
Texture2D baseTexture : register(t0);
Texture2D gainTexture : register(t1);
SamplerState linearSampler : register(s0);
SamplerState pointSampler : register(s1);
cbuffer ItemConstants : register(b0)
{
    float4 uvRect;
    float4 mapOrigin;
    float4 mapAxisY;
    float4 outputParams;
    float4 gainParams0;
    float4 gainParams1;
    float4 backgroundSrgb;
};

float3 SrgbToLinear(float3 c)
{
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, 2.4);
    return lerp(low, high, step(0.04045, c));
}

float3 Rec709ToRec2020(float3 c)
{
    return float3(
        dot(c, float3(0.6274, 0.3293, 0.0433)),
        dot(c, float3(0.0691, 0.9195, 0.0114)),
        dot(c, float3(0.0164, 0.0880, 0.8956)));
}

float3 LinearNitsToPq(float3 nits)
{
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 32.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 128.0;
    const float c3 = 2392.0 / 128.0;

    float3 x = saturate(nits / 10000.0);
    float3 xm1 = pow(x, m1);
    float3 num = c1 + c2 * xm1;
    float3 den = 1.0 + c3 * xm1;
    return pow(num / den, m2);
}

float4 main(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    // uv: position in the window. Map it to the image; outside the image keep the background.
    float2 st = mapOrigin.xy + uv.x * mapOrigin.zw + uv.y * mapAxisY.xy;
    if (st.x < 0.0 || st.x > 1.0 || st.y < 0.0 || st.y > 1.0)
    {
        discard;
    }

    float2 sampleUv = lerp(uvRect.xy, uvRect.zw, st);
    float4 sampled;
    if (gainParams1.y > 0.5)
    {
        sampled = baseTexture.Sample(pointSampler, sampleUv);
    }
    else
    {
        sampled = baseTexture.Sample(linearSampler, sampleUv);
    }

    float kind = outputParams.w;
    float3 linear709;
    if (kind < 0.5)
    {
        linear709 = max(sampled.rgb, 0.0);
        if (gainParams1.z > 0.5)
        {
            linear709 = lerp(SrgbToLinear(backgroundSrgb.rgb), linear709, saturate(sampled.a));
        }
    }
    else
    {
        float3 srgb = saturate(sampled.rgb);
        if (gainParams1.z > 0.5)
        {
            srgb = lerp(backgroundSrgb.rgb, srgb, saturate(sampled.a));
        }

        linear709 = SrgbToLinear(srgb);

        if (kind > 1.5)
        {
            float gainValue = gainTexture.Sample(linearSampler, sampleUv).r;
            float gainMin = gainParams0.x;
            float gainMax = gainParams0.y;
            float gamma = max(gainParams0.z, 0.0001);
            float offsetSdr = gainParams0.w;
            float offsetHdr = gainParams1.x;

            float weight = gamma == 1.0 ? gainValue : pow(gainValue, gamma);
            float gainLog2 = gainMin + (gainMax - gainMin) * weight;
            float scale = exp2(gainLog2);
            linear709 = max((linear709 + offsetSdr) * scale - offsetHdr, 0.0);
            linear709 = min(linear709, 125.0);
        }
    }

    float paperWhiteNits = max(outputParams.y, 80.0);
    float mode = outputParams.x;
    if (mode > 2.5)
    {
        float3 nits2020 = Rec709ToRec2020(linear709) * paperWhiteNits;
        return float4(LinearNitsToPq(nits2020), 1.0);
    }

    if (mode > 1.5)
    {
        // scRGB: 1.0 is 80 nits.
        return float4(linear709 * (paperWhiteNits / 80.0), 1.0);
    }

    // SDR output: compress highlights above SDR white, then gamma-encode.
    float peak = max(linear709.r, max(linear709.g, linear709.b));
    if (peak > 1.0)
    {
        linear709 = linear709 / (1.0 + linear709);
    }

    return float4(pow(saturate(linear709), 1.0 / 2.2), 1.0);
}";

        #endregion

        private static void Write(string message)
        {
            HdrPerfLog.WriteTagged("HDRVIEW", message);
        }
    }

    /// <summary>
    /// 子ウィンドウで描く画像のテクスチャ。
    /// </summary>
    internal sealed class HdrViewTexture : IDisposable
    {
        public HdrViewTexture(ID3D11Texture2D baseTexture, ID3D11ShaderResourceView baseView, ID3D11Texture2D? gainTexture, ID3D11ShaderResourceView? gainView, int kind, UltraHdrImageProcessor.UltraHdrGpuPayload? payload, int width, int height, long bytes)
        {
            BaseTexture = baseTexture;
            BaseView = baseView;
            GainTexture = gainTexture;
            GainView = gainView;
            Kind = kind;
            Payload = payload;
            Width = width;
            Height = height;
            Bytes = bytes;
        }

        public ID3D11Texture2D BaseTexture { get; }
        public ID3D11ShaderResourceView BaseView { get; }
        public ID3D11Texture2D? GainTexture { get; }
        public ID3D11ShaderResourceView? GainView { get; }

        /// <summary>
        /// 0: 浮動小数点（線形）、1: sRGB の 8 ビット、2: Ultra HDR（sRGB の 8 ビットとゲインマップ）
        /// </summary>
        public int Kind { get; }

        public UltraHdrImageProcessor.UltraHdrGpuPayload? Payload { get; }
        public int Width { get; }
        public int Height { get; }
        public long Bytes { get; }
        public long LastUsed { get; set; }

        public void Dispose()
        {
            BaseView.Dispose();
            BaseTexture.Dispose();
            GainView?.Dispose();
            GainTexture?.Dispose();
        }
    }

    /// <summary>
    /// 子ウィンドウで描く画像のテクスチャを、画像（BitmapSource）ごとに持っておく。
    /// テクスチャは作業用のスレッド 1 本で作る。画像のデコードが終わった時点で先に作り始め（先読み）、
    /// ページが表示されるときには用意できているようにする。UI スレッドではテクスチャを作らない。
    /// 前のページに戻ったときに作り直さずに済むよう、いくつか残しておく。
    /// 画像は弱い参照で持ち、使われなくなった画像のテクスチャは捨てる。
    /// </summary>
    internal sealed class HdrViewTextureCache
    {
        // 残しておく数と大きさの上限
        private const int MaxEntries = 10;
        private const long MaxBytes = 768L * 1024 * 1024;

        private sealed class Entry
        {
            public Entry(BitmapSource bitmap, string? payloadKey, string label, string source)
            {
                Bitmap = new WeakReference<BitmapSource>(bitmap);
                PayloadKey = payloadKey;
                Label = label;
                Source = source;
            }

            public WeakReference<BitmapSource> Bitmap { get; }
            public string? PayloadKey { get; }
            public string Label { get; set; }
            public string Source { get; set; }
            public HdrViewTexture? Texture { get; set; }
            public bool IsQueued { get; set; }
            public bool IsUploading { get; set; }
            public bool IsFailed { get; set; }
            public long LastUsed { get; set; }
            public long RequestedAt { get; set; }
        }

        private readonly object _lock = new();
        private readonly List<Entry> _entries = new();
        private readonly LinkedList<Entry> _queue = new();
        private readonly HashSet<HdrViewTexture> _pinned = new();
        private ID3D11Device? _device;
        private bool _isWorkerRunning;
        private int _version;
        private long _clock;

        /// <summary>
        /// テクスチャができたときに、作業用のスレッドから呼ばれる。
        /// </summary>
        public event Action? Uploaded;

        /// <summary>
        /// テクスチャを作るデバイス。null のあいだは作らない。
        /// </summary>
        public void SetDevice(ID3D11Device? device)
        {
            lock (_lock)
            {
                _device = device;
            }
        }

        /// <summary>
        /// テクスチャを作るよう頼む。すでにある、または作っている途中なら何もしない。
        /// 表示に必要なもの（demand）は、先読みより先に作る。
        /// </summary>
        public void Request(BitmapSource bitmap, string? payloadKey, string label, bool demand)
        {
            if (!bitmap.IsFrozen)
            {
                // 凍結されていない画像は、ほかのスレッドから読めない。
                HdrPerfLog.WriteTagged("HDRTEX", $"skip not-frozen label={label}");
                return;
            }

            lock (_lock)
            {
                if (_device is null)
                {
                    return;
                }

                var entry = Find(bitmap);
                if (entry is null)
                {
                    entry = new Entry(bitmap, payloadKey, label, demand ? "demand" : "prefetch") { RequestedAt = HdrPerfLog.Now };
                    _entries.Add(entry);
                }
                else if (entry.Texture is not null || entry.IsUploading || entry.IsFailed)
                {
                    if (demand)
                    {
                        entry.Label = label;
                    }
                    return;
                }

                if (entry.IsQueued)
                {
                    if (demand)
                    {
                        entry.Label = label;
                        _queue.Remove(entry);
                        _queue.AddFirst(entry);
                    }
                    return;
                }

                entry.IsQueued = true;
                if (demand)
                {
                    _queue.AddFirst(entry);
                }
                else
                {
                    _queue.AddLast(entry);
                }

                if (!_isWorkerRunning)
                {
                    _isWorkerRunning = true;
                    System.Threading.Tasks.Task.Run(RunWorker);
                }
            }
        }

        /// <summary>
        /// 描くためのテクスチャを返す。まだ無ければ作るよう頼み、null を返す。
        /// </summary>
        /// <param name="failed">作れなかったとき true</param>
        public HdrViewTexture? TryGet(BitmapSource bitmap, string? payloadKey, string label, out bool failed)
        {
            lock (_lock)
            {
                var entry = Find(bitmap);
                if (entry?.Texture is HdrViewTexture texture)
                {
                    entry.LastUsed = ++_clock;
                    failed = false;
                    return texture;
                }

                if (entry?.IsFailed == true || !bitmap.IsFrozen)
                {
                    failed = true;
                    return null;
                }
            }

            failed = false;
            Request(bitmap, payloadKey, label, demand: true);
            return null;
        }

        /// <summary>
        /// 表示中の絵が使っているテクスチャを、捨てないようにする。UI スレッドで呼ぶ。
        /// </summary>
        public void Pin(IEnumerable<HdrViewTexture> textures)
        {
            lock (_lock)
            {
                _pinned.Clear();
                foreach (var texture in textures)
                {
                    _pinned.Add(texture);
                }
            }
        }

        /// <summary>
        /// 使われなくなった画像のテクスチャと、上限を超えた分を、使った時期の古いものから捨てる。UI スレッドで呼ぶ。
        /// 描画の途中で捨てないよう、描画と同じ UI スレッドだけで捨てる。
        /// </summary>
        public void Trim()
        {
            lock (_lock)
            {
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    var entry = _entries[i];
                    if (!entry.Bitmap.TryGetTarget(out _) && !entry.IsUploading && (entry.Texture is null || !_pinned.Contains(entry.Texture)))
                    {
                        RemoveAt(i, "dead");
                    }
                }

                while (true)
                {
                    var count = _entries.Count(e => e.Texture is not null);
                    var bytes = _entries.Sum(e => e.Texture?.Bytes ?? 0);
                    if (count <= MaxEntries && bytes <= MaxBytes)
                    {
                        break;
                    }

                    var oldest = _entries
                        .Where(e => e.Texture is not null && !_pinned.Contains(e.Texture))
                        .OrderBy(e => e.LastUsed)
                        .FirstOrDefault();
                    if (oldest is null)
                    {
                        break;
                    }

                    RemoveAt(_entries.IndexOf(oldest), "lru");
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _version++;
                foreach (var entry in _entries)
                {
                    entry.Texture?.Dispose();
                    entry.Texture = null;
                }

                _entries.Clear();
                _queue.Clear();
                _pinned.Clear();
            }
        }

        private Entry? Find(BitmapSource bitmap)
        {
            foreach (var entry in _entries)
            {
                if (entry.Bitmap.TryGetTarget(out var target) && ReferenceEquals(target, bitmap))
                {
                    return entry;
                }
            }

            return null;
        }

        private void RemoveAt(int index, string reason)
        {
            var entry = _entries[index];
            _entries.RemoveAt(index);
            if (entry.IsQueued)
            {
                _queue.Remove(entry);
            }

            if (entry.Texture is HdrViewTexture texture)
            {
                HdrPerfLog.WriteTagged("HDRTEX", $"evict reason={reason} label={entry.Label} size={texture.Width}x{texture.Height} entries={_entries.Count}");
                texture.Dispose();
                entry.Texture = null;
            }
        }

        private void RunWorker()
        {
            while (true)
            {
                Entry entry;
                BitmapSource? bitmap;
                ID3D11Device? device;
                int version;
                lock (_lock)
                {
                    if (_queue.First is null)
                    {
                        _isWorkerRunning = false;
                        return;
                    }

                    entry = _queue.First.Value;
                    _queue.RemoveFirst();
                    entry.IsQueued = false;
                    if (!entry.Bitmap.TryGetTarget(out bitmap) || _device is null)
                    {
                        continue;
                    }

                    entry.IsUploading = true;
                    device = _device;
                    version = _version;
                }

                HdrViewTexture? texture = null;
                var start = HdrPerfLog.Now;
                try
                {
                    texture = Upload(device, bitmap, entry.PayloadKey);
                }
                catch (Exception ex)
                {
                    HdrPerfLog.WriteTagged("HDRTEX", $"upload failed label={entry.Label} {ex.GetType().Name}: {ex.Message}");
                }

                lock (_lock)
                {
                    entry.IsUploading = false;
                    if (texture is null)
                    {
                        entry.IsFailed = true;
                    }
                    else if (version != _version || !_entries.Contains(entry))
                    {
                        // 作っているあいだに捨てられた。
                        texture.Dispose();
                        texture = null;
                    }
                    else
                    {
                        entry.Texture = texture;
                        entry.LastUsed = ++_clock;
                    }
                }

                if (texture is not null)
                {
                    HdrPerfLog.WriteTagged("HDRTEX", $"upload source={entry.Source} label={entry.Label} kind={texture.Kind} size={texture.Width}x{texture.Height} bytes={texture.Bytes / (1024 * 1024)}MB elapsed={HdrPerfLog.Since(start):0.0} sinceRequest={HdrPerfLog.Since(entry.RequestedAt):0.0}");
                }

                Uploaded?.Invoke();
            }
        }

        private static HdrViewTexture Upload(ID3D11Device device, BitmapSource bitmap, string? payloadKey)
        {
            if (HdrSwapChainHost.TryGetUltraHdrPayload(bitmap, payloadKey, out var payload) && payload is not null)
            {
                var (baseTexture, baseView, baseBytes) = CreateBgra8Texture(device, bitmap);
                var gain = payload.GainMapBitmap.Format == PixelFormats.Gray8
                    ? payload.GainMapBitmap
                    : new FormatConvertedBitmap(payload.GainMapBitmap, PixelFormats.Gray8, null, 0);
                var gainRowPitch = (uint)gain.PixelWidth;
                var gainBuffer = new byte[gain.PixelWidth * gain.PixelHeight];
                gain.CopyPixels(gainBuffer, (int)gainRowPitch, 0);
                var (gainTexture, gainView) = CreateTexture(device, gainBuffer, gainRowPitch, gain.PixelWidth, gain.PixelHeight, Format.R8_UNorm);
                return new HdrViewTexture(baseTexture, baseView, gainTexture, gainView, 2, payload, bitmap.PixelWidth, bitmap.PixelHeight, baseBytes + gainBuffer.Length);
            }

            if (bitmap.Format == PixelFormats.Rgba128Float)
            {
                var (halfData, rowPitch) = HdrSwapChainHost.CreateHalfBuffer(bitmap);
                var (texture, view) = CreateTexture(device, halfData, rowPitch, bitmap.PixelWidth, bitmap.PixelHeight, Format.R16G16B16A16_Float);
                return new HdrViewTexture(texture, view, null, null, 0, null, bitmap.PixelWidth, bitmap.PixelHeight, (long)rowPitch * bitmap.PixelHeight);
            }

            var (sdrTexture, sdrView, sdrBytes) = CreateBgra8Texture(device, bitmap);
            return new HdrViewTexture(sdrTexture, sdrView, null, null, 1, null, bitmap.PixelWidth, bitmap.PixelHeight, sdrBytes);
        }

        private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView View, long Bytes) CreateBgra8Texture(ID3D11Device device, BitmapSource bitmap)
        {
            var (data, rowPitch) = HdrSwapChainHost.CreateBgra8Buffer(bitmap);
            var (texture, view) = CreateTexture(device, data, rowPitch, bitmap.PixelWidth, bitmap.PixelHeight, Format.B8G8R8A8_UNorm);
            return (texture, view, data.Length);
        }

        private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView View) CreateTexture<T>(ID3D11Device device, T[] data, uint rowPitch, int width, int height, Format format) where T : unmanaged
        {
            var desc = new Texture2DDescription()
            {
                Width = (uint)width,
                Height = (uint)height,
                ArraySize = 1,
                MipLevels = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };

            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var initial = new SubresourceData(handle.AddrOfPinnedObject(), rowPitch, rowPitch * (uint)height);
                var texture = device.CreateTexture2D(desc, new[] { initial });
                var view = device.CreateShaderResourceView(texture, null);
                return (texture, view);
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
