using System.Collections.Generic;

namespace Novilune.Compiler
{
    // 式の Pratt パース、PrefixExpr 連鎖、テーブルコンストラクタ・関数本体パース担当
    public sealed partial class LuaParser
    {
        // 優先順位 minPrecedence 以上の二項演算子をまとめて 1 つの式として読む（Pratt Parsing）
        Expr ParseExpr(int minPrecedence = 1)
        {
            EnterSyntaxDepth(_current);
            try
            {
                var left = ParsePrefixOrPrimaryExpr();

                while (TryGetBinaryOp(_current.Kind, out var op, out var prec, out var isRightAssoc)
                    && prec >= minPrecedence)
                {
                    var opTok = Advance();
                    // 右結合（^, ..）は同じ優先度で再帰し、左結合は +1 で再帰する
                    var nextMinPrec = isRightAssoc ? prec : prec + 1;
                    var right = ParseExpr(nextMinPrec);
                    left = new BinaryExpr(op, left, right, opTok.Line, opTok.Column);
                }

                return left;
            }
            finally
            {
                LeaveSyntaxDepth();
            }
        }

        // リテラル・単項演算子・テーブルリテラル・無名関数・PrefixExpr のパース
        Expr ParsePrefixOrPrimaryExpr()
        {
            var tok = _current;
            switch (tok.Kind)
            {
                case TokenKind.Nil:
                    Advance();
                    return new NilLiteralExpr(tok.Line, tok.Column);

                case TokenKind.True:
                    Advance();
                    return new BoolLiteralExpr(true, tok.Line, tok.Column);

                case TokenKind.False:
                    Advance();
                    return new BoolLiteralExpr(false, tok.Line, tok.Column);

                case TokenKind.Integer:
                    Advance();
                    return new IntLiteralExpr(_lexer.ParseInteger(tok), tok.Line, tok.Column);

                case TokenKind.Number:
                    Advance();
                    return new NumberLiteralExpr(_lexer.ParseNumber(tok), tok.Line, tok.Column);

                case TokenKind.String:
                    Advance();
                    return new StringLiteralExpr(_lexer.ParseString(tok), tok.Line, tok.Column);

                case TokenKind.DotDotDot:
                    Advance();
                    return new VarargExpr(tok.Line, tok.Column);

                case TokenKind.Minus:
                    {
                        Advance();
                        // 単項優先度(11) < べき乗(12) なので -2 ^ 2 は -(2 ^ 2) = -4 になる
                        var operand = ParseExpr(UnaryPrecedence);
                        return new UnaryExpr(UnaryOp.Negate, operand, tok.Line, tok.Column);
                    }

                case TokenKind.Not:
                    {
                        Advance();
                        var operand = ParseExpr(UnaryPrecedence);
                        return new UnaryExpr(UnaryOp.Not, operand, tok.Line, tok.Column);
                    }

                case TokenKind.Hash:
                    {
                        Advance();
                        var operand = ParseExpr(UnaryPrecedence);
                        return new UnaryExpr(UnaryOp.Length, operand, tok.Line, tok.Column);
                    }

                case TokenKind.BitwiseXor:
                    {
                        // 単項位置の ~ はビット反転（BitwiseNot）
                        Advance();
                        var operand = ParseExpr(UnaryPrecedence);
                        return new UnaryExpr(UnaryOp.BitwiseNot, operand, tok.Line, tok.Column);
                    }

                case TokenKind.LeftBrace:
                    return ParseTableConstructor();

                case TokenKind.Function:
                    Advance();
                    return ParseFunctionBody(tok.Line, tok.Column);

                case TokenKind.Identifier:
                case TokenKind.LeftParen:
                    return ParsePrefixExpr();

                default:
                    throw Error($"Unexpected token '{tok.Kind}' in expression.", tok);
            }
        }

