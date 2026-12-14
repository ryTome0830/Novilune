using System;
using System.Collections.Generic;

namespace Novilune
{
    // Lua 5.3 準拠のバイナリパック／アンパック担当（string.pack / string.unpack / string.packsize）
    static partial class StringLibrary
    {
        const int PackMaxIntSize = 16;
        const int PackNativeMaxAlign = 8;

        enum PackOptKind : byte
        {
            Int,
            Uint,
            Float,
            Double,
            Char,
            String,
            ZStr,
            Padding,
            PadAlign,
            Nop,
        }

        struct PackHeader
        {
            public bool IsLittleEndian;
            public int MaxAlign;

            public static PackHeader CreateDefault() => new()
            {
                IsLittleEndian = BitConverter.IsLittleEndian,
                MaxAlign = 1,
            };
        }

        // string.pack(fmt, v1, v2, ...) -> binaryString
        static NativeCallResult Pack(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var fmt))
            {
                return ctx.Error("bad argument #1 to 'string.pack' (string expected)");
            }

            var h = PackHeader.CreateDefault();
            var fmtPos = 0;
            var argIdx = 1;
            List<byte> output = new(32);

            while (fmtPos < fmt.Length)
            {
                if (!TryReadPackOption(fmt, ref fmtPos, ref h, output.Count, out var opt, out var size, out var alignPad, out var err))
                {
                    return ctx.Error(err!);
                }

                for (var p = 0; p < alignPad; p++) { output.Add(0); }

                switch (opt)
                {
                    case PackOptKind.Int:
                    case PackOptKind.Uint:
                        {
                            if (argIdx >= args.Length || !TryGetInt(args[argIdx], out var iv))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (integer expected)");
                            }
                            argIdx++;
                            if (!TryPackInt(output, iv, size, isSigned: opt == PackOptKind.Int, h.IsLittleEndian, out var intErr))
                            {
                                return ctx.Error($"bad argument #{argIdx} to 'string.pack' ({intErr})");
                            }
                            break;
                        }

                    case PackOptKind.Float:
                        {
                            if (argIdx >= args.Length || !TryGetNumberArg(args[argIdx], out var dv))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (number expected)");
                            }
                            argIdx++;
                            var fBytes = BitConverter.GetBytes((float)dv);
                            AppendWithEndian(output, fBytes, h.IsLittleEndian);
                            break;
                        }

