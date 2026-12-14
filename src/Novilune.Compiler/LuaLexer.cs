using System;
using System.Text;

namespace Novilune.Compiler
{
    /// <summary>
    /// UTF-8 バイト列を直接走査する Pull 型の Lua 5.5 字句解析器（Lexer）。
    /// - LuaLexer.cs          : コア状態・トークン切り出し・コメント読み飛ばし
    /// - LuaLexer.Literals.cs : 数値・文字列リテラルの読み取りと値変換
    /// - LuaLexer.Keywords.cs : 予約語の分類
    /// </summary>
    public sealed partial class LuaLexer
    {
        readonly byte[] _source;
        readonly string _sourceName;
        int _pos;
        int _line = 1;
        int _column = 1;

        public LuaLexer(byte[] utf8Source, string sourceName = "<chunk>")
        {
            _source = utf8Source ?? throw new ArgumentNullException(nameof(utf8Source));
            _sourceName = sourceName ?? "<chunk>";
        }

        public LuaLexer(string source, string sourceName = "<chunk>")
            : this(LuaUtf8Bytes.GetBytes(source ?? throw new ArgumentNullException(nameof(source))), sourceName)
        {
        }

        public string SourceName => _sourceName;

        // トークンが指す元ソースの UTF-8 スライスを取得
        public ReadOnlySpan<byte> GetSlice(Token token)
            => new(_source, token.Start, token.Length);

        // トークン文字列を C# string として取得（識別子や数値パース時に使用）
        public string GetText(Token token)
            => Encoding.UTF8.GetString(_source, token.Start, token.Length);

        /// <summary>
        /// 次のトークンを 1 つ切り出して返す。末尾なら EndOfFile。
        /// </summary>
        public Token NextToken()
        {
            SkipWhitespaceAndComments();

            if (_pos >= _source.Length)
            {
                return new Token(TokenKind.EndOfFile, _pos, 0, _line, _column);
            }

            var start = _pos;
            var line = _line;
            var col = _column;
            var c = _source[_pos];

            // 識別子または予約語
            if (IsIdentStart(c))
            {
                Advance();
                while (_pos < _source.Length && IsIdentPart(_source[_pos]))
                {
                    Advance();
                }

                var len = _pos - start;
                var kw = ClassifyKeyword(new ReadOnlySpan<byte>(_source, start, len));
                return new Token(kw, start, len, line, col);
            }

            // 数値リテラル（先頭が数字、または ".5" のような小数点始まり）
            if (IsDigit(c) || (c == (byte)'.' && _pos + 1 < _source.Length && IsDigit(_source[_pos + 1])))
            {
                return ReadNumber(start, line, col);
            }

            // 引用符文字列 ("..." / '...')
            if (c == (byte)'"' || c == (byte)'\'')
            {
                return ReadQuotedString(start, line, col, c);
            }

            // 長文字列 ([[ ... ]] / [=[ ... ]=])
            if (c == (byte)'[' && TryMatchLongBracketOpen(out var eqCount))
            {
                ReadLongBracketBody(eqCount, line, col, isComment: false);
                return new Token(TokenKind.String, start, _pos - start, line, col);
            }

            // 演算子・記号類
            Advance();
            switch (c)
            {
                case (byte)'+': return new Token(TokenKind.Plus, start, 1, line, col);
                case (byte)'-': return new Token(TokenKind.Minus, start, 1, line, col);
                case (byte)'*': return new Token(TokenKind.Star, start, 1, line, col);
                case (byte)'%': return new Token(TokenKind.Percent, start, 1, line, col);
                case (byte)'^': return new Token(TokenKind.Caret, start, 1, line, col);
                case (byte)'|': return new Token(TokenKind.BitwiseOr, start, 1, line, col);
                case (byte)'&': return new Token(TokenKind.BitwiseAnd, start, 1, line, col);
                case (byte)'#': return new Token(TokenKind.Hash, start, 1, line, col);
                case (byte)'(': return new Token(TokenKind.LeftParen, start, 1, line, col);
                case (byte)')': return new Token(TokenKind.RightParen, start, 1, line, col);
                case (byte)'{': return new Token(TokenKind.LeftBrace, start, 1, line, col);
                case (byte)'}': return new Token(TokenKind.RightBrace, start, 1, line, col);
                case (byte)'[': return new Token(TokenKind.LeftBracket, start, 1, line, col);
                case (byte)']': return new Token(TokenKind.RightBracket, start, 1, line, col);
                case (byte)',': return new Token(TokenKind.Comma, start, 1, line, col);
                case (byte)';': return new Token(TokenKind.Semicolon, start, 1, line, col);

                case (byte)'.':
                    if (Match((byte)'.'))
                    {
                        if (Match((byte)'.')) { return new Token(TokenKind.DotDotDot, start, 3, line, col); }
                        return new Token(TokenKind.DotDot, start, 2, line, col);
                    }
                    return new Token(TokenKind.Dot, start, 1, line, col);

                case (byte)':':
                    if (Match((byte)':')) { return new Token(TokenKind.DoubleColon, start, 2, line, col); }
                    return new Token(TokenKind.Colon, start, 1, line, col);

                case (byte)'/':
                    if (Match((byte)'/')) { return new Token(TokenKind.DoubleSlash, start, 2, line, col); }
                    return new Token(TokenKind.Slash, start, 1, line, col);

                case (byte)'=':
                    if (Match((byte)'=')) { return new Token(TokenKind.EqualEqual, start, 2, line, col); }
                    return new Token(TokenKind.Assign, start, 1, line, col);

                case (byte)'~':
                    // ~= なら不等比較、単独の ~ は単項 NOT / 二項 XOR 共通トークン
                    if (Match((byte)'=')) { return new Token(TokenKind.TildeEqual, start, 2, line, col); }
                    return new Token(TokenKind.BitwiseXor, start, 1, line, col);

                case (byte)'<':
                    if (Match((byte)'=')) { return new Token(TokenKind.LessEqual, start, 2, line, col); }
                    if (Match((byte)'<')) { return new Token(TokenKind.BitwiseShiftLeft, start, 2, line, col); }
                    return new Token(TokenKind.Less, start, 1, line, col);

                case (byte)'>':
                    if (Match((byte)'=')) { return new Token(TokenKind.GreaterEqual, start, 2, line, col); }
                    if (Match((byte)'>')) { return new Token(TokenKind.BitwiseShiftRight, start, 2, line, col); }
                    return new Token(TokenKind.Greater, start, 1, line, col);

                default:
                    throw Error($"Unexpected character '{(char)c}' (0x{c:X2}).", line, col);
            }
        }