        // 識別子または (expr) に続く .field / [index] / :method(...) / f(...) / f"s" / f{...} を連鎖パース
        Expr ParsePrefixExpr()
        {
            Expr expr;
            if (_current.Kind == TokenKind.LeftParen)
            {
                var openTok = Advance();
                var inner = ParseExpr();
                Expect(TokenKind.RightParen);
                // 括弧を ParenExpr として残し、(f()) の多値切り詰めをコンパイラ側で判定する
                expr = new ParenExpr(inner, openTok.Line, openTok.Column);
            }
            else if (_current.Kind == TokenKind.Identifier)
            {
                var idTok = Advance();
                expr = new IdentifierExpr(_lexer.GetText(idTok), idTok.Line, idTok.Column);
            }
            else
            {
                throw Error($"unexpected symbol near '{_current.Kind}' (expected identifier or '(').", _current);
            }

            while (true)
            {
                if (_current.Kind == TokenKind.Dot)
                {
                    Advance();
                    var fieldTok = Expect(TokenKind.Identifier);
                    expr = new FieldAccessExpr(expr, _lexer.GetText(fieldTok), fieldTok.Line, fieldTok.Column);
                }
                else if (_current.Kind == TokenKind.LeftBracket)
                {
                    var bracketTok = Advance();
                    var index = ParseExpr();
                    Expect(TokenKind.RightBracket);
                    expr = new IndexAccessExpr(expr, index, bracketTok.Line, bracketTok.Column);
                }
                else if (_current.Kind == TokenKind.Colon)
                {
                    Advance();
                    var methodTok = Expect(TokenKind.Identifier);
                    var methodName = _lexer.GetText(methodTok);
                    var args = ParseCallArguments();
                    expr = new MethodCallExpr(expr, methodName, args, methodTok.Line, methodTok.Column);
                }
                else if (_current.Kind == TokenKind.LeftParen
                    || _current.Kind == TokenKind.String
                    || _current.Kind == TokenKind.LeftBrace)
                {
                    var callTok = _current;
                    var args = ParseCallArguments();
                    expr = new CallExpr(expr, args, callTok.Line, callTok.Column);
                }
                else
                {
                    break;
                }
            }

            return expr;
        }

        // 関数呼び出し引数: (a, b) / "str" / { ... } の 3 パターンを統一処理
        IReadOnlyList<Expr> ParseCallArguments()
        {
            if (_current.Kind == TokenKind.LeftParen)
            {
                Advance();
                var args = new List<Expr>();
                if (_current.Kind != TokenKind.RightParen)
                {
                    ParseExprList(args);
                }
                Expect(TokenKind.RightParen);
                return args;
            }

            if (_current.Kind == TokenKind.String)
            {
                var strTok = Advance();
                Expr arg = new StringLiteralExpr(_lexer.ParseString(strTok), strTok.Line, strTok.Column);
                return new[] { arg };
            }

            if (_current.Kind == TokenKind.LeftBrace)
            {
                Expr tableArg = ParseTableConstructor();
                return new[] { tableArg };
            }

            throw Error($"expected function call arguments ('(', string, or '{{'), found '{_current.Kind}'.", _current);
        }

        // テーブルコンストラクタ { 1, a = 2, [k] = v; }
        TableConstructorExpr ParseTableConstructor()
        {
            var openTok = Expect(TokenKind.LeftBrace);
            var fields = new List<TableField>();

            while (_current.Kind != TokenKind.RightBrace)
            {
                var fieldStart = _current;
                if (_current.Kind == TokenKind.LeftBracket)
                {
                    Advance();
                    var key = ParseExpr();
                    Expect(TokenKind.RightBracket);
                    Expect(TokenKind.Assign);
                    var val = ParseExpr();
                    fields.Add(new TableField(TableFieldKind.Indexed, null, key, val, fieldStart.Line, fieldStart.Column));
                }
                else if (_current.Kind == TokenKind.Identifier && _peek.Kind == TokenKind.Assign)
                {
                    var nameTok = Advance();
                    Advance(); // '='
                    var val = ParseExpr();
                    fields.Add(new TableField(TableFieldKind.Named, _lexer.GetText(nameTok), null, val, nameTok.Line, nameTok.Column));
                }
                else
                {
                    var val = ParseExpr();
                    fields.Add(new TableField(TableFieldKind.Positional, null, null, val, fieldStart.Line, fieldStart.Column));
                }

                if (_current.Kind == TokenKind.Comma || _current.Kind == TokenKind.Semicolon)
                {
                    Advance();
                }
                else
                {
                    break;
                }
            }

            Expect(TokenKind.RightBrace);
            return new TableConstructorExpr(fields, openTok.Line, openTok.Column);
        }

