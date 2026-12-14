using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Novilune
{
    // string.format 実装担当（Lua 5.3/5.5 書式指定子: %d %i %u %o %x %X %f %F %e %E %g %G %a %A %c %s %q %%）
    static partial class StringLibrary
    {
        static NativeCallResult Format(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var fmtStr))
            {
                return ctx.Error("bad argument #1 to 'string.format' (string expected)");
            }

            var maxBytes = ctx.Vm.MaxStringBytes;
            var fmt = LuaUtf8Bytes.GetBytes(fmtStr);
            if (fmt.Length > maxBytes)
            {
                return ctx.Error("resulting string too large (memory protection)");
            }
            List<byte> output = new(Math.Min(fmt.Length + 16, maxBytes));
            var argIndex = 1;
            var pos = 0;

            while (pos < fmt.Length)
            {
                if (fmt[pos] != (byte)'%')
                {
                    output.Add(fmt[pos++]);
                    continue;
                }

                pos++; // '%' をスキップ
                if (pos >= fmt.Length)
                {
                    return ctx.Error("invalid option '%' to 'format'");
                }

                if (fmt[pos] == (byte)'%')
                {
                    output.Add((byte)'%');
                    pos++;
                    continue;
                }

                // フラグ読み取り: '-', '+', ' ', '#', '0'（Lua 5.3 準拠: 重複フラグを拒否）
                var leftAlign = false;
                var plusSign = false;
                var spaceSign = false;
                var altForm = false;
                var zeroPad = false;
                var hasModifier = false;

                while (pos < fmt.Length)
                {
                    var ch = fmt[pos];
                    if (ch == (byte)'-')
                    {
                        if (leftAlign) { return ctx.Error("invalid format (repeated flags)"); }
                        leftAlign = true;
                        hasModifier = true;
                        pos++;
                    }
                    else if (ch == (byte)'+')
                    {
                        if (plusSign) { return ctx.Error("invalid format (repeated flags)"); }
                        plusSign = true;
                        hasModifier = true;
                        pos++;
                    }
                    else if (ch == (byte)' ')
                    {
                        if (spaceSign) { return ctx.Error("invalid format (repeated flags)"); }
                        spaceSign = true;
                        hasModifier = true;
                        pos++;
                    }
                    else if (ch == (byte)'#')
                    {
                        if (altForm) { return ctx.Error("invalid format (repeated flags)"); }
                        altForm = true;
                        hasModifier = true;
                        pos++;
                    }
                    else if (ch == (byte)'0')
                    {
                        if (zeroPad) { return ctx.Error("invalid format (repeated flags)"); }
                        zeroPad = true;
                        hasModifier = true;
                        pos++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (leftAlign) { zeroPad = false; }

                // 最小幅（Lua 5.3 準拠: 最大 2 桁 = 0..99）
                var width = 0;
                var widthDigits = 0;
                while (pos < fmt.Length && fmt[pos] >= (byte)'0' && fmt[pos] <= (byte)'9')
                {
                    width = width * 10 + (fmt[pos] - (byte)'0');
                    widthDigits++;
                    hasModifier = true;
                    if (widthDigits > 2)
                    {
                        return ctx.Error("invalid format (width or precision too long)");
                    }
                    pos++;
                }

                // 精度 (.precision、Lua 5.3 準拠: 最大 2 桁 = 0..99)
                var hasPrecision = false;
                var precision = 0;
                if (pos < fmt.Length && fmt[pos] == (byte)'.')
                {
                    hasPrecision = true;
                    hasModifier = true;
                    pos++;
                    var precDigits = 0;
                    while (pos < fmt.Length && fmt[pos] >= (byte)'0' && fmt[pos] <= (byte)'9')
                    {
                        precision = precision * 10 + (fmt[pos] - (byte)'0');
                        precDigits++;
                        if (precDigits > 2)
                        {
                            return ctx.Error("invalid format (width or precision too long)");
                        }
                        pos++;
                    }
                }

                if (pos >= fmt.Length)
                {
                    return ctx.Error("invalid format (missing specifier)");
                }

                var spec = (char)fmt[pos++];
                if (argIndex >= args.Length)
                {
                    return ctx.Error($"bad argument #{argIndex + 1} to 'string.format' (no value)");
                }

                var val = args[argIndex++];

                switch (spec)
                {
                    case 'd':
                    case 'i':
                        {
                            if (!TryGetInt(val, out var iv))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (number has no integer representation)");
                            }
                            AppendAscii(output, FormatSignedInt(iv, plusSign, spaceSign, hasPrecision, precision, width, leftAlign, zeroPad));
                            break;
                        }

                    case 'u':
                    case 'o':
                    case 'x':
                    case 'X':
                        {
                            if (!TryGetInt(val, out var iv))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (number has no integer representation)");
                            }
                            AppendAscii(output, FormatUnsignedInt(unchecked((ulong)iv), spec, altForm, hasPrecision, precision, width, leftAlign, zeroPad));
                            break;
                        }

                    case 'f':
                    case 'F':
                    case 'e':
                    case 'E':
                    case 'g':
                    case 'G':
                        {
                            if (!val.TryGetDouble(out var dv))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (number expected)");
                            }
                            AppendAscii(output, FormatFloat(dv, spec, plusSign, spaceSign, altForm, hasPrecision, precision, width, leftAlign, zeroPad));
                            break;
                        }

                    case 'a':
                    case 'A':
                        {
                            if (!val.TryGetDouble(out var dv))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (number expected)");
                            }
                            AppendAscii(output, FormatHexFloat(dv, spec == 'A', plusSign, spaceSign, altForm, hasPrecision, precision, width, leftAlign, zeroPad));
                            break;
                        }

                    case 'c':
                        {
                            if (!TryGetInt(val, out var cv))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (integer expected)");
                            }
                            var pad = width > 1 ? width - 1 : 0;
                            if (!leftAlign)
                            {
                                for (var k = 0; k < pad; k++) { output.Add((byte)' '); }
                            }
                            output.Add((byte)cv);
                            if (leftAlign)
                            {
                                for (var k = 0; k < pad; k++) { output.Add((byte)' '); }
                            }
                            break;
                        }

                    case 's':
                        {
                            if (!ctx.Vm.TryToLuaString(val, out var str, out var strErr))
                            {
                                return ctx.Error(strErr ?? "error converting value to string");
                            }

                            var strBytes = LuaUtf8Bytes.GetBytes(str);
                            if ((long)output.Count + strBytes.Length + width > maxBytes)
                            {
                                return ctx.Error("resulting string too large (memory protection)");
                            }
                            if (!hasModifier)
                            {
                                output.AddRange(strBytes);
                            }
                            else
                            {
                                // Lua 5.3 仕様: 修飾子付き %s は NUL バイトを含む文字列を禁止する
                                for (var k = 0; k < strBytes.Length; k++)
                                {
                                    if (strBytes[k] == 0)
                                    {
                                        return ctx.Error($"bad argument #{argIndex} to 'format' (string contains zeros)");
                                    }
                                }

                                var len = hasPrecision && precision < strBytes.Length ? precision : strBytes.Length;
                                var pad = width > len ? width - len : 0;
                                if (!leftAlign)
                                {
                                    for (var k = 0; k < pad; k++) { output.Add((byte)' '); }
                                }
                                for (var k = 0; k < len; k++) { output.Add(strBytes[k]); }
                                if (leftAlign)
                                {
                                    for (var k = 0; k < pad; k++) { output.Add((byte)' '); }
                                }
                            }
                            break;
                        }

                    case 'q':
                        {
                            if (hasModifier)
                            {
                                return ctx.Error("specifier '%q' cannot have modifiers");
                            }
                            if (!TryAppendQuoted(output, val))
                            {
                                return ctx.Error($"bad argument #{argIndex} to 'string.format' (value has no literal form)");
                            }
                            break;
                        }

                    default:
                        return ctx.Error($"invalid option '%{spec}' to 'format'");
                }

                if (output.Count > maxBytes)
                {
                    return ctx.Error("resulting string too large (memory protection)");
                }
            }

            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(output.ToArray())));
        }

        static void AppendAscii(List<byte> output, string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                output.Add((byte)text[i]);
            }
        }

        static string FormatSignedInt(long value, bool plusSign, bool spaceSign, bool hasPrecision, int precision, int width, bool leftAlign, bool zeroPad)
        {
            var isNeg = value < 0;
            var absVal = isNeg ? unchecked((ulong)(-value)) : (ulong)value;
            var sign = isNeg ? "-" : (plusSign ? "+" : (spaceSign ? " " : string.Empty));

            // 精度 0 かつ値 0 のときは空文字列（C printf / Lua 準拠）
            var digits = (hasPrecision && precision == 0 && absVal == 0)
                ? string.Empty
                : absVal.ToString(CultureInfo.InvariantCulture);

            if (hasPrecision && digits.Length < precision)
            {
                digits = digits.PadLeft(precision, '0');
            }

            if (zeroPad && !hasPrecision && !leftAlign && sign.Length + digits.Length < width)
            {
                digits = digits.PadLeft(width - sign.Length, '0');
            }

            return ApplyPadding(sign + digits, width, leftAlign, ' ');
        }

        static string FormatUnsignedInt(ulong value, char spec, bool altForm, bool hasPrecision, int precision, int width, bool leftAlign, bool zeroPad)
        {
            var digits = (hasPrecision && precision == 0 && value == 0)
                ? string.Empty
                : spec switch
                {
                    'u' => value.ToString(CultureInfo.InvariantCulture),
                    'x' => value.ToString("x", CultureInfo.InvariantCulture),
                    'X' => value.ToString("X", CultureInfo.InvariantCulture),
                    'o' => FormatOctal(value),
                    _ => value.ToString(CultureInfo.InvariantCulture),
                };

            if (hasPrecision && digits.Length < precision)
            {
                digits = digits.PadLeft(precision, '0');
            }

            var prefix = string.Empty;
            if (altForm)
            {
                if (spec == 'x' && value != 0) { prefix = "0x"; }
                else if (spec == 'X' && value != 0) { prefix = "0X"; }
                else if (spec == 'o' && (digits.Length == 0 || digits[0] != '0')) { prefix = "0"; }
            }

            if (zeroPad && !hasPrecision && !leftAlign && prefix.Length + digits.Length < width)
            {
                digits = digits.PadLeft(width - prefix.Length, '0');
            }

            return ApplyPadding(prefix + digits, width, leftAlign, ' ');
        }

        static string FormatOctal(ulong value)
        {
            if (value == 0) { return "0"; }
            Span<char> buf = stackalloc char[22];
            var idx = buf.Length;
            while (value > 0)
            {
                buf[--idx] = (char)('0' + (value & 7));
                value >>= 3;
            }
            return new string(buf.Slice(idx));
        }

        static string FormatFloat(double value, char spec, bool plusSign, bool spaceSign, bool altForm, bool hasPrecision, int precision, int width, bool leftAlign, bool zeroPad)
        {
            var isNeg = BitConverter.DoubleToInt64Bits(value) < 0 && !double.IsNaN(value);
            var sign = isNeg ? "-" : (plusSign ? "+" : (spaceSign ? " " : string.Empty));
            var absVal = isNeg ? -value : value;

            if (double.IsNaN(absVal) || double.IsInfinity(absVal))
            {
                var upper = spec == 'F' || spec == 'E' || spec == 'G';
                var special = double.IsNaN(absVal)
                    ? (upper ? "NAN" : "nan")
                    : (upper ? "INF" : "inf");
                return ApplyPadding(sign + special, width, leftAlign, ' ');
            }

            var prec = hasPrecision ? precision : 6;
            string body;
            switch (spec)
            {
                case 'f':
                case 'F':
                    body = absVal.ToString("F" + prec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                    if (altForm && prec == 0 && body.IndexOf('.') < 0) { body += "."; }
                    break;

                case 'e':
                case 'E':
                    body = FormatScientific(absVal, prec, spec == 'E', altForm);
                    break;

                case 'g':
                case 'G':
                    {
                        var effPrec = prec == 0 ? 1 : prec;
                        body = FormatGeneral(absVal, effPrec, spec == 'G', altForm);
                        break;
                    }

                default:
                    body = absVal.ToString(CultureInfo.InvariantCulture);
                    break;
            }

            if (zeroPad && !leftAlign && sign.Length + body.Length < width)
            {
                body = body.PadLeft(width - sign.Length, '0');
            }

            return ApplyPadding(sign + body, width, leftAlign, ' ');
        }

        // ISO C / Lua 5.3 準拠の 16 進浮動小数点書式 (%a / %A)
        static string FormatHexFloat(
            double value,
            bool upper,
            bool plusSign,
            bool spaceSign,
            bool altForm,
            bool hasPrecision,
            int precision,
            int width,
            bool leftAlign,
            bool zeroPad)
        {
            var bits = BitConverter.DoubleToInt64Bits(value);
            var isNeg = bits < 0;
            var sign = isNeg ? "-" : (plusSign ? "+" : (spaceSign ? " " : string.Empty));

            if (double.IsNaN(value))
            {
                return ApplyPadding(sign + (upper ? "NAN" : "nan"), width, leftAlign, ' ');
            }

            if (double.IsInfinity(value))
            {
                return ApplyPadding(sign + (upper ? "INF" : "inf"), width, leftAlign, ' ');
            }

            var rawExp = (int)((bits >> 52) & 0x7FFL);
            var rawFrac = (ulong)bits & 0x000F_FFFF_FFFF_FFFFUL;
            var hexDigits = upper ? "0123456789ABCDEF" : "0123456789abcdef";
            var prefix = sign + (upper ? "0X" : "0x");
            var pChar = upper ? 'P' : 'p';

            int lead;
            int exp;
            ulong mantissa;
            if (rawExp == 0 && rawFrac == 0)
            {
                lead = 0;
                exp = 0;
                mantissa = 0;
            }
            else if (rawExp == 0)
            {
                // 非正規化数は 1.xxx * 2^exp へ正規化（ISO C 準拠）
                exp = -1022;
                var m = rawFrac;
                while ((m & (1UL << 52)) == 0)
                {
                    m <<= 1;
                    exp--;
                }
                lead = 1;
                mantissa = m & 0x000F_FFFF_FFFF_FFFFUL;
            }
            else
            {
                lead = 1;
                exp = rawExp - 1023;
                mantissa = rawFrac;
            }

            StringBuilder fracSb = new();
            if (!hasPrecision)
            {
                // 末尾の 0 ニブルを省略した最小桁数で厳密表現
                var m = mantissa;
                var nibbles = 13;
                while (nibbles > 0 && (m & 0xFUL) == 0)
                {
                    m >>= 4;
                    nibbles--;
                }
                for (var i = nibbles - 1; i >= 0; i--)
                {
                    fracSb.Append(hexDigits[(int)((m >> (i * 4)) & 0xFUL)]);
                }
            }
            else if (precision < 13)
            {
                // 52 bit 仮数を precision 個の 16 進桁へ round-half-to-even で丸める
                var shift = (13 - precision) * 4;
                var half = 1UL << (shift - 1);
                var remMask = (1UL << shift) - 1UL;
                var rem = mantissa & remMask;
                var kept = precision == 0 ? 0UL : (mantissa >> shift);
                var lsb = precision == 0 ? (ulong)(lead & 1) : (kept & 1UL);

                if (rem > half || (rem == half && lsb != 0))
                {
                    if (precision == 0)
                    {
                        lead++;
                        if (lead == 2)
                        {
                            lead = 1;
                            exp++;
                        }
                    }
                    else
                    {
                        kept++;
                        var limit = 1UL << (precision * 4);
                        if (kept >= limit)
                        {
                            kept = 0;
                            lead++;
                            if (lead == 2)
                            {
                                lead = 1;
                                exp++;
                            }
                        }
                    }
                }

                for (var i = precision - 1; i >= 0; i--)
                {
                    fracSb.Append(hexDigits[(int)((kept >> (i * 4)) & 0xFUL)]);
                }
            }
            else
            {
                for (var i = 12; i >= 0; i--)
                {
                    fracSb.Append(hexDigits[(int)((mantissa >> (i * 4)) & 0xFUL)]);
                }
                for (var i = 13; i < precision; i++)
                {
                    fracSb.Append('0');
                }
            }

            var expSign = exp >= 0 ? "+" : "-";
            var expAbs = exp >= 0 ? exp : -exp;
            var dotPart = fracSb.Length > 0 || altForm ? "." + fracSb.ToString() : string.Empty;
            var body = $"{hexDigits[lead]}{dotPart}{pChar}{expSign}{expAbs.ToString(CultureInfo.InvariantCulture)}";

            if (zeroPad && !leftAlign && prefix.Length + body.Length < width)
            {
                body = body.PadLeft(width - prefix.Length, '0');
            }

            return ApplyPadding(prefix + body, width, leftAlign, ' ');
        }

        // C printf 互換の指数表記（指数部は 2 桁最小: e+00）
        static string FormatScientific(double absVal, int prec, bool upper, bool altForm)
        {
            var raw = absVal.ToString((upper ? "E" : "e") + prec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            var eIdx = raw.IndexOf(upper ? 'E' : 'e');
            if (eIdx < 0) { return raw; }

            var mantissa = raw.Substring(0, eIdx);
            if (altForm && prec == 0 && mantissa.IndexOf('.') < 0) { mantissa += "."; }

            // .NET の E 指定子は指数部 3 桁（+005）なので 2 桁（+05）へ正規化
            var expPart = raw.Substring(eIdx + 1); // "+005"
            if (expPart.Length == 4 && expPart[1] == '0')
            {
                expPart = expPart[0] + expPart.Substring(2);
            }

            return mantissa + (upper ? 'E' : 'e') + expPart;
        }

        static string FormatGeneral(double absVal, int sigDigits, bool upper, bool altForm)
        {
            var raw = absVal.ToString((upper ? "G" : "g") + sigDigits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            if (!altForm) { return raw; }

            // '#' 指定時は有効桁数の末尾 0 と小数点を保持
            var eIdx = raw.IndexOf(upper ? 'E' : 'e');
            var mantissa = eIdx >= 0 ? raw.Substring(0, eIdx) : raw;
            var exp = eIdx >= 0 ? raw.Substring(eIdx) : string.Empty;
            if (mantissa.IndexOf('.') < 0) { mantissa += "."; }
            return mantissa + exp;
        }

        // Lua 5.3+ %q: 文字列・数値・真偽値・nil を Lua ソースとして厳密に再パース可能なリテラルへ変換
        static bool TryAppendQuoted(List<byte> output, LuaValue val)
        {
            switch (val.Type)
            {
                case LuaType.Nil:
                    AppendAscii(output, "nil");
                    return true;

                case LuaType.Boolean:
                    AppendAscii(output, val.AsBoolean ? "true" : "false");
                    return true;

                case LuaType.Integer:
                    AppendAscii(output, val.AsInteger == long.MinValue
                        ? "0x8000000000000000"
                        : val.AsInteger.ToString(CultureInfo.InvariantCulture));
                    return true;

                case LuaType.Number:
                    {
                        var d = val.AsNumber;
                        if (double.IsNaN(d)) { AppendAscii(output, "(0/0)"); return true; }
                        if (double.IsPositiveInfinity(d)) { AppendAscii(output, "1e9999"); return true; }
                        if (double.IsNegativeInfinity(d)) { AppendAscii(output, "-1e9999"); return true; }
                        // 16 進浮動小数点リテラルで IEEE 754 全ビットを無損失出力（Lua 5.3 準拠）
                        AppendAscii(output, FormatHexFloat(d, upper: false, plusSign: false, spaceSign: false, altForm: false, hasPrecision: false, precision: 0, width: 0, leftAlign: false, zeroPad: false));
                        return true;
                    }

                case LuaType.String:
                    {
                        var bytes = LuaUtf8Bytes.GetBytes((string)val.AsObject!);
                        output.Add((byte)'"');
                        for (var i = 0; i < bytes.Length; i++)
                        {
                            var b = bytes[i];
                            if (b == (byte)'"' || b == (byte)'\\' || b == (byte)'\n')
                            {
                                output.Add((byte)'\\');
                                output.Add(b);
                            }
                            else if (b < 0x20 || b == 0x7F)
                            {
                                // 直後が数字のときは曖昧さ回避のため 3 桁ゼロ埋め（Lua 仕様）
                                var nextIsDigit = i + 1 < bytes.Length && bytes[i + 1] >= (byte)'0' && bytes[i + 1] <= (byte)'9';
                                output.Add((byte)'\\');
                                AppendAscii(output, nextIsDigit
                                    ? ((int)b).ToString("D3", CultureInfo.InvariantCulture)
                                    : ((int)b).ToString(CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                output.Add(b);
                            }
                        }
                        output.Add((byte)'"');
                        return true;
                    }

                default:
                    return false;
            }
        }

        static string ApplyPadding(string text, int width, bool leftAlign, char padChar)
        {
            if (text.Length >= width) { return text; }
            return leftAlign ? text.PadRight(width, padChar) : text.PadLeft(width, padChar);
        }
    }
}