        // 空白・改行・単行コメント(--)・ブロックコメント(--[[...]])を読み飛ばす
        void SkipWhitespaceAndComments()
        {
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == (byte)' ' || c == (byte)'\t' || c == (byte)'\v' || c == (byte)'\f')
                {
                    Advance();
                    continue;
                }

                if (c == (byte)'\n' || c == (byte)'\r')
                {
                    AdvanceNewline();
                    continue;
                }

                if (c == (byte)'-' && _pos + 1 < _source.Length && _source[_pos + 1] == (byte)'-')
                {
                    var commentLine = _line;
                    var commentCol = _column;
                    Advance();
                    Advance();

                    if (_pos < _source.Length && _source[_pos] == (byte)'[' && TryMatchLongBracketOpen(out var eqCount))
                    {
                        ReadLongBracketBody(eqCount, commentLine, commentCol, isComment: true);
                    }
                    else
                    {
                        while (_pos < _source.Length && _source[_pos] != (byte)'\n' && _source[_pos] != (byte)'\r')
                        {
                            Advance();
                        }
                    }
                    continue;
                }

                break;
            }
        }

        void Advance()
        {
            _pos++;
            _column++;
        }

        // \r\n / \n\r / \r / \n をすべて 1 行としてカウント
        void AdvanceNewline()
        {
            var first = _source[_pos++];
            if (_pos < _source.Length && ((first == (byte)'\r' && _source[_pos] == (byte)'\n') || (first == (byte)'\n' && _source[_pos] == (byte)'\r')))
            {
                _pos++;
            }

            _line++;
            _column = 1;
        }

        bool Match(byte expected)
        {
            if (_pos < _source.Length && _source[_pos] == expected)
            {
                Advance();
                return true;
            }

            return false;
        }

        LuaCompileException Error(string message, int line, int col)
            => new(message, _sourceName, line, col);

        static bool IsWhitespace(byte b)
            => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\n' || b == (byte)'\r' || b == (byte)'\v' || b == (byte)'\f';

        static bool IsDigit(byte b) => b >= (byte)'0' && b <= (byte)'9';

        static bool IsHexDigit(byte b)
            => (b >= (byte)'0' && b <= (byte)'9')
            || (b >= (byte)'a' && b <= (byte)'f')
            || (b >= (byte)'A' && b <= (byte)'F');

        static bool TryHexDigit(byte b, out int value)
        {
            if (b >= (byte)'0' && b <= (byte)'9') { value = b - (byte)'0'; return true; }
            if (b >= (byte)'a' && b <= (byte)'f') { value = b - (byte)'a' + 10; return true; }
            if (b >= (byte)'A' && b <= (byte)'F') { value = b - (byte)'A' + 10; return true; }
            value = 0;
            return false;
        }

        static bool IsIdentStart(byte b)
            => (b >= (byte)'a' && b <= (byte)'z')
            || (b >= (byte)'A' && b <= (byte)'Z')
            || b == (byte)'_';

        static bool IsIdentPart(byte b)
            => IsIdentStart(b) || IsDigit(b);
    }
}
