using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NeeView
{
    /// <summary>
    /// Picture 用のリソース
    /// </summary>
    public class BitmapPictureSource : IPictureSource<IStreamSource>
    {
        private static readonly BitmapFactory _bitmapFactory = new();
        private readonly object _hdrCacheLock = new();
        private BitmapSource? _cachedHdrBitmap;
        private string? _cachedHdrBitmapKey;
        private bool? _cachedHdrRequested;
        private bool? _cachedAdvancedColorEnabled;


        public BitmapPictureSource(ArchiveEntry archiveEntry, PictureInfo? pictureInfo)
        {
            ArchiveEntry = archiveEntry;
            PictureInfo = pictureInfo;
        }


        public ArchiveEntry ArchiveEntry { get; }

        public PictureInfo? PictureInfo { get; }


        /// <summary>
        /// ImageSource作成
        /// </summary>
        /// <remarks>
        /// 元データは _pageContent からではなく引数で渡す
        /// </remarks>
        /// <param name="streamSource">元データ</param>
        /// <param name="size">作成する画像サイズ。Size.Emptyの場合は元データサイズで作成</param>
        /// <param name="setting">生成オプション</param>
        /// <param name="token">キャンセルトークン</param>
        /// <returns>ImageSource</returns>
        public async Task<ImageSource> CreateImageSourceAsync(IStreamSource streamSource, Size size, BitmapCreateSetting setting, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            Trace.WriteLine($"HDR: CreateImageSource Entry={ArchiveEntry.EntryLastName}, RequestSize={size.Truncate()}, Mode={setting.Mode}, KeepAspect={setting.IsKeepAspectRatio}");

            using var stream = await streamSource.OpenStreamAsync(token);

            if (setting.IsKeepAspectRatio && !size.IsEmpty)
            {
                size = new Size(size.Width, 0);
            }

            BitmapSource bitmapSource = _bitmapFactory.CreateBitmapSource(stream, PictureInfo?.BitmapInfo, size, setting, token);
            var displayProfile = HdrDisplayEnvironment.GetCurrentProfile();
            var isHdrDisplayRequested = Config.Current.Image.Standard.IsHdrDisplayEnabled;
            var isHdrDisplayActive = isHdrDisplayRequested && displayProfile.IsAdvancedColorEnabled;
            var canUseHdrPipeline = TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath;

            if (_cachedHdrRequested != isHdrDisplayRequested || _cachedAdvancedColorEnabled != displayProfile.IsAdvancedColorEnabled)
            {
                InvalidateCachedHdrBitmap();
                _cachedHdrRequested = isHdrDisplayRequested;
                _cachedAdvancedColorEnabled = displayProfile.IsAdvancedColorEnabled;
            }

            Trace.WriteLine($"HDR: Effective state requested={isHdrDisplayRequested}, active={isHdrDisplayActive}, advancedColor={displayProfile.IsAdvancedColorEnabled}, detail={displayProfile.Detail}");

            // Keep float source while HDR is requested to avoid caching an SDR-clipped
            // fallback image when AdvancedColor detection is temporarily unstable.
            if (!isHdrDisplayRequested && !displayProfile.IsAdvancedColorEnabled && bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                Trace.WriteLine($"HDR: AdvancedColor disabled. Normalize float bitmap to SDR Bgra32. Entry={ArchiveEntry.EntryLastName}");
                var normalized = new FormatConvertedBitmap(bitmapSource, PixelFormats.Bgra32, null, 0);
                normalized.Freeze();
                bitmapSource = normalized;
            }

            if (isHdrDisplayRequested && !displayProfile.IsAdvancedColorEnabled)
            {
                Trace.WriteLine($"HDR: Ignore HDR toggle because AdvancedColor is disabled. Entry={ArchiveEntry.EntryLastName}");
            }

            if (isHdrDisplayRequested && canUseHdrPipeline)
            {
                var preferHighlightPreservation = canUseHdrPipeline;
                Trace.WriteLine($"HDR: AdvancedColor check result={displayProfile.IsAdvancedColorEnabled}, bpc={displayProfile.BitsPerColorChannel}, peak={displayProfile.PeakBrightnessNits:0}nits, detail={displayProfile.Detail}");
                Trace.WriteLine($"HDR: preferHighlightPreservation={preferHighlightPreservation}");

                var hdrBitmapKey = CreateHdrBitmapKey(bitmapSource, displayProfile, preferHighlightPreservation, isHdrDisplayRequested);
                var cached = GetCachedHdrBitmap(hdrBitmapKey);
                if (cached is not null)
                {
                    Trace.WriteLine($"HDR: Final HDR bitmap cache hit Entry={ArchiveEntry.EntryLastName}, Key={hdrBitmapKey}");
                    bitmapSource = cached;
                    PictureInfo?.SetPixelInfo(bitmapSource);
                    return bitmapSource;
                }

                try
                {
                    var hdrBitmap = UltraHdrImageProcessor.TryCreateHdrBitmap(stream, bitmapSource, displayProfile, ArchiveEntry.EntryFullName, preferHighlightPreservation);
                    if (hdrBitmap is not null)
                    {
                        Trace.WriteLine($"HDR: Gain map merged Entry={ArchiveEntry.EntryLastName}, Size={hdrBitmap.PixelWidth}x{hdrBitmap.PixelHeight}, Format={hdrBitmap.Format}");
                        SetCachedHdrBitmap(hdrBitmapKey, hdrBitmap);
                        bitmapSource = hdrBitmap;
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"HDR: Gain map merge failed. Entry={ArchiveEntry.EntryLastName}, Error={ex.Message}");
                }
            }

            // 色情報とBPP設定。
            PictureInfo?.SetPixelInfo(bitmapSource);

            if (bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                HdrSwapChainHost.PrewarmSource(bitmapSource);
            }

            return bitmapSource;
        }

        public async Task<byte[]> CreateImageAsync(IStreamSource streamSource, Size size, BitmapCreateSetting setting, BitmapImageFormat format, int quality, CancellationToken token)
        {
            using var stream = await streamSource.OpenStreamAsync(token);
            return CreateImage(stream, size, setting, format, quality, token);
        }

        public byte[] CreateImage(Stream stream, Size size, BitmapCreateSetting setting, BitmapImageFormat format, int quality, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            using var outStream = new MemoryStream();
            _bitmapFactory.CreateImage(stream, PictureInfo?.BitmapInfo, outStream, size, format, quality, setting, token);
            return outStream.ToArray();
        }

        public async Task<byte[]> CreateThumbnailAsync(IStreamSource streamSource, ThumbnailProfile profile, CancellationToken token)
        {
            using var stream = await streamSource.OpenStreamAsync(token);
            return CreateThumbnail(stream, profile, token);
        }

        public byte[] CreateThumbnail(Stream stream, ThumbnailProfile profile, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            Size size;
            BitmapInfo? bitmapInfo;
            if (PictureInfo != null)
            {
                size = PictureInfo.Size;
                bitmapInfo = PictureInfo.BitmapInfo;
            }
            else
            {
                bitmapInfo = BitmapInfo.Create(stream);
                size = bitmapInfo.IsTranspose ? bitmapInfo.GetPixelSize().Transpose() : bitmapInfo.GetPixelSize();
            }

            size = ThumbnailProfile.GetThumbnailSize(size);
            var setting = profile.CreateBitmapCreateSetting(bitmapInfo?.Metadata?.IsOrientationEnabled == true);
            stream.Seek(0, SeekOrigin.Begin);
            return CreateImage(stream, size, setting, Config.Current.Thumbnail.Format, Config.Current.Thumbnail.Quality, token);
        }


        public Size FixedSize(Size size)
        {
            Debug.Assert(PictureInfo != null);

            var maxWidth = Math.Max(PictureInfo.Size.Width, Config.Current.Performance.MaximumSize.Width);
            var maxHeight = Math.Max(PictureInfo.Size.Height, Config.Current.Performance.MaximumSize.Height);
            var maxSize = new Size(maxWidth, maxHeight);
            return size.Limit(maxSize);
        }

        private string CreateHdrBitmapKey(BitmapSource bitmapSource, HdrDisplayEnvironment.HdrDisplayProfile profile, bool preferHighlightPreservation, bool isHdrDisplayRequested)
        {
            return $"{ArchiveEntry.EntryFullName}|{bitmapSource.PixelWidth}x{bitmapSource.PixelHeight}|hdrReq={isHdrDisplayRequested}|bpc={profile.BitsPerColorChannel}|peak={profile.PeakBrightnessNits:0.0}|preserveHighlights={preferHighlightPreservation}";
        }

        private void InvalidateCachedHdrBitmap()
        {
            lock (_hdrCacheLock)
            {
                _cachedHdrBitmapKey = null;
                _cachedHdrBitmap = null;
            }
        }

        private BitmapSource? GetCachedHdrBitmap(string key)
        {
            lock (_hdrCacheLock)
            {
                if (_cachedHdrBitmapKey == key)
                {
                    return _cachedHdrBitmap;
                }
            }

            return null;
        }

        private void SetCachedHdrBitmap(string key, BitmapSource bitmap)
        {
            lock (_hdrCacheLock)
            {
                _cachedHdrBitmapKey = key;
                _cachedHdrBitmap = bitmap;
            }
        }
    }
}
