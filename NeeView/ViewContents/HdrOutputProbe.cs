using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;

namespace NeeView
{
    /// <summary>
    /// 調査用。DWM が合成して画面に送った絵を Desktop Duplication で受け取り、
    /// メインウィンドウの中央の縦の線上の 5 点（上から 10%、30%、50%、70%、90%）の明るさを記録する。
    /// 画像は中央にそろえて表示されるので、縦長でも横長でもこの線は画像の中に入る。
    /// 切り替えのときに黒い絵が実際に画面へ送られているかと、その時刻を確かめるのに使う。
    /// NEEVIEW_HDR_OUTPUT_PROBE=1（AppContext: NeeView.HdrOutputProbe）のときだけ動く。
    /// ログは HDROUT で始まり、HDRPERF と同じ時計（t=）を使う。
    /// </summary>
    internal static class HdrOutputProbe
    {
        private static readonly double[] SampleRatios = { 0.1, 0.3, 0.5, 0.7, 0.9 };

        // 前に記録した値からこれ以上変わったときだけ記録する（割合と nits の両方を超えたとき）
        private const double ChangeRatio = 0.05;
        private const double ChangeNits = 2.0;

        // scRGB の 1.0 に当たる明るさ
        private const double ScRgbUnitNits = 80.0;

        public static readonly bool IsEnabled = IsSwitchEnabled("NEEVIEW_HDR_OUTPUT_PROBE", "NeeView.HdrOutputProbe");

        private static int _started;
        private static IntPtr _parentHwnd;

        /// <summary>
        /// 記録を始める。2 回目以降は、記録する対象のウィンドウを差し替えるだけになる。
        /// </summary>
        public static void EnsureStarted(IntPtr parentHwnd)
        {
            if (!IsEnabled || parentHwnd == IntPtr.Zero)
            {
                return;
            }

            Interlocked.Exchange(ref _parentHwnd, parentHwnd);
            if (Interlocked.Exchange(ref _started, 1) != 0)
            {
                return;
            }

            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "HdrOutputProbe",
                Priority = ThreadPriority.AboveNormal,
            };
            thread.Start();
        }

        private static void Run()
        {
            while (true)
            {
                try
                {
                    CaptureUntilLost();
                }
                catch (Exception ex)
                {
                    Write($"error {ex.GetType().Name}: {ex.Message}");
                }

                // 画面のモードが変わったときなどは受け取りが切れるので、少し待ってからやり直す。
                Thread.Sleep(500);
            }
        }

