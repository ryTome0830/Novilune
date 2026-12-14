using System;
using System.Globalization;
using System.Text;

namespace Novilune.Compiler
{
    // 数値・文字列リテラルの読み取りと値デコード担当
    public sealed partial class LuaLexer
    {
        // Integer トークンを 64-bit 整数（10進 / 0x16進ラップアラウンド）へ変換
        public long ParseInteger(Token token)
        {
            var text = GetText(token);
            if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
            {
                if (LuaNumberParser.TryParseHexInteger(text, out var hexVal))
                {
                    return hexVal;
                }

                throw Error($"Invalid hexadecimal integer literal '{text}'.", token.Line, token.Column);
            }

            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
            {
                return val;
            }

            throw Error($"Invalid integer literal '{text}'.", token.Line, token.Column);
        }

        // Number トークンを倍精度浮動小数点数（10進 / 16進浮動小数点）へ変換
        public double ParseNumber(Token token)
        {
            var text = GetText(token);
            if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
            {
                if (LuaNumberParser.TryParseHexFloat(text, out var hexFloat))
                {
                    return hexFloat;
                }

                throw Error($"Invalid hexadecimal float literal '{text}'.", token.Line, token.Column);
            }

            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                return val;
            }

            throw Error($"Invalid numeric literal '{text}'.", token.Line, token.Column);
        }

        // 文字列トークン（"..." / '...' / [[...]]）のエスケープを展開して返す
        public string ParseString(Token token)
        {
            var raw = GetSlice(token);
            if (raw.Length >= 2 && raw[0] == (byte)'[')
            {
                return DecodeLongString(token, raw);
            }

            return DecodeQuotedString(token, raw);
        }

        string DecodeLongString(Token token, ReadOnlySpan<byte> raw)
        {
            var eqCount = 0;
            var idx = 1;
            while (idx < raw.Length && raw[idx] == (byte)'=')
            {
                eqCount++;
                idx++;
            }

            // 開き '[' を飛ばし、直後の 1 改行だけは Lua 仕様通り無視する
            idx++;
            if (idx < raw.Length && (raw[idx] == (byte)'\n' || raw[idx] == (byte)'\r'))
            {
                var first = raw[idx++];
                if (idx < raw.Length && ((first == (byte)'\r' && raw[idx] == (byte)'\n') || (first == (byte)'\n' && raw[idx] == (byte)'\r')))
                {
                    idx++;
                }
            }

            var endLen = 2 + eqCount;
            var contentEnd = raw.Length - endLen;
            if (contentEnd <= idx) { return string.Empty; }

            // Lua 仕様: 長文字列内の \r\n / \n\r / \r はすべて \n へ正規化
            var buf = new System.Collections.Generic.List<byte>(contentEnd - idx);
            for (var k = idx; k < contentEnd; k++)
            {
                var b = raw[k];
                if (b == (byte)'\r')
                {
                    if (k + 1 < contentEnd && raw[k + 1] == (byte)'\n') { k++; }
                    buf.Add((byte)'\n');
                }
                else if (b == (byte)'\n')
                {
                    if (k + 1 < contentEnd && raw[k + 1] == (byte)'\r') { k++; }
                    buf.Add((byte)'\n');
                }
                else
                {
                    buf.Add(b);
                }
            }

            return LuaUtf8Bytes.FromBytes(buf.ToArray());
        }

