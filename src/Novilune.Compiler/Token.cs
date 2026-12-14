namespace Novilune.Compiler
{
    public enum TokenKind : byte
    {
        EndOfFile = 0,

        // Identifiers & Literals
        Identifier,
        Integer,
        Number,
        String,

        // Keywords
        And,
        Break,
        Do,
        Else,
        ElseIf,
        End,
        False,
        For,
        Function,
        Goto,
        If,
        In,
        Local,
        Nil,
        Not,
        Or,
        Repeat,
        Return,
        Then,
        True,
        Until,
        While,

        // Operators
        Plus,           // +
        Minus,          // -
        Star,           // *
        Slash,          // /
        DoubleSlash,    // //
        Percent,        // %
        Caret,          // ^
        Hash,           // #
        Dot,            // .
        DotDot,         // ..
        DotDotDot,      // ...
        Colon,          // :
        DoubleColon,    // ::
        EqualEqual,     // ==
        TildeEqual,     // ~=
        Less,           // <
        LessEqual,      // <=
        Greater,        // >
        GreaterEqual,   // >=
        Assign,         // =
        BitwiseAnd,     // &
        BitwiseOr,      // |
        BitwiseXor,     // ~
        BitwiseShiftLeft,  // <<
        BitwiseShiftRight, // >>

        // Punctuation
        LeftParen,      // (
        RightParen,     // )
        LeftBrace,      // {
        RightBrace,     // }
        LeftBracket,    // [
        RightBracket,   // ]
        Comma,          // ,
        Semicolon,      // ;
    }

    /// <summary>
    /// Lightweight value-type token pointing directly to a slice of the UTF-8 source buffer.
    /// </summary>
    public readonly struct Token
    {
        public readonly TokenKind Kind;
        public readonly int Start;
        public readonly int Length;
        public readonly int Line;
        public readonly int Column;

        public Token(TokenKind kind, int start, int length, int line, int column)
        {
            Kind = kind;
            Start = start;
            Length = length;
            Line = line;
            Column = column;
        }

        public override string ToString() => $"{Kind} ({Line}:{Column}, len={Length})";
    }
}
