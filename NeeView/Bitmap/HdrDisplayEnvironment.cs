using System;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Vortice.DXGI;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace NeeView
{
    /// <summary>
    /// Windows の Advanced Color(HDR)有効状態を判定する。
    /// </summary>
    internal static class HdrDisplayEnvironment
    {
        public readonly record struct HdrDisplayProfile(bool IsAdvancedColorEnabled, int BitsPerColorChannel, float PeakBrightnessNits, float PaperWhiteNits, string Detail)
        {
            public float MaxScRgb => PeakBrightnessNits / 80.0f;
        }

        private const uint QdcOnlyActivePaths = 0x00000002;
        private const int ErrorSuccess = 0;
        private const int DisplayConfigDeviceInfoGetAdvancedColorInfo = 9;
        private const int DisplayConfigDeviceInfoGetSourceName = 1;
        private const int DisplayConfigDeviceInfoGetSdrWhiteLevel = 11;

        // SDRの白の明るさを読めなかったときの値（ITU-R BT.2408の基準の白）。
        private const float DefaultSdrWhiteNits = 203.0f;

        private static IntPtr _mainWindowHandle;

        // 表示エリアのあるウィンドウ。表示エリアを別ウィンドウにしているときは、そのウィンドウになる。
        private static IntPtr _viewWindowHandle;

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        /// <summary>
        /// HDRの状態とSDRの白の明るさを調べるウィンドウとして、表示エリアのあるウィンドウを設定する。
        /// HDR表示用の子ウィンドウ（HdrViewPresenter）が、親のウィンドウが決まったときに設定する。
        /// </summary>
        public static void SetViewWindow(IntPtr hwnd)
        {
            _viewWindowHandle = hwnd;
        }

        /// <summary>
        /// HDRの状態とSDRの白の明るさを調べるウィンドウ。
        /// 表示エリアのあるウィンドウが分かっていればそのウィンドウ、分からなければメインウィンドウになる。
        /// </summary>
        private static IntPtr GetTargetWindowHandle()
        {
            var view = _viewWindowHandle;
            if (view != IntPtr.Zero && IsWindow(view))
            {
                return view;
            }

            // メインウィンドウにはUIスレッドからしか触れないので、UIスレッドで読めたハンドルを覚えておき、ほかのスレッドではそれを使う。
            var app = App.Current;
            if (app is not null && app.Dispatcher.CheckAccess() && app.MainWindow is { } mainWindow)
            {
                _mainWindowHandle = new WindowInteropHelper(mainWindow).Handle;
            }

            return _mainWindowHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigRational
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathSourceInfo
        {
            public Luid AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathTargetInfo
        {
            public Luid AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public int OutputTechnology;
            public int Rotation;
            public int Scaling;
            public DisplayConfigRational RefreshRate;
            public int ScanLineOrdering;

            [MarshalAs(UnmanagedType.Bool)]
            public bool TargetAvailable;

            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathInfo
        {
            public DisplayConfigPathSourceInfo SourceInfo;
            public DisplayConfigPathTargetInfo TargetInfo;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DisplayConfigModeInfoDummy
        {
            public int InfoType;
            public uint Id;
            public Luid AdapterId;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
            public byte[] Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigDeviceInfoHeader
        {
            public int Type;
            public uint Size;
            public Luid AdapterId;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigGetAdvancedColorInfo
        {
            public DisplayConfigDeviceInfoHeader Header;
            public uint Value;
            public uint ColorEncoding;
            public uint BitsPerColorChannel;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DisplayConfigPathInfo[] pathArray,
            ref uint numModeInfoArrayElements,
            [Out] DisplayConfigModeInfoDummy[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigGetAdvancedColorInfo requestPacket);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayConfigSourceDeviceName
        {
            public DisplayConfigDeviceInfoHeader Header;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string ViewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigSdrWhiteLevel
        {
            public DisplayConfigDeviceInfoHeader Header;

            // 1000で80nitsになる単位。
            public uint SdrWhiteLevel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfoEx
        {
            public uint Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public uint Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
        }

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSdrWhiteLevel requestPacket);

        [DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
        private static extern IntPtr NativeMonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

        /// <summary>
        /// いずれかの有効ディスプレイで Advanced Color(HDR) が有効なら true。
        /// </summary>
        public static bool IsAdvancedColorEnabled()
        {
            return IsAdvancedColorEnabled(out _);
        }

        public static HdrDisplayProfile GetCurrentProfile()
        {
            if (!TryGetCurrentProfile(out var profile))
            {
                return new HdrDisplayProfile(false, 8, 203.0f, 80.0f, "profile unavailable");
            }

            return profile;
        }

        public static bool TryGetCurrentProfile(out HdrDisplayProfile profile)
        {
            var enabled = IsAdvancedColorEnabled(out var detail, out var bitsPerChannel);

            // Conservative defaults for desktop HDR/SDR behavior.
            var peakNits = enabled ? (bitsPerChannel >= 10 ? 1000.0f : 600.0f) : 203.0f;

            // HDR表示中のSDRの白は、Windowsの「SDRコンテンツの明るさ」に合わせる。
            // Windowsが描くSDRの部品（NeeViewのメニューやほかのアプリ）と、SDRの画像の白が同じ明るさになる。
            var paperWhite = 80.0f;
            if (enabled)
            {
                if (TryGetSdrWhiteLevelNits(out var sdrWhite, out var sdrDetail))
                {
                    paperWhite = sdrWhite;
                }
                else
                {
                    paperWhite = DefaultSdrWhiteNits;
                }

                detail = $"{detail}, sdrWhite=({sdrDetail})";
            }

            profile = new HdrDisplayProfile(enabled, bitsPerChannel, peakNits, paperWhite, detail);
            return true;
        }

        /// <summary>
        /// 表示エリアのあるウィンドウ（GetTargetWindowHandle）がいるモニターの、
        /// Windowsの「SDRコンテンツの明るさ」（SDRの白の明るさ）をnitsで読む。
        /// </summary>
        private static bool TryGetSdrWhiteLevelNits(out float nits, out string detail)
        {
            nits = DefaultSdrWhiteNits;
            var hwnd = GetTargetWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                detail = "no-window";
                return false;
            }

            const uint monitorDefaultToNearest = 2;
            var monitor = NativeMonitorFromWindow(hwnd, monitorDefaultToNearest);
            if (!TryGetMonitorDisplayState(monitor, out var state, out detail))
            {
                return false;
            }

            if (state.SdrWhiteLevel == 0)
            {
                detail = $"{state.DeviceName} white-level unavailable ({detail})";
                return false;
            }

            nits = state.SdrWhiteNits;
            detail = $"{state.DeviceName} level={state.SdrWhiteLevel} nits={nits:0.0}";
            return true;
        }

        /// <summary>
        /// 1台のモニターの表示の状態。Windowsの設定（HDRの切り替え、SDRコンテンツの明るさ）が変わったかを見分けるのに使う。
        /// </summary>
        /// <param name="DeviceName">GDIのデバイス名（\\.\DISPLAY1など）</param>
        /// <param name="AdvancedColorValue">DISPLAYCONFIG_GET_ADVANCED_COLOR_INFOのビットの値</param>
        /// <param name="BitsPerColorChannel">色のチャンネルごとのビット数</param>
        /// <param name="SdrWhiteLevel">SDRの白の明るさ（1000で80nits）。読めなければ0</param>
        public readonly record struct MonitorDisplayState(string DeviceName, uint AdvancedColorValue, int BitsPerColorChannel, uint SdrWhiteLevel)
        {
            public bool IsAdvancedColorSupported => (AdvancedColorValue & (1u << 0)) != 0;

            /// <summary>
            /// HDRが有効か。Windows 11の自動カラー管理（ACM）だけが有効なときも「advanced color」が有効になるので、
            /// その印（wideColorEnforced）が付いていれば HDR ではないとみなす。
            /// </summary>
            public bool IsHdrEnabled => (AdvancedColorValue & (1u << 1)) != 0 && (AdvancedColorValue & (1u << 2)) == 0;

            public float SdrWhiteNits => SdrWhiteLevel == 0 ? DefaultSdrWhiteNits : Math.Clamp(SdrWhiteLevel / 1000.0f * 80.0f, 80.0f, 480.0f);

            /// <summary>
            /// 変わったかを比べるための文字列。
            /// </summary>
            public string Signature => $"{DeviceName}|0x{AdvancedColorValue:X}|{BitsPerColorChannel}|{SdrWhiteLevel}";

            public override string ToString() => $"{DeviceName} advancedColor=0x{AdvancedColorValue:X} hdr={IsHdrEnabled} bpc={BitsPerColorChannel} sdrWhite={SdrWhiteLevel}({SdrWhiteNits:0.0}nits)";
        }

        /// <summary>
        /// モニターの表示の状態を、表示経路（QueryDisplayConfig）から読む。どのスレッドから呼んでもよい。
        /// </summary>
        public static bool TryGetMonitorDisplayState(IntPtr monitor, out MonitorDisplayState state, out string detail)
        {
            state = default;
            try
            {
                var monitorInfo = new MonitorInfoEx() { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
                if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
                {
                    detail = "no-monitor";
                    return false;
                }

                var result = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
                if (result != ErrorSuccess || pathCount == 0)
                {
                    detail = $"buffer-sizes result={result}";
                    return false;
                }

                var paths = new DisplayConfigPathInfo[pathCount];
                var modes = new DisplayConfigModeInfoDummy[Math.Max(modeCount, 1u)];
                result = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (result != ErrorSuccess)
                {
                    detail = $"query result={result}";
                    return false;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    var sourceName = new DisplayConfigSourceDeviceName()
                    {
                        Header = new DisplayConfigDeviceInfoHeader()
                        {
                            Type = DisplayConfigDeviceInfoGetSourceName,
                            Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                            AdapterId = paths[i].SourceInfo.AdapterId,
                            Id = paths[i].SourceInfo.Id,
                        },
                    };

                    if (DisplayConfigGetDeviceInfo(ref sourceName) != ErrorSuccess
                        || !string.Equals(sourceName.ViewGdiDeviceName, monitorInfo.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var target = paths[i].TargetInfo;
                    var colorInfo = new DisplayConfigGetAdvancedColorInfo()
                    {
                        Header = new DisplayConfigDeviceInfoHeader()
                        {
                            Type = DisplayConfigDeviceInfoGetAdvancedColorInfo,
                            Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                            AdapterId = target.AdapterId,
                            Id = target.Id,
                        },
                    };

                    var colorResult = DisplayConfigGetDeviceInfo(ref colorInfo);

                    var whiteLevel = new DisplayConfigSdrWhiteLevel()
                    {
                        Header = new DisplayConfigDeviceInfoHeader()
                        {
                            Type = DisplayConfigDeviceInfoGetSdrWhiteLevel,
                            Size = (uint)Marshal.SizeOf<DisplayConfigSdrWhiteLevel>(),
                            AdapterId = target.AdapterId,
                            Id = target.Id,
                        },
                    };

                    var whiteResult = DisplayConfigGetDeviceInfo(ref whiteLevel);

                    state = new MonitorDisplayState(
                        monitorInfo.DeviceName,
                        colorResult == ErrorSuccess ? colorInfo.Value : 0u,
                        colorResult == ErrorSuccess ? (int)colorInfo.BitsPerColorChannel : 8,
                        whiteResult == ErrorSuccess ? whiteLevel.SdrWhiteLevel : 0u);
                    detail = $"colorResult={colorResult} whiteResult={whiteResult}";
                    return colorResult == ErrorSuccess;
                }

                detail = $"{monitorInfo.DeviceName} path-not-found";
                return false;
            }
            catch (Exception ex)
            {
                detail = $"error {ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// モニターのDXGIの出力の情報（色空間、最大の明るさ）を読む。
        /// DXGIのfactoryは作ったときの出力の情報を覚えていて、WindowsでHDRを切り替えても古いままになる。
        /// そのため、読むたびに新しいfactoryを作る。
        /// </summary>
        public static bool TryGetOutputDescription(IntPtr monitor, out OutputDescription1 description)
        {
            description = default;
            if (monitor == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory6>();
                for (uint adapterIndex = 0; ; adapterIndex++)
                {
                    var adapterResult = factory.EnumAdapters1(adapterIndex, out IDXGIAdapter1 adapter);
                    if (adapterResult.Failure || adapter is null)
                    {
                        return false;
                    }

                    using (adapter)
                    {
                        for (uint outputIndex = 0; ; outputIndex++)
                        {
                            var outputResult = adapter.EnumOutputs(outputIndex, out IDXGIOutput output);
                            if (outputResult.Failure || output is null)
                            {
                                break;
                            }

                            using (output)
                            {
                                if (output.Description.Monitor != monitor)
                                {
                                    continue;
                                }

                                using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                                if (output6 is null)
                                {
                                    return false;
                                }

                                description = output6.Description1;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsAdvancedColorEnabled(out string detail)
        {
            return IsAdvancedColorEnabled(out detail, out _);
        }

        public static bool IsAdvancedColorEnabled(out string detail, out int maxBitsPerColorChannel)
        {
            detail = string.Empty;
            maxBitsPerColorChannel = 8;

            try
            {
                var hasDisplayConfig = TryGetDisplayConfigAdvancedColor(out var displayEnabled, out var displayBits, out var displayDetail);
                if (hasDisplayConfig)
                {
                    maxBitsPerColorChannel = Math.Max(maxBitsPerColorChannel, displayBits);
                }

                if (TryGetMainWindowOutputAdvancedColor(out var windowEnabled, out var windowBits, out var windowDetail))
                {
                    maxBitsPerColorChannel = Math.Max(maxBitsPerColorChannel, windowBits);

                    // Prefer the current window's output state.
                    // DisplayConfig is queried across active paths, so it can reflect another monitor.
                    // When both are available, require both to be enabled to avoid false positives.
                    if (hasDisplayConfig)
                    {
                        detail = $"displayConfig=({displayDetail}), window=({windowDetail}), windowEnabled={windowEnabled}";
                        return displayEnabled && windowEnabled;
                    }

                    detail = windowDetail;
                    return windowEnabled;
                }

                if (hasDisplayConfig)
                {
                    detail = displayDetail;
                    return displayEnabled;
                }

                detail = "HDR profile unavailable";
                return false;
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return false;
            }
        }

        private static bool TryGetDisplayConfigAdvancedColor(out bool isEnabled, out int maxBitsPerColorChannel, out string detail)
        {
            isEnabled = false;
            maxBitsPerColorChannel = 8;
            detail = string.Empty;

            var result = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (result != ErrorSuccess || pathCount == 0)
            {
                detail = $"GetDisplayConfigBufferSizes result={result}, pathCount={pathCount}, modeCount={modeCount}";
                return false;
            }

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfoDummy[Math.Max(modeCount, 1u)];
            result = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result != ErrorSuccess)
            {
                detail = $"QueryDisplayConfig result={result}, pathCount={pathCount}, modeCount={modeCount}";
                return false;
            }

            var queriedCount = 0;
            var enabledCount = 0;
            var status = new StringBuilder();
            status.Append($"paths={pathCount}");

            for (int i = 0; i < pathCount; i++)
            {
                var target = paths[i].TargetInfo;
                var packet = new DisplayConfigGetAdvancedColorInfo()
                {
                    Header = new DisplayConfigDeviceInfoHeader()
                    {
                        Type = DisplayConfigDeviceInfoGetAdvancedColorInfo,
                        Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                        AdapterId = target.AdapterId,
                        Id = target.Id,
                    },
                };

                var getInfoResult = DisplayConfigGetDeviceInfo(ref packet);
                if (getInfoResult != ErrorSuccess)
                {
                    status.Append($", p{i}:err={getInfoResult}");
                    continue;
                }

                queriedCount++;

                const uint advancedColorSupportedMask = 1u << 0;
                const uint advancedColorEnabledMask = 1u << 1;
                var isSupported = (packet.Value & advancedColorSupportedMask) != 0;
                var isPathEnabled = (packet.Value & advancedColorEnabledMask) != 0;
                maxBitsPerColorChannel = Math.Max(maxBitsPerColorChannel, (int)packet.BitsPerColorChannel);
                if (isPathEnabled)
                {
                    enabledCount++;
                }

                status.Append($", p{i}:value=0x{packet.Value:X8},supported={isSupported},enabled={isPathEnabled},bpc={packet.BitsPerColorChannel}");
            }

            // If multiple active paths are mixed (enabled/disabled), do not treat as HDR-enabled
            // unless the main-window output could be resolved separately.
            isEnabled = queriedCount > 0 && enabledCount == queriedCount;
            detail = status.Append($", queried={queriedCount}, enabled={enabledCount}").ToString();
            return true;
        }

        private static bool TryGetMainWindowOutputAdvancedColor(out bool isEnabled, out int bitsPerColorChannel, out string detail)
        {
            isEnabled = false;
            bitsPerColorChannel = 8;
            detail = string.Empty;

            try
            {
                // 表示エリアを別ウィンドウにしているときは、そのウィンドウのモニターで調べる。
                var hwnd = GetTargetWindowHandle();
                if (hwnd == IntPtr.Zero)
                {
                    detail = "DXGI monitor profile unavailable: window handle is zero";
                    return false;
                }

                var monitor = PInvoke.MonitorFromWindow((HWND)hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
                if (monitor == IntPtr.Zero)
                {
                    detail = "DXGI monitor profile unavailable: monitor handle is zero";
                    return false;
                }

                if (!TryGetOutputDescription(monitor, out var description1))
                {
                    detail = "DXGI monitor profile unavailable: matching output was not found";
                    return false;
                }

                bitsPerColorChannel = (int)Math.Max(description1.BitsPerColor, 8u);
                isEnabled = IsHdrOutputColorSpace(description1.ColorSpace);
                detail = $"DXGI monitor profile: colorspace={description1.ColorSpace}, bits={description1.BitsPerColor}, maxNits={description1.MaxLuminance:0.0}, minNits={description1.MinLuminance:0.0000}";
                return true;
            }
            catch (Exception ex)
            {
                detail = $"DXGI monitor profile exception: {ex.Message}";
                return false;
            }
        }

        private static bool IsHdrOutputColorSpace(ColorSpaceType colorSpace)
        {
            if (colorSpace == ColorSpaceType.RgbFullG22NoneP709)
            {
                return false;
            }

            var colorSpaceName = colorSpace.ToString();
            return colorSpaceName.Contains("G2084", StringComparison.OrdinalIgnoreCase)
                || colorSpaceName.Contains("G10", StringComparison.OrdinalIgnoreCase);
        }
    }
}