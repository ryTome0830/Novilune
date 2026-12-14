using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Novilune
{
    /// <summary>
    /// Lua の任意バイト列（0x00..0xFF）と C# <see cref="string"/> を無損失で相互変換する PEP-383 (UTF-8B) ユーティリティ。
    /// - 正当な UTF-8 テキスト（ASCII / 日本語 / 絵文字等）は 100% 通常の C# <see cref="string"/> にマップされる。
    /// - 不正な UTF-8 バイト（0x80..0xFF）やバイナリデータ（string.pack 等）は単独下位サロゲート (0xDC80..0xDCFF) として無損失保持される。
    /// </summary>
    public static class LuaUtf8Bytes
    {
        const char SurrogateEscapeMin = '\uDC80';
        const char SurrogateEscapeMax = '\uDCFF';

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsContinuationByte(byte b) => (b & 0xC0) == 0x80;

        /// <summary>
        /// 厳格な RFC 3629 UTF-8 シーケンスを 1 文字分デコードする（過長表現・サロゲート・0x10FFFF 超過は拒否）。
        /// </summary>
        public static bool TryDecodeUtf8(ReadOnlySpan<byte> bytes, int index, out uint codePoint, out int length)
        {
            codePoint = 0;
            length = 0;
            if ((uint)index >= (uint)bytes.Length) { return false; }

            var b0 = bytes[index];
            if (b0 < 0x80)
            {
                codePoint = b0;
                length = 1;
                return true;
            }

            if (b0 >= 0xC2 && b0 <= 0xDF)
            {
                if (index + 1 >= bytes.Length) { return false; }
                var b1 = bytes[index + 1];
                if (!IsContinuationByte(b1)) { return false; }
                codePoint = ((uint)(b0 & 0x1F) << 6) | (uint)(b1 & 0x3F);
                length = 2;
                return true;
            }

            if (b0 >= 0xE0 && b0 <= 0xEF)
            {
                if (index + 2 >= bytes.Length) { return false; }
                var b1 = bytes[index + 1];
                var b2 = bytes[index + 2];
                if (!IsContinuationByte(b1) || !IsContinuationByte(b2)) { return false; }
                // 過長表現（< 0x800）および UTF-16 サロゲート（0xD800..0xDFFF）を拒否
                if (b0 == 0xE0 && b1 < 0xA0) { return false; }
                if (b0 == 0xED && b1 >= 0xA0) { return false; }
                codePoint = ((uint)(b0 & 0x0F) << 12) | ((uint)(b1 & 0x3F) << 6) | (uint)(b2 & 0x3F);
                length = 3;
                return true;
            }

            if (b0 >= 0xF0 && b0 <= 0xF4)
            {
                if (index + 3 >= bytes.Length) { return false; }
                var b1 = bytes[index + 1];
                var b2 = bytes[index + 2];
                var b3 = bytes[index + 3];
                if (!IsContinuationByte(b1) || !IsContinuationByte(b2) || !IsContinuationByte(b3)) { return false; }
                // 過長表現（< 0x10000）および上限超過（> 0x10FFFF）を拒否
                if (b0 == 0xF0 && b1 < 0x90) { return false; }
                if (b0 == 0xF4 && b1 > 0x8F) { return false; }
                codePoint = ((uint)(b0 & 0x07) << 18) | ((uint)(b1 & 0x3F) << 12) | ((uint)(b2 & 0x3F) << 6) | (uint)(b3 & 0x3F);
                length = 4;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 任意のバイト列を無損失で C# <see cref="string"/> へ変換する。
        /// </summary>
        public static string FromBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 0) { return string.Empty; }

            // 純 ASCII 高速パス
            var allAscii = true;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] >= 0x80) { allAscii = false; break; }
            }

            if (allAscii)
            {
                var asciiChars = new char[bytes.Length];
                for (var i = 0; i < bytes.Length; i++) { asciiChars[i] = (char)bytes[i]; }
                return new string(asciiChars);
            }

            var chars = new char[bytes.Length]; // UTF-16 char 数は常に元バイト数以下
            var dst = 0;
            var pos = 0;
            while (pos < bytes.Length)
            {
                if (TryDecodeUtf8(bytes, pos, out var cp, out var seqLen))
                {
                    if (cp <= 0xFFFF)
                    {
                        chars[dst++] = (char)cp;
                    }
                    else
                    {
                        var v = cp - 0x10000u;
                        chars[dst++] = (char)(0xD800u + (v >> 10));
                        chars[dst++] = (char)(0xDC00u + (v & 0x3FFu));
                    }
                    pos += seqLen;
                }
                else
                {
                    // 不正 UTF-8 バイトは単独下位サロゲート (0xDC80..0xDCFF) として無損失保持
                    chars[dst++] = (char)(0xDC00u | bytes[pos]);
                    pos++;
                }
            }

            return new string(chars, 0, dst);
        }

        public static string FromBytes(byte[] bytes)
            => bytes is null ? string.Empty : FromBytes(new ReadOnlySpan<byte>(bytes));

        public static string FromBytes(byte[] bytes, int index, int count)
            => FromBytes(new ReadOnlySpan<byte>(bytes, index, count));

        /// <summary>
        /// C# <see cref="string"/> の Lua バイト長をゼロアロケーションで算出する。
        /// </summary>
        public static int GetByteCount(string s)
        {
            if (string.IsNullOrEmpty(s)) { return 0; }

            var count = 0;
            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];
                if (ch < 0x80)
                {
                    count += 1;
                }
                else if (ch >= 0xD800 && ch <= 0xDBFF && i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
                {
                    count += 4;
                    i++;
                }
                else if (ch >= SurrogateEscapeMin && ch <= SurrogateEscapeMax)
                {
                    // 単独サロゲート退避は元の 1 バイト
                    count += 1;
                }
                else if (ch < 0x800)
                {
                    count += 2;
                }
                else
                {
                    count += 3;
                }
            }

            return count;
        }

        /// <summary>
        /// C# <see cref="string"/> を元の Lua 生バイト列へ無損失変換する。
        /// </summary>
        public static byte[] GetBytes(string s)
        {
            if (string.IsNullOrEmpty(s)) { return Array.Empty<byte>(); }

            var byteCount = GetByteCount(s);
            var bytes = new byte[byteCount];
            var dst = 0;

            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];
                if (ch < 0x80)
                {
                    bytes[dst++] = (byte)ch;
                }
                else if (ch >= 0xD800 && ch <= 0xDBFF && i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
                {
                    var cp = 0x10000u + (((uint)(ch - 0xD800) << 10) | (uint)(s[i + 1] - 0xDC00));
                    bytes[dst++] = (byte)(0xF0u | (cp >> 18));
                    bytes[dst++] = (byte)(0x80u | ((cp >> 12) & 0x3Fu));
                    bytes[dst++] = (byte)(0x80u | ((cp >> 6) & 0x3Fu));
                    bytes[dst++] = (byte)(0x80u | (cp & 0x3Fu));
                    i++;
                }
                else if (ch >= SurrogateEscapeMin && ch <= SurrogateEscapeMax)
                {
                    bytes[dst++] = (byte)(ch & 0xFF);
                }
                else if (ch < 0x800)
                {
                    bytes[dst++] = (byte)(0xC0u | ((uint)ch >> 6));
                    bytes[dst++] = (byte)(0x80u | ((uint)ch & 0x3Fu));
                }
                else
                {
                    bytes[dst++] = (byte)(0xE0u | ((uint)ch >> 12));
                    bytes[dst++] = (byte)(0x80u | (((uint)ch >> 6) & 0x3Fu));
                    bytes[dst++] = (byte)(0x80u | ((uint)ch & 0x3Fu));
                }
            }

            return bytes;
        }

        /// <summary>
        /// 2 つの Lua 文字列を連結する（境界に単独サロゲート退避バイトが隣接する場合のみバイト正規化）。
        /// </summary>
        public static string Concat(string a, string b)
        {
            if (a.Length == 0) { return b; }
            if (b.Length == 0) { return a; }

            var lastA = a[a.Length - 1];
            var firstB = b[0];
            if ((lastA < SurrogateEscapeMin || lastA > SurrogateEscapeMax)
                && (firstB < SurrogateEscapeMin || firstB > SurrogateEscapeMax))
            {
                return string.Concat(a, b);
            }

            var ba = GetBytes(a);
            var bb = GetBytes(b);
            var combined = new byte[ba.Length + bb.Length];
            Buffer.BlockCopy(ba, 0, combined, 0, ba.Length);
            Buffer.BlockCopy(bb, 0, combined, ba.Length, bb.Length);
            return FromBytes(combined);
        }

        /// <summary>
        /// 文字列内に単独サロゲート退避バイトが含まれるかを高速チェックする。
        /// </summary>
        public static bool ContainsRawSurrogateEscape(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];
                if (ch >= 0xD800 && ch <= 0xDBFF)
                {
                    i++; // 正当なサロゲートペアはスキップ
                    continue;
                }
                if (ch >= SurrogateEscapeMin && ch <= SurrogateEscapeMax)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Lua のバイト辞書順で 2 つの文字列を比較する（サロゲートを含まない通常文字列はゼロアロケーションの Ordinal 比較）。
        /// </summary>
        public static int CompareOrdinalBytes(string a, string b)
        {
            if (!ContainsAnySurrogate(a) && !ContainsAnySurrogate(b))
            {
                return string.CompareOrdinal(a, b);
            }

            var ba = GetBytes(a);
            var bb = GetBytes(b);
            var minLen = ba.Length < bb.Length ? ba.Length : bb.Length;
            for (var i = 0; i < minLen; i++)
            {
                if (ba[i] != bb[i])
                {
                    return ba[i] < bb[i] ? -1 : 1;
                }
            }
            return ba.Length.CompareTo(bb.Length);
        }

        static bool ContainsAnySurrogate(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];
                if (ch >= 0xD800 && ch <= 0xDFFF) { return true; }
            }
            return false;
        }

        /// <summary>
        /// Unicode コードポイント 1 個を UTF-8 バイト列としてリストへ追記する。
        /// </summary>
        public static void AppendUtf8CodePoint(List<byte> dst, uint cp)
        {
            if (cp <= 0x7Fu)
            {
                dst.Add((byte)cp);
            }
            else if (cp <= 0x7FFu)
            {
                dst.Add((byte)(0xC0u | (cp >> 6)));
                dst.Add((byte)(0x80u | (cp & 0x3Fu)));
            }
            else if (cp <= 0xFFFFu)
            {
                dst.Add((byte)(0xE0u | (cp >> 12)));
                dst.Add((byte)(0x80u | ((cp >> 6) & 0x3Fu)));
                dst.Add((byte)(0x80u | (cp & 0x3Fu)));
            }
            else
            {
                dst.Add((byte)(0xF0u | (cp >> 18)));
                dst.Add((byte)(0x80u | ((cp >> 12) & 0x3Fu)));
                dst.Add((byte)(0x80u | ((cp >> 6) & 0x3Fu)));
                dst.Add((byte)(0x80u | (cp & 0x3Fu)));
            }
        }
    }
}