        string DecodeQuotedString(Token token, ReadOnlySpan<byte> raw)
        {
            // UTF-8 バイト列として蓄積し、\xC2\x80 と \u{80} が等価になるようにする
            var bytes = new System.Collections.Generic.List<byte>(raw.Length - 2);
            var i = 1;
            var end = raw.Length - 1;

            while (i < end)
            {
                var b = raw[i++];
                if (b != (byte)'\\')
                {
                    bytes.Add(b);
                    continue;
                }

                if (i >= end)
                {
                    throw Error("Unfinished escape sequence in string literal.", token.Line, token.Column);
                }

                var esc = raw[i++];
                switch (esc)
                {
                    case (byte)'a': bytes.Add((byte)'\a'); break;
                    case (byte)'b': bytes.Add((byte)'\b'); break;
                    case (byte)'f': bytes.Add((byte)'\f'); break;
                    case (byte)'n': bytes.Add((byte)'\n'); break;
                    case (byte)'r': bytes.Add((byte)'\r'); break;
                    case (byte)'t': bytes.Add((byte)'\t'); break;
                    case (byte)'v': bytes.Add((byte)'\v'); break;
                    case (byte)'\\': bytes.Add((byte)'\\'); break;
                    case (byte)'"': bytes.Add((byte)'"'); break;
                    case (byte)'\'': bytes.Add((byte)'\''); break;
                    case (byte)'\n':
                    case (byte)'\r':
                        if (i < end && ((esc == (byte)'\r' && raw[i] == (byte)'\n') || (esc == (byte)'\n' && raw[i] == (byte)'\r')))
                        {
                            i++;
                        }
                        bytes.Add((byte)'\n');
                        break;
                    case (byte)'z': // 後続の空白・改行を全スキップ
                        while (i < end && IsWhitespace(raw[i])) { i++; }
                        break;
                    case (byte)'x':
                        {
                            if (i + 1 >= end || !TryHexDigit(raw[i], out var h1) || !TryHexDigit(raw[i + 1], out var h2))
                            {
                                throw Error("Hexadecimal digit expected in '\\xXX' escape.", token.Line, token.Column);
                            }
                            bytes.Add((byte)((h1 << 4) | h2));
                            i += 2;
                            break;
                        }
                    case (byte)'u':
                        {
                            if (i >= end || raw[i] != (byte)'{')
                            {
                                throw Error("Missing '{' in '\\u{...}' escape.", token.Line, token.Column);
                            }
                            i++;
                            uint codePoint = 0;
                            var digits = 0;
                            while (i < end && raw[i] != (byte)'}')
                            {
                                if (!TryHexDigit(raw[i], out var hd))
                                {
                                    throw Error("Invalid hexadecimal digit in '\\u{...}' escape.", token.Line, token.Column);
                                }
                                codePoint = (codePoint << 4) | (uint)hd;
                                digits++;
                                if (codePoint > 0x10FFFF)
                                {
                                    throw Error("UTF-8 code point too large.", token.Line, token.Column);
                                }
                                i++;
                            }
                            if (digits == 0 || i >= end || raw[i] != (byte)'}')
                            {
                                throw Error("Invalid '\\u{...}' escape.", token.Line, token.Column);
                            }
                            i++;
                            AppendUtf8CodePoint(bytes, codePoint);
                            break;
                        }
                    default:
                        {
                            if (IsDigit(esc))
                            {
                                var dec = esc - (byte)'0';
                                for (var d = 0; d < 2 && i < end && IsDigit(raw[i]); d++)
                                {
                                    dec = dec * 10 + (raw[i++] - (byte)'0');
                                }
                                if (dec > 255)
                                {
                                    throw Error("Decimal escape too large (> 255).", token.Line, token.Column);
                                }
                                bytes.Add((byte)dec);
                            }
                            else
                            {
                                throw Error($"Invalid escape sequence '\\{(char)esc}'.", token.Line, token.Column);
                            }
                            break;
                        }
                }
            }

            return LuaUtf8Bytes.FromBytes(bytes.ToArray());
        }

        static void AppendUtf8CodePoint(System.Collections.Generic.List<byte> dst, uint cp)
        {
            if (cp <= 0x7F)
            {
                dst.Add((byte)cp);
            }
            else if (cp <= 0x7FF)
            {
                dst.Add((byte)(0xC0 | (cp >> 6)));
                dst.Add((byte)(0x80 | (cp & 0x3F)));
            }
            else if (cp <= 0xFFFF)
            {
                dst.Add((byte)(0xE0 | (cp >> 12)));
                dst.Add((byte)(0x80 | ((cp >> 6) & 0x3F)));
                dst.Add((byte)(0x80 | (cp & 0x3F)));
            }
            else
            {
                dst.Add((byte)(0xF0 | (cp >> 18)));
                dst.Add((byte)(0x80 | ((cp >> 12) & 0x3F)));
                dst.Add((byte)(0x80 | ((cp >> 6) & 0x3F)));
                dst.Add((byte)(0x80 | (cp & 0x3F)));
            }
        }

