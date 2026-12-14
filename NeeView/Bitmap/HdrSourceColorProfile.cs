using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NeeView
{
    /// <summary>
    /// 画像に埋め込まれたICCプロファイルのうち、HDRの子ウィンドウで色を変換するのに使う値。
    /// 赤、緑、青の位置（rXYZ、gXYZ、bXYZ）とトーンカーブ（rTRC、gTRC、bTRC）を持つ、行列の形式のプロファイルに対応する。
    /// </summary>
    /// <remarks>
    /// 色の変換は、相対的な色の合わせ方（元の白をモニターの白に合わせる）で行う。
    /// プロファイルの色の位置はD50の白に合わせた値なので、Bradfordの変換でD65に戻してから出力の色空間に変える。
    /// P3やBT.2020に限った近似は使わず、プロファイルに書いてある値から行列を計算する。
    /// </remarks>
    internal sealed class HdrSourceColorProfile
    {
        /// <summary>
        /// トーンカーブの表の段数。
        /// </summary>
        public const int TrcLutSize = 4096;

        // D50からD65へのBradfordの変換。
        private static readonly double[] BradfordD50ToD65 =
        {
            0.9555766, -0.0230393, 0.0631636,
            -0.0282895, 1.0099416, 0.0210077,
            0.0122982, -0.0204830, 1.3299098,
        };

        // XYZ（D65）からBT.2020の線形RGBへの変換。
        private static readonly double[] XyzD65ToBt2020 =
        {
            1.7166512, -0.3556708, -0.2533663,
            -0.6666844, 1.6164812, 0.0157685,
            0.0176399, -0.0427706, 0.9421031,
        };

        // XYZ（D65）からBT.709（sRGBと同じ原色）の線形RGBへの変換。
        private static readonly double[] XyzD65ToRec709 =
        {
            3.2409699, -1.5373832, -0.4986108,
            -0.9692436, 1.8759675, 0.0415551,
            0.0556301, -0.2039770, 1.0569715,
        };

        // sRGBのICCプロファイルの色の位置（D50に合わせた値）。sRGBと同じかを見分けるのに使う。
        private static readonly double[] SrgbColorantsD50 =
        {
            0.4361, 0.3851, 0.1431,
            0.2225, 0.7169, 0.0606,
            0.0139, 0.0971, 0.7141,
        };

        private static readonly ConditionalWeakTable<BitmapSource, Entry> _registry = new();

        private HdrSourceColorProfile(string description, float[] toBt2020, float[] toRec709, float[] trcLut, bool isSrgbEquivalent)
        {
            Description = description;
            ToBt2020 = toBt2020;
            ToRec709 = toRec709;
            TrcLut = trcLut;
            IsSrgbEquivalent = isSrgbEquivalent;
        }

        /// <summary>
        /// プロファイルの説明（desc）。ログに出す。
        /// </summary>
        public string Description { get; }

        /// <summary>
        /// 元の色空間の線形RGBからBT.2020の線形RGBへの行列（行ごとに3つずつ、9個）。
        /// </summary>
        public float[] ToBt2020 { get; }

        /// <summary>
        /// 元の色空間の線形RGBからBT.709の線形RGBへの行列。scRGBとSDRの出力で使う。BT.709より広い色は負の値や1を超える値になる。
        /// </summary>
        public float[] ToRec709 { get; }

        /// <summary>
        /// トーンカーブの表。TrcLutSize段で、1段にR、G、B、A（未使用）の4つの値が並ぶ。
        /// </summary>
        public float[] TrcLut { get; }

        /// <summary>
        /// 色の位置とトーンカーブがsRGBとほぼ同じときtrue。そのときはWPFの変換と結果が変わらないので、この経路を使わない。
        /// </summary>
        public bool IsSrgbEquivalent { get; }

        private sealed record Entry(BitmapSource Raw, HdrSourceColorProfile Profile);

        /// <summary>
        /// WPFに描く絵（sRGBに変換したもの）に、変換していない画素とプロファイルを結びつける。
        /// 結びつけた値は、WPFに描く絵が使われなくなると一緒に捨てられる。
        /// </summary>
        public static void Register(BitmapSource display, BitmapSource raw, HdrSourceColorProfile profile)
        {
            _registry.AddOrUpdate(display, new Entry(raw, profile));
        }

        /// <summary>
        /// Registerで結びつけた、変換していない画素とプロファイルを取り出す。
        /// </summary>
        public static bool TryGet(BitmapSource display, out BitmapSource raw, out HdrSourceColorProfile profile)
        {
            if (_registry.TryGetValue(display, out var entry))
            {
                raw = entry.Raw;
                profile = entry.Profile;
                return true;
            }

            raw = null!;
            profile = null!;
            return false;
        }

        /// <summary>
        /// 画像のストリームから、埋め込まれたICCプロファイルを読む。
        /// </summary>
        /// <param name="stream">画像のストリーム。読んだあとは元の位置に戻す</param>
        /// <param name="colorContext">WPFの変換に使う、元のプロファイル</param>
        /// <param name="profile">読み取った値</param>
        /// <param name="reason">使えないときの理由（ログ用）</param>
        public static bool TryRead(Stream stream, out ColorContext? colorContext, out HdrSourceColorProfile? profile, out string reason)
        {
            colorContext = null;
            profile = null;
            if (!stream.CanSeek)
            {
                reason = "not-seekable";
                return false;
            }

            var position = stream.Position;
            try
            {
                stream.Seek(0, SeekOrigin.Begin);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                var contexts = frame.ColorContexts;
                if (contexts is null || contexts.Count == 0)
                {
                    reason = "no-profile";
                    return false;
                }

                colorContext = contexts[0];
                byte[] icc;
                using (var profileStream = colorContext.OpenProfileStream())
                using (var ms = new MemoryStream())
                {
                    profileStream.CopyTo(ms);
                    icc = ms.ToArray();
                }

                return TryParse(icc, out profile, out reason);
            }
            catch (Exception ex)
            {
                reason = $"error {ex.GetType().Name}: {ex.Message}";
                return false;
            }
            finally
            {
                stream.Seek(position, SeekOrigin.Begin);
            }
        }

        /// <summary>
        /// ICCプロファイルを読む。行列の形式でないものは読めない（falseを返す）。
        /// </summary>
        public static bool TryParse(byte[] icc, out HdrSourceColorProfile? profile, out string reason)
        {
            profile = null;
            if (icc.Length < 132)
            {
                reason = "too-short";
                return false;
            }

            var colorSpace = Encoding.ASCII.GetString(icc, 16, 4);
            var pcs = Encoding.ASCII.GetString(icc, 20, 4);
            if (colorSpace != "RGB ")
            {
                reason = $"colorspace={colorSpace.Trim()}";
                return false;
            }

            if (pcs != "XYZ ")
            {
                reason = $"pcs={pcs.Trim()}";
                return false;
            }

            var tagCount = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128));
            ReadOnlySpan<byte> rXyz = default, gXyz = default, bXyz = default, rTrc = default, gTrc = default, bTrc = default, desc = default;
            var hasA2B0 = false;
            for (var i = 0; i < tagCount; i++)
            {
                var entryOffset = 132 + i * 12;
                if (entryOffset + 12 > icc.Length)
                {
                    break;
                }

                var signature = Encoding.ASCII.GetString(icc, entryOffset, 4);
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entryOffset + 4));
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entryOffset + 8));
                if (offset < 0 || size < 0 || offset + size > icc.Length)
                {
                    continue;
                }

                var data = icc.AsSpan(offset, size);
                switch (signature)
                {
                    case "rXYZ": rXyz = data; break;
                    case "gXYZ": gXyz = data; break;
                    case "bXYZ": bXyz = data; break;
                    case "rTRC": rTrc = data; break;
                    case "gTRC": gTrc = data; break;
                    case "bTRC": bTrc = data; break;
                    case "desc": desc = data; break;
                    case "A2B0": hasA2B0 = true; break;
                }
            }

            var description = ReadDescription(desc);
            if (rXyz.IsEmpty || gXyz.IsEmpty || bXyz.IsEmpty || rTrc.IsEmpty || gTrc.IsEmpty || bTrc.IsEmpty)
            {
                reason = hasA2B0 ? $"lut-only desc={description}" : $"no-matrix desc={description}";
                return false;
            }

            if (!TryReadXyz(rXyz, out var r) || !TryReadXyz(gXyz, out var g) || !TryReadXyz(bXyz, out var b))
            {
                reason = $"bad-xyz desc={description}";
                return false;
            }

            var lut = new float[TrcLutSize * 4];
            if (!TryFillTrc(rTrc, lut, 0) || !TryFillTrc(gTrc, lut, 1) || !TryFillTrc(bTrc, lut, 2))
            {
                reason = $"bad-trc desc={description}";
                return false;
            }

            // 元の線形RGBからXYZ（D50）への行列。列が赤、緑、青の位置になる。
            var toXyzD50 = new double[]
            {
                r.X, g.X, b.X,
                r.Y, g.Y, b.Y,
                r.Z, g.Z, b.Z,
            };

            var toXyzD65 = Multiply(BradfordD50ToD65, toXyzD50);
            var toBt2020 = NormalizeWhite(Multiply(XyzD65ToBt2020, toXyzD65));
            var toRec709 = NormalizeWhite(Multiply(XyzD65ToRec709, toXyzD65));
            var isSrgb = IsCloseToSrgb(toXyzD50, lut);

            profile = new HdrSourceColorProfile(description, ToFloat(toBt2020), ToFloat(toRec709), lut, isSrgb);
            reason = hasA2B0 ? "ok (A2B0 ignored, matrix used)" : "ok";
            return true;
        }

        public override string ToString()
        {
            var m = ToBt2020;
            return FormattableString.Invariant($"desc={Description} srgb={IsSrgbEquivalent} toBt2020=[{m[0]:0.####},{m[1]:0.####},{m[2]:0.####};{m[3]:0.####},{m[4]:0.####},{m[5]:0.####};{m[6]:0.####},{m[7]:0.####},{m[8]:0.####}]");
        }

        private static string ReadDescription(ReadOnlySpan<byte> data)
        {
            try
            {
                if (data.Length >= 12 && data[..4].SequenceEqual("desc"u8))
                {
                    var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
                    length = Math.Clamp(length, 0, data.Length - 12);
                    return Encoding.ASCII.GetString(data.Slice(12, length)).TrimEnd('\0');
                }

                if (data.Length >= 28 && data[..4].SequenceEqual("mluc"u8))
                {
                    var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
                    var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(data[24..]);
                    if (offset >= 0 && length >= 0 && offset + length <= data.Length)
                    {
                        return Encoding.BigEndianUnicode.GetString(data.Slice(offset, length)).TrimEnd('\0');
                    }
                }
            }
            catch (ArgumentException)
            {
            }

            return "?";
        }

        private static bool TryReadXyz(ReadOnlySpan<byte> data, out (double X, double Y, double Z) xyz)
        {
            xyz = default;
            if (data.Length < 20 || !data[..4].SequenceEqual("XYZ "u8))
            {
                return false;
            }

            xyz = (ReadS15Fixed16(data[8..]), ReadS15Fixed16(data[12..]), ReadS15Fixed16(data[16..]));
            return true;
        }

        private static double ReadS15Fixed16(ReadOnlySpan<byte> data)
        {
            return BinaryPrimitives.ReadInt32BigEndian(data) / 65536.0;
        }

        /// <summary>
        /// トーンカーブ（curvかpara）を表にして、lutのchannel番目に書き込む。
        /// </summary>
        private static bool TryFillTrc(ReadOnlySpan<byte> data, float[] lut, int channel)
        {
            if (data.Length < 12)
            {
                return false;
            }

            Func<double, double>? curve = null;
            if (data[..4].SequenceEqual("curv"u8))
            {
                var count = (int)BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
                if (count == 0)
                {
                    curve = x => x;
                }
                else if (count == 1)
                {
                    if (data.Length < 14)
                    {
                        return false;
                    }

                    var gamma = BinaryPrimitives.ReadUInt16BigEndian(data[12..]) / 256.0;
                    curve = x => Math.Pow(x, gamma);
                }
                else
                {
                    if (data.Length < 12 + count * 2)
                    {
                        return false;
                    }

                    var table = new double[count];
                    for (var i = 0; i < count; i++)
                    {
                        table[i] = BinaryPrimitives.ReadUInt16BigEndian(data[(12 + i * 2)..]) / 65535.0;
                    }

                    curve = x =>
                    {
                        var position = x * (table.Length - 1);
                        var index = Math.Clamp((int)Math.Floor(position), 0, table.Length - 2);
                        var t = position - index;
                        return table[index] + (table[index + 1] - table[index]) * t;
                    };
                }
            }
            else if (data[..4].SequenceEqual("para"u8))
            {
                var function = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
                var parameterCount = function switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => -1 };
                if (parameterCount < 0 || data.Length < 12 + parameterCount * 4)
                {
                    return false;
                }

                var p = new double[7];
                for (var i = 0; i < parameterCount; i++)
                {
                    p[i] = ReadS15Fixed16(data[(12 + i * 4)..]);
                }

                double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4], e = p[5], f = p[6];
                curve = function switch
                {
                    0 => x => Math.Pow(x, g),
                    1 => x => x >= -b / a ? Math.Pow(Math.Max(a * x + b, 0.0), g) : 0.0,
                    2 => x => x >= -b / a ? Math.Pow(Math.Max(a * x + b, 0.0), g) + c : c,
                    3 => x => x >= d ? Math.Pow(Math.Max(a * x + b, 0.0), g) : c * x,
                    _ => x => x >= d ? Math.Pow(Math.Max(a * x + b, 0.0), g) + e : c * x + f,
                };
            }

            if (curve is null)
            {
                return false;
            }

            for (var i = 0; i < TrcLutSize; i++)
            {
                lut[i * 4 + channel] = (float)curve(i / (double)(TrcLutSize - 1));
            }

            return true;
        }

        private static bool IsCloseToSrgb(double[] toXyzD50, float[] lut)
        {
            for (var i = 0; i < 9; i++)
            {
                if (Math.Abs(toXyzD50[i] - SrgbColorantsD50[i]) > 0.003)
                {
                    return false;
                }
            }

            for (var i = 0; i < TrcLutSize; i++)
            {
                var x = i / (double)(TrcLutSize - 1);
                var srgb = x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
                for (var channel = 0; channel < 3; channel++)
                {
                    if (Math.Abs(lut[i * 4 + channel] - srgb) > 0.002)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static double[] Multiply(double[] a, double[] b)
        {
            var result = new double[9];
            for (var row = 0; row < 3; row++)
            {
                for (var column = 0; column < 3; column++)
                {
                    result[row * 3 + column] = a[row * 3] * b[column] + a[row * 3 + 1] * b[3 + column] + a[row * 3 + 2] * b[6 + column];
                }
            }

            return result;
        }

        /// <summary>
        /// 白（1, 1, 1）がちょうど白に移るように、行ごとに合わせる。プロファイルの値の丸めで白に色が付くのを防ぐ。
        /// </summary>
        private static double[] NormalizeWhite(double[] m)
        {
            var result = new double[9];
            for (var row = 0; row < 3; row++)
            {
                var sum = m[row * 3] + m[row * 3 + 1] + m[row * 3 + 2];
                if (Math.Abs(sum) < 1e-6)
                {
                    sum = 1.0;
                }

                for (var column = 0; column < 3; column++)
                {
                    result[row * 3 + column] = m[row * 3 + column] / sum;
                }
            }

            return result;
        }

        private static float[] ToFloat(double[] values)
        {
            var result = new float[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                result[i] = (float)values[i];
            }

            return result;
        }
    }
}
