using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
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
        /// <summary>
        /// GPUでゲインマップを合成するための値。
        /// </summary>
        /// <remarks>
        /// 先頭の5つのdoubleは旧方式（HdrSwapChainHost）向けで、赤のチャンネルの値になる。
        /// 新方式（HdrViewPresenter）は、チャンネルごとの値（...Rgb）とHDRCapacityMin / Maxを使う。
        /// </remarks>
        internal sealed record UltraHdrGpuPayload(double GainMapMin, double GainMapMax, double Gamma, double OffsetSdr, double OffsetHdr, BitmapSource GainMapBitmap)
        {
            public Vector3 GainMapMinRgb { get; init; } = new((float)GainMapMin);
            public Vector3 GainMapMaxRgb { get; init; } = new((float)GainMapMax);
            public Vector3 GammaRgb { get; init; } = new((float)Gamma);
            public Vector3 OffsetSdrRgb { get; init; } = new((float)OffsetSdr);
            public Vector3 OffsetHdrRgb { get; init; } = new((float)OffsetHdr);

            /// <summary>
            /// ゲインマップをまったく掛けない表示の余裕（log2）。これ以下の表示ではゲインマップを掛けない。
            /// </summary>
            public double HdrCapacityMin { get; init; }

            /// <summary>
            /// ゲインマップを最後まで掛ける表示の余裕（log2）。
            /// </summary>
            public double HdrCapacityMax { get; init; } = GainMapMax;

            /// <summary>
            /// ゲインマップがRGBの3チャンネルを持つときtrue。1チャンネルならGainMapBitmapはGray8になる。
            /// </summary>
            public bool IsMultiChannel => GainMapBitmap.Format != PixelFormats.Gray8;
        }

        /// <summary>
        /// XMPのhdrgmの値。GainMapMin、GainMapMax、HDRCapacityMin、HDRCapacityMaxはlog2の値になる。
        /// </summary>
        private readonly record struct UltraHdrMetadata(Vector3 GainMapMin, Vector3 GainMapMax, Vector3 Gamma, Vector3 OffsetSdr, Vector3 OffsetHdr, double HdrCapacityMin, double HdrCapacityMax, int GainMapLength);

        // OffsetSDRとOffsetHDRを省略したときの値（Ultra HDRの仕様）。
        private const float DefaultGainMapOffset = 1.0f / 64.0f;

        // ゲインマップのJPEGのXMPを探す範囲。XMPはJPEGの先頭近くにある。
        private const int GainMapHeaderScanBytes = 64 * 1024;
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

                if (!TryReadUltraHdr(sourceBytes, out var metadata, out var gainMapBytes))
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
                    return CreatePayload(cached.Metadata, cached.GainMapBitmap);
                }

                var sourceBytes = ReadAllBytes(sourceStream);
                if (sourceBytes.Length == 0)
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: source bytes empty key={imageCacheKey}");
                    return null;
                }

                if (!TryReadUltraHdr(sourceBytes, out var metadata, out var gainMapBytes))
                {
                    Trace.WriteLine($"HDR: UltraHdr GPU payload skipped: metadata or gain-map jpeg not found key={imageCacheKey}");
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

                Trace.WriteLine($"HDR: UltraHdr GPU payload created key={imageCacheKey}, gainMap={gainMap.PixelWidth}x{gainMap.PixelHeight} {gainMap.Format}, elapsed={watch.ElapsedMilliseconds}ms");
                return CreatePayload(metadata, gainMap);
            }
        }

        private static UltraHdrGpuPayload CreatePayload(UltraHdrMetadata metadata, BitmapSource gainMap)
        {
            return new UltraHdrGpuPayload(
                metadata.GainMapMin.X,
                metadata.GainMapMax.X,
                metadata.Gamma.X,
                metadata.OffsetSdr.X,
                metadata.OffsetHdr.X,
                gainMap)
            {
                GainMapMinRgb = metadata.GainMapMin,
                GainMapMaxRgb = metadata.GainMapMax,
                GammaRgb = metadata.Gamma,
                OffsetSdrRgb = metadata.OffsetSdr,
                OffsetHdrRgb = metadata.OffsetHdr,
                HdrCapacityMin = metadata.HdrCapacityMin,
                HdrCapacityMax = metadata.HdrCapacityMax,
            };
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

        /// <summary>
        /// Ultra HDRのゲインマップのJPEGと、その値を読む。
        /// </summary>
        /// <remarks>
        /// 値は、ゲインマップのJPEGが自分で持っているXMPから読む。ファイル全体から探すと、ほかの画像のXMPを拾うおそれがある。
        /// ゲインマップのJPEGにhdrgmの値が無いときだけ、ファイル全体から探す。
        /// </remarks>
        private static bool TryReadUltraHdr(byte[] sourceBytes, out UltraHdrMetadata metadata, out byte[] gainMapBytes)
        {
            metadata = default;
            gainMapBytes = Array.Empty<byte>();

            var text = Encoding.UTF8.GetString(sourceBytes);
            if (text.IndexOf("hdr-gain-map", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            var directoryLength = TryReadGainMapLength(text, out var len) ? len : 0;
            if (!TryExtractGainMapJpeg(sourceBytes, directoryLength, out gainMapBytes, out var foundBy))
            {
                Trace.WriteLine($"HDR: UltraHdr gain-map jpeg not found (treated as SDR). directoryLength={directoryLength}");
                return false;
            }

            var gainMapText = Encoding.UTF8.GetString(gainMapBytes, 0, Math.Min(gainMapBytes.Length, GainMapHeaderScanBytes));
            var hasOwnMetadata = gainMapText.Contains("hdrgm:GainMapMax", StringComparison.OrdinalIgnoreCase);
            Trace.WriteLine($"HDR: UltraHdr gain-map jpeg foundBy={foundBy} bytes={gainMapBytes.Length} directoryLength={directoryLength} metadata={(hasOwnMetadata ? "gain-map" : "file")}");
            metadata = ParseUltraHdrMetadata(hasOwnMetadata ? gainMapText : text, directoryLength);
            return true;
        }

        private static UltraHdrMetadata ParseUltraHdrMetadata(string text, int gainMapLength)
        {
            var gainMapMaxFound = TryReadChannelValues(text, "hdrgm:GainMapMax", out var gainMapMax);
            if (!gainMapMaxFound)
            {
                // Some gain-map files omit optional hdrgm tuning values.
                // Keep HDR path alive with conservative defaults rather than falling back to SDR.
                gainMapMax = new Vector3(1.0f);
            }

            var gainMapMin = TryReadChannelValues(text, "hdrgm:GainMapMin", out var min) ? min : Vector3.Zero;
            var gamma = TryReadChannelValues(text, "hdrgm:Gamma", out var g) ? Vector3.Max(g, new Vector3(0.0001f)) : Vector3.One;
            var offsetSdr = TryReadChannelValues(text, "hdrgm:OffsetSDR", out var os) ? os : new Vector3(DefaultGainMapOffset);
            var offsetHdr = TryReadChannelValues(text, "hdrgm:OffsetHDR", out var oh) ? oh : new Vector3(DefaultGainMapOffset);
            var maxBoost = MathF.Max(gainMapMax.X, MathF.Max(gainMapMax.Y, gainMapMax.Z));
            var capacityMin = TryReadChannelValues(text, "hdrgm:HDRCapacityMin", out var cmin) ? cmin.X : 0.0;
            var capacityMax = TryReadChannelValues(text, "hdrgm:HDRCapacityMax", out var cmax) ? cmax.X : maxBoost;
            if (Regex.IsMatch(text, "hdrgm:BaseRenditionIsHDR\\s*=\\s*\"True\"", RegexOptions.IgnoreCase))
            {
                // ベース画像がHDRの側になっている形式。いまはSDRの側として扱うので、明るさがずれる。
                Trace.WriteLine("HDR: UltraHdr BaseRenditionIsHDR=True is not supported. The base image is treated as SDR.");
            }

            Trace.WriteLine($"HDR: UltraHdr metadata min={Format(gainMapMin)} max={Format(gainMapMax)} gamma={Format(gamma)} offsetSdr={Format(offsetSdr)} offsetHdr={Format(offsetHdr)} capacity={capacityMin:0.####}..{capacityMax:0.####} len={gainMapLength}" + (gainMapMaxFound ? "" : " (GainMapMax not found, default applied)"));

            return new UltraHdrMetadata(gainMapMin, gainMapMax, gamma, offsetSdr, offsetHdr, capacityMin, capacityMax, gainMapLength);

            static string Format(Vector3 v) => FormattableString.Invariant($"[{v.X:0.####},{v.Y:0.####},{v.Z:0.####}]");
        }

        /// <summary>
        /// hdrgmの値を読む。次の3つの書き方に対応する。
        /// 属性（hdrgm:GainMapMax="2.3"）、要素（&lt;hdrgm:GainMapMax&gt;2.3&lt;/hdrgm:GainMapMax&gt;）、
        /// チャンネルごとの並び（&lt;hdrgm:GainMapMax&gt;&lt;rdf:Seq&gt;&lt;rdf:li&gt;...）。
        /// 値が1つなら、3チャンネルとも同じ値にする。
        /// </summary>
        private static bool TryReadChannelValues(string text, string name, out Vector3 values)
        {
            values = default;
            var escaped = Regex.Escape(name);

            var attribute = Regex.Match(text, escaped + "\\s*=\\s*\"(?<value>[^\"]*)\"", RegexOptions.IgnoreCase);
            if (attribute.Success)
            {
                return TryCreateChannelValues(new[] { attribute.Groups["value"].Value }, out values);
            }

            var element = Regex.Match(text, "<" + escaped + "\\s*>(?<body>.*?)</" + escaped + "\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!element.Success)
            {
                return false;
            }

            var body = element.Groups["body"].Value;
            var items = Regex.Matches(body, "<rdf:li[^>]*>(?<value>[^<]*)</rdf:li\\s*>", RegexOptions.IgnoreCase);
            if (items.Count == 0)
            {
                return TryCreateChannelValues(new[] { body }, out values);
            }

            var texts = new string[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                texts[i] = items[i].Groups["value"].Value;
            }

            return TryCreateChannelValues(texts, out values);
        }

        private static bool TryCreateChannelValues(string[] texts, out Vector3 values)
        {
            values = default;
            if (texts.Length != 1 && texts.Length != 3)
            {
                return false;
            }

            var parsed = new float[texts.Length];
            for (int i = 0; i < texts.Length; i++)
            {
                if (!float.TryParse(texts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i]))
                {
                    return false;
                }
            }

            values = texts.Length == 1 ? new Vector3(parsed[0]) : new Vector3(parsed[0], parsed[1], parsed[2]);
            return true;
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

        /// <summary>
        /// ファイルの中のゲインマップのJPEGを取り出す。
        /// </summary>
        /// <remarks>
        /// 次の順で探す。
        /// 1. 2つ目以降のJPEGのうち、自分のXMPにhdrgm:GainMapMaxを持つもの。主画像のXMPはhdrgm:Versionしか持たない。
        /// 2. XMPの目次（Container:Item）のGainMapの長さと同じ長さのJPEG。
        ///    Camera Rawの書き出しのように、元のファイルの目次を引き継いで長さが合わないことがあるので、2番目にする。
        /// どちらにも当たらなければ、ゲインマップは無いものとする。
        /// Camera RawでSDRとして書き出した画像には、元のファイルのhdrgm:Versionと目次だけが残り、ゲインマップが無いことがある。
        /// そこで最後のJPEG（縮小版のプレビューなど）をゲインマップとして使うと、SDRの画像の明るいところが持ち上がってしまう。
        /// </remarks>
        private static bool TryExtractGainMapJpeg(byte[] sourceBytes, int gainMapLength, out byte[] gainMapBytes, out string foundBy)
        {
            gainMapBytes = Array.Empty<byte>();
            foundBy = "none";

            var segments = FindJpegSegments(sourceBytes);
            if (segments.Count < 2)
            {
                return false;
            }

            (int Start, int Length) gainMapSegment = default;
            var isFound = false;

            var marker = Encoding.ASCII.GetBytes("hdrgm:GainMapMax");
            for (int i = 1; i < segments.Count && !isFound; i++)
            {
                var segment = segments[i];
                var header = sourceBytes.AsSpan(segment.Start, Math.Min(segment.Length, GainMapHeaderScanBytes));
                if (header.IndexOf(marker) >= 0)
                {
                    gainMapSegment = segment;
                    isFound = true;
                    foundBy = "xmp";
                }
            }

            if (!isFound && gainMapLength > 0)
            {
                for (int i = 1; i < segments.Count; i++)
                {
                    if (segments[i].Length == gainMapLength)
                    {
                        gainMapSegment = segments[i];
                        isFound = true;
                        foundBy = "directory-length";
                        break;
                    }
                }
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
                // ゲインマップは元の大きさのまま持つ。Pixelの写真のように元の画像の4分の1の大きさのことがある。
                // GPUでは画像の中の位置で読むので、読むときになめらかに引き伸ばされる。CPUの合成（CreateScRgbBitmap）は大きさが違えば自分で広げる。
                using var ms = new MemoryStream(gainMapBytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();

                // 縦横比が元の画像と違うときは、向き（EXIFの回転）がそろっていない可能性がある。
                var sourceAspect = (double)width / Math.Max(height, 1);
                var gainAspect = (double)bitmap.PixelWidth / Math.Max(bitmap.PixelHeight, 1);
                if (Math.Abs(sourceAspect - gainAspect) > 0.05 * sourceAspect)
                {
                    Trace.WriteLine($"HDR: UltraHdr gain-map aspect differs from the image. image={width}x{height}, gainMap={bitmap.PixelWidth}x{bitmap.PixelHeight}");
                }

                // 1チャンネルのゲインマップはGray8、RGBのゲインマップはBgr32のまま持つ。
                // RGBをGray8にすると、チャンネルごとのゲインの違いが失われる。
                var format = bitmap.Format == PixelFormats.Gray8 ? PixelFormats.Gray8 : PixelFormats.Bgr32;
                if (bitmap.Format == format)
                {
                    return bitmap;
                }

                var converted = new FormatConvertedBitmap(bitmap, format, null, 0);
                converted.Freeze();
                return converted;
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

            // 旧方式のCPUの合成。チャンネルごとの値には対応せず、赤のチャンネルの値で3チャンネルとも合成する。
            var gainMin = metadata.GainMapMin.X;
            var gainMax = metadata.GainMapMax.X;
            var gainRange = gainMax - gainMin;
            var gamma = MathF.Max(metadata.Gamma.X, 0.0001f);
            var offsetSdr = metadata.OffsetSdr.X;
            var offsetHdr = metadata.OffsetHdr.X;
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
                // ゲインマップの値はGammaで符号化されているので、1 / Gamma乗で戻す（Ultra HDRの仕様）。
                var weight = gamma == 1.0f ? gainValue : MathF.Pow(gainValue, 1.0f / gamma);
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
