using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NeeView
{
    /// <summary>
    /// Ultra HDR (JPEG gain map) を scRGB 浮動小数点画像へ合成する。
    /// </summary>
    internal static class UltraHdrImageProcessor
    {
        internal sealed record UltraHdrGpuPayload(double GainMapMin, double GainMapMax, double Gamma, double OffsetSdr, double OffsetHdr, BitmapSource GainMapBitmap);

        private readonly record struct UltraHdrMetadata(double GainMapMin, double GainMapMax, double Gamma, double OffsetSdr, double OffsetHdr, int GainMapLength);
        private sealed record CachedUltraHdr(UltraHdrMetadata Metadata, BitmapSource GainMapBitmap, long SizeBytes);

        private static readonly ConcurrentDictionary<string, CachedUltraHdr> _cache = new(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _cacheOrder = new();
        private static readonly ConcurrentDictionary<string, BitmapSource> _finalBitmapCache = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, long> _finalBitmapCacheSize = new(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _finalBitmapCacheOrder = new();
        private static readonly float[] _srgbToLinearLut = BuildSrgbToLinearLut();
        private static readonly ConcurrentDictionary<string, float[]> _gainPowLutCache = new(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _gainPowLutCacheOrder = new();
        private static readonly object[] _processLocks = CreateProcessLocks();
        private static readonly object _cacheTrimLock = new();
        private static long _cacheTotalBytes;
        private static long _finalBitmapCacheTotalBytes;
        private const int CacheLimit = 256;
        private const int FinalBitmapCacheLimit = 96;
        private const int GainPowLutCacheLimit = 128;
        private const long CacheBytesLimit = 768L * 1024L * 1024L;
        private const long FinalBitmapCacheBytesLimit = 1536L * 1024L * 1024L;
        private const double MemoryPressureThreshold = 0.88;

        internal static BitmapSource? TryCreateHdrBitmap(Stream sourceStream, BitmapSource sourceBitmap, HdrDisplayEnvironment.HdrDisplayProfile displayProfile, string? cacheKey = null, bool preferHighlightPreservation = false)
        {
            if (sourceStream is null || sourceBitmap is null)
            {
                return null;
            }

            if (!sourceStream.CanSeek)
            {
                return null;
            }

            if (sourceBitmap.PixelWidth <= 0 || sourceBitmap.PixelHeight <= 0)
            {
                return null;
            }

            var imageCacheKey = CreateCacheKey(cacheKey, sourceBitmap.PixelWidth, sourceBitmap.PixelHeight);
            var finalCacheKey = CreateFinalBitmapCacheKey(imageCacheKey, displayProfile, preferHighlightPreservation);
            if (!string.IsNullOrEmpty(finalCacheKey) && TryGetFinalBitmapCache(finalCacheKey, out var cachedBitmap))
            {
                Trace.WriteLine($"HDR: UltraHdr final cache hit key={finalCacheKey}");
                return cachedBitmap;
            }

            lock (GetProcessLock(finalCacheKey))
            {
                if (!string.IsNullOrEmpty(finalCacheKey) && TryGetFinalBitmapCache(finalCacheKey, out cachedBitmap))
                {
                    Trace.WriteLine($"HDR: UltraHdr final cache hit(after-lock) key={finalCacheKey}");
                    return cachedBitmap;
                }

                if (!string.IsNullOrEmpty(imageCacheKey) && _cache.TryGetValue(imageCacheKey, out var cached))
                {
                    Trace.WriteLine($"HDR: UltraHdr cache hit key={imageCacheKey}");
                    var cachedResult = CreateScRgbBitmap(sourceBitmap, cached.GainMapBitmap, cached.Metadata, displayProfile, preferHighlightPreservation);
                    SetFinalBitmapCache(finalCacheKey, cachedResult);
                    return cachedResult;
                }

                var sourceBytes = ReadAllBytes(sourceStream);
                if (sourceBytes.Length == 0)
                {
                    return null;
                }

                if (!TryParseUltraHdrMetadata(sourceBytes, out var metadata))
                {
                    return null;
                }

                if (!TryExtractGainMapJpeg(sourceBytes, metadata.GainMapLength, out var gainMapBytes))
                {
                    return null;
                }

                var gainMap = DecodeGainMap(gainMapBytes, sourceBitmap.PixelWidth, sourceBitmap.PixelHeight);
                if (gainMap is null)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(imageCacheKey))
                {
                    SetGainMapCache(imageCacheKey, metadata, gainMap);
                }

                var result = CreateScRgbBitmap(sourceBitmap, gainMap, metadata, displayProfile, preferHighlightPreservation);
                SetFinalBitmapCache(finalCacheKey, result);
                return result;
            }
        }

        internal static UltraHdrGpuPayload? TryCreateGpuPayload(Stream sourceStream, BitmapSource sourceBitmap, string? cacheKey = null)
        {
            if (sourceStream is null || sourceBitmap is null)
            {
                Trace.WriteLine("HDR: UltraHdr GPU payload skipped: source stream or bitmap is null.");
                return null;
            }

            if (!sourceStream.CanSeek)
            {
                Trace.WriteLine("HDR: UltraHdr GPU payload skipped: source stream is not seekable.");
                return null;
            }

            if (sourceBitmap.PixelWidth <= 0 || sourceBitmap.PixelHeight <= 0)
            {
                return null;
            }

            var watch = Stopwatch.StartNew();
            var imageCacheKey = CreateCacheKey(cacheKey, sourceBitmap.PixelWidth, sourceBitmap.PixelHeight);

            lock (GetProcessLock(imageCacheKey))
            {
                if (!string.IsNullOrEmpty(imageCacheKey) && _cache.TryGetValue(imageCacheKey, out var cached))
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload cache hit key={imageCacheKey}, elapsed={watch.ElapsedMilliseconds}ms");
                    return new UltraHdrGpuPayload(
                        cached.Metadata.GainMapMin,
                        cached.Metadata.GainMapMax,
                        cached.Metadata.Gamma,
                        cached.Metadata.OffsetSdr,
                        cached.Metadata.OffsetHdr,
                        cached.GainMapBitmap);
                }

                var sourceBytes = ReadAllBytes(sourceStream);
                if (sourceBytes.Length == 0)
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: source bytes empty key={imageCacheKey}");
                    return null;
                }

                if (!TryParseUltraHdrMetadata(sourceBytes, out var metadata))
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: metadata not found key={imageCacheKey}");
                    return null;
                }

                if (!TryExtractGainMapJpeg(sourceBytes, metadata.GainMapLength, out var gainMapBytes))
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: gain-map jpeg not found key={imageCacheKey}");
                    return null;
                }

                var gainMap = DecodeGainMap(gainMapBytes, sourceBitmap.PixelWidth, sourceBitmap.PixelHeight);
                if (gainMap is null)
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: gain-map decode failed key={imageCacheKey}");
                    return null;
                }

                if (!string.IsNullOrEmpty(imageCacheKey))
                {
                    SetGainMapCache(imageCacheKey, metadata, gainMap);
                }

                Trace.WriteLine($"HDR: UltraHdr GPU payload created key={imageCacheKey}, elapsed={watch.ElapsedMilliseconds}ms");
                return new UltraHdrGpuPayload(
                    metadata.GainMapMin,
                    metadata.GainMapMax,
                    metadata.Gamma,
                    metadata.OffsetSdr,
                    metadata.OffsetHdr,
                    gainMap);
            }
        }

        internal static void ClearCaches()
        {
            lock (_cacheTrimLock)
            {
                _cache.Clear();
                _finalBitmapCache.Clear();
                _finalBitmapCacheSize.Clear();
                _gainPowLutCache.Clear();
                _cacheTotalBytes = 0;
                _finalBitmapCacheTotalBytes = 0;

                while (_cacheOrder.TryDequeue(out _)) { }
                while (_finalBitmapCacheOrder.TryDequeue(out _)) { }
                while (_gainPowLutCacheOrder.TryDequeue(out _)) { }
            }

            Trace.WriteLine("HDR: UltraHdr caches cleared.");
        }

        private static object[] CreateProcessLocks()
        {
            var locks = new object[64];
            for (int i = 0; i < locks.Length; i++)
            {
                locks[i] = new object();
            }

            return locks;
        }

        private static object GetProcessLock(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return _processLocks[0];
            }

            var index = (key.GetHashCode() & 0x7FFFFFFF) % _processLocks.Length;
            return _processLocks[index];
        }

        private static string CreateCacheKey(string? cacheKey, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(cacheKey))
            {
                return string.Empty;
            }

            return cacheKey + "|" + width + "x" + height;
        }

        private static void TrimCache()
        {
            while ((_cache.Count > CacheLimit || _cacheTotalBytes > CacheBytesLimit) && _cacheOrder.TryDequeue(out var key))
            {
                if (_cache.TryRemove(key, out var removed))
                {
                    _cacheTotalBytes -= removed.SizeBytes;
                }
            }
        }

        private static void SetGainMapCache(string key, UltraHdrMetadata metadata, BitmapSource gainMap)
        {
            var bytes = EstimateBitmapBytes(gainMap);

            lock (_cacheTrimLock)
            {
                if (_cache.TryGetValue(key, out var old))
                {
                    _cacheTotalBytes -= old.SizeBytes;
                }

                _cache[key] = new CachedUltraHdr(metadata, gainMap, bytes);
                _cacheTotalBytes += bytes;
                _cacheOrder.Enqueue(key);
                TrimCache();
                TrimForMemoryPressure();
            }

            Trace.WriteLine($"HDR: UltraHdr cache store key={key}, entries={_cache.Count}, bytes={ToMiB(_cacheTotalBytes):0.0}MiB");
        }

        private static string CreateFinalBitmapCacheKey(string imageCacheKey, HdrDisplayEnvironment.HdrDisplayProfile profile, bool preferHighlightPreservation)
        {
            if (string.IsNullOrEmpty(imageCacheKey))
            {
                return string.Empty;
            }

            return imageCacheKey + $"|bpc={profile.BitsPerColorChannel}|peak={profile.PeakBrightnessNits:0.0}|paper={profile.PaperWhiteNits:0.0}|preserveHighlights={preferHighlightPreservation}";
        }

        private static bool TryGetFinalBitmapCache(string key, out BitmapSource bitmap)
        {
            bitmap = null!;

            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            if (!_finalBitmapCache.TryGetValue(key, out var resolved))
            {
                return false;
            }

            bitmap = resolved;

            return true;
        }

        private static void SetFinalBitmapCache(string key, BitmapSource bitmap)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            var bytes = EstimateBitmapBytes(bitmap);

            lock (_cacheTrimLock)
            {
                if (_finalBitmapCacheSize.TryGetValue(key, out var oldBytes))
                {
                    _finalBitmapCacheTotalBytes -= oldBytes;
                }

                _finalBitmapCache[key] = bitmap;
                _finalBitmapCacheSize[key] = bytes;
                _finalBitmapCacheTotalBytes += bytes;
                _finalBitmapCacheOrder.Enqueue(key);
                TrimFinalBitmapCache();
                TrimForMemoryPressure();
            }

            Trace.WriteLine($"HDR: UltraHdr final cache store key={key}, entries={_finalBitmapCache.Count}, bytes={ToMiB(_finalBitmapCacheTotalBytes):0.0}MiB");
        }

        private static void TrimFinalBitmapCache()
        {
            while ((_finalBitmapCache.Count > FinalBitmapCacheLimit || _finalBitmapCacheTotalBytes > FinalBitmapCacheBytesLimit) && _finalBitmapCacheOrder.TryDequeue(out var key))
            {
                if (_finalBitmapCache.TryRemove(key, out _))
                {
                    if (_finalBitmapCacheSize.TryRemove(key, out var bytes))
                    {
                        _finalBitmapCacheTotalBytes -= bytes;
                    }
                }
            }
        }

        private static void TrimForMemoryPressure()
        {
            var info = GC.GetGCMemoryInfo();
            if (info.HighMemoryLoadThresholdBytes <= 0)
            {
                return;
            }

            var loadRatio = (double)info.MemoryLoadBytes / info.HighMemoryLoadThresholdBytes;
            if (loadRatio < MemoryPressureThreshold)
            {
                return;
            }

            var targetCacheBytes = CacheBytesLimit / 2;
            var targetFinalBytes = FinalBitmapCacheBytesLimit / 2;
            var targetCacheCount = CacheLimit / 2;
            var targetFinalCount = FinalBitmapCacheLimit / 2;

            while ((_cacheTotalBytes > targetCacheBytes || _cache.Count > targetCacheCount) && _cacheOrder.TryDequeue(out var key))
            {
                if (_cache.TryRemove(key, out var removed))
                {
                    _cacheTotalBytes -= removed.SizeBytes;
                }
            }

            while ((_finalBitmapCacheTotalBytes > targetFinalBytes || _finalBitmapCache.Count > targetFinalCount) && _finalBitmapCacheOrder.TryDequeue(out var key))
            {
                if (_finalBitmapCache.TryRemove(key, out _))
                {
                    if (_finalBitmapCacheSize.TryRemove(key, out var bytes))
                    {
                        _finalBitmapCacheTotalBytes -= bytes;
                    }
                }
            }

            Trace.WriteLine($"HDR: memory-pressure trim applied. load={loadRatio:0.00}, cache={ToMiB(_cacheTotalBytes):0.0}MiB, final={ToMiB(_finalBitmapCacheTotalBytes):0.0}MiB");
        }

        private static long EstimateBitmapBytes(BitmapSource bitmap)
        {
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return 0L;
            }

            return (long)bitmap.PixelWidth * bitmap.PixelHeight * bitmap.Format.BitsPerPixel / 8;
        }

        private static double ToMiB(long bytes)
        {
            return bytes / 1024.0 / 1024.0;
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            var originalPosition = stream.Position;
            try
            {
                stream.Seek(0, SeekOrigin.Begin);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
            finally
            {
                stream.Seek(originalPosition, SeekOrigin.Begin);
            }
        }

        private static bool TryParseUltraHdrMetadata(byte[] sourceBytes, out UltraHdrMetadata metadata)
        {
            metadata = default;

            var text = Encoding.UTF8.GetString(sourceBytes);
            if (text.IndexOf("hdr-gain-map", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            var gainMapMaxFound = TryReadDoubleAttribute(text, "hdrgm:GainMapMax", out var gainMapMax);
            if (!gainMapMaxFound)
            {
                // Some gain-map files omit optional hdrgm tuning values.
                // Keep HDR path alive with conservative defaults rather than falling back to SDR.
                gainMapMax = 1.0;
            }

            var gainMapMin = TryReadDoubleAttribute(text, "hdrgm:GainMapMin", out var min) ? min : 0.0;
            var gamma = TryReadDoubleAttribute(text, "hdrgm:Gamma", out var g) ? g : 1.0;
            var offsetSdr = TryReadDoubleAttribute(text, "hdrgm:OffsetSDR", out var os) ? os : 0.0;
            var offsetHdr = TryReadDoubleAttribute(text, "hdrgm:OffsetHDR", out var oh) ? oh : 0.0;
            var gainMapLength = TryReadGainMapLength(text, out var len) ? len : 0;

            if (!gainMapMaxFound)
            {
                Trace.WriteLine($"HDR: UltraHdr metadata fallback defaults applied. len={gainMapLength}, min={gainMapMin}, max={gainMapMax}, gamma={gamma}");
            }

            metadata = new UltraHdrMetadata(gainMapMin, gainMapMax, gamma, offsetSdr, offsetHdr, gainMapLength);
            return true;
        }

        private static bool TryReadDoubleAttribute(string text, string attributeName, out double value)
        {
            var pattern = attributeName + "\\s*=\\s*\"(?<value>[-+0-9.Ee]+)\"";
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                value = default;
                return false;
            }

            return double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryReadGainMapLength(string text, out int gainMapLength)
        {
            gainMapLength = default;

            var itemPattern = "<Container:Item(?=[^>]*Item:Semantic=\"GainMap\")(?=[^>]*Item:Mime=\"image/jpeg\")[^>]*>";
            var itemMatch = Regex.Match(text, itemPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!itemMatch.Success)
            {
                return false;
            }

            var lenMatch = Regex.Match(itemMatch.Value, "Item:Length\\s*=\\s*\"(?<len>\\d+)\"", RegexOptions.IgnoreCase);
            if (!lenMatch.Success)
            {
                return false;
            }

            return int.TryParse(lenMatch.Groups["len"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out gainMapLength);
        }

        private static bool TryExtractGainMapJpeg(byte[] sourceBytes, int gainMapLength, out byte[] gainMapBytes)
        {
            gainMapBytes = Array.Empty<byte>();

            var segments = FindJpegSegments(sourceBytes);
            if (segments.Count < 2)
            {
                return false;
            }

            (int Start, int Length) gainMapSegment = default;
            var isFound = false;

            if (gainMapLength > 0)
            {
                foreach (var segment in segments)
                {
                    if (segment.Length == gainMapLength)
                    {
                        gainMapSegment = segment;
                        isFound = true;
                        break;
                    }
                }
            }

            if (!isFound)
            {
                gainMapSegment = segments[^1];
                isFound = true;
            }

            if (!isFound || gainMapSegment.Length <= 4)
            {
                return false;
            }

            gainMapBytes = new byte[gainMapSegment.Length];
            Buffer.BlockCopy(sourceBytes, gainMapSegment.Start, gainMapBytes, 0, gainMapSegment.Length);
            return true;
        }

        private static List<(int Start, int Length)> FindJpegSegments(byte[] sourceBytes)
        {
            var segments = new List<(int Start, int Length)>();

            for (int i = 0; i < sourceBytes.Length - 1; i++)
            {
                if (sourceBytes[i] == 0xFF && sourceBytes[i + 1] == 0xD8)
                {
                    var start = i;
                    for (int j = i + 2; j < sourceBytes.Length - 1; j++)
                    {
                        if (sourceBytes[j] == 0xFF && sourceBytes[j + 1] == 0xD9)
                        {
                            var endExclusive = j + 2;
                            segments.Add((start, endExclusive - start));
                            i = j + 1;
                            break;
                        }
                    }
                }
            }

            return segments;
        }

        private static BitmapSource? DecodeGainMap(byte[] gainMapBytes, int width, int height)
        {
            try
            {
                using var ms = new MemoryStream(gainMapBytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.DecodePixelWidth = width;
                bitmap.DecodePixelHeight = height;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();

                var gray = new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, null, 0);
                gray.Freeze();
                return gray;
            }
            catch
            {
                return null;
            }
        }

        private static BitmapSource CreateScRgbBitmap(BitmapSource sourceBitmap, BitmapSource gainMapBitmap, UltraHdrMetadata metadata, HdrDisplayEnvironment.HdrDisplayProfile displayProfile, bool preferHighlightPreservation)
        {
            var width = sourceBitmap.PixelWidth;
            var height = sourceBitmap.PixelHeight;

            var source = sourceBitmap.Format == PixelFormats.Bgr32
                ? sourceBitmap
                : new FormatConvertedBitmap(sourceBitmap, PixelFormats.Bgr32, null, 0);

            var gain = gainMapBitmap;
            if (gainMapBitmap.PixelWidth != width || gainMapBitmap.PixelHeight != height)
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawImage(gainMapBitmap, new Rect(0, 0, width, height));
                }

                var resized = new RenderTargetBitmap(width, height, 96.0, 96.0, PixelFormats.Pbgra32);
                resized.Render(visual);
                resized.Freeze();
                gain = resized;
            }

            if (gain.Format != PixelFormats.Gray8)
            {
                gain = new FormatConvertedBitmap(gain, PixelFormats.Gray8, null, 0);
            }

            source.Freeze();
            gain.Freeze();

            var sourceStride = (width * source.Format.BitsPerPixel + 7) / 8;
            var sourcePixels = new byte[sourceStride * height];
            source.CopyPixels(sourcePixels, sourceStride, 0);

            var gainStride = (width * gain.Format.BitsPerPixel + 7) / 8;
            var gainPixels = new byte[gainStride * height];
            gain.CopyPixels(gainPixels, gainStride, 0);

            var dstFloats = new float[width * height * 4];

            var gainMin = (float)metadata.GainMapMin;
            var gainMax = (float)metadata.GainMapMax;
            var gainRange = gainMax - gainMin;
            var gamma = (float)Math.Max(metadata.Gamma, 0.0001);
            var offsetSdr = (float)metadata.OffsetSdr;
            var offsetHdr = (float)metadata.OffsetHdr;
            var gainPowLut = GetOrCreateGainPowLut(gainMin, gainRange, gamma);

            var maxScRgb = MathF.Max(displayProfile.MaxScRgb, 1.0f);
            var kneeStart = maxScRgb * 0.70f;

            Parallel.For(0, height, y =>
            {
                var sourceRow = y * sourceStride;
                var gainRow = y * gainStride;

                for (int x = 0; x < width; x++)
                {
                    var sourceIndex = sourceRow + x * 4;
                    var gainIndex = gainRow + x;
                    var dstIndex = (y * width + x) * 4;

                    var scale = gainPowLut[gainPixels[gainIndex]];

                    var b = _srgbToLinearLut[sourcePixels[sourceIndex]];
                    var gValue = _srgbToLinearLut[sourcePixels[sourceIndex + 1]];
                    var r = _srgbToLinearLut[sourcePixels[sourceIndex + 2]];

                    dstFloats[dstIndex] = ApplyDisplayToneMap((r + offsetSdr) * scale - offsetHdr, maxScRgb, kneeStart, preferHighlightPreservation);
                    dstFloats[dstIndex + 1] = ApplyDisplayToneMap((gValue + offsetSdr) * scale - offsetHdr, maxScRgb, kneeStart, preferHighlightPreservation);
                    dstFloats[dstIndex + 2] = ApplyDisplayToneMap((b + offsetSdr) * scale - offsetHdr, maxScRgb, kneeStart, preferHighlightPreservation);
                    dstFloats[dstIndex + 3] = 1.0f;
                }
            });

            var result = BitmapSource.Create(width, height, sourceBitmap.DpiX, sourceBitmap.DpiY, PixelFormats.Rgba128Float, null, dstFloats, width * sizeof(float) * 4);
            result.Freeze();
            return result;
        }

        private static float SrgbToLinear(float value)
        {
            if (value <= 0.04045f)
            {
                return value / 12.92f;
            }

            return MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
        }

        private static float[] BuildSrgbToLinearLut()
        {
            var lut = new float[256];
            for (int i = 0; i < lut.Length; i++)
            {
                lut[i] = SrgbToLinear(i / 255.0f);
            }

            return lut;
        }

        private static float[] BuildGainPowLut(float gainMin, float gainRange, float gamma)
        {
            var lut = new float[256];
            for (int i = 0; i < lut.Length; i++)
            {
                var gainValue = i / 255.0f;
                var weight = gamma == 1.0f ? gainValue : MathF.Pow(gainValue, gamma);
                var gainLog2 = gainMin + gainRange * weight;
                lut[i] = MathF.Pow(2.0f, gainLog2);
            }

            return lut;
        }

        private static float[] GetOrCreateGainPowLut(float gainMin, float gainRange, float gamma)
        {
            var key = $"{gainMin:0.######}|{gainRange:0.######}|{gamma:0.######}";
            if (_gainPowLutCache.TryGetValue(key, out var lut))
            {
                return lut;
            }

            lut = BuildGainPowLut(gainMin, gainRange, gamma);
            _gainPowLutCache[key] = lut;
            _gainPowLutCacheOrder.Enqueue(key);
            TrimGainPowLutCache();
            return lut;
        }

        private static void TrimGainPowLutCache()
        {
            while (_gainPowLutCache.Count > GainPowLutCacheLimit && _gainPowLutCacheOrder.TryDequeue(out var key))
            {
                _gainPowLutCache.TryRemove(key, out _);
            }
        }

        private static float ApplyDisplayToneMap(float value, float maxScRgb, float kneeStart, bool preferHighlightPreservation)
        {
            if (value < 0.0f)
            {
                return 0.0f;
            }

            if (preferHighlightPreservation)
            {
                // Keep highlights for true HDR presentation paths. 125 ~= 10,000 nits in scRGB (80 nits = 1.0).
                return MathF.Min(value, 125.0f);
            }

            if (value <= kneeStart)
            {
                return value;
            }

            var shoulder = MathF.Max(maxScRgb - kneeStart, 0.01f);
            var excess = value - kneeStart;
            var compressed = kneeStart + shoulder * (excess / (excess + shoulder));

            if (compressed > maxScRgb)
            {
                return maxScRgb;
            }

            return compressed;
        }
    }
}