                    case PackOptKind.Double:
                        {
                            if (argIdx >= args.Length || !TryGetNumberArg(args[argIdx], out var dv))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (number expected)");
                            }
                            argIdx++;
                            var dBytes = BitConverter.GetBytes(dv);
                            AppendWithEndian(output, dBytes, h.IsLittleEndian);
                            break;
                        }

                    case PackOptKind.Char:
                        {
                            if (!TryGetStringArg(args, argIdx, out var s))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (string expected)");
                            }
                            argIdx++;
                            if ((long)output.Count + size > ctx.Vm.MaxStringBytes)
                            {
                                return ctx.Error("resulting string too large (memory protection)");
                            }
                            var sBytes = LuaUtf8Bytes.GetBytes(s);
                            if (sBytes.Length > size)
                            {
                                return ctx.Error($"bad argument #{argIdx} to 'string.pack' (string longer than given size)");
                            }
                            output.AddRange(sBytes);
                            for (var p = sBytes.Length; p < size; p++) { output.Add(0); }
                            break;
                        }

                    case PackOptKind.String:
                        {
                            if (!TryGetStringArg(args, argIdx, out var s))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (string expected)");
                            }
                            argIdx++;
                            var sBytes = LuaUtf8Bytes.GetBytes(s);
                            if ((long)output.Count + size + sBytes.Length > ctx.Vm.MaxStringBytes)
                            {
                                return ctx.Error("resulting string too large (memory protection)");
                            }
                            if (size < 8 && (ulong)sBytes.Length >= (1UL << (size * 8)))
                            {
                                return ctx.Error($"bad argument #{argIdx} to 'string.pack' (string length does not fit in given size)");
                            }
                            if (!TryPackInt(output, sBytes.Length, size, isSigned: false, h.IsLittleEndian, out var lenErr))
                            {
                                return ctx.Error($"bad argument #{argIdx} to 'string.pack' ({lenErr})");
                            }
                            output.AddRange(sBytes);
                            break;
                        }

                    case PackOptKind.ZStr:
                        {
                            if (!TryGetStringArg(args, argIdx, out var s))
                            {
                                return ctx.Error($"bad argument #{argIdx + 1} to 'string.pack' (string expected)");
                            }
                            argIdx++;
                            var sBytes = LuaUtf8Bytes.GetBytes(s);
                            if ((long)output.Count + sBytes.Length + 1 > ctx.Vm.MaxStringBytes)
                            {
                                return ctx.Error("resulting string too large (memory protection)");
                            }
                            for (var k = 0; k < sBytes.Length; k++)
                            {
                                if (sBytes[k] == 0)
                                {
                                    return ctx.Error($"bad argument #{argIdx} to 'string.pack' (string contains zeros)");
                                }
                            }
                            output.AddRange(sBytes);
                            output.Add(0);
                            break;
                        }

                    case PackOptKind.Padding:
                        output.Add(0);
                        break;

                    case PackOptKind.PadAlign:
                    case PackOptKind.Nop:
                        break;
                }

                if (output.Count > ctx.Vm.MaxStringBytes)
                {
                    return ctx.Error("resulting string too large (memory protection)");
                }
            }

            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(output.ToArray())));
        }

        // string.packsize(fmt) -> integer
        static NativeCallResult PackSize(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var fmt))
            {
                return ctx.Error("bad argument #1 to 'string.packsize' (string expected)");
            }

            var h = PackHeader.CreateDefault();
            var fmtPos = 0;
            long totalSize = 0;

            while (fmtPos < fmt.Length)
            {
                if (!TryReadPackOption(fmt, ref fmtPos, ref h, totalSize, out var opt, out var size, out var alignPad, out var err))
                {
                    return ctx.Error(err!);
                }

                if (opt == PackOptKind.String || opt == PackOptKind.ZStr)
                {
                    return ctx.Error("bad argument #1 to 'string.packsize' (variable-length format)");
                }

                totalSize += alignPad;
                if (opt != PackOptKind.PadAlign && opt != PackOptKind.Nop)
                {
                    totalSize += size;
                }

                if (totalSize > int.MaxValue)
                {
                    return ctx.Error("format result too large");
                }
            }

            return ctx.Return(new LuaValue(totalSize));
        }

        // string.unpack(fmt, s [, pos]) -> v1, v2, ..., nextPos
        static NativeCallResult Unpack(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var fmt))
            {
                return ctx.Error("bad argument #1 to 'string.unpack' (string expected)");
            }

            if (!TryGetStringArg(args, 1, out var s))
            {
                return ctx.Error("bad argument #2 to 'string.unpack' (string expected)");
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            long posArg = 1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out posArg))
                {
                    return ctx.Error("bad argument #3 to 'string.unpack' (integer expected)");
                }
            }

            var pos1 = posArg >= 0 ? posArg : bytes.Length + posArg + 1;
            if (pos1 < 1 || pos1 > bytes.Length + 1)
            {
                return ctx.Error("bad argument #3 to 'string.unpack' (initial position out of string)");
            }

            var h = PackHeader.CreateDefault();
            var fmtPos = 0;
            var curPos = (int)(pos1 - 1);

            while (fmtPos < fmt.Length)
            {
                if (!TryReadPackOption(fmt, ref fmtPos, ref h, curPos, out var opt, out var size, out var alignPad, out var err))
                {
                    return ctx.Error(err!);
                }

                if (alignPad > bytes.Length - curPos)
                {
                    return ctx.Error("data string too short");
                }
                curPos += alignPad;

                switch (opt)
                {
                    case PackOptKind.Int:
                    case PackOptKind.Uint:
                        {
                            if (size > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                            if (!TryUnpackInt(bytes, curPos, size, isSigned: opt == PackOptKind.Int, h.IsLittleEndian, out var iv, out var intErr))
                            {
                                return ctx.Error(intErr!);
                            }
                            curPos += size;
                            ctx.PushResult(new LuaValue(iv));
                            break;
                        }

                    case PackOptKind.Float:
                        {
                            if (4 > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                            var f = ReadFloatWithEndian(bytes, curPos, h.IsLittleEndian);
                            curPos += 4;
                            ctx.PushResult(new LuaValue((double)f));
                            break;
                        }

                    case PackOptKind.Double:
                        {
                            if (8 > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                            var d = ReadDoubleWithEndian(bytes, curPos, h.IsLittleEndian);
                            curPos += 8;
                            ctx.PushResult(new LuaValue(d));
                            break;
                        }

                    case PackOptKind.Char:
                        {
                            if (size > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                            ctx.PushResult(new LuaValue(LuaUtf8Bytes.FromBytes(bytes, curPos, size)));
                            curPos += size;
                            break;
                        }

                    case PackOptKind.String:
                        {
                            if (size > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                            if (!TryUnpackInt(bytes, curPos, size, isSigned: false, h.IsLittleEndian, out var lenVal, out var lenErr))
                            {
                                return ctx.Error(lenErr!);
                            }
                            curPos += size;
                            if (lenVal < 0 || lenVal > bytes.Length - curPos)
                            {
                                return ctx.Error("data string too short");
                            }
                            ctx.PushResult(new LuaValue(LuaUtf8Bytes.FromBytes(bytes, curPos, (int)lenVal)));
                            curPos += (int)lenVal;
                            break;
                        }

                    case PackOptKind.ZStr:
                        {
                            var nul = Array.IndexOf(bytes, (byte)0, curPos);
                            if (nul < 0)
                            {
                                return ctx.Error("unfinished string for format 'z'");
                            }
                            ctx.PushResult(new LuaValue(LuaUtf8Bytes.FromBytes(bytes, curPos, nul - curPos)));
                            curPos = nul + 1;
                            break;
                        }

                    case PackOptKind.Padding:
                        if (1 > bytes.Length - curPos) { return ctx.Error("data string too short"); }
                        curPos++;
                        break;

                    case PackOptKind.PadAlign:
                    case PackOptKind.Nop:
                        break;
                }
            }

            // Lua 仕様: 最後に次の読み取り開始位置（1-based）を返す
            ctx.PushResult(new LuaValue((long)(curPos + 1)));
            return ctx.Return();
        }

        // ============================================================
        // フォーマット解析・アライメント・整数／浮動小数点読み書きヘルパ
        // ============================================================

        static bool TryReadPackOption(
            string fmt,
            ref int pos,
            ref PackHeader h,
            long totalSize,
            out PackOptKind opt,
            out int size,
            out int alignPad,
            out string? error)
        {
            alignPad = 0;
            if (!TryGetRawOption(fmt, ref pos, ref h, out opt, out size, out var align, out error))
            {
                return false;
            }

            if (opt == PackOptKind.PadAlign)
            {
                // X<op>: 直後にアライメント可能な固定サイズオプションが必要
                if (pos >= fmt.Length)
                {
                    error = "invalid next option for option 'X'";
                    return false;
                }
                if (!TryGetRawOption(fmt, ref pos, ref h, out var nextOpt, out var nextSize, out var nextAlign, out error))
                {
                    return false;
                }
                if (nextAlign == 0 || nextOpt == PackOptKind.Char)
                {
                    error = "invalid next option for option 'X'";
                    return false;
                }
                align = nextAlign;
                size = 0;
            }

            if (align > 1)
            {
                var effAlign = Math.Min(align, h.MaxAlign);
                if (effAlign > 1)
                {
                    if ((effAlign & (effAlign - 1)) != 0)
                    {
                        error = "format asks for alignment not power of 2";
                        return false;
                    }
                    alignPad = (int)((effAlign - (totalSize & (effAlign - 1))) & (effAlign - 1));
                }
            }

            error = null;
            return true;
        }

        static bool TryGetRawOption(
            string fmt,
            ref int pos,
            ref PackHeader h,
            out PackOptKind opt,
            out int size,
            out int align,
            out string? error)
        {
            opt = PackOptKind.Nop;
            size = 0;
            align = 0;
            error = null;

            var ch = fmt[pos++];
            switch (ch)
            {
                case 'b': opt = PackOptKind.Int; size = 1; align = 1; return true;
                case 'B': opt = PackOptKind.Uint; size = 1; align = 1; return true;
                case 'h': opt = PackOptKind.Int; size = 2; align = 2; return true;
                case 'H': opt = PackOptKind.Uint; size = 2; align = 2; return true;
                case 'l': opt = PackOptKind.Int; size = 8; align = 8; return true;
                case 'L': opt = PackOptKind.Uint; size = 8; align = 8; return true;
                case 'j': opt = PackOptKind.Int; size = 8; align = 8; return true;
                case 'J': opt = PackOptKind.Uint; size = 8; align = 8; return true;
                case 'T': opt = PackOptKind.Uint; size = 8; align = 8; return true;
                case 'f': opt = PackOptKind.Float; size = 4; align = 4; return true;
                case 'd': opt = PackOptKind.Double; size = 8; align = 8; return true;
                case 'n': opt = PackOptKind.Double; size = 8; align = 8; return true;

                case 'i':
                case 'I':
                    if (!TryReadIntLimit(fmt, ref pos, defaultVal: 4, out size, out error)) { return false; }
                    opt = ch == 'i' ? PackOptKind.Int : PackOptKind.Uint;
                    align = size;
                    return true;

                case 's':
                    if (!TryReadIntLimit(fmt, ref pos, defaultVal: 8, out size, out error)) { return false; }
                    opt = PackOptKind.String;
                    align = size;
                    return true;

                case 'c':
                    if (!TryReadRequiredNum(fmt, ref pos, out size, out error))
                    {
                        if (error is null) { error = "missing size for format option 'c'"; }
                        return false;
                    }
                    opt = PackOptKind.Char;
                    align = 1;
                    return true;

                case 'z':
                    opt = PackOptKind.ZStr;
                    size = 0;
                    align = 0;
                    return true;

                case 'x':
                    opt = PackOptKind.Padding;
                    size = 1;
                    align = 1;
                    return true;

                case 'X':
                    opt = PackOptKind.PadAlign;
                    size = 0;
                    align = 0;
                    return true;

                case ' ':
                    opt = PackOptKind.Nop;
                    return true;

                case '<':
                    h.IsLittleEndian = true;
                    opt = PackOptKind.Nop;
                    return true;

                case '>':
                    h.IsLittleEndian = false;
                    opt = PackOptKind.Nop;
                    return true;

                case '=':
                    h.IsLittleEndian = BitConverter.IsLittleEndian;
                    opt = PackOptKind.Nop;
                    return true;

                case '!':
                    if (!TryReadIntLimit(fmt, ref pos, defaultVal: PackNativeMaxAlign, out var maxAlign, out error)) { return false; }
                    h.MaxAlign = maxAlign;
                    opt = PackOptKind.Nop;
                    return true;

                default:
                    error = $"invalid format option '{ch}'";
                    return false;
            }
        }

        static bool TryReadIntLimit(string fmt, ref int pos, int defaultVal, out int value, out string? error)
        {
            if (pos >= fmt.Length || fmt[pos] < '0' || fmt[pos] > '9')
            {
                value = defaultVal;
                error = null;
                return true;
            }

            if (!TryReadRequiredNum(fmt, ref pos, out value, out error))
            {
                return false;
            }

            if (value < 1 || value > PackMaxIntSize)
            {
                error = $"integral size ({value}) out of limits [1,{PackMaxIntSize}]";
                return false;
            }

            error = null;
            return true;
        }

        static bool TryReadRequiredNum(string fmt, ref int pos, out int value, out string? error)
        {
            value = 0;
            error = null;
            if (pos >= fmt.Length || fmt[pos] < '0' || fmt[pos] > '9')
            {
                return false;
            }

            long acc = 0;
            while (pos < fmt.Length && fmt[pos] >= '0' && fmt[pos] <= '9')
            {
                acc = acc * 10 + (fmt[pos++] - '0');
                if (acc > int.MaxValue)
                {
                    error = "invalid format (size overflow)";
                    return false;
                }
            }

            value = (int)acc;
            return true;
        }

        static bool TryPackInt(List<byte> output, long value, int size, bool isSigned, bool isLittleEndian, out string? error)
        {
            if (size < 8)
            {
                if (isSigned)
                {
                    var min = -(1L << (size * 8 - 1));
                    var max = (1L << (size * 8 - 1)) - 1;
                    if (value < min || value > max)
                    {
                        error = "integer overflow";
                        return false;
                    }
                }
                else
                {
                    var umax = (1UL << (size * 8)) - 1UL;
                    if (value < 0 || (ulong)value > umax)
                    {
                        error = "unsigned overflow";
                        return false;
                    }
                }
            }

            var uval = unchecked((ulong)value);
            var extByte = isSigned && value < 0 ? (byte)0xFF : (byte)0x00;

            if (isLittleEndian)
            {
                for (var i = 0; i < size; i++)
                {
                    output.Add(i < 8 ? (byte)((uval >> (i * 8)) & 0xFF) : extByte);
                }
            }
            else
            {
                for (var i = size - 1; i >= 0; i--)
                {
                    output.Add(i < 8 ? (byte)((uval >> (i * 8)) & 0xFF) : extByte);
                }
            }

            error = null;
            return true;
        }

        static bool TryUnpackInt(byte[] bytes, int offset, int size, bool isSigned, bool isLittleEndian, out long result, out string? error)
        {
            ulong acc = 0;
            var limit = size < 8 ? size : 8;

            for (var i = limit - 1; i >= 0; i--)
            {
                var b = isLittleEndian ? bytes[offset + i] : bytes[offset + size - 1 - i];
                acc = (acc << 8) | b;
            }

            if (size < 8)
            {
                if (isSigned)
                {
                    var signBit = 1UL << (size * 8 - 1);
                    if ((acc & signBit) != 0)
                    {
                        acc |= ~(signBit - 1UL);
                    }
                }
            }
            else if (size > 8)
            {
                var expectedExt = (isSigned && unchecked((long)acc) < 0) ? (byte)0xFF : (byte)0x00;
                for (var i = 8; i < size; i++)
                {
                    var b = isLittleEndian ? bytes[offset + i] : bytes[offset + size - 1 - i];
                    if (b != expectedExt)
                    {
                        result = 0;
                        error = $"{size}-byte integer does not fit into Lua Integer";
                        return false;
                    }
                }
            }

            result = unchecked((long)acc);
            error = null;
            return true;
        }

        static void AppendWithEndian(List<byte> output, byte[] nativeBytes, bool isLittleEndian)
        {
            if (BitConverter.IsLittleEndian == isLittleEndian)
            {
                output.AddRange(nativeBytes);
            }
            else
            {
                for (var i = nativeBytes.Length - 1; i >= 0; i--) { output.Add(nativeBytes[i]); }
            }
        }

        static float ReadFloatWithEndian(byte[] bytes, int offset, bool isLittleEndian)
        {
            if (BitConverter.IsLittleEndian == isLittleEndian)
            {
                return BitConverter.ToSingle(bytes, offset);
            }

            var buf = new byte[4];
            for (var i = 0; i < 4; i++) { buf[i] = bytes[offset + 3 - i]; }
            return BitConverter.ToSingle(buf, 0);
        }

        static double ReadDoubleWithEndian(byte[] bytes, int offset, bool isLittleEndian)
        {
            if (BitConverter.IsLittleEndian == isLittleEndian)
            {
                return BitConverter.ToDouble(bytes, offset);
            }

            var buf = new byte[8];
            for (var i = 0; i < 8; i++) { buf[i] = bytes[offset + 7 - i]; }
            return BitConverter.ToDouble(buf, 0);
        }

        static bool TryGetNumberArg(LuaValue v, out double result)
        {
            if (v.TryGetDouble(out result)) { return true; }
            if (v.AsObject is string s && LuaNumberParser.TryParseLuaNumber(s, out var lv) && lv.TryGetDouble(out result))
            {
                return true;
            }
            result = 0.0;
            return false;
        }
    }
}
