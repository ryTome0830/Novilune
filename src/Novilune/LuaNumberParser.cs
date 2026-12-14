using System;
using System.Globalization;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3/5.5 準拠の数値文字列・リテラルパーサ。
    /// 10 進整数／浮動小数点に加え、16 進整数（64bit ラップアラウンド）と 16 進浮動小数点（<c>0x1.8p-2</c> 等）を処理する。
    /// </summary>
    public static class LuaNumberParser
    {
        /// <summary>
        /// Lua 文字列を数値（整数優先、小数点／指数／64bit 超過時は浮動小数点）へ変換する。
        /// </summary>
        public static bool TryParseLuaNumber(string text, out LuaValue result)
        {
            result = LuaValue.Nil;
            if (string.IsNullOrEmpty(text)) { return false; }

            var start = 0;
            var end = text.Length;
            while (start < end && IsLuaSpace(text[start])) { start++; }
            while (end > start && IsLuaSpace(text[end - 1])) { end--; }
            if (start >= end) { return false; }

            var pos = start;
            var negative = false;
            if (text[pos] == '-') { negative = true; pos++; }
            else if (text[pos] == '+') { pos++; }
            if (pos >= end) { return false; }

            // 16 進数値（整数または浮動小数点）
            if (pos + 1 < end && text[pos] == '0' && (text[pos + 1] == 'x' || text[pos + 1] == 'X'))
            {
                pos += 2;
                return TryParseHexNumberBody(text, pos, end, negative, out result);
            }

            // 先頭は数字または '.' 必須（"NaN" / "Infinity" 等の単語を除外）
            if (!((text[pos] >= '0' && text[pos] <= '9') || text[pos] == '.'))
            {
                return false;
            }

            // 10 進表記の厳密検証（整数か浮動小数点かを判定）
            var hasDot = false;
            var hasExp = false;
            var digits = 0;
            var scan = pos;
            while (scan < end && text[scan] >= '0' && text[scan] <= '9') { scan++; digits++; }
            if (scan < end && text[scan] == '.')
            {
                hasDot = true;
                scan++;
                while (scan < end && text[scan] >= '0' && text[scan] <= '9') { scan++; digits++; }
            }
            if (digits == 0) { return false; }

            if (scan < end && (text[scan] == 'e' || text[scan] == 'E'))
            {
                hasExp = true;
                scan++;
                if (scan < end && (text[scan] == '+' || text[scan] == '-')) { scan++; }
                var expDigits = 0;
                while (scan < end && text[scan] >= '0' && text[scan] <= '9') { scan++; expDigits++; }
                if (expDigits == 0) { return false; }
            }
            if (scan != end) { return false; }

            var slice = text.Substring(start, end - start);
            if (!hasDot && !hasExp && long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
            {
                result = new LuaValue(intVal);
                return true;
            }

            if (double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
            {
                result = new LuaValue(dblVal);
                return true;
            }

            return false;
        }

        /// <summary>
        /// 16 進浮動小数点文字列（先頭符号＋0x 付き）を IEEE-754 double へ変換する。
        /// </summary>
        public static bool TryParseHexFloat(string text, out double value)
        {
            if (TryParseLuaNumber(text, out var lv) && lv.TryGetDouble(out value))
            {
                return true;
            }

            value = 0.0;
            return false;
        }

        /// <summary>
        /// 16 進整数文字列（0x 付き、任意長）を Lua 5.3 準拠の 64-bit ラップアラウンド整数へ変換する。
        /// </summary>
        public static bool TryParseHexInteger(string text, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text)) { return false; }
            var pos = 0;
            var negative = false;
            if (text[pos] == '-') { negative = true; pos++; }
            else if (text[pos] == '+') { pos++; }
            if (pos + 2 >= text.Length || text[pos] != '0' || (text[pos + 1] != 'x' && text[pos + 1] != 'X'))
            {
                return false;
            }

            pos += 2;
            ulong acc = 0;
            var digits = 0;
            for (; pos < text.Length; pos++)
            {
                if (!TryHexDigit(text[pos], out var d)) { return false; }
                acc = unchecked((acc << 4) | (uint)d);
                digits++;
            }

            if (digits == 0) { return false; }
            value = negative ? unchecked(-(long)acc) : unchecked((long)acc);
            return true;
        }

        static bool TryParseHexNumberBody(string text, int pos, int end, bool negative, out LuaValue result)
        {
            result = LuaValue.Nil;
            var hasDot = false;
            var hasExp = false;

            // 先に小数点・p 指数の有無を確認
            for (var k = pos; k < end; k++)
            {
                var ch = text[k];
                if (ch == '.') { hasDot = true; break; }
                if (ch == 'p' || ch == 'P') { hasExp = true; break; }
            }

            // 純粋な 16 進整数（小数点も p 指数も無し）→ 下位 64-bit ラップアラウンド
            if (!hasDot && !hasExp)
            {
                ulong acc = 0;
                var count = 0;
                for (var k = pos; k < end; k++)
                {
                    if (!TryHexDigit(text[k], out var d)) { return false; }
                    acc = unchecked((acc << 4) | (uint)d);
                    count++;
                }
                if (count == 0) { return false; }
                var iv = negative ? unchecked(-(long)acc) : unchecked((long)acc);
                result = new LuaValue(iv);
                return true;
            }

            // 16 進浮動小数点: 先頭/末尾の大量ゼロにも耐える有効桁抽出 + 2 進指数スケーリング
            double mantissa = 0.0;
            long binExp = 0;
            var sigDigits = 0;
            var totalDigits = 0;
            var seenDot = false;
            var scan = pos;

            while (scan < end)
            {
                var ch = text[scan];
                if (ch == '.')
                {
                    if (seenDot) { return false; }
                    seenDot = true;
                    scan++;
                    continue;
                }
                if (ch == 'p' || ch == 'P') { break; }
                if (!TryHexDigit(ch, out var d)) { return false; }

                totalDigits++;
                if (d == 0 && sigDigits == 0)
                {
                    // 先頭ゼロ: 小数点以降なら指数を -4 するだけ
                    if (seenDot) { binExp -= 4; }
                }
                else if (sigDigits < 20)
                {
                    mantissa = mantissa * 16.0 + d;
                    sigDigits++;
                    if (seenDot) { binExp -= 4; }
                }
                else
                {
                    // 20 桁（80-bit）超の下位桁は丸め影響外だが、整数部なら指数だけ +4
                    if (!seenDot) { binExp += 4; }
                }

                scan++;
            }

            if (totalDigits == 0) { return false; }

            if (scan < end && (text[scan] == 'p' || text[scan] == 'P'))
            {
                scan++;
                var expNeg = false;
                if (scan < end && text[scan] == '-') { expNeg = true; scan++; }
                else if (scan < end && text[scan] == '+') { scan++; }

                var expDigits = 0;
                long expVal = 0;
                while (scan < end && text[scan] >= '0' && text[scan] <= '9')
                {
                    if (expVal < 1_000_000) { expVal = expVal * 10 + (text[scan] - '0'); }
                    expDigits++;
                    scan++;
                }

                if (expDigits == 0 || scan != end) { return false; }
                binExp += expNeg ? -expVal : expVal;
            }
            else if (scan != end)
            {
                return false;
            }

            double val;
            if (mantissa == 0.0)
            {
                val = 0.0;
            }
            else
            {
                val = ScaleByPowerOfTwo(mantissa, binExp);
            }

            if (negative) { val = -val; }
            result = new LuaValue(val);
            return true;
        }

        // Math.Pow(2, exp) のオーバーフローを避けつつ安全に 2^exp 倍する（ldexp 相当）
        static double ScaleByPowerOfTwo(double mantissa, long binExp)
        {
            if (binExp == 0 || mantissa == 0.0) { return mantissa; }

            var v = mantissa;
            while (binExp > 1023)
            {
                v *= 8.98846567431158e+307; // 2^1023
                if (double.IsInfinity(v)) { return v; }
                binExp -= 1023;
            }

            while (binExp < -1022)
            {
                v *= 2.2250738585072014e-308; // 2^-1022
                if (v == 0.0) { return 0.0; }
                binExp += 1022;
            }

            return v * Math.Pow(2.0, (int)binExp);
        }

        static bool IsLuaSpace(char ch)
            => ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\v' || ch == '\f';

        static bool TryHexDigit(char ch, out int value)
        {
            if (ch >= '0' && ch <= '9') { value = ch - '0'; return true; }
            if (ch >= 'a' && ch <= 'f') { value = ch - 'a' + 10; return true; }
            if (ch >= 'A' && ch <= 'F') { value = ch - 'A' + 10; return true; }
            value = 0;
            return false;
        }
    }
}