        private static void CaptureUntilLost()
        {
            var parent = Interlocked.CompareExchange(ref _parentHwnd, IntPtr.Zero, IntPtr.Zero);
            if (!GetWindowRect(parent, out var windowRect))
            {
                Write("window not found");
                return;
            }

            var centerX = (windowRect.Left + windowRect.Right) / 2;
            var centerY = (windowRect.Top + windowRect.Bottom) / 2;

            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIAdapter1? targetAdapter = null;
            IDXGIOutput? targetOutput = null;
            for (uint adapterIndex = 0; targetOutput is null && factory.EnumAdapters1(adapterIndex, out var adapter).Success; adapterIndex++)
            {
                for (uint outputIndex = 0; adapter.EnumOutputs(outputIndex, out var output).Success; outputIndex++)
                {
                    var bounds = output.Description.DesktopCoordinates;
                    if (centerX >= bounds.Left && centerX < bounds.Right && centerY >= bounds.Top && centerY < bounds.Bottom)
                    {
                        targetOutput = output;
                        break;
                    }

                    output.Dispose();
                }

                if (targetOutput is null)
                {
                    adapter.Dispose();
                }
                else
                {
                    targetAdapter = adapter;
                }
            }

            if (targetAdapter is null || targetOutput is null)
            {
                Write("output not found");
                return;
            }

            using var adapterScope = targetAdapter;
            using var outputScope = targetOutput;
            var desktop = targetOutput.Description.DesktopCoordinates;

            // Desktop Duplication は、画面をつないでいるアダプターで作ったデバイスでしか使えない。
            var created = D3D11CreateDevice(targetAdapter, DriverType.Unknown, DeviceCreationFlags.None, Array.Empty<FeatureLevel>(), out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (created.Failure || device is null || context is null)
            {
                device?.Dispose();
                context?.Dispose();
                Write($"device creation failed result={created}");
                return;
            }

            using var deviceScope = device;
            using var contextScope = context;

            using var duplication = CreateDuplication(targetOutput, device);
            if (duplication is null)
            {
                Write("duplication not available");
                return;
            }

            var format = duplication.Description.ModeDescription.Format;
            Write($"start output={targetOutput.Description.DeviceName} desktop=({desktop.Left},{desktop.Top},{desktop.Right - desktop.Left}x{desktop.Bottom - desktop.Top}) format={format}");

            using var staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)SampleRatios.Length,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
            });

            var values = new double[SampleRatios.Length];
            var lastLogged = new double[SampleRatios.Length];
            var hasLogged = false;

            while (true)
            {
                var acquired = duplication.AcquireNextFrame(100, out var frameInfo, out var resource);
                if (acquired.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                {
                    continue;
                }

                if (acquired.Failure || resource is null)
                {
                    resource?.Dispose();
                    Write($"acquire failed hr=0x{acquired.Code:X8}");
                    return;
                }

                try
                {
                    // マウスの動きだけで、画面の絵が変わっていないときは飛ばす。
                    if (frameInfo.LastPresentTime == 0)
                    {
                        continue;
                    }

                    if (!TryGetSamplePoints(desktop, out var sampleX, out var sampleYs))
                    {
                        continue;
                    }

                    using (var texture = resource.QueryInterface<ID3D11Texture2D>())
                    {
                        for (var i = 0; i < sampleYs.Length; i++)
                        {
                            var box = new Box((int)sampleX, (int)sampleYs[i], 0, (int)sampleX + 1, (int)sampleYs[i] + 1, 1);
                            context.CopySubresourceRegion(staging, 0, (uint)i, 0, 0, texture, 0, box);
                        }
                    }

                    var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        for (var i = 0; i < values.Length; i++)
                        {
                            values[i] = ReadNits(mapped.DataPointer, i, format);
                        }
                    }
                    finally
                    {
                        context.Unmap(staging, 0);
                    }

                    var changed = !hasLogged;
                    for (var i = 0; i < values.Length && !changed; i++)
                    {
                        var diff = Math.Abs(values[i] - lastLogged[i]);
                        changed = diff >= ChangeNits && diff >= Math.Abs(lastLogged[i]) * ChangeRatio;
                    }

                    if (changed)
                    {
                        hasLogged = true;
                        Array.Copy(values, lastLogged, values.Length);
                        Write($"frame present={HdrPerfLog.MsFromTimestamp(frameInfo.LastPresentTime):0.0} accumulated={frameInfo.AccumulatedFrames} x={sampleX} nits=[{string.Join(",", Array.ConvertAll(values, v => v.ToString("0")))}]");
                    }
                }
                finally
                {
                    resource.Dispose();
                    duplication.ReleaseFrame();
                }
            }
        }

        private static IDXGIOutputDuplication? CreateDuplication(IDXGIOutput output, ID3D11Device device)
        {
            // HDR の絵をそのまま受け取るため、FP16 で受け取れるなら FP16 にする。
            using var output5 = output.QueryInterfaceOrNull<IDXGIOutput5>();
            if (output5 is not null)
            {
                try
                {
                    return output5.DuplicateOutput1(device, new[] { Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm });
                }
                catch (Exception ex)
                {
                    Write($"DuplicateOutput1 failed {ex.Message}");
                }
            }

            using var output1 = output.QueryInterfaceOrNull<IDXGIOutput1>();
            return output1?.DuplicateOutput(device);
        }

        /// <summary>
        /// 記録する 5 点の位置（画面の左上を原点とする、受け取った絵の中の座標）。
        /// </summary>
        private static bool TryGetSamplePoints(Vortice.RawRect desktop, out uint x, out uint[] ys)
        {
            x = 0;
            ys = Array.Empty<uint>();

            var parent = Interlocked.CompareExchange(ref _parentHwnd, IntPtr.Zero, IntPtr.Zero);
            if (!GetClientRect(parent, out var client))
            {
                return false;
            }

            var origin = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(parent, ref origin))
            {
                return false;
            }

            var width = client.Right - client.Left;
            var height = client.Bottom - client.Top;
            var desktopWidth = desktop.Right - desktop.Left;
            var desktopHeight = desktop.Bottom - desktop.Top;
            var localX = origin.X - desktop.Left + width / 2;
            if (width <= 0 || height <= 0 || localX < 0 || localX >= desktopWidth)
            {
                return false;
            }

            var result = new uint[SampleRatios.Length];
            for (var i = 0; i < SampleRatios.Length; i++)
            {
                var localY = origin.Y - desktop.Top + (int)(height * SampleRatios[i]);
                if (localY < 0 || localY >= desktopHeight)
                {
                    return false;
                }

                result[i] = (uint)localY;
            }

            x = (uint)localX;
            ys = result;
            return true;
        }

        private static double ReadNits(IntPtr data, int index, Format format)
        {
            if (format == Format.R16G16B16A16_Float)
            {
                var offset = index * 8;
                var r = (double)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(data, offset));
                var g = (double)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(data, offset + 2));
                var b = (double)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(data, offset + 4));
                return (0.2126 * r + 0.7152 * g + 0.0722 * b) * ScRgbUnitNits;
            }

            // SDR で受け取ったときは、0 から 255 の値をそのまま明るさの目安にする。
            var pixel = Marshal.ReadInt32(data, index * 4);
            var blue = pixel & 0xFF;
            var green = (pixel >> 8) & 0xFF;
            var red = (pixel >> 16) & 0xFF;
            return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
        }

        private static void Write(string message)
        {
            HdrPerfLog.WriteTagged("HDROUT", message);
        }

        private static bool IsSwitchEnabled(string environmentVariable, string appContextSwitch)
        {
            var env = System.Environment.GetEnvironmentVariable(environmentVariable);
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return AppContext.TryGetSwitch(appContextSwitch, out var enabled) && enabled;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    }
}
