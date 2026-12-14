using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    static partial class LuaOptimizer
    {
        // ============================================================
        // Pass 3: デッドコード除去（DCE）
        //   3A: 定数条件分岐（if true/false, while false）および return/break/goto 後の到達不能文の除去
        //   3B: 定数伝播・分岐除去の後に参照数が 0 になった純粋定数 local 宣言の除去
        // ============================================================
        static BlockStmt EliminateDeadCode(BlockStmt chunk, LuaCompileOptions options)
        {
            var forbidden = BuildForbiddenSetForDce(options);
            var pruned = new BranchAndReachabilityPruner(options, forbidden).PruneBlock(chunk);

            // debug ライブラリ有効時は debug.getlocal 等で未使用ローカルを観測し得るため宣言除去をスキップ
            if (options.IsUseDebugLibrary)
            {
                return pruned;
            }

            var refCounts = new Dictionary<LocalDeclStmt, int[]>();
            var funcsWithGoto = new HashSet<BlockStmt>();
            new LocalUsageAnalyzer(refCounts, funcsWithGoto).AnalyzeRoot(pruned);

            return new DeadLocalEliminator(refCounts, funcsWithGoto).RewriteRoot(pruned);
        }

        static HashSet<string>? BuildForbiddenSetForDce(LuaCompileOptions options)
        {
            HashSet<string>? set = null;
            if (!options.IsUseIOLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("io");
            }
            if (!options.IsUseOSLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("os");
            }
            if (!options.IsUseDebugLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("debug");
            }
            if (options.ForbiddenGlobals != null)
            {
                foreach (var name in options.ForbiddenGlobals)
                {
                    if (!string.IsNullOrEmpty(name))
                    {
                        set ??= new HashSet<string>(StringComparer.Ordinal);
                        set.Add(name);
                    }
                }
            }
            return set;
        }

        static bool TryEvaluateConstantTruthiness(Expr expr, out bool isTruthy)
        {
            var c = UnwrapConstantParen(expr);
            switch (c)
            {
                case NilLiteralExpr:
                    isTruthy = false;
                    return true;
                case BoolLiteralExpr b:
                    isTruthy = b.Value;
                    return true;
                case IntLiteralExpr:
                case NumberLiteralExpr:
                case StringLiteralExpr:
                    isTruthy = true;
                    return true;
                default:
                    isTruthy = false;
                    return false;
            }
        }

        static bool IsPurePrimitiveInit(Expr expr)
            => IsPrimitiveConstant(UnwrapConstantParen(expr));

        // ------------------------------------------------------------
        // Pass 3A: 定数分岐・到達不能文の除去
        // ------------------------------------------------------------
        sealed class BranchAndReachabilityPruner
        {
            readonly LuaCompileOptions _options;
            readonly HashSet<string>? _forbiddenGlobals;

            public BranchAndReachabilityPruner(LuaCompileOptions options, HashSet<string>? forbiddenGlobals)
            {
                _options = options;
                _forbiddenGlobals = forbiddenGlobals;
            }

            public BlockStmt PruneBlock(BlockStmt block)
            {
                var stmts = new List<Stmt>(block.Statements.Count);
                var unreachable = false;
                var unreachableFromGoto = false;

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    var s = block.Statements[i];
                    if (unreachable)
                    {
                        // 同一ブロック内の ::label:: は前方 goto の飛び先になり得るため到達可能性を復帰
                        if (s is LabelStmt)
                        {
                            unreachable = false;
                            unreachableFromGoto = false;
                            stmts.Add(s);
                            continue;
                        }

                        // goto 直後の local 宣言は Lua 仕様の「goto によるローカルスコープ跨ぎ禁止」検査対象のため残す
                        if (unreachableFromGoto && (s is LocalDeclStmt || s is LocalFunctionStmt))
                        {
                            var keptLocal = PruneStmt(s);
                            if (keptLocal != null)
                            {
                                stmts.Add(keptLocal);
                            }
                            continue;
                        }

                        if (CanSafelyDropStmt(s))
                        {
                            continue;
                        }

                        // コンパイル時チェック対象の文だけは検証維持のため残す
                        var kept = PruneStmt(s);
                        if (kept != null)
                        {
                            stmts.Add(kept);
                        }
                        continue;
                    }

                    var pruned = PruneStmt(s);
                    if (pruned != null)
                    {
                        stmts.Add(pruned);
                        if (pruned is GotoStmt)
                        {
                            unreachable = true;
                            unreachableFromGoto = true;
                        }
                        else if (pruned is ReturnStmt || pruned is BreakStmt || AlwaysReturns(pruned))
                        {
                            unreachable = true;
                            unreachableFromGoto = false;
                        }
                    }
                }

                return new BlockStmt(stmts, block.Line, block.Column);
            }

            static bool AlwaysReturns(Stmt stmt)
            {
                if (stmt is ReturnStmt) { return true; }
                if (stmt is DoStmt d && d.Body.Statements.Count > 0)
                {
                    return AlwaysReturns(d.Body.Statements[d.Body.Statements.Count - 1]);
                }
                return false;
            }

            Stmt? PruneStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        {
                            var body = PruneBlock(d.Body);
                            return body.Statements.Count == 0 ? null : new DoStmt(body, d.Line, d.Column);
                        }

                    case LocalDeclStmt decl:
                        {
                            var inits = PruneExprList(decl.Initializers);
                            return new LocalDeclStmt(decl.Names, decl.Attributes, inits, decl.Line, decl.Column);
                        }

                    case LocalFunctionStmt lf:
                        return new LocalFunctionStmt(lf.Name, PruneFunction(lf.Function), lf.Line, lf.Column);

                    case GlobalDeclStmt gd:
                        return new GlobalDeclStmt(gd.Kind, gd.Names, gd.Attributes, PruneExprList(gd.Initializers), gd.Line, gd.Column);

                    case GlobalFunctionStmt gf:
                        return new GlobalFunctionStmt(gf.Name, PruneFunction(gf.Function), gf.Line, gf.Column);

                    case AssignStmt assign:
                        return new AssignStmt(PruneExprList(assign.Targets), PruneExprList(assign.Values), assign.Line, assign.Column);

                    case CallStmt call:
                        return new CallStmt(PruneExpr(call.Call), call.Line, call.Column);

                    case IfStmt ifs:
                        return PruneIfStmt(ifs);

                    case WhileStmt w:
                        {
                            var cond = PruneExpr(w.Condition);
                            if (TryEvaluateConstantTruthiness(cond, out var isTruthy) && !isTruthy && CanSafelyDropBlock(w.Body))
                            {
                                return null;
                            }
                            return new WhileStmt(cond, PruneBlock(w.Body), w.Line, w.Column);
                        }

                    case RepeatStmt rep:
                        return new RepeatStmt(PruneBlock(rep.Body), PruneExpr(rep.Condition), rep.Line, rep.Column);

                    case NumericForStmt nf:
                        return new NumericForStmt(
                            nf.VariableName,
                            PruneExpr(nf.Init),
                            PruneExpr(nf.Limit),
                            nf.Step != null ? PruneExpr(nf.Step) : null,
                            PruneBlock(nf.Body),
                            nf.Line,
                            nf.Column);

                    case GenericForStmt gf:
                        return new GenericForStmt(gf.VariableNames, PruneExprList(gf.Iterators), PruneBlock(gf.Body), gf.Line, gf.Column);

                    case ReturnStmt ret:
                        return new ReturnStmt(PruneExprList(ret.Values), ret.Line, ret.Column);

                    default:
                        return stmt;
                }
            }

            Stmt? PruneIfStmt(IfStmt ifs)
            {
                var keptBranches = new List<IfBranch>(ifs.Branches.Count);
                BlockStmt? elseBody = ifs.ElseBody;
                var hitAlwaysTrue = false;

                for (var i = 0; i < ifs.Branches.Count; i++)
                {
                    var br = ifs.Branches[i];
                    var cond = PruneExpr(br.Condition);

                    if (TryEvaluateConstantTruthiness(cond, out var isTruthy))
                    {
                        if (!isTruthy)
                        {
                            if (CanSafelyDropBlock(br.Body))
                            {
                                continue;
                            }
                            keptBranches.Add(new IfBranch(cond, PruneBlock(br.Body)));
                            continue;
                        }

                        // 定数真ブランチ: 後続の全 elseif / else が安全に落とせる場合のみ短絡確定する
                        if (CanSafelyDropTail(ifs, i + 1))
                        {
                            var body = PruneBlock(br.Body);
                            if (keptBranches.Count == 0)
                            {
                                // 唯一の到達ブランチ → DoStmt（ブロック内ローカルのスコープを維持しつつ分岐命令 0）
                                return body.Statements.Count == 0 ? null : new DoStmt(body, ifs.Line, ifs.Column);
                            }

                            // 先行する動的 if の末尾に無条件 else として畳む
                            elseBody = body;
                            hitAlwaysTrue = true;
                            break;
                        }
                    }

                    keptBranches.Add(new IfBranch(cond, PruneBlock(br.Body)));
                }

                if (keptBranches.Count == 0)
                {
                    if (elseBody is null)
                    {
                        return null;
                    }
                    var prunedElse = PruneBlock(elseBody);
                    return prunedElse.Statements.Count == 0 ? null : new DoStmt(prunedElse, ifs.Line, ifs.Column);
                }

                var finalElse = hitAlwaysTrue ? elseBody : (elseBody != null ? PruneBlock(elseBody) : null);
                return new IfStmt(keptBranches, finalElse, ifs.Line, ifs.Column);
            }

            bool CanSafelyDropTail(IfStmt ifs, int startIndex)
            {
                for (var i = startIndex; i < ifs.Branches.Count; i++)
                {
                    if (!CanSafelyDropExpr(ifs.Branches[i].Condition) || !CanSafelyDropBlock(ifs.Branches[i].Body))
                    {
                        return false;
                    }
                }
                return ifs.ElseBody is null || CanSafelyDropBlock(ifs.ElseBody);
            }

            // コンパイルエラー検証が必要な構文（goto/label/break/<const>/<close>/禁止グローバル等）を
            // 含むデッドコードは、仕様テスト互換のためコンパイラ検査へ渡せるよう残す。
            bool CanSafelyDropBlock(BlockStmt block)
            {
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (!CanSafelyDropStmt(block.Statements[i]))
                    {
                        return false;
                    }
                }
                return true;
            }

            bool CanSafelyDropStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        return CanSafelyDropBlock(d.Body);
                    case LocalDeclStmt decl:
                        for (var i = 0; i < decl.Attributes.Count; i++)
                        {
                            if (decl.Attributes[i] != VarAttribute.None) { return false; }
                        }
                        return CanSafelyDropExprList(decl.Initializers);
                    case LocalFunctionStmt lf:
                        return CanSafelyDropBlock(lf.Function.Body);
                    case GlobalDeclStmt:
                    case GlobalFunctionStmt:
                    case BreakStmt:
                    case LabelStmt:
                    case GotoStmt:
                        return false;
                    case AssignStmt assign:
                        // Strict モードや禁止グローバルチェックを壊さないよう、グローバル代入候補は慎重に検査
                        return CanSafelyDropExprList(assign.Targets) && CanSafelyDropExprList(assign.Values);
                    case CallStmt call:
                        return CanSafelyDropExpr(call.Call);
                    case IfStmt ifs:
                        for (var i = 0; i < ifs.Branches.Count; i++)
                        {
                            if (!CanSafelyDropExpr(ifs.Branches[i].Condition) || !CanSafelyDropBlock(ifs.Branches[i].Body))
                            {
                                return false;
                            }
                        }
                        return ifs.ElseBody is null || CanSafelyDropBlock(ifs.ElseBody);
                    case WhileStmt w:
                        return CanSafelyDropExpr(w.Condition) && CanSafelyDropBlock(w.Body);
                    case RepeatStmt rep:
                        return CanSafelyDropBlock(rep.Body) && CanSafelyDropExpr(rep.Condition);
                    case NumericForStmt nf:
                        return CanSafelyDropExpr(nf.Init)
                            && CanSafelyDropExpr(nf.Limit)
                            && (nf.Step is null || CanSafelyDropExpr(nf.Step))
                            && CanSafelyDropBlock(nf.Body);
                    case GenericForStmt gf:
                        return CanSafelyDropExprList(gf.Iterators) && CanSafelyDropBlock(gf.Body);
                    case ReturnStmt ret:
                        return CanSafelyDropExprList(ret.Values);
                    default:
                        return false;
                }
            }

            bool CanSafelyDropExprList(IReadOnlyList<Expr> list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (!CanSafelyDropExpr(list[i])) { return false; }
                }
                return true;
            }

            bool CanSafelyDropExpr(Expr expr)
            {
                switch (expr)
                {
                    case NilLiteralExpr:
                    case BoolLiteralExpr:
                    case IntLiteralExpr:
                    case NumberLiteralExpr:
                    case StringLiteralExpr:
                        return true;
                    case IdentifierExpr id:
                        if (_options.DefaultGlobalMode == LuaGlobalMode.Strict)
                        {
                            return false;
                        }
                        return _forbiddenGlobals is null || !_forbiddenGlobals.Contains(id.Name);
                    case VarargExpr:
                        return false;
                    case ParenExpr p:
                        return CanSafelyDropExpr(p.Inner);
                    case UnaryExpr u:
                        return CanSafelyDropExpr(u.Operand);
                    case BinaryExpr b:
                        return CanSafelyDropExpr(b.Left) && CanSafelyDropExpr(b.Right);
                    case CallExpr c:
                        return CanSafelyDropExpr(c.Callee) && CanSafelyDropExprList(c.Arguments);
                    case MethodCallExpr m:
                        return CanSafelyDropExpr(m.Receiver) && CanSafelyDropExprList(m.Arguments);
                    case FieldAccessExpr f:
                        return CanSafelyDropExpr(f.Target);
                    case IndexAccessExpr idx:
                        return CanSafelyDropExpr(idx.Target) && CanSafelyDropExpr(idx.Index);
                    case TableConstructorExpr tbl:
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            if (fld.Key != null && !CanSafelyDropExpr(fld.Key)) { return false; }
                            if (!CanSafelyDropExpr(fld.Value)) { return false; }
                        }
                        return true;
                    case FunctionExpr fn:
                        return CanSafelyDropBlock(fn.Body);
                    default:
                        return false;
                }
            }

            FunctionExpr PruneFunction(FunctionExpr fn)
                => new FunctionExpr(fn.Parameters, PruneBlock(fn.Body), fn.Line, fn.Column, fn.IsVararg, fn.VarargName);

            IReadOnlyList<Expr> PruneExprList(IReadOnlyList<Expr> list)
            {
                if (list.Count == 0) { return list; }
                var result = new Expr[list.Count];
                for (var i = 0; i < list.Count; i++)
                {
                    result[i] = PruneExpr(list[i]);
                }
                return result;
            }

            Expr PruneExpr(Expr expr)
            {
                switch (expr)
                {
                    case FunctionExpr fn:
                        return PruneFunction(fn);
                    case ParenExpr p:
                        return new ParenExpr(PruneExpr(p.Inner), p.Line, p.Column);
                    case UnaryExpr u:
                        return new UnaryExpr(u.Op, PruneExpr(u.Operand), u.Line, u.Column);
                    case BinaryExpr b:
                        return new BinaryExpr(b.Op, PruneExpr(b.Left), PruneExpr(b.Right), b.Line, b.Column);
                    case CallExpr c:
                        return new CallExpr(PruneExpr(c.Callee), PruneExprList(c.Arguments), c.Line, c.Column);
                    case MethodCallExpr m:
                        return new MethodCallExpr(PruneExpr(m.Receiver), m.MethodName, PruneExprList(m.Arguments), m.Line, m.Column);
                    case FieldAccessExpr f:
                        return new FieldAccessExpr(PruneExpr(f.Target), f.FieldName, f.Line, f.Column);
                    case IndexAccessExpr idx:
                        return new IndexAccessExpr(PruneExpr(idx.Target), PruneExpr(idx.Index), idx.Line, idx.Column);
                    case TableConstructorExpr tbl:
                        if (tbl.Fields.Count == 0) { return tbl; }
                        var fields = new TableField[tbl.Fields.Count];
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            fields[i] = new TableField(
                                fld.Kind,
                                fld.Name,
                                fld.Key != null ? PruneExpr(fld.Key) : null,
                                PruneExpr(fld.Value),
                                fld.Line,
                                fld.Column);
                        }
                        return new TableConstructorExpr(fields, tbl.Line, tbl.Column);
                    default:
                        return expr;
                }
            }
        }

        // ------------------------------------------------------------
        // Pass 3B-1: 未使用ローカル参照カウント解析（字句スコープ厳密追従）
        // ------------------------------------------------------------
        sealed class LocalUsageAnalyzer
        {
            readonly struct ScopeSlot
            {
                public readonly string Name;
                public readonly int[]? Counts;
                public readonly int Index;

                public ScopeSlot(string name, int[]? counts, int index)
                {
                    Name = name;
                    Counts = counts;
                    Index = index;
                }
            }

            readonly Dictionary<LocalDeclStmt, int[]> _refCounts;
            readonly HashSet<BlockStmt> _funcsWithGoto;
            readonly List<ScopeSlot> _scope = new();
            BlockStmt? _currentFuncBody;

            public LocalUsageAnalyzer(Dictionary<LocalDeclStmt, int[]> refCounts, HashSet<BlockStmt> funcsWithGoto)
            {
                _refCounts = refCounts;
                _funcsWithGoto = funcsWithGoto;
            }

            public void AnalyzeRoot(BlockStmt root)
            {
                _currentFuncBody = root;
                AnalyzeBlock(root);
            }

            void AnalyzeBlock(BlockStmt block)
            {
                var saved = _scope.Count;
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    AnalyzeStmt(block.Statements[i]);
                }
                PopTo(saved);
            }

            void AnalyzeStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        AnalyzeBlock(d.Body);
                        break;

                    case LocalDeclStmt decl:
                        {
                            for (var i = 0; i < decl.Initializers.Count; i++)
                            {
                                AnalyzeExpr(decl.Initializers[i]);
                            }

                            var counts = new int[decl.Names.Count];
                            _refCounts[decl] = counts;
                            for (var i = 0; i < decl.Names.Count; i++)
                            {
                                _scope.Add(new ScopeSlot(decl.Names[i], counts, i));
                            }
                            break;
                        }

                    case LocalFunctionStmt lf:
                        _scope.Add(new ScopeSlot(lf.Name, null, 0));
                        AnalyzeFunction(lf.Function);
                        break;

                    case GlobalDeclStmt gd:
                        for (var i = 0; i < gd.Initializers.Count; i++) { AnalyzeExpr(gd.Initializers[i]); }
                        break;

                    case GlobalFunctionStmt gf:
                        AnalyzeFunction(gf.Function);
                        break;

                    case AssignStmt assign:
                        for (var i = 0; i < assign.Values.Count; i++) { AnalyzeExpr(assign.Values[i]); }
                        for (var i = 0; i < assign.Targets.Count; i++) { AnalyzeExpr(assign.Targets[i]); }
                        break;

                    case CallStmt call:
                        AnalyzeExpr(call.Call);
                        break;

                    case IfStmt ifs:
                        for (var i = 0; i < ifs.Branches.Count; i++)
                        {
                            AnalyzeExpr(ifs.Branches[i].Condition);
                            AnalyzeBlock(ifs.Branches[i].Body);
                        }
                        if (ifs.ElseBody != null) { AnalyzeBlock(ifs.ElseBody); }
                        break;

                    case WhileStmt w:
                        AnalyzeExpr(w.Condition);
                        AnalyzeBlock(w.Body);
                        break;

                    case RepeatStmt rep:
                        {
                            var saved = _scope.Count;
                            for (var i = 0; i < rep.Body.Statements.Count; i++)
                            {
                                AnalyzeStmt(rep.Body.Statements[i]);
                            }
                            AnalyzeExpr(rep.Condition);
                            PopTo(saved);
                            break;
                        }

                    case NumericForStmt nf:
                        {
                            AnalyzeExpr(nf.Init);
                            AnalyzeExpr(nf.Limit);
                            if (nf.Step != null) { AnalyzeExpr(nf.Step); }
                            var saved = _scope.Count;
                            _scope.Add(new ScopeSlot(nf.VariableName, null, 0));
                            AnalyzeBlock(nf.Body);
                            PopTo(saved);
                            break;
                        }

                    case GenericForStmt gf:
                        {
                            for (var i = 0; i < gf.Iterators.Count; i++) { AnalyzeExpr(gf.Iterators[i]); }
                            var saved = _scope.Count;
                            for (var i = 0; i < gf.VariableNames.Count; i++)
                            {
                                _scope.Add(new ScopeSlot(gf.VariableNames[i], null, 0));
                            }
                            AnalyzeBlock(gf.Body);
                            PopTo(saved);
                            break;
                        }

                    case ReturnStmt ret:
                        for (var i = 0; i < ret.Values.Count; i++) { AnalyzeExpr(ret.Values[i]); }
                        break;

                    case GotoStmt:
                        if (_currentFuncBody != null)
                        {
                            _funcsWithGoto.Add(_currentFuncBody);
                        }
                        break;
                }
            }

            void AnalyzeFunction(FunctionExpr fn)
            {
                var prevFunc = _currentFuncBody;
                _currentFuncBody = fn.Body;
                var saved = _scope.Count;
                for (var i = 0; i < fn.Parameters.Count; i++)
                {
                    _scope.Add(new ScopeSlot(fn.Parameters[i], null, 0));
                }
                if (fn.VarargName != null)
                {
                    _scope.Add(new ScopeSlot(fn.VarargName, null, 0));
                }
                AnalyzeBlock(fn.Body);
                PopTo(saved);
                _currentFuncBody = prevFunc;
            }

            void AnalyzeExpr(Expr expr)
            {
                switch (expr)
                {
                    case IdentifierExpr id:
                        for (var i = _scope.Count - 1; i >= 0; i--)
                        {
                            if (string.Equals(_scope[i].Name, id.Name, StringComparison.Ordinal))
                            {
                                if (_scope[i].Counts != null)
                                {
                                    _scope[i].Counts![_scope[i].Index]++;
                                }
                                return;
                            }
                        }
                        break;

                    case ParenExpr p:
                        AnalyzeExpr(p.Inner);
                        break;

                    case UnaryExpr u:
                        AnalyzeExpr(u.Operand);
                        break;

                    case BinaryExpr b:
                        AnalyzeExpr(b.Left);
                        AnalyzeExpr(b.Right);
                        break;

                    case CallExpr c:
                        AnalyzeExpr(c.Callee);
                        for (var i = 0; i < c.Arguments.Count; i++) { AnalyzeExpr(c.Arguments[i]); }
                        break;

                    case MethodCallExpr m:
                        AnalyzeExpr(m.Receiver);
                        for (var i = 0; i < m.Arguments.Count; i++) { AnalyzeExpr(m.Arguments[i]); }
                        break;

                    case FieldAccessExpr f:
                        AnalyzeExpr(f.Target);
                        break;

                    case IndexAccessExpr idx:
                        AnalyzeExpr(idx.Target);
                        AnalyzeExpr(idx.Index);
                        break;

                    case TableConstructorExpr tbl:
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            if (fld.Key != null) { AnalyzeExpr(fld.Key); }
                            AnalyzeExpr(fld.Value);
                        }
                        break;

                    case FunctionExpr fn:
                        AnalyzeFunction(fn);
                        break;
                }
            }

            void PopTo(int count)
            {
                if (_scope.Count > count)
                {
                    _scope.RemoveRange(count, _scope.Count - count);
                }
            }
        }

        // ------------------------------------------------------------
        // Pass 3B-2: 参照数 0 かつ副作用ゼロの定数 local 宣言を除去
        // ------------------------------------------------------------
        sealed class DeadLocalEliminator
        {
            readonly Dictionary<LocalDeclStmt, int[]> _refCounts;
            readonly HashSet<BlockStmt> _funcsWithGoto;
            bool _currentFuncHasGoto;

            public DeadLocalEliminator(Dictionary<LocalDeclStmt, int[]> refCounts, HashSet<BlockStmt> funcsWithGoto)
            {
                _refCounts = refCounts;
                _funcsWithGoto = funcsWithGoto;
            }

            public BlockStmt RewriteRoot(BlockStmt root)
            {
                _currentFuncHasGoto = _funcsWithGoto.Contains(root);
                return RewriteBlock(root);
            }

            BlockStmt RewriteBlock(BlockStmt block)
            {
                var stmts = new List<Stmt>(block.Statements.Count);
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    var s = RewriteStmt(block.Statements[i]);
                    if (s != null)
                    {
                        stmts.Add(s);
                    }
                }
                return new BlockStmt(stmts, block.Line, block.Column);
            }

            Stmt? RewriteStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case LocalDeclStmt decl:
                        if (!_currentFuncHasGoto && CanEliminateDeadLocal(decl))
                        {
                            return null;
                        }
                        return new LocalDeclStmt(decl.Names, decl.Attributes, RewriteExprList(decl.Initializers), decl.Line, decl.Column);

                    case DoStmt d:
                        {
                            var body = RewriteBlock(d.Body);
                            return body.Statements.Count == 0 ? null : new DoStmt(body, d.Line, d.Column);
                        }

                    case LocalFunctionStmt lf:
                        return new LocalFunctionStmt(lf.Name, RewriteFunction(lf.Function), lf.Line, lf.Column);

                    case GlobalDeclStmt gd:
                        return new GlobalDeclStmt(gd.Kind, gd.Names, gd.Attributes, RewriteExprList(gd.Initializers), gd.Line, gd.Column);

                    case GlobalFunctionStmt gf:
                        return new GlobalFunctionStmt(gf.Name, RewriteFunction(gf.Function), gf.Line, gf.Column);

                    case AssignStmt assign:
                        return new AssignStmt(RewriteExprList(assign.Targets), RewriteExprList(assign.Values), assign.Line, assign.Column);

                    case CallStmt call:
                        return new CallStmt(RewriteExpr(call.Call), call.Line, call.Column);

                    case IfStmt ifs:
                        {
                            var branches = new IfBranch[ifs.Branches.Count];
                            for (var i = 0; i < ifs.Branches.Count; i++)
                            {
                                branches[i] = new IfBranch(RewriteExpr(ifs.Branches[i].Condition), RewriteBlock(ifs.Branches[i].Body));
                            }
                            var elseBody = ifs.ElseBody != null ? RewriteBlock(ifs.ElseBody) : null;
                            return new IfStmt(branches, elseBody, ifs.Line, ifs.Column);
                        }

                    case WhileStmt w:
                        return new WhileStmt(RewriteExpr(w.Condition), RewriteBlock(w.Body), w.Line, w.Column);

                    case RepeatStmt rep:
                        return new RepeatStmt(RewriteBlock(rep.Body), RewriteExpr(rep.Condition), rep.Line, rep.Column);

                    case NumericForStmt nf:
                        return new NumericForStmt(
                            nf.VariableName,
                            RewriteExpr(nf.Init),
                            RewriteExpr(nf.Limit),
                            nf.Step != null ? RewriteExpr(nf.Step) : null,
                            RewriteBlock(nf.Body),
                            nf.Line,
                            nf.Column);

                    case GenericForStmt gf:
                        return new GenericForStmt(gf.VariableNames, RewriteExprList(gf.Iterators), RewriteBlock(gf.Body), gf.Line, gf.Column);

                    case ReturnStmt ret:
                        return new ReturnStmt(RewriteExprList(ret.Values), ret.Line, ret.Column);

                    default:
                        return stmt;
                }
            }

            bool CanEliminateDeadLocal(LocalDeclStmt decl)
            {
                if (!_refCounts.TryGetValue(decl, out var counts))
                {
                    return false;
                }

                // <close> 未対応エラーを握り潰さないよう属性検査
                for (var i = 0; i < decl.Attributes.Count; i++)
                {
                    if (decl.Attributes[i] == VarAttribute.Close)
                    {
                        return false;
                    }
                }

                // 宣言された全変数が一切参照されていないこと
                for (var i = 0; i < counts.Length; i++)
                {
                    if (counts[i] > 0)
                    {
                        return false;
                    }
                }

                // 初期化式がすべて副作用ゼロのプリミティブ定数（または初期化なし = nil）であること
                for (var i = 0; i < decl.Initializers.Count; i++)
                {
                    if (!IsPurePrimitiveInit(decl.Initializers[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            FunctionExpr RewriteFunction(FunctionExpr fn)
            {
                var prev = _currentFuncHasGoto;
                _currentFuncHasGoto = _funcsWithGoto.Contains(fn.Body);
                var body = RewriteBlock(fn.Body);
                _currentFuncHasGoto = prev;
                return new FunctionExpr(fn.Parameters, body, fn.Line, fn.Column, fn.IsVararg, fn.VarargName);
            }

            IReadOnlyList<Expr> RewriteExprList(IReadOnlyList<Expr> list)
            {
                if (list.Count == 0) { return list; }
                var result = new Expr[list.Count];
                for (var i = 0; i < list.Count; i++)
                {
                    result[i] = RewriteExpr(list[i]);
                }
                return result;
            }

            Expr RewriteExpr(Expr expr)
            {
                switch (expr)
                {
                    case FunctionExpr fn:
                        return RewriteFunction(fn);
                    case ParenExpr p:
                        return new ParenExpr(RewriteExpr(p.Inner), p.Line, p.Column);
                    case UnaryExpr u:
                        return new UnaryExpr(u.Op, RewriteExpr(u.Operand), u.Line, u.Column);
                    case BinaryExpr b:
                        return new BinaryExpr(b.Op, RewriteExpr(b.Left), RewriteExpr(b.Right), b.Line, b.Column);
                    case CallExpr c:
                        return new CallExpr(RewriteExpr(c.Callee), RewriteExprList(c.Arguments), c.Line, c.Column);
                    case MethodCallExpr m:
                        return new MethodCallExpr(RewriteExpr(m.Receiver), m.MethodName, RewriteExprList(m.Arguments), m.Line, m.Column);
                    case FieldAccessExpr f:
                        return new FieldAccessExpr(RewriteExpr(f.Target), f.FieldName, f.Line, f.Column);
                    case IndexAccessExpr idx:
                        return new IndexAccessExpr(RewriteExpr(idx.Target), RewriteExpr(idx.Index), idx.Line, idx.Column);
                    case TableConstructorExpr tbl:
                        if (tbl.Fields.Count == 0) { return tbl; }
                        var fields = new TableField[tbl.Fields.Count];
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            fields[i] = new TableField(
                                fld.Kind,
                                fld.Name,
                                fld.Key != null ? RewriteExpr(fld.Key) : null,
                                RewriteExpr(fld.Value),
                                fld.Line,
                                fld.Column);
                        }
                        return new TableConstructorExpr(fields, tbl.Line, tbl.Column);
                    default:
                        return expr;
                }
            }
        }
    }
}
