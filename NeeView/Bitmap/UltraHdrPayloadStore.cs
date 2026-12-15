using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace NeeView
{
    /// <summary>
    /// Ultra HDR の画像の、GPU で合成するためのデータ（ゲインマップとメタデータ）の置き場所。
    /// デコードしたときに登録し、HDR 表示でテクスチャを作るときに取り出す。
    /// 画像のオブジェクトと、ファイル名と大きさから作るキーの 2 通りで引ける。
    /// 画像のオブジェクトが作り直されても（拡大縮小のやり直しなど）、キーで同じデータが見つかる。
    /// </summary>
    internal static class UltraHdrPayloadStore
    {
        // キーで引けるデータの数の上限。古いものから捨てる。
        private const int KeyCacheLimit = 512;

        private static readonly object _lock = new();
        private static readonly ConditionalWeakTable<BitmapSource, UltraHdrImageProcessor.UltraHdrGpuPayload> _byBitmap = new();
        private static readonly ConcurrentDictionary<string, UltraHdrImageProcessor.UltraHdrGpuPayload> _byKey = new(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _keyOrder = new();

        /// <summary>
        /// ファイル名と大きさからキーを作る。どちらかが無ければ空の文字列になる。
        /// </summary>
        public static string CreateKey(string? entryFullName, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(entryFullName) || width <= 0 || height <= 0)
            {
                return string.Empty;
            }

            return string.Concat(entryFullName, "|", width, "x", height);
        }

        public static void Register(BitmapSource bitmap, UltraHdrImageProcessor.UltraHdrGpuPayload payload, string? key)
        {
            if (bitmap is null || payload is null)
            {
                return;
            }

            lock (_lock)
            {
                _byBitmap.Remove(bitmap);
                _byBitmap.Add(bitmap, payload);

                if (!string.IsNullOrEmpty(key))
                {
                    _byKey[key] = payload;
                    _keyOrder.Enqueue(key);
                    while (_byKey.Count > KeyCacheLimit && _keyOrder.TryDequeue(out var oldKey))
                    {
                        _byKey.TryRemove(oldKey, out _);
                    }
                }
            }
        }

        /// <summary>
        /// 画像のオブジェクトで探し、無ければキーで探す。
        /// キーで見つかったときは、次から画像のオブジェクトでも見つかるようにする。
        /// </summary>
        public static bool TryGet(BitmapSource bitmap, string? key, out UltraHdrImageProcessor.UltraHdrGpuPayload? payload)
        {
            payload = null;

            if (bitmap is null)
            {
                return false;
            }

            lock (_lock)
            {
                if (_byBitmap.TryGetValue(bitmap, out var resolved))
                {
                    payload = resolved;
                    return true;
                }

                if (!string.IsNullOrEmpty(key) && _byKey.TryGetValue(key, out resolved))
                {
                    _byBitmap.Remove(bitmap);
                    _byBitmap.Add(bitmap, resolved);
                    payload = resolved;
                    return true;
                }
            }

            return false;
        }
    }
}
