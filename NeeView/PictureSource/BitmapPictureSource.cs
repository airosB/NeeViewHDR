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
            MemoryStream? bufferedStream = null;

            if (setting.IsKeepAspectRatio && !size.IsEmpty)
            {
                size = new Size(size.Width, 0);
            }

            var displayProfile = HdrDisplayEnvironment.GetCurrentProfile();
            var isHdrDisplayRequested = Config.Current.Image.Standard.IsHdrDisplayEnabled;
            var isHdrDisplayActive = isHdrDisplayRequested && displayProfile.IsAdvancedColorEnabled;
            var canUseHdrPipeline = TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath;
            var shouldTryGpuPayload = isHdrDisplayRequested && canUseHdrPipeline;

            Stream decodeStream = stream;
            if (shouldTryGpuPayload && !stream.CanSeek)
            {
                bufferedStream = new MemoryStream();
                await stream.CopyToAsync(bufferedStream, token);
                bufferedStream.Position = 0;
                decodeStream = bufferedStream;
                Trace.WriteLine($"HDR: Source stream is non-seekable. Buffered for decode/payload. Entry={ArchiveEntry.EntryLastName}, bytes={bufferedStream.Length}");
            }

            if (decodeStream.CanSeek)
            {
                decodeStream.Seek(0, SeekOrigin.Begin);
            }

            BitmapSource? rawBitmap = null;
            BitmapSource bitmapSource = (shouldTryGpuPayload ? TryCreateWideGamutBitmap(decodeStream, size, token, out rawBitmap) : null)
                ?? _bitmapFactory.CreateBitmapSource(decodeStream, PictureInfo?.BitmapInfo, size, setting, token);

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

            if (shouldTryGpuPayload)
            {
                Trace.WriteLine($"HDR: AdvancedColor check result={displayProfile.IsAdvancedColorEnabled}, bpc={displayProfile.BitsPerColorChannel}, peak={displayProfile.PeakBrightnessNits:0}nits, detail={displayProfile.Detail}");

                try
                {
                    if (decodeStream.CanSeek)
                    {
                        decodeStream.Seek(0, SeekOrigin.Begin);
                    }

                    var payload = UltraHdrImageProcessor.TryCreateGpuPayload(decodeStream, bitmapSource, ArchiveEntry.EntryFullName);
                    if (payload is not null)
                    {
                        var payloadKey = HdrSwapChainHost.CreateUltraHdrPayloadKey(ArchiveEntry.EntryFullName, bitmapSource.PixelWidth, bitmapSource.PixelHeight);
                        HdrSwapChainHost.RegisterUltraHdrPayload(bitmapSource, payload, payloadKey);
                        Trace.WriteLine($"HDR: Registered GPU payload Entry={ArchiveEntry.EntryLastName}, GainMap={payload.GainMapBitmap.PixelWidth}x{payload.GainMapBitmap.PixelHeight}");
                    }
                    else
                    {
                        Trace.WriteLine($"HDR: GPU payload not found. Entry={ArchiveEntry.EntryLastName}, format={bitmapSource.Format}, size={bitmapSource.PixelWidth}x{bitmapSource.PixelHeight}");
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"HDR: GPU payload extraction failed. Entry={ArchiveEntry.EntryLastName}, Error={ex.Message}");
                }
            }

            // 色情報とBPP設定。
            PictureInfo?.SetPixelInfo(rawBitmap ?? bitmapSource);

            if (bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                HdrSwapChainHost.PrewarmSource(bitmapSource);
            }

            return bitmapSource;
        }

        /// <summary>
        /// sRGBでないICCプロファイル（Display P3、BT.2020など）が埋め込まれた画像を、HDR表示のためにデコードする。
        /// </summary>
        /// <remarks>
        /// デコードは1回だけで、プロファイルによる変換はしない。変換していない画素はHDRの子ウィンドウが使い、
        /// GPUで元の色空間から出力の色空間に変換する（sRGBに押し込まないので、広い色域が残る）。
        /// 戻り値はWPFに描く絵で、変換していない画素をsRGBに変換するColorConvertedBitmapになる。
        /// 変換はWPFが実際に描くとき（子ウィンドウを隠したときなど）まで行われない。
        /// 画像エフェクトが有効なときはWPFで描くことが分かっているので、ここで先に変換しておく。
        /// 対象でない画像や、読めないプロファイルのときはnullを返し、ふだんのデコードに任せる。
        /// </remarks>
        private BitmapSource? TryCreateWideGamutBitmap(Stream stream, Size size, CancellationToken token, out BitmapSource? rawBitmap)
        {
            rawBitmap = null;
            if (!stream.CanSeek)
            {
                return null;
            }

            try
            {
                stream.Seek(0, SeekOrigin.Begin);
                if (new WebPBitmapDecoder().CheckFormat(stream))
                {
                    return null;
                }

                stream.Seek(0, SeekOrigin.Begin);
                if (!HdrSourceColorProfile.TryRead(stream, out var colorContext, out var profile, out var reason) || profile is null || colorContext is null)
                {
                    if (reason != "no-profile")
                    {
                        Trace.WriteLine($"HDR: Wide gamut profile not used. Entry={ArchiveEntry.EntryLastName}, reason={reason}");
                    }

                    return null;
                }

                if (profile.IsSrgbEquivalent)
                {
                    return null;
                }

                stream.Seek(0, SeekOrigin.Begin);
                var raw = DefaultBitmapDecoder.CreateWithoutColorConversion(stream, PictureInfo?.BitmapInfo, size, token);
                token.ThrowIfCancellationRequested();

                var displayFormat = raw.Format == PixelFormats.Bgr32 || raw.Format == PixelFormats.Rgb24 || raw.Format == PixelFormats.Rgb48 ? PixelFormats.Bgr32 : PixelFormats.Bgra32;
                BitmapSource display = new ColorConvertedBitmap(raw, colorContext, new ColorContext(displayFormat), displayFormat);
                display.Freeze();
                if (Config.Current.ImageEffect.IsEnabled)
                {
                    var cached = new CachedBitmap(display, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    cached.Freeze();
                    display = cached;
                }

                HdrSourceColorProfile.Register(display, raw, profile);
                rawBitmap = raw;
                Trace.WriteLine($"HDR: Wide gamut source Entry={ArchiveEntry.EntryLastName}, raw={raw.Format} {raw.PixelWidth}x{raw.PixelHeight}, display={displayFormat}, {profile}, reason={reason}");
                return display;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: Wide gamut decode failed. Entry={ArchiveEntry.EntryLastName}, Error={ex.GetType().Name}: {ex.Message}");
                return null;
            }
            finally
            {
                stream.Seek(0, SeekOrigin.Begin);
            }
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