        // 数値リテラルをスキャン（16進整数/浮動小数点・10進・指数・Int64 溢れ時の float 昇格に対応）
        Token ReadNumber(int start, int line, int col)
        {
            var isFloat = false;
            var isHex = false;

            if (_source[_pos] == (byte)'0' && _pos + 1 < _source.Length && (_source[_pos + 1] == (byte)'x' || _source[_pos + 1] == (byte)'X'))
            {
                isHex = true;
                Advance();
                Advance();
                var hexDigits = 0;
                while (_pos < _source.Length && IsHexDigit(_source[_pos]))
                {
                    Advance();
                    hexDigits++;
                }

                // 16 進小数点（".." 連結演算子でない単独 '.'）
                if (_pos < _source.Length && _source[_pos] == (byte)'.' && (_pos + 1 >= _source.Length || _source[_pos + 1] != (byte)'.'))
                {
                    isFloat = true;
                    Advance();
                    while (_pos < _source.Length && IsHexDigit(_source[_pos]))
                    {
                        Advance();
                        hexDigits++;
                    }
                }

                if (hexDigits == 0)
                {
                    throw Error("Malformed hexadecimal number.", line, col);
                }

                // 16 進 2 進指数（p / P）
                if (_pos < _source.Length && (_source[_pos] == (byte)'p' || _source[_pos] == (byte)'P'))
                {
                    isFloat = true;
                    Advance();
                    if (_pos < _source.Length && (_source[_pos] == (byte)'+' || _source[_pos] == (byte)'-'))
                    {
                        Advance();
                    }

                    var expDigits = 0;
                    while (_pos < _source.Length && IsDigit(_source[_pos]))
                    {
                        Advance();
                        expDigits++;
                    }

                    if (expDigits == 0)
                    {
                        throw Error("Malformed exponent in hexadecimal literal.", line, col);
                    }
                }

                return new Token(isFloat ? TokenKind.Number : TokenKind.Integer, start, _pos - start, line, col);
            }

            while (_pos < _source.Length && IsDigit(_source[_pos]))
            {
                Advance();
            }

            // ".." (連結演算子) ではなく単独の '.' のときだけ小数点として読む
            if (_pos < _source.Length && _source[_pos] == (byte)'.' && (_pos + 1 >= _source.Length || _source[_pos + 1] != (byte)'.'))
            {
                isFloat = true;
                Advance();
                while (_pos < _source.Length && IsDigit(_source[_pos]))
                {
                    Advance();
                }
            }

            if (!isHex && _pos < _source.Length && (_source[_pos] == (byte)'e' || _source[_pos] == (byte)'E'))
            {
                isFloat = true;
                Advance();
                if (_pos < _source.Length && (_source[_pos] == (byte)'+' || _source[_pos] == (byte)'-'))
                {
                    Advance();
                }

                var expDigits = 0;
                while (_pos < _source.Length && IsDigit(_source[_pos]))
                {
                    Advance();
                    expDigits++;
                }

                if (expDigits == 0)
                {
                    throw Error("Malformed exponent in numeric literal.", line, col);
                }
            }

            var len = _pos - start;
            if (!isFloat)
            {
                // Lua 5.5: Int64 に収まらない整数リテラルは自動で浮動小数点へ昇格
                var text = Encoding.UTF8.GetString(_source, start, len);
                if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    isFloat = true;
                }
            }

