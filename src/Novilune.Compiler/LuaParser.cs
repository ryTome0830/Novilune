using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    /// <summary>
    /// 再帰下降（文）＋ Pratt Parsing（式）による Lua 5.5 構文解析器（Parser）。
    /// - LuaParser.cs             : ブロック・各種文のパース、トークン操作
    /// - LuaParser.Expressions.cs : 式の優先順位パース、PrefixExpr、テーブル／関数本体
    /// </summary>
    public sealed partial class LuaParser
    {
        const int UnaryPrecedence = 11;
        const int MaxSyntaxDepth = 200; // 本家 Lua LUAI_MAXCCALLS=200 と同等のネスト上限（スタック枯渇防御）

        readonly LuaLexer _lexer;
        Token _current; // 現在見ているトークン
        Token _peek;    // 1つ先の先読みトークン（テーブルの name = expr 判別などに使用）
        int _syntaxDepth;

        void EnterSyntaxDepth(Token tok)
        {
            if (++_syntaxDepth > MaxSyntaxDepth)
            {
                throw Error("chunk has too many syntax levels (too many C levels).", tok);
            }
        }

        void LeaveSyntaxDepth() => _syntaxDepth--;

        public LuaParser(LuaLexer lexer)
        {
            _lexer = lexer ?? throw new ArgumentNullException(nameof(lexer));
            _current = _lexer.NextToken();
            _peek = _lexer.NextToken();
        }

        public static BlockStmt Parse(string source, string sourceName = "<chunk>")
        {
            var lexer = new LuaLexer(source, sourceName);
            var parser = new LuaParser(lexer);
            return parser.ParseChunk();
        }

        public static BlockStmt Parse(byte[] sourceBytes, string sourceName = "<chunk>")
        {
            var lexer = new LuaLexer(sourceBytes, sourceName);
            var parser = new LuaParser(lexer);
            return parser.ParseChunk();
        }

        public BlockStmt ParseChunk()
        {
            var line = _current.Line;
            var col = _current.Column;
            var block = ParseBlock();
            if (_current.Kind != TokenKind.EndOfFile)
            {
                throw Error($"Unexpected token '{_current.Kind}' at end of chunk.", _current);
            }

            return new BlockStmt(block.Statements, line, col);
        }

        // end / else / elseif / until / EOF まで文を連続パース
        BlockStmt ParseBlock()
        {
            EnterSyntaxDepth(_current);
            try
            {
                var line = _current.Line;
                var col = _current.Column;
                var statements = new List<Stmt>();

                while (!IsBlockTerminator(_current.Kind))
                {
                    if (_current.Kind == TokenKind.Semicolon)
                    {
                        Advance();
                        continue;
                    }

                    // Lua 仕様: return はブロックの最後の文としてのみ許可
                    if (_current.Kind == TokenKind.Return)
                    {
                        statements.Add(ParseReturnStmt());
                        if (_current.Kind == TokenKind.Semicolon) { Advance(); }

                        if (!IsBlockTerminator(_current.Kind))
                        {
                            throw Error("expected end of block after 'return' statement.", _current);
                        }
                        break;
                    }

                    statements.Add(ParseStatement());
                }

                return new BlockStmt(statements, line, col);
            }
            finally
            {
                LeaveSyntaxDepth();
            }
        }

        // 先頭キーワードで文を振り分け（どれにも当てはまらなければ代入または関数呼出文）
        Stmt ParseStatement()
        {
            switch (_current.Kind)
            {
                case TokenKind.Do: return ParseDoStmt();
                case TokenKind.If: return ParseIfStmt();
                case TokenKind.While: return ParseWhileStmt();
                case TokenKind.Repeat: return ParseRepeatStmt();
                case TokenKind.For: return ParseForStmt();
                case TokenKind.Local: return ParseLocalStmt();
                case TokenKind.Function: return ParseFunctionStmt();
                case TokenKind.Break:
                    {
                        var tok = Advance();
                        return new BreakStmt(tok.Line, tok.Column);
                    }
                case TokenKind.Goto:
                    {
                        var tok = Advance();
                        var targetTok = Expect(TokenKind.Identifier);
                        return new GotoStmt(_lexer.GetText(targetTok), tok.Line, tok.Column);
                    }
                case TokenKind.DoubleColon:
                    {
                        var tok = Advance();
                        var labelTok = Expect(TokenKind.Identifier);
                        Expect(TokenKind.DoubleColon);
                        return new LabelStmt(_lexer.GetText(labelTok), tok.Line, tok.Column);
                    }
                default:
                    // Lua 5.5 文脈キーワード `global` 宣言の判別（global * / global none / global a, b / global function）
                    if (IsGlobalDeclStart())
                    {
                        return ParseGlobalStmt();
                    }
                    return ParseExprOrAssignStmt();
            }
        }

        DoStmt ParseDoStmt()
        {
            var tok = Expect(TokenKind.Do);
            var body = ParseBlock();
            Expect(TokenKind.End);
            return new DoStmt(body, tok.Line, tok.Column);
        }

        IfStmt ParseIfStmt()
        {
            var ifTok = Expect(TokenKind.If);
            var branches = new List<IfBranch>();

            var cond = ParseExpr();
            Expect(TokenKind.Then);
            var body = ParseBlock();
            branches.Add(new IfBranch(cond, body));

            while (_current.Kind == TokenKind.ElseIf)
            {
                Advance();
                var elseIfCond = ParseExpr();
                Expect(TokenKind.Then);
                var elseIfBody = ParseBlock();
                branches.Add(new IfBranch(elseIfCond, elseIfBody));
            }

            BlockStmt? elseBody = null;
            if (_current.Kind == TokenKind.Else)
            {
                Advance();
                elseBody = ParseBlock();
            }

            Expect(TokenKind.End);
            return new IfStmt(branches, elseBody, ifTok.Line, ifTok.Column);
        }

        WhileStmt ParseWhileStmt()
        {
            var tok = Expect(TokenKind.While);
            var cond = ParseExpr();
            Expect(TokenKind.Do);
            var body = ParseBlock();
            Expect(TokenKind.End);
            return new WhileStmt(cond, body, tok.Line, tok.Column);
        }

        RepeatStmt ParseRepeatStmt()
        {
            var tok = Expect(TokenKind.Repeat);
            var body = ParseBlock();
            Expect(TokenKind.Until);
            var cond = ParseExpr();
            return new RepeatStmt(body, cond, tok.Line, tok.Column);
        }

        Stmt ParseForStmt()
        {
            var forTok = Expect(TokenKind.For);
            var firstVarTok = Expect(TokenKind.Identifier);
            var firstVarName = _lexer.GetText(firstVarTok);

            // 数値 for: `for i = init, limit [, step] do ... end`
            if (_current.Kind == TokenKind.Assign)
            {
                Advance();
                var init = ParseExpr();
                Expect(TokenKind.Comma);
                var limit = ParseExpr();

                Expr? step = null;
                if (_current.Kind == TokenKind.Comma)
                {
                    Advance();
                    step = ParseExpr();
                }

                Expect(TokenKind.Do);
                var body = ParseBlock();
                Expect(TokenKind.End);
                return new NumericForStmt(firstVarName, init, limit, step, body, forTok.Line, forTok.Column);
            }

            // 汎用 for: `for k, v in explist do ... end`
            var varNames = new List<string> { firstVarName };
            while (_current.Kind == TokenKind.Comma)
            {
                Advance();
                var nextVar = Expect(TokenKind.Identifier);
                varNames.Add(_lexer.GetText(nextVar));
            }

            Expect(TokenKind.In);
            var iterators = new List<Expr>();
            ParseExprList(iterators);
            Expect(TokenKind.Do);
            var genericBody = ParseBlock();
            Expect(TokenKind.End);
            return new GenericForStmt(varNames, iterators, genericBody, forTok.Line, forTok.Column);
        }

        // local function f() ... end または local [<attr>] a [<attr>], b = expr1, expr2
        Stmt ParseLocalStmt()
        {
            var localTok = Expect(TokenKind.Local);

            if (_current.Kind == TokenKind.Function)
            {
                Advance();
                var nameTok = Expect(TokenKind.Identifier);
                var name = _lexer.GetText(nameTok);
                var func = ParseFunctionBody(nameTok.Line, nameTok.Column);
                return new LocalFunctionStmt(name, func, localTok.Line, localTok.Column);
            }

            // Lua 5.5 先頭一括属性（例: `local <const> a, b = 1, 2`）
            var defaultAttr = ParseOptionalAttribute();

            var names = new List<string>();
            var attributes = new List<VarAttribute>();

            var firstName = Expect(TokenKind.Identifier);
            names.Add(_lexer.GetText(firstName));
            var firstAttr = ParseOptionalAttribute();
            attributes.Add(firstAttr != VarAttribute.None ? firstAttr : defaultAttr);

            while (_current.Kind == TokenKind.Comma)
            {
                Advance();
                var nextName = Expect(TokenKind.Identifier);
                names.Add(_lexer.GetText(nextName));
                var nextAttr = ParseOptionalAttribute();
                attributes.Add(nextAttr != VarAttribute.None ? nextAttr : defaultAttr);
            }

            var initializers = new List<Expr>();
            if (_current.Kind == TokenKind.Assign)
            {
                Advance();
                ParseExprList(initializers);
            }

            return new LocalDeclStmt(names, attributes, initializers, localTok.Line, localTok.Column);
        }

        // Lua 5.5 文脈キーワード `global`: 次トークンが * / function / 識別子 / <attr> のときのみ宣言文として扱う
        bool IsGlobalDeclStart()
        {
            if (_current.Kind != TokenKind.Identifier) { return false; }
            if (!string.Equals(_lexer.GetText(_current), "global", StringComparison.Ordinal)) { return false; }
            return _peek.Kind == TokenKind.Star
                || _peek.Kind == TokenKind.Function
                || _peek.Kind == TokenKind.Identifier
                || _peek.Kind == TokenKind.Less;
        }

        Stmt ParseGlobalStmt()
        {
            var globalTok = Advance(); // "global"

            if (_current.Kind == TokenKind.Star)
            {
                Advance();
                return new GlobalDeclStmt(GlobalDeclKind.Wildcard, Array.Empty<string>(), Array.Empty<VarAttribute>(), Array.Empty<Expr>(), globalTok.Line, globalTok.Column);
            }

            if (_current.Kind == TokenKind.Function)
            {
                Advance();
                var nameTok = Expect(TokenKind.Identifier);
                var name = _lexer.GetText(nameTok);
                var func = ParseFunctionBody(nameTok.Line, nameTok.Column);
                return new GlobalFunctionStmt(name, func, globalTok.Line, globalTok.Column);
            }

            // Lua 5.5 先頭一括属性（例: `global <const> PI, E = 3.14, 2.71`）
            var defaultAttr = ParseOptionalAttribute();

            // `global none`（属性・カンマ・代入が続かない単独の none）
            if (defaultAttr == VarAttribute.None
                && _current.Kind == TokenKind.Identifier
                && string.Equals(_lexer.GetText(_current), "none", StringComparison.Ordinal)
                && _peek.Kind != TokenKind.Comma
                && _peek.Kind != TokenKind.Assign
                && _peek.Kind != TokenKind.Less)
            {
                Advance();
                return new GlobalDeclStmt(GlobalDeclKind.None, Array.Empty<string>(), Array.Empty<VarAttribute>(), Array.Empty<Expr>(), globalTok.Line, globalTok.Column);
            }

            var names = new List<string>();
            var attributes = new List<VarAttribute>();

            var firstName = Expect(TokenKind.Identifier);
            names.Add(_lexer.GetText(firstName));
            var firstAttr = ParseOptionalAttribute();
            attributes.Add(firstAttr != VarAttribute.None ? firstAttr : defaultAttr);

            while (_current.Kind == TokenKind.Comma)
            {
                Advance();
                var nextName = Expect(TokenKind.Identifier);
                names.Add(_lexer.GetText(nextName));
                var nextAttr = ParseOptionalAttribute();
                attributes.Add(nextAttr != VarAttribute.None ? nextAttr : defaultAttr);
            }

            var initializers = new List<Expr>();
            if (_current.Kind == TokenKind.Assign)
            {
                Advance();
                ParseExprList(initializers);
            }

            return new GlobalDeclStmt(GlobalDeclKind.Names, names, attributes, initializers, globalTok.Line, globalTok.Column);
        }

        // 変数属性 `<const>` / `<close>` を任意でパースする
        VarAttribute ParseOptionalAttribute()
        {
            if (_current.Kind != TokenKind.Less)
            {
                return VarAttribute.None;
            }

            Advance(); // '<'
            var attrTok = Expect(TokenKind.Identifier);
            var attrName = _lexer.GetText(attrTok);
            Expect(TokenKind.Greater);

            if (string.Equals(attrName, "const", StringComparison.Ordinal))
            {
                return VarAttribute.Const;
            }

            if (string.Equals(attrName, "close", StringComparison.Ordinal))
            {
                return VarAttribute.Close;
            }

            throw Error($"Unknown variable attribute '<{attrName}>'.", attrTok);
        }

        // function t.a:m(x) ... end を t.a.m = function(self, x) ... end にデシュガー
        Stmt ParseFunctionStmt()
        {
            var funcTok = Expect(TokenKind.Function);
            var firstTok = Expect(TokenKind.Identifier);
            Expr target = new IdentifierExpr(_lexer.GetText(firstTok), firstTok.Line, firstTok.Column);

            while (_current.Kind == TokenKind.Dot)
            {
                Advance();
                var fieldTok = Expect(TokenKind.Identifier);
                target = new FieldAccessExpr(target, _lexer.GetText(fieldTok), fieldTok.Line, fieldTok.Column);
            }

            var isMethod = false;
            if (_current.Kind == TokenKind.Colon)
            {
                Advance();
                var methodTok = Expect(TokenKind.Identifier);
                target = new FieldAccessExpr(target, _lexer.GetText(methodTok), methodTok.Line, methodTok.Column);
                isMethod = true;
            }

            var func = ParseFunctionBody(funcTok.Line, funcTok.Column, prependSelf: isMethod);
            return new AssignStmt(new[] { target }, new Expr[] { func }, funcTok.Line, funcTok.Column);
        }

        ReturnStmt ParseReturnStmt()
        {
            var retTok = Expect(TokenKind.Return);
            var values = new List<Expr>();

            if (!IsBlockTerminator(_current.Kind) && _current.Kind != TokenKind.Semicolon)
            {
                ParseExprList(values);
            }

            return new ReturnStmt(values, retTok.Line, retTok.Column);
        }

        // 先頭 PrefixExpr を読み、次が '=' / ',' なら代入文、そうでなければ関数呼出文と判定
        Stmt ParseExprOrAssignStmt()
        {
            var first = ParsePrefixExpr();

            if (_current.Kind == TokenKind.Assign || _current.Kind == TokenKind.Comma)
            {
                var targets = new List<Expr>();
                if (!IsAssignableTarget(first))
                {
                    throw Error("Invalid assignment target.", first.Line, first.Column);
                }
                targets.Add(first);

                while (_current.Kind == TokenKind.Comma)
                {
                    Advance();
                    var next = ParsePrefixExpr();
                    if (!IsAssignableTarget(next))
                    {
                        throw Error("Invalid assignment target.", next.Line, next.Column);
                    }
                    targets.Add(next);
                }

                Expect(TokenKind.Assign);
                var values = new List<Expr>();
                ParseExprList(values);
                return new AssignStmt(targets, values, first.Line, first.Column);
            }

            if (first is CallExpr || first is MethodCallExpr)
            {
                return new CallStmt(first, first.Line, first.Column);
            }

            throw Error("expected assignment or function call statement.", first.Line, first.Column);
        }

        static bool IsAssignableTarget(Expr expr)
            => expr is IdentifierExpr || expr is FieldAccessExpr || expr is IndexAccessExpr;

        static bool IsBlockTerminator(TokenKind kind)
            => kind == TokenKind.EndOfFile
            || kind == TokenKind.End
            || kind == TokenKind.Else
            || kind == TokenKind.ElseIf
            || kind == TokenKind.Until;

        Token Advance()
        {
            var prev = _current;
            _current = _peek;
            _peek = _lexer.NextToken();
            return prev;
        }

        Token Expect(TokenKind expected)
        {
            if (_current.Kind != expected)
            {
                throw Error($"expected '{expected}', found '{_current.Kind}'.", _current);
            }

            return Advance();
        }

        LuaCompileException Error(string message, Token token)
            => new(message, _lexer.SourceName, token.Line, token.Column);

        LuaCompileException Error(string message, int line, int column)
            => new(message, _lexer.SourceName, line, column);
    }
}
