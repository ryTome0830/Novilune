using System;

namespace Novilune.Compiler
{
    // 識別子スライスを Lua 予約語へ高速分類するテーブル
    public sealed partial class LuaLexer
    {
        static TokenKind ClassifyKeyword(ReadOnlySpan<byte> s)
        {
            switch (s.Length)
            {
                case 2:
                    if (EqualsAscii(s, "do")) return TokenKind.Do;
                    if (EqualsAscii(s, "if")) return TokenKind.If;
                    if (EqualsAscii(s, "in")) return TokenKind.In;
                    if (EqualsAscii(s, "or")) return TokenKind.Or;
                    break;
                case 3:
                    if (EqualsAscii(s, "and")) return TokenKind.And;
                    if (EqualsAscii(s, "end")) return TokenKind.End;
                    if (EqualsAscii(s, "for")) return TokenKind.For;
                    if (EqualsAscii(s, "nil")) return TokenKind.Nil;
                    if (EqualsAscii(s, "not")) return TokenKind.Not;
                    break;
                case 4:
                    if (EqualsAscii(s, "else")) return TokenKind.Else;
                    if (EqualsAscii(s, "goto")) return TokenKind.Goto;
                    if (EqualsAscii(s, "then")) return TokenKind.Then;
                    if (EqualsAscii(s, "true")) return TokenKind.True;
                    break;
                case 5:
                    if (EqualsAscii(s, "break")) return TokenKind.Break;
                    if (EqualsAscii(s, "false")) return TokenKind.False;
                    if (EqualsAscii(s, "local")) return TokenKind.Local;
                    if (EqualsAscii(s, "until")) return TokenKind.Until;
                    if (EqualsAscii(s, "while")) return TokenKind.While;
                    break;
                case 6:
                    if (EqualsAscii(s, "elseif")) return TokenKind.ElseIf;
                    if (EqualsAscii(s, "repeat")) return TokenKind.Repeat;
                    if (EqualsAscii(s, "return")) return TokenKind.Return;
                    break;
                case 8:
                    if (EqualsAscii(s, "function")) return TokenKind.Function;
                    break;
            }

            return TokenKind.Identifier;
        }

        static bool EqualsAscii(ReadOnlySpan<byte> span, string ascii)
        {
            if (span.Length != ascii.Length) { return false; }

            for (var i = 0; i < span.Length; i++)
            {
                if (span[i] != (byte)ascii[i]) { return false; }
            }

            return true;
        }
    }
}