            return new Token(isFloat ? TokenKind.Number : TokenKind.Integer, start, len, line, col);
        }

        Token ReadQuotedString(int start, int line, int col, byte quote)
        {
            Advance();
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == quote)
                {
                    Advance();
                    return new Token(TokenKind.String, start, _pos - start, line, col);
                }

                if (c == (byte)'\n' || c == (byte)'\r')
                {
                    throw Error($"unfinished string {FormatNearSlice(start, _pos)}", line, col);
                }

                if (c == (byte)'\\')
                {
                    Advance();
                    if (_pos >= _source.Length)
                    {
                        throw Error("unfinished string near <eof>", line, col);
                    }

                    var esc = _source[_pos];
                    switch (esc)
                    {
                        case (byte)'a':
                        case (byte)'b':
                        case (byte)'f':
                        case (byte)'n':
                        case (byte)'r':
                        case (byte)'t':
                        case (byte)'v':
                        case (byte)'\\':
                        case (byte)'"':
                        case (byte)'\'':
                            Advance();
                            break;

                        case (byte)'\n':
                        case (byte)'\r':
                            AdvanceNewline();
                            break;

                        case (byte)'z':
                            // \z: 後続の空白・改行をすべて読み飛ばす（Lua 5.2+ 仕様）
                            Advance();
                            while (_pos < _source.Length && IsWhitespace(_source[_pos]))
                            {
                                if (_source[_pos] == (byte)'\n' || _source[_pos] == (byte)'\r')
                                {
                                    AdvanceNewline();
                                }
                                else
                                {
                                    Advance();
                                }
                            }
                            break;

                        case (byte)'x':
                            Advance();
                            for (var k = 0; k < 2; k++)
                            {
                                if (_pos >= _source.Length)
                                {
                                    throw Error($"hexadecimal digit expected {FormatNearSlice(start, _pos)}", line, col);
                                }
                                if (!IsHexDigit(_source[_pos]))
                                {
                                    Advance();
                                    throw Error($"hexadecimal digit expected {FormatNearSlice(start, _pos)}", line, col);
                                }
                                Advance();
                            }
                            break;

                        case (byte)'u':
                            {
                                Advance();
                                if (_pos >= _source.Length)
                                {
                                    throw Error($"missing '{{' {FormatNearSlice(start, _pos)}", line, col);
                                }
                                if (_source[_pos] != (byte)'{')
                                {
                                    Advance();
                                    throw Error($"missing '{{' {FormatNearSlice(start, _pos)}", line, col);
                                }
                                Advance();

                                if (_pos >= _source.Length)
                                {
                                    throw Error($"hexadecimal digit expected {FormatNearSlice(start, _pos)}", line, col);
                                }
                                if (!TryHexDigit(_source[_pos], out _))
                                {
                                    Advance();
                                    throw Error($"hexadecimal digit expected {FormatNearSlice(start, _pos)}", line, col);
                                }

                                uint cp = 0;
                                while (_pos < _source.Length && TryHexDigit(_source[_pos], out var hd))
                                {
                                    Advance();
                                    cp = (cp << 4) | (uint)hd;
                                    if (cp > 0x10FFFF)
                                    {
                                        throw Error($"UTF-8 value too large {FormatNearSlice(start, _pos)}", line, col);
                                    }
                                }

                                if (_pos >= _source.Length)
                                {
                                    throw Error($"missing '}}' {FormatNearSlice(start, _pos)}", line, col);
                                }
                                if (_source[_pos] != (byte)'}')
                                {
                                    Advance();
                                    throw Error($"missing '}}' {FormatNearSlice(start, _pos)}", line, col);
                                }
                                Advance();
                                break;
                            }

                        default:
                            if (IsDigit(esc))
                            {
                                var dec = 0;
                                for (var d = 0; d < 3 && _pos < _source.Length && IsDigit(_source[_pos]); d++)
                                {
                                    dec = dec * 10 + (_source[_pos] - (byte)'0');
                                    Advance();
                                }
                                if (dec > 255)
                                {
                                    if (_pos < _source.Length) { Advance(); }
                                    throw Error($"decimal escape too large {FormatNearSlice(start, _pos)}", line, col);
                                }
                            }
                            else
                            {
                                Advance();
                                throw Error($"invalid escape sequence {FormatNearSlice(start, _pos)}", line, col);
                            }
                            break;
                    }
                    continue;
                }

                Advance();
            }

            throw Error("unfinished string near <eof>", line, col);
        }

        string FormatNearSlice(int start, int endPos)
        {
            var len = Math.Max(0, endPos - start);
            if (len > 40)
            {
                start = endPos - 40;
                len = 40;
            }
            var text = LuaUtf8Bytes.FromBytes(new ReadOnlySpan<byte>(_source, start, len));
            return $"near '{text}'";
        }

        // [=*[ の開きブラケットか判定し、'=' の個数を返す
        bool TryMatchLongBracketOpen(out int eqCount)
        {
            eqCount = 0;
            var idx = _pos + 1;
            while (idx < _source.Length && _source[idx] == (byte)'=')
            {
                eqCount++;
                idx++;
            }

            if (idx < _source.Length && _source[idx] == (byte)'[')
            {
                return true;
            }

            eqCount = 0;
            return false;
        }

        // 対応する ]=*] まで読み進める（長文字列・ブロックコメント共通）
        void ReadLongBracketBody(int eqCount, int startLine, int startCol, bool isComment)
        {
            Advance();
            for (var i = 0; i < eqCount; i++) { Advance(); }
            Advance();

            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == (byte)'\n' || c == (byte)'\r')
                {
                    AdvanceNewline();
                    continue;
                }

                if (c == (byte)']')
                {
                    var idx = _pos + 1;
                    var matchedEq = 0;
                    while (idx < _source.Length && _source[idx] == (byte)'=' && matchedEq < eqCount)
                    {
                        matchedEq++;
                        idx++;
                    }

                    if (matchedEq == eqCount && idx < _source.Length && _source[idx] == (byte)']')
                    {
                        var closeLen = eqCount + 2;
                        for (var i = 0; i < closeLen; i++) { Advance(); }
                        return;
                    }
                }

                Advance();
            }

            throw Error(isComment ? "unfinished long comment near <eof>" : "unfinished long string near <eof>", startLine, startCol);
        }
    }
}
