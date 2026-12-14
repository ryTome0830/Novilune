using System;
using System.Collections.Generic;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3/5.5 準拠の標準 <c>utf8</c> ライブラリ。
    /// char / charpattern / codes / codepoint / len / offset を提供する。
    /// </summary>
    static class Utf8Library
    {
        const long MaxUnicode = 0x10FFFFL;
        static readonly LuaNativeFunction CodesIterDelegate = CodesIter;

        // "[\0-\x7F\xC2-\xF4][\x80-\xBF]*"
        static readonly string CharPattern = LuaUtf8Bytes.FromBytes(new byte[]
        {
            (byte)'[', 0x00, (byte)'-', 0x7F, 0xC2, (byte)'-', 0xF4, (byte)']',
            (byte)'[', 0x80, (byte)'-', 0xBF, (byte)']', (byte)'*',
        });

        public static void Register(NoviluneVM vm)
        {
            LuaTable utf8Lib = new(arrayCapacity: 0, hashCapacity: 8);
            utf8Lib.TryRawSet(new LuaValue("charpattern"), new LuaValue(CharPattern));
            utf8Lib.TryRawSet(new LuaValue("char"), new LuaValue((LuaNativeFunction)Utf8Char));
            utf8Lib.TryRawSet(new LuaValue("len"), new LuaValue((LuaNativeFunction)Utf8Len));
            utf8Lib.TryRawSet(new LuaValue("codepoint"), new LuaValue((LuaNativeFunction)Codepoint));
            utf8Lib.TryRawSet(new LuaValue("codes"), new LuaValue((LuaNativeFunction)Codes));
            utf8Lib.TryRawSet(new LuaValue("offset"), new LuaValue((LuaNativeFunction)Offset));

            vm.Globals.TryRawSet(new LuaValue("utf8"), new LuaValue(utf8Lib));
        }

        // utf8.char(...) -> string
        static NativeCallResult Utf8Char(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length == 0)
            {
                return ctx.Return(new LuaValue(string.Empty));
            }

            List<byte> bytes = new(args.Length * 2);
            for (var i = 0; i < args.Length; i++)
            {
                if (!TryGetInt(args[i], out var cp))
                {
                    return ctx.Error($"bad argument #{i + 1} to 'utf8.char' (integer expected)");
                }
                if (cp < 0 || cp > MaxUnicode)
                {
                    return ctx.Error($"bad argument #{i + 1} to 'utf8.char' (value out of range)");
                }

                LuaUtf8Bytes.AppendUtf8CodePoint(bytes, (uint)cp);
            }

            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(bytes.ToArray())));
        }

        // utf8.len(s [, i [, j]]) -> count | (nil, badPos)
        static NativeCallResult Utf8Len(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'utf8.len' (string expected)");
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var len = bytes.Length;

            long iArg = 1;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out iArg))
                {
                    return ctx.Error("bad argument #2 to 'utf8.len' (integer expected)");
                }
            }

            long jArg = -1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out jArg))
                {
                    return ctx.Error("bad argument #3 to 'utf8.len' (integer expected)");
                }
            }

            var start = ResolveRelativePos(iArg, len);
            var end = ResolveRelativePos(jArg, len);
            if (start < 1 || start > len + 1)
            {
                return ctx.Error("bad argument #2 to 'utf8.len' (initial position out of string)");
            }
            if (end > len)
            {
                return ctx.Error("bad argument #3 to 'utf8.len' (final position out of string)");
            }

            var pos = (int)(start - 1);
            var endIdx = (int)(end - 1);
            long count = 0;

            while (pos <= endIdx)
            {
                if (!TryDecodeLuaUtf8(bytes, pos, out _, out var seqLen))
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue((long)(pos + 1)));
                }
                pos += seqLen;
                count++;
            }

            return ctx.Return(new LuaValue(count));
        }

        // utf8.codepoint(s [, i [, j]]) -> cp1, cp2, ...
        static NativeCallResult Codepoint(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'utf8.codepoint' (string expected)");
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var len = bytes.Length;

            long iArg = 1;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out iArg))
                {
                    return ctx.Error("bad argument #2 to 'utf8.codepoint' (integer expected)");
                }
            }

            long jArg = iArg;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out jArg))
                {
                    return ctx.Error("bad argument #3 to 'utf8.codepoint' (integer expected)");
                }
            }

            var start = ResolveRelativePos(iArg, len);
            var end = ResolveRelativePos(jArg, len);
            if (start < 1)
            {
                return ctx.Error("bad argument #2 to 'utf8.codepoint' (out of range)");
            }
            if (end > len)
            {
                return ctx.Error("bad argument #3 to 'utf8.codepoint' (out of range)");
            }

            if (start > end)
            {
                return ctx.Return();
            }

            var pos = (int)(start - 1);
            var endIdx = (int)(end - 1);
            while (pos <= endIdx)
            {
                if (!TryDecodeLuaUtf8(bytes, pos, out var cp, out var seqLen))
                {
                    return ctx.Error("invalid UTF-8 code");
                }
                ctx.PushResult(new LuaValue((long)cp));
                pos += seqLen;
            }

            return ctx.Return();
        }

        // utf8.codes(s) -> iter, s, 0
        static NativeCallResult Codes(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'utf8.codes' (string expected)");
            }

            ctx.PushResult(new LuaValue(CodesIterDelegate));
            ctx.PushResult(new LuaValue(s));
            ctx.PushResult(new LuaValue(0L));
            return ctx.Return();
        }

        static NativeCallResult CodesIter(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s) || args.Length < 2 || !TryGetInt(args[1], out var prevPos))
            {
                return ctx.Error("invalid arguments to utf8.codes iterator");
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var len = bytes.Length;
            int nextPos;
            if (prevPos == 0)
            {
                nextPos = 0;
            }
            else
            {
                // 前回の文字の継続バイト列を読み飛ばして次の文字先頭へ進める
                nextPos = (int)prevPos;
                while (nextPos < len && LuaUtf8Bytes.IsContinuationByte(bytes[nextPos]))
                {
                    nextPos++;
                }
            }

            if (nextPos >= len)
            {
                return ctx.Return(LuaValue.Nil);
            }

            if (!TryDecodeLuaUtf8(bytes, nextPos, out var cp, out _))
            {
                return ctx.Error("invalid UTF-8 code");
            }

            return ctx.Return(new LuaValue((long)(nextPos + 1)), new LuaValue((long)cp));
        }

        // utf8.offset(s, n [, i]) -> bytePos | nil
        static NativeCallResult Offset(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'utf8.offset' (string expected)");
            }

            if (args.Length < 2 || !TryGetInt(args[1], out var n))
            {
                return ctx.Error("bad argument #2 to 'utf8.offset' (integer expected)");
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var len = bytes.Length;

            long iArg = n >= 0 ? 1 : len + 1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out iArg))
                {
                    return ctx.Error("bad argument #3 to 'utf8.offset' (integer expected)");
                }
            }

            var pos1 = ResolveRelativePos(iArg, len);
            if (pos1 < 1 || pos1 > len + 1)
            {
                return ctx.Error("bad argument #3 to 'utf8.offset' (position out of range)");
            }

            var pos = (int)(pos1 - 1); // 0-based
            if (n == 0)
            {
                // 現在文字の先頭バイトまで巻き戻す
                while (pos > 0 && LuaUtf8Bytes.IsContinuationByte(bytes[pos]))
                {
                    pos--;
                }
                return ctx.Return(new LuaValue((long)(pos + 1)));
            }

            if (pos < len && LuaUtf8Bytes.IsContinuationByte(bytes[pos]))
            {
                return ctx.Error("initial position is a continuation byte");
            }

            if (n < 0)
            {
                while (n < 0 && pos > 0)
                {
                    do
                    {
                        pos--;
                    } while (pos > 0 && LuaUtf8Bytes.IsContinuationByte(bytes[pos]));
                    n++;
                }
            }
            else
            {
                n--; // n == 1 なら現在位置そのまま
                while (n > 0 && pos < len)
                {
                    do
                    {
                        pos++;
                    } while (pos < len && LuaUtf8Bytes.IsContinuationByte(bytes[pos]));
                    n--;
                }
            }

            return n == 0
                ? ctx.Return(new LuaValue((long)(pos + 1)))
                : ctx.Return(LuaValue.Nil);
        }

        // Lua 5.3 utf8 ライブラリ準拠デコーダ（0..0x10FFFF、過長表現拒否、Lua 5.3 はサロゲート帯も通す）
        static bool TryDecodeLuaUtf8(byte[] bytes, int index, out uint codePoint, out int length)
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
                if (!LuaUtf8Bytes.IsContinuationByte(b1)) { return false; }
                codePoint = ((uint)(b0 & 0x1F) << 6) | (uint)(b1 & 0x3F);
                length = 2;
                return true;
            }

            if (b0 >= 0xE0 && b0 <= 0xEF)
            {
                if (index + 2 >= bytes.Length) { return false; }
                var b1 = bytes[index + 1];
                var b2 = bytes[index + 2];
                if (!LuaUtf8Bytes.IsContinuationByte(b1) || !LuaUtf8Bytes.IsContinuationByte(b2)) { return false; }
                if (b0 == 0xE0 && b1 < 0xA0) { return false; }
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
                if (!LuaUtf8Bytes.IsContinuationByte(b1) || !LuaUtf8Bytes.IsContinuationByte(b2) || !LuaUtf8Bytes.IsContinuationByte(b3)) { return false; }
                if (b0 == 0xF0 && b1 < 0x90) { return false; }
                if (b0 == 0xF4 && b1 > 0x8F) { return false; }
                codePoint = ((uint)(b0 & 0x07) << 18) | ((uint)(b1 & 0x3F) << 12) | ((uint)(b2 & 0x3F) << 6) | (uint)(b3 & 0x3F);
                length = 4;
                return true;
            }

            return false;
        }

        static long ResolveRelativePos(long pos, int len)
            => pos >= 0 ? pos : len + pos + 1;

        static bool TryGetStringArg(ReadOnlySpan<LuaValue> args, int index, out string result)
        {
            if ((uint)index >= (uint)args.Length) { result = string.Empty; return false; }
            var v = args[index];
            if (v.AsObject is string s) { result = s; return true; }
            if (v.IsNumeric) { result = v.ToString(); return true; }
            result = string.Empty;
            return false;
        }

        static bool TryGetInt(LuaValue v, out long value)
        {
            if (v.IsInteger) { value = v.AsInteger; return true; }
            if (v.IsNumber)
            {
                var d = v.AsNumber;
                if (!double.IsNaN(d) && !double.IsInfinity(d)
                    && d >= -9223372036854775808.0 && d < 9223372036854775808.0
                    && Math.Truncate(d) == d)
                {
                    value = (long)d;
                    return true;
                }
            }
            value = 0;
            return false;
        }
    }
}