        FunctionExpr ParseFunctionBody(int line, int column, bool prependSelf = false)
        {
            Expect(TokenKind.LeftParen);
            var parameters = new List<string>();
            var isVararg = false;
            string? varargName = null;

            if (prependSelf)
            {
                parameters.Add("self");
            }

            if (_current.Kind != TokenKind.RightParen)
            {
                while (true)
                {
                    if (_current.Kind == TokenKind.DotDotDot)
                    {
                        Advance();
                        isVararg = true;
                        // Lua 5.5 名前付き可変長引数テーブル: function f(a, ...args)
                        if (_current.Kind == TokenKind.Identifier)
                        {
                            var varargTok = Advance();
                            varargName = _lexer.GetText(varargTok);
                        }
                        break;
                    }

                    var paramTok = Expect(TokenKind.Identifier);
                    parameters.Add(_lexer.GetText(paramTok));

                    if (_current.Kind == TokenKind.Comma)
                    {
                        Advance();
                        continue;
                    }

                    break;
                }
            }

            Expect(TokenKind.RightParen);
            var body = ParseBlock();
            Expect(TokenKind.End);
            return new FunctionExpr(parameters, body, line, column, isVararg, varargName);
        }

        void ParseExprList(List<Expr> destination)
        {
            destination.Add(ParseExpr());
            while (_current.Kind == TokenKind.Comma)
            {
                Advance();
                destination.Add(ParseExpr());
            }
        }

        // Lua 5.5 二項演算子の優先順位表（数値が大きいほど結合が強い）
        static bool TryGetBinaryOp(TokenKind kind, out BinaryOp op, out int precedence, out bool isRightAssoc)
        {
            isRightAssoc = false;
            switch (kind)
            {
                case TokenKind.Or: op = BinaryOp.Or; precedence = 1; return true;
                case TokenKind.And: op = BinaryOp.And; precedence = 2; return true;
                case TokenKind.EqualEqual: op = BinaryOp.Equal; precedence = 3; return true;
                case TokenKind.TildeEqual: op = BinaryOp.NotEqual; precedence = 3; return true;
                case TokenKind.Less: op = BinaryOp.LessThan; precedence = 3; return true;
                case TokenKind.LessEqual: op = BinaryOp.LessThanOrEqual; precedence = 3; return true;
                case TokenKind.Greater: op = BinaryOp.GreaterThan; precedence = 3; return true;
                case TokenKind.GreaterEqual: op = BinaryOp.GreaterThanOrEqual; precedence = 3; return true;
                case TokenKind.BitwiseOr: op = BinaryOp.BitwiseOr; precedence = 4; return true;
                case TokenKind.BitwiseXor: op = BinaryOp.BitwiseXor; precedence = 5; return true;
                case TokenKind.BitwiseAnd: op = BinaryOp.BitwiseAnd; precedence = 6; return true;
                case TokenKind.BitwiseShiftLeft: op = BinaryOp.ShiftLeft; precedence = 7; return true;
                case TokenKind.BitwiseShiftRight: op = BinaryOp.ShiftRight; precedence = 7; return true;
                case TokenKind.DotDot: op = BinaryOp.Concat; precedence = 8; isRightAssoc = true; return true;
                case TokenKind.Plus: op = BinaryOp.Add; precedence = 9; return true;
                case TokenKind.Minus: op = BinaryOp.Subtract; precedence = 9; return true;
                case TokenKind.Star: op = BinaryOp.Multiply; precedence = 10; return true;
                case TokenKind.Slash: op = BinaryOp.Divide; precedence = 10; return true;
                case TokenKind.DoubleSlash: op = BinaryOp.FloorDivide; precedence = 10; return true;
                case TokenKind.Percent: op = BinaryOp.Modulo; precedence = 10; return true;
                case TokenKind.Caret: op = BinaryOp.Power; precedence = 12; isRightAssoc = true; return true;
                default: op = default; precedence = 0; return false;
            }
        }
    }
}
