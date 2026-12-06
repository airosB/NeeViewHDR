using System;
using System.Diagnostics;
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
    internal static class TrueHdrPresentationProbe
    {
        public static TrueHdrPresentationCapability Capability { get; private set; }

        public static void Initialize()
        {
            using var span = StartupLog.Span("TrueHdrPresentationProbe.Initialize");
            Capability = Probe();
            Trace.WriteLine($"HDR: TrueHDR probe ready={Capability.IsReadyForSwapChainPath}, detail={Capability.Detail}");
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
                // 引き継いだあとは HdrSwapChainHost が捨てるので、ここでは捨てない。
                if (capability.IsReadyForSwapChainPath && context is not null && HdrSwapChainHost.TryAdoptDevice(device, context))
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
