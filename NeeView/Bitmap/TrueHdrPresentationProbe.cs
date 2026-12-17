using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace NeeView
{
    internal readonly record struct TrueHdrPresentationCapability(
        bool DeviceCreated,
        bool SupportsFloat16RenderTarget,
        bool SupportsBgra8RenderTarget,
        bool SupportsDisplayP3ColorSpace,
        bool SupportsHdr10ColorSpace,
        string Detail)
    {
        public bool IsReadyForSwapChainPath => DeviceCreated && SupportsFloat16RenderTarget;
    }

    /// <summary>
    /// 真HDRスワップチェーン実装に必要なD3D11/DXGI機能を起動時に確認する。
    /// </summary>
    /// <remarks>
    /// D3D11 のデバイスの作成に 170ms ほどかかるので、起動処理を待たせないよう別のスレッドで確認する。
    /// 確認が終わる前に <see cref="Capability"/> を読んだときは、終わるまで待つ。
    /// 確認を始める前に読んだときは、その場で確認を始めて待つ。
    /// </remarks>
    internal static class TrueHdrPresentationProbe
    {
        private static readonly System.Threading.Lock _lock = new();
        private static Task<TrueHdrPresentationCapability>? _task;

        /// <summary>
        /// 確認の結果。確認が終わっていなければ、終わるまで待つ
        /// </summary>
        public static TrueHdrPresentationCapability Capability
        {
            get
            {
                var task = EnsureStarted();
                if (!task.IsCompleted)
                {
                    using var span = StartupLog.Span("TrueHdrPresentationProbe.Capability: wait");
                    task.Wait();
                }
                return task.GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// 確認の完了を待つ。確認を始めていなければ、ここで始める
        /// </summary>
        public static Task WaitAsync()
        {
            return EnsureStarted();
        }

        /// <summary>
        /// 別のスレッドで確認を始める。2 回目以降の呼び出しでは何もしない
        /// </summary>
        public static void Initialize()
        {
            EnsureStarted();
        }

        private static Task<TrueHdrPresentationCapability> EnsureStarted()
        {
            lock (_lock)
            {
                return _task ??= Task.Run(() =>
                {
                    using var span = StartupLog.Span("TrueHdrPresentationProbe.Probe (background)");
                    var capability = Probe();
                    Trace.WriteLine($"HDR: TrueHDR probe ready={capability.IsReadyForSwapChainPath}, detail={capability.Detail}");
                    return capability;
                });
            }
        }

        private static TrueHdrPresentationCapability Probe()
        {
            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;

            try
            {
                StartupLog.Mark("TrueHDR probe: D3D11CreateDevice begin");
                var result = D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    (FeatureLevel[])null!,
                    out device,
                    out context);

                if (result.Failure || device is null)
                {
                    return new TrueHdrPresentationCapability(false, false, false, false, false, $"D3D11CreateDevice failed: {result.Code}");
                }

                StartupLog.Mark("TrueHDR probe: D3D11CreateDevice end");
                var f16Support = device.CheckFormatSupport(Format.R16G16B16A16_Float);
                var supportsFloat16 = (f16Support & FormatSupport.RenderTarget) != 0;

                var bgraSupport = device.CheckFormatSupport(Format.B8G8R8A8_UNorm);
                var supportsBgra8 = (bgraSupport & FormatSupport.RenderTarget) != 0;

                var supportsP3 = false;
                var supportsHdr10 = false;

                try
                {
                    using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                    using var adapter = dxgiDevice.GetAdapter();
                    using var factory = adapter.GetParent<IDXGIFactory6>();

                    supportsP3 = factory.IsCurrent;
                    supportsHdr10 = true;
                }
                catch
                {
                    // DXGI factory capability detection is best-effort.
                }

                var detail = $"f16RT={supportsFloat16}, bgraRT={supportsBgra8}, p3Hint={supportsP3}, hdr10Hint={supportsHdr10}";
                var capability = new TrueHdrPresentationCapability(true, supportsFloat16, supportsBgra8, supportsP3, supportsHdr10, detail);

                // HDR 表示で使えるデバイスなら捨てずに引き継ぎ、あとで作り直す手間を省く。
                // 引き継いだあとは HdrSharedDevice が捨てるので、ここでは捨てない。
                if (capability.IsReadyForSwapChainPath && context is not null && HdrSharedDevice.TryAdopt(device, context))
                {
                    device = null;
                    context = null;
                }

                return capability;
            }
            catch (Exception ex)
            {
                return new TrueHdrPresentationCapability(false, false, false, false, false, ex.Message);
            }
            finally
            {
                context?.Dispose();
                device?.Dispose();
            }
        }
    }
}
