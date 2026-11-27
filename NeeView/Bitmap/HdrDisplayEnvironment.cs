using System;
using System.Text;
using System.Runtime.InteropServices;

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
            var paperWhite = enabled ? 203.0f : 80.0f;
            profile = new HdrDisplayProfile(enabled, bitsPerChannel, peakNits, paperWhite, detail);
            return true;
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
                    var isEnabled = (packet.Value & advancedColorEnabledMask) != 0;
                    maxBitsPerColorChannel = Math.Max(maxBitsPerColorChannel, (int)packet.BitsPerColorChannel);
                    if (isEnabled)
                    {
                        enabledCount++;
                    }

                    status.Append($", p{i}:value=0x{packet.Value:X8},supported={isSupported},enabled={isEnabled},bpc={packet.BitsPerColorChannel}");
                }

                detail = status.Append($", queried={queriedCount}, enabled={enabledCount}").ToString();
                return enabledCount > 0;
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return false;
            }
        }
    }
}