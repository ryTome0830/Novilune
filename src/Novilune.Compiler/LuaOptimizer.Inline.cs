using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    static partial class LuaOptimizer
    {
        // ============================================================
        // Level 3 Pass A: 小さな非再帰ローカル関数のインライン展開（新規 OpCode なし）
        //   1. 単一式 return 関数（`local function sq(x) return x * x end` 等）の式レベル展開
        //   2. 戻り値なし小ヘルパー関数（`local function add_vec(v, dx, dy) v.x = v.x + dx; ... end` 等）の文レベル展開
        //   - 全識別子が自パラメータ（または本体内ローカル）のみで完結する関数のみ対象とし、
        //     シャドーイング・_ENV 差替・クロージャ捕捉・引数評価順序・副作用回数を 100% 厳密保護する。
        // ============================================================
        const int MaxInlineExprNodes = 24;
        const int MaxInlineVoidStmts = 6;
        const int MaxInlineVoidNodes = 36;
        const int MaxInlineDepth = 3;

        enum InlineCandidateKind : byte
        {
            None = 0,
            ExprReturn = 1,
            VoidBlock = 2,
        }

        sealed class InlineCandidate
        {
            public readonly InlineCandidateKind Kind;
            public readonly FunctionExpr Function;
            public readonly Expr? ReturnExpr;
            public readonly int[] ParamUses;
            public readonly bool[] ParamMutated;

            public InlineCandidate(
                InlineCandidateKind kind,
                FunctionExpr function,
                Expr? returnExpr,
                int[] paramUses,
                bool[] paramMutated)
            {
                Kind = kind;
                Function = function;
                ReturnExpr = returnExpr;
                ParamUses = paramUses;
                ParamMutated = paramMutated;
            }
        }

        static BlockStmt InlineSmallLocalFunctions(BlockStmt chunk, LuaCompileOptions options, out bool didInline)
        {
            didInline = false;
            // debug ライブラリ有効時はスタックトレース・debug.getinfo のフレーム構造を厳密維持するため展開しない
            if (options.IsUseDebugLibrary)
            {
                return chunk;
            }

            var funcMutated = new Dictionary<AstNode, bool>();
            new InlineMutationAnalyzer(funcMutated).AnalyzeBlock(chunk);

            var rewriter = new FunctionInliner(funcMutated);
            var result = rewriter.RewriteBlock(chunk);
            didInline = rewriter.InlinedCount > 0;
            return result;
        }

        // ------------------------------------------------------------
        // ローカル関数束縛が再代入されるかを字句スコープ厳密追従で解析
        // ------------------------------------------------------------
        sealed class InlineMutationAnalyzer
        {
            sealed class Slot
            {
                public readonly string Name;
                public readonly AstNode? DeclNode;
                public bool Mutated;

                public Slot(string name, AstNode? declNode)
                {
                    Name = name;
                    DeclNode = declNode;
                }
            }

            readonly Dictionary<AstNode, bool> _mutated;
            readonly List<Slot> _scope = new();

            public InlineMutationAnalyzer(Dictionary<AstNode, bool> mutated) => _mutated = mutated;

            public void AnalyzeBlock(BlockStmt block)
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
                        for (var i = 0; i < decl.Initializers.Count; i++) { AnalyzeExpr(decl.Initializers[i]); }
                        for (var i = 0; i < decl.Names.Count; i++)
                        {
                            var isSingleFn = decl.Names.Count == 1 && decl.Initializers.Count == 1 && decl.Initializers[0] is FunctionExpr;
                            var slot = new Slot(decl.Names[i], isSingleFn ? decl : null);
                            if (isSingleFn) { _mutated[decl] = false; }
                            _scope.Add(slot);
                        }
                        break;

                    case LocalFunctionStmt lf:
                        {
                            var slot = new Slot(lf.Name, lf);
                            _mutated[lf] = false;
                            _scope.Add(slot);
                            AnalyzeFunction(lf.Function);
                            break;
                        }

                    case GlobalDeclStmt gd:
                        for (var i = 0; i < gd.Initializers.Count; i++) { AnalyzeExpr(gd.Initializers[i]); }
                        break;

                    case GlobalFunctionStmt gf:
                        AnalyzeFunction(gf.Function);
                        break;

                    case AssignStmt assign:
                        for (var i = 0; i < assign.Values.Count; i++) { AnalyzeExpr(assign.Values[i]); }
                        for (var i = 0; i < assign.Targets.Count; i++)
                        {
                            var t = assign.Targets[i];
                            if (t is IdentifierExpr id)
                            {
                                var s = Resolve(id.Name);
                                if (s != null)
                                {
                                    s.Mutated = true;
                                    if (s.DeclNode != null) { _mutated[s.DeclNode] = true; }
                                }
                            }
                            else
                            {
                                AnalyzeExpr(t);
                            }
                        }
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
                            for (var i = 0; i < rep.Body.Statements.Count; i++) { AnalyzeStmt(rep.Body.Statements[i]); }
                            AnalyzeExpr(rep.Condition);
                            PopTo(saved);
                            break;
                        }

                    case NumericForStmt nf:
                        AnalyzeExpr(nf.Init);
                        AnalyzeExpr(nf.Limit);
                        if (nf.Step != null) { AnalyzeExpr(nf.Step); }
                        {
                            var saved = _scope.Count;
                            _scope.Add(new Slot(nf.VariableName, null));
                            AnalyzeBlock(nf.Body);
                            PopTo(saved);
                        }
                        break;

                    case GenericForStmt gf:
                        for (var i = 0; i < gf.Iterators.Count; i++) { AnalyzeExpr(gf.Iterators[i]); }
                        {
                            var saved = _scope.Count;
                            for (var i = 0; i < gf.VariableNames.Count; i++) { _scope.Add(new Slot(gf.VariableNames[i], null)); }
                            AnalyzeBlock(gf.Body);
                            PopTo(saved);
                        }
                        break;

                    case ReturnStmt ret:
                        for (var i = 0; i < ret.Values.Count; i++) { AnalyzeExpr(ret.Values[i]); }
                        break;
                }
            }

            void AnalyzeFunction(FunctionExpr fn)
            {
                var saved = _scope.Count;
                for (var i = 0; i < fn.Parameters.Count; i++) { _scope.Add(new Slot(fn.Parameters[i], null)); }
                if (fn.VarargName != null) { _scope.Add(new Slot(fn.VarargName, null)); }
                AnalyzeBlock(fn.Body);
                PopTo(saved);
            }

            void AnalyzeExpr(Expr expr)
            {
                switch (expr)
                {
                    case ParenExpr p: AnalyzeExpr(p.Inner); break;
                    case UnaryExpr u: AnalyzeExpr(u.Operand); break;
                    case BinaryExpr b: AnalyzeExpr(b.Left); AnalyzeExpr(b.Right); break;
                    case CallExpr c:
                        AnalyzeExpr(c.Callee);
                        for (var i = 0; i < c.Arguments.Count; i++) { AnalyzeExpr(c.Arguments[i]); }
                        break;
                    case MethodCallExpr m:
                        AnalyzeExpr(m.Receiver);
                        for (var i = 0; i < m.Arguments.Count; i++) { AnalyzeExpr(m.Arguments[i]); }
                        break;
                    case FieldAccessExpr f: AnalyzeExpr(f.Target); break;
                    case IndexAccessExpr idx: AnalyzeExpr(idx.Target); AnalyzeExpr(idx.Index); break;
                    case TableConstructorExpr tbl:
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            if (tbl.Fields[i].Key != null) { AnalyzeExpr(tbl.Fields[i].Key!); }
                            AnalyzeExpr(tbl.Fields[i].Value);
                        }
                        break;
                    case FunctionExpr fn: AnalyzeFunction(fn); break;
                }
            }

            Slot? Resolve(string name)
            {
                for (var i = _scope.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_scope[i].Name, name, StringComparison.Ordinal))
                    {
                        return _scope[i];
                    }
                }
                return null;
            }

            void PopTo(int count)
            {
                if (_scope.Count > count) { _scope.RemoveRange(count, _scope.Count - count); }
            }
        }

        // ------------------------------------------------------------
        // インライン展開候補の判定（完全自己完結・非再帰・サイズ上限検査）
        // ------------------------------------------------------------
        static InlineCandidate? TryBuildInlineCandidate(FunctionExpr fn)
        {
            if (fn.IsVararg || fn.VarargName != null)
            {
                return null;
            }

            var paramIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < fn.Parameters.Count; i++)
            {
                // 同名パラメータ重複（`function f(a, a)`）は安全のため対象外
                if (paramIndex.ContainsKey(fn.Parameters[i]))
                {
                    return null;
                }
                paramIndex[fn.Parameters[i]] = i;
            }

            var paramUses = new int[fn.Parameters.Count];
            var paramMutated = new bool[fn.Parameters.Count];

            // Form 1: 単一式 return 関数
            if (fn.Body.Statements.Count == 1
                && fn.Body.Statements[0] is ReturnStmt ret
                && ret.Values.Count == 1
                && !IsMultiReturnExpr(ret.Values[0]))
            {
                var nodeBudget = MaxInlineExprNodes;
                if (ValidateSelfContainedExpr(ret.Values[0], paramIndex, localNames: null, paramUses, ref nodeBudget))
                {
                    return new InlineCandidate(InlineCandidateKind.ExprReturn, fn, ret.Values[0], paramUses, paramMutated);
                }
                return null;
            }

            // Form 2: 戻り値なし小ヘルパー関数（CallStmt 向け）
            if (fn.Body.Statements.Count >= 1 && fn.Body.Statements.Count <= MaxInlineVoidStmts)
            {
                var nodeBudget = MaxInlineVoidNodes;
                var localNames = new List<string>();
                if (ValidateSelfContainedVoidBlock(fn.Body, paramIndex, localNames, paramUses, paramMutated, ref nodeBudget))
                {
                    return new InlineCandidate(InlineCandidateKind.VoidBlock, fn, null, paramUses, paramMutated);
                }
            }

            return null;
        }

        static bool ValidateSelfContainedExpr(
            Expr expr,
            Dictionary<string, int> paramIndex,
            List<string>? localNames,
            int[] paramUses,
            ref int budget)
        {
            if (--budget < 0) { return false; }

            switch (expr)
            {
                case NilLiteralExpr:
                case BoolLiteralExpr:
                case IntLiteralExpr:
                case NumberLiteralExpr:
                case StringLiteralExpr:
                    return true;

                case IdentifierExpr id:
                    if (localNames != null && localNames.Contains(id.Name))
                    {
                        return true;
                    }
                    if (paramIndex.TryGetValue(id.Name, out var pIdx))
                    {
                        paramUses[pIdx]++;
                        return true;
                    }
                    // パラメータ以外の自由変数（グローバル・外側ローカル・再帰自己参照）は展開禁止
                    return false;

                case ParenExpr p:
                    return ValidateSelfContainedExpr(p.Inner, paramIndex, localNames, paramUses, ref budget);

                case UnaryExpr u:
                    return ValidateSelfContainedExpr(u.Operand, paramIndex, localNames, paramUses, ref budget);

                case BinaryExpr b:
                    return ValidateSelfContainedExpr(b.Left, paramIndex, localNames, paramUses, ref budget)
                        && ValidateSelfContainedExpr(b.Right, paramIndex, localNames, paramUses, ref budget);

                case FieldAccessExpr f:
                    return ValidateSelfContainedExpr(f.Target, paramIndex, localNames, paramUses, ref budget);

                case IndexAccessExpr idx:
                    return ValidateSelfContainedExpr(idx.Target, paramIndex, localNames, paramUses, ref budget)
                        && ValidateSelfContainedExpr(idx.Index, paramIndex, localNames, paramUses, ref budget);

                case TableConstructorExpr tbl:
                    for (var i = 0; i < tbl.Fields.Count; i++)
                    {
                        var fld = tbl.Fields[i];
                        if (fld.Key != null && !ValidateSelfContainedExpr(fld.Key, paramIndex, localNames, paramUses, ref budget))
                        {
                            return false;
                        }
                        if (!ValidateSelfContainedExpr(fld.Value, paramIndex, localNames, paramUses, ref budget))
                        {
                            return false;
                        }
                    }
                    return true;

                default:
                    // CallExpr / MethodCallExpr / FunctionExpr / VarargExpr は展開対象外
                    return false;
            }
        }

        static bool ValidateSelfContainedVoidBlock(
            BlockStmt block,
            Dictionary<string, int> paramIndex,
            List<string> localNames,
            int[] paramUses,
            bool[] paramMutated,
            ref int budget)
        {
            var saved = localNames.Count;
            for (var i = 0; i < block.Statements.Count; i++)
            {
                if (--budget < 0) { return false; }
                var s = block.Statements[i];
                switch (s)
                {
                    case DoStmt d:
                        if (!ValidateSelfContainedVoidBlock(d.Body, paramIndex, localNames, paramUses, paramMutated, ref budget))
                        {
                            return false;
                        }
                        break;

                    case LocalDeclStmt decl:
                        for (var a = 0; a < decl.Attributes.Count; a++)
                        {
                            if (decl.Attributes[a] == VarAttribute.Close) { return false; }
                        }
                        for (var k = 0; k < decl.Initializers.Count; k++)
                        {
                            if (!ValidateSelfContainedExpr(decl.Initializers[k], paramIndex, localNames, paramUses, ref budget))
                            {
                                return false;
                            }
                        }
                        for (var k = 0; k < decl.Names.Count; k++)
                        {
                            // パラメータと同名のローカルによるシャドーイングは安全のため避ける
                            if (paramIndex.ContainsKey(decl.Names[k])) { return false; }
                            localNames.Add(decl.Names[k]);
                        }
                        break;

                    case AssignStmt assign:
                        for (var k = 0; k < assign.Values.Count; k++)
                        {
                            if (!ValidateSelfContainedExpr(assign.Values[k], paramIndex, localNames, paramUses, ref budget))
                            {
                                return false;
                            }
                        }
                        for (var k = 0; k < assign.Targets.Count; k++)
                        {
                            var t = assign.Targets[k];
                            if (t is IdentifierExpr id)
                            {
                                if (localNames.Contains(id.Name)) { continue; }
                                if (paramIndex.TryGetValue(id.Name, out var pIdx))
                                {
                                    paramMutated[pIdx] = true;
                                    paramUses[pIdx]++;
                                    continue;
                                }
                                return false;
                            }
                            if (!ValidateSelfContainedExpr(t, paramIndex, localNames, paramUses, ref budget))
                            {
                                return false;
                            }
                        }
                        break;

                    case IfStmt ifs:
                        for (var b = 0; b < ifs.Branches.Count; b++)
                        {
                            if (!ValidateSelfContainedExpr(ifs.Branches[b].Condition, paramIndex, localNames, paramUses, ref budget))
                            {
                                return false;
                            }
                            if (!ValidateSelfContainedVoidBlock(ifs.Branches[b].Body, paramIndex, localNames, paramUses, paramMutated, ref budget))
                            {
                                return false;
                            }
                        }
                        if (ifs.ElseBody != null
                            && !ValidateSelfContainedVoidBlock(ifs.ElseBody, paramIndex, localNames, paramUses, paramMutated, ref budget))
                        {
                            return false;
                        }
                        break;

                    default:
                        // return / break / goto / label / loop / call / local function / global は対象外
                        return false;
                }
            }

            if (localNames.Count > saved)
            {
                localNames.RemoveRange(saved, localNames.Count - saved);
            }
            return true;
        }

        // ------------------------------------------------------------
        // 呼び出し箇所のインライン書き換え器
        // ------------------------------------------------------------
        sealed class FunctionInliner
        {
            readonly struct ScopeEntry
            {
                public readonly string Name;
                public readonly InlineCandidate? Candidate;

                public ScopeEntry(string name, InlineCandidate? candidate)
                {
                    Name = name;
                    Candidate = candidate;
                }
            }

            readonly Dictionary<AstNode, bool> _mutated;
            readonly List<ScopeEntry> _scope = new();
            int _inlineDepth;

            public int InlinedCount { get; private set; }

            public FunctionInliner(Dictionary<AstNode, bool> mutated) => _mutated = mutated;

            public BlockStmt RewriteBlock(BlockStmt block)
            {
                var saved = _scope.Count;
                var stmts = new List<Stmt>(block.Statements.Count);
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    stmts.Add(RewriteStmt(block.Statements[i]));
                }
                PopTo(saved);
                return new BlockStmt(stmts, block.Line, block.Column);
            }

            Stmt RewriteStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        return new DoStmt(RewriteBlock(d.Body), d.Line, d.Column);

                    case LocalDeclStmt decl:
                        {
                            var inits = RewriteExprList(decl.Initializers);
                            var newDecl = new LocalDeclStmt(decl.Names, decl.Attributes, inits, decl.Line, decl.Column);
                            var isSingleFn = decl.Names.Count == 1
                                && inits.Count == 1
                                && inits[0] is FunctionExpr fn
                                && _mutated.TryGetValue(decl, out var isMut)
                                && !isMut;
                            InlineCandidate? cand = isSingleFn ? TryBuildInlineCandidate((FunctionExpr)inits[0]) : null;
                            for (var i = 0; i < decl.Names.Count; i++)
                            {
                                _scope.Add(new ScopeEntry(decl.Names[i], i == 0 ? cand : null));
                            }
                            return newDecl;
                        }

                    case LocalFunctionStmt lf:
                        {
                            // 本体内の呼び出しを先に展開してから自身を候補登録（小関数同士の多段展開に対応）
                            var placeholderIdx = _scope.Count;
                            _scope.Add(new ScopeEntry(lf.Name, null));
                            var rewrittenFn = RewriteFunction(lf.Function);
                            if (_mutated.TryGetValue(lf, out var isMut) && !isMut)
                            {
                                _scope[placeholderIdx] = new ScopeEntry(lf.Name, TryBuildInlineCandidate(rewrittenFn));
                            }
                            return new LocalFunctionStmt(lf.Name, rewrittenFn, lf.Line, lf.Column);
                        }

                    case GlobalDeclStmt gd:
                        return new GlobalDeclStmt(gd.Kind, gd.Names, gd.Attributes, RewriteExprList(gd.Initializers), gd.Line, gd.Column);

                    case GlobalFunctionStmt gf:
                        return new GlobalFunctionStmt(gf.Name, RewriteFunction(gf.Function), gf.Line, gf.Column);

                    case AssignStmt assign:
                        return new AssignStmt(RewriteExprList(assign.Targets), RewriteExprList(assign.Values), assign.Line, assign.Column);

                    case CallStmt call:
                        if (call.Call is CallExpr callExpr && callExpr.Callee is IdentifierExpr calleeId)
                        {
                            var rewrittenArgs = RewriteExprList(callExpr.Arguments);
                            var cand = ResolveCandidate(calleeId.Name);
                            if (cand != null
                                && cand.Kind == InlineCandidateKind.VoidBlock
                                && _inlineDepth < MaxInlineDepth
                                && TryInlineVoidCall(cand, rewrittenArgs, call.Line, call.Column, out var inlinedDo))
                            {
                                InlinedCount++;
                                return inlinedDo;
                            }
                            return new CallStmt(new CallExpr(calleeId, rewrittenArgs, callExpr.Line, callExpr.Column), call.Line, call.Column);
                        }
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
                        {
                            var saved = _scope.Count;
                            var stmts = new List<Stmt>(rep.Body.Statements.Count);
                            for (var i = 0; i < rep.Body.Statements.Count; i++) { stmts.Add(RewriteStmt(rep.Body.Statements[i])); }
                            var cond = RewriteExpr(rep.Condition);
                            PopTo(saved);
                            return new RepeatStmt(new BlockStmt(stmts, rep.Body.Line, rep.Body.Column), cond, rep.Line, rep.Column);
                        }

                    case NumericForStmt nf:
                        {
                            var init = RewriteExpr(nf.Init);
                            var limit = RewriteExpr(nf.Limit);
                            var step = nf.Step != null ? RewriteExpr(nf.Step) : null;
                            var saved = _scope.Count;
                            _scope.Add(new ScopeEntry(nf.VariableName, null));
                            var body = RewriteBlock(nf.Body);
                            PopTo(saved);
                            return new NumericForStmt(nf.VariableName, init, limit, step, body, nf.Line, nf.Column);
                        }

                    case GenericForStmt gf:
                        {
                            var iters = RewriteExprList(gf.Iterators);
                            var saved = _scope.Count;
                            for (var i = 0; i < gf.VariableNames.Count; i++) { _scope.Add(new ScopeEntry(gf.VariableNames[i], null)); }
                            var body = RewriteBlock(gf.Body);
                            PopTo(saved);
                            return new GenericForStmt(gf.VariableNames, iters, body, gf.Line, gf.Column);
                        }

                    case ReturnStmt ret:
                        return new ReturnStmt(RewriteExprList(ret.Values), ret.Line, ret.Column);

                    default:
                        return stmt;
                }
            }

            FunctionExpr RewriteFunction(FunctionExpr fn)
            {
                var saved = _scope.Count;
                for (var i = 0; i < fn.Parameters.Count; i++) { _scope.Add(new ScopeEntry(fn.Parameters[i], null)); }
                if (fn.VarargName != null) { _scope.Add(new ScopeEntry(fn.VarargName, null)); }
                var body = RewriteBlock(fn.Body);
                PopTo(saved);
                return new FunctionExpr(fn.Parameters, body, fn.Line, fn.Column, fn.IsVararg, fn.VarargName);
            }

            IReadOnlyList<Expr> RewriteExprList(IReadOnlyList<Expr> list)
            {
                if (list.Count == 0) { return list; }
                var res = new Expr[list.Count];
                for (var i = 0; i < list.Count; i++) { res[i] = RewriteExpr(list[i]); }
                return res;
            }

            Expr RewriteExpr(Expr expr)
            {
                switch (expr)
                {
                    case CallExpr c:
                        {
                            var rewrittenArgs = RewriteExprList(c.Arguments);
                            if (c.Callee is IdentifierExpr calleeId)
                            {
                                var cand = ResolveCandidate(calleeId.Name);
                                if (cand != null
                                    && cand.Kind == InlineCandidateKind.ExprReturn
                                    && _inlineDepth < MaxInlineDepth
                                    && TryInlineExprCall(cand, rewrittenArgs, c.Line, c.Column, out var inlinedExpr))
                                {
                                    InlinedCount++;
                                    return inlinedExpr;
                                }
                                return new CallExpr(calleeId, rewrittenArgs, c.Line, c.Column);
                            }
                            return new CallExpr(RewriteExpr(c.Callee), rewrittenArgs, c.Line, c.Column);
                        }

                    case ParenExpr p:
                        return new ParenExpr(RewriteExpr(p.Inner), p.Line, p.Column);
                    case UnaryExpr u:
                        return new UnaryExpr(u.Op, RewriteExpr(u.Operand), u.Line, u.Column);
                    case BinaryExpr b:
                        return new BinaryExpr(b.Op, RewriteExpr(b.Left), RewriteExpr(b.Right), b.Line, b.Column);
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
                    case FunctionExpr fn:
                        return RewriteFunction(fn);
                    default:
                        return expr;
                }
            }

            bool TryInlineExprCall(
                InlineCandidate cand,
                IReadOnlyList<Expr> args,
                int line,
                int col,
                out Expr result)
            {
                result = null!;
                var paramCount = cand.Function.Parameters.Count;

                // 末尾が多値展開かつパラメータ数が余る場合は安全のため展開しない
                if (args.Count > 0 && args.Count < paramCount && IsMultiReturnExpr(args[args.Count - 1]))
                {
                    return false;
                }

                // 余剰引数は副作用ゼロのプリミティブ定数のみ破棄許可
                for (var i = paramCount; i < args.Count; i++)
                {
                    if (!IsPurePrimitiveInit(args[i]))
                    {
                        return false;
                    }
                }

                // 単独引数・1 回参照なら任意式（多値なら 1 値切り詰め）を安全に展開可能
                var isSingleOnceArg = args.Count == 1 && paramCount == 1 && cand.ParamUses[0] == 1;
                if (!isSingleOnceArg)
                {
                    for (var i = 0; i < args.Count && i < paramCount; i++)
                    {
                        var arg = args[i];
                        if (cand.ParamUses[i] == 0)
                        {
                            if (!IsPurePrimitiveInit(arg)) { return false; }
                        }
                        else
                        {
                            if (!IsSafeRepeatableArg(arg)) { return false; }
                        }
                    }
                }

                var subst = new Dictionary<string, Expr>(StringComparer.Ordinal);
                for (var i = 0; i < paramCount; i++)
                {
                    Expr bound;
                    if (i < args.Count)
                    {
                        bound = IsMultiReturnExpr(args[i])
                            ? new ParenExpr(args[i], args[i].Line, args[i].Column)
                            : args[i];
                    }
                    else
                    {
                        bound = new NilLiteralExpr(line, col);
                    }
                    subst[cand.Function.Parameters[i]] = bound;
                }

                _inlineDepth++;
                var cloned = SubstituteExpr(cand.ReturnExpr!, subst, line, col);
                _inlineDepth--;

                // 演算子優先度と 1 値返却を維持するため複合式は ParenExpr で包む
                result = IsPrimitiveConstant(cloned) || cloned is IdentifierExpr
                    ? cloned
                    : new ParenExpr(cloned, line, col);
                return true;
            }

            bool TryInlineVoidCall(
                InlineCandidate cand,
                IReadOnlyList<Expr> args,
                int line,
                int col,
                out DoStmt result)
            {
                result = null!;
                var paramCount = cand.Function.Parameters.Count;

                // 多値展開で引数がパラメータ数へ展開されるケースは安全のため展開しない
                if (args.Count > 0 && args.Count < paramCount && IsMultiReturnExpr(args[args.Count - 1]))
                {
                    return false;
                }

                // 関数本体内ローカル名が呼び出し側のローカル参照と衝突しないよう、
                // まず「直接置換できる非破壊パラメータ（定数またはローカル識別子）」と
                // 「一時 local で束縛すべきパラメータ」に分類する。
                var directSubst = new Dictionary<string, Expr>(StringComparer.Ordinal);
                var localNames = new List<string>();
                var localAttrs = new List<VarAttribute>();
                var localInits = new List<Expr>();

                // 余剰引数がある場合は副作用維持のため、そのまま展開を見送る（定数なら無視）
                for (var i = paramCount; i < args.Count; i++)
                {
                    if (!IsPurePrimitiveInit(args[i]))
                    {
                        return false;
                    }
                }

                var allArgsPureOrLocal = true;
                for (var i = 0; i < args.Count && i < paramCount; i++)
                {
                    if (!IsSafeRepeatableArg(args[i]))
                    {
                        allArgsPureOrLocal = false;
                        break;
                    }
                }

                for (var i = 0; i < paramCount; i++)
                {
                    var pName = cand.Function.Parameters[i];
                    var arg = i < args.Count ? args[i] : new NilLiteralExpr(line, col);

                    if (!cand.ParamMutated[i] && allArgsPureOrLocal && IsSafeRepeatableArg(arg))
                    {
                        directSubst[pName] = arg;
                    }
                    else
                    {
                        var syntheticName = $"\x01p{i}";
                        localNames.Add(syntheticName);
                        localAttrs.Add(VarAttribute.None);
                        localInits.Add(IsMultiReturnExpr(arg) ? new ParenExpr(arg, arg.Line, arg.Column) : arg);
                        directSubst[pName] = new IdentifierExpr(syntheticName, line, col);
                    }
                }

                var stmts = new List<Stmt>(cand.Function.Body.Statements.Count + 1);
                if (localNames.Count > 0)
                {
                    stmts.Add(new LocalDeclStmt(localNames, localAttrs, localInits, line, col));
                }

                _inlineDepth++;
                var localIdCounter = 0;
                for (var i = 0; i < cand.Function.Body.Statements.Count; i++)
                {
                    stmts.Add(SubstituteStmt(cand.Function.Body.Statements[i], directSubst, ref localIdCounter, line, col));
                }
                _inlineDepth--;

                result = new DoStmt(new BlockStmt(stmts, line, col), line, col);
                return true;
            }

            // プリミティブ定数、または呼び出し箇所の字句スコープに存在するローカル変数（グローバル参照は __index 副作用があり得るため不可）
            bool IsSafeRepeatableArg(Expr expr)
            {
                var e = UnwrapSingleValueParen(expr);
                if (IsPrimitiveConstant(e))
                {
                    return true;
                }
                if (e is IdentifierExpr id)
                {
                    return IsLocalInScope(id.Name);
                }
                return false;
            }

            bool IsLocalInScope(string name)
            {
                for (var i = _scope.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_scope[i].Name, name, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }

            InlineCandidate? ResolveCandidate(string name)
            {
                for (var i = _scope.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_scope[i].Name, name, StringComparison.Ordinal))
                    {
                        return _scope[i].Candidate;
                    }
                }
                return null;
            }

            static Stmt SubstituteStmt(Stmt stmt, Dictionary<string, Expr> subst, ref int localIdCounter, int line, int col)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        {
                            var blockSubst = new Dictionary<string, Expr>(subst, StringComparer.Ordinal);
                            var list = new List<Stmt>(d.Body.Statements.Count);
                            for (var i = 0; i < d.Body.Statements.Count; i++)
                            {
                                list.Add(SubstituteStmt(d.Body.Statements[i], blockSubst, ref localIdCounter, line, col));
                            }
                            return new DoStmt(new BlockStmt(list, line, col), line, col);
                        }

                    case LocalDeclStmt decl:
                        {
                            // 初期化式は古い置換マップで評価し、新ローカル名は衝突不可能な衛生名へリネームする
                            var inits = new Expr[decl.Initializers.Count];
                            for (var i = 0; i < decl.Initializers.Count; i++)
                            {
                                inits[i] = SubstituteExpr(decl.Initializers[i], subst, line, col);
                            }
                            var renamedNames = new string[decl.Names.Count];
                            for (var i = 0; i < decl.Names.Count; i++)
                            {
                                var synth = $"\x01l{localIdCounter++}";
                                renamedNames[i] = synth;
                                subst[decl.Names[i]] = new IdentifierExpr(synth, line, col);
                            }
                            return new LocalDeclStmt(renamedNames, decl.Attributes, inits, line, col);
                        }

                    case AssignStmt assign:
                        {
                            var targets = new Expr[assign.Targets.Count];
                            for (var i = 0; i < assign.Targets.Count; i++)
                            {
                                targets[i] = SubstituteExpr(assign.Targets[i], subst, line, col);
                            }
                            var values = new Expr[assign.Values.Count];
                            for (var i = 0; i < assign.Values.Count; i++)
                            {
                                values[i] = SubstituteExpr(assign.Values[i], subst, line, col);
                            }
                            return new AssignStmt(targets, values, line, col);
                        }

                    case IfStmt ifs:
                        {
                            var branches = new IfBranch[ifs.Branches.Count];
                            for (var i = 0; i < ifs.Branches.Count; i++)
                            {
                                var branchSubst = new Dictionary<string, Expr>(subst, StringComparer.Ordinal);
                                var bStmts = new List<Stmt>(ifs.Branches[i].Body.Statements.Count);
                                for (var k = 0; k < ifs.Branches[i].Body.Statements.Count; k++)
                                {
                                    bStmts.Add(SubstituteStmt(ifs.Branches[i].Body.Statements[k], branchSubst, ref localIdCounter, line, col));
                                }
                                branches[i] = new IfBranch(
                                    SubstituteExpr(ifs.Branches[i].Condition, subst, line, col),
                                    new BlockStmt(bStmts, line, col));
                            }
                            BlockStmt? elseBody = null;
                            if (ifs.ElseBody != null)
                            {
                                var elseSubst = new Dictionary<string, Expr>(subst, StringComparer.Ordinal);
                                var eStmts = new List<Stmt>(ifs.ElseBody.Statements.Count);
                                for (var k = 0; k < ifs.ElseBody.Statements.Count; k++)
                                {
                                    eStmts.Add(SubstituteStmt(ifs.ElseBody.Statements[k], elseSubst, ref localIdCounter, line, col));
                                }
                                elseBody = new BlockStmt(eStmts, line, col);
                            }
                            return new IfStmt(branches, elseBody, line, col);
                        }

                    default:
                        return stmt;
                }
            }

            static Expr SubstituteExpr(Expr expr, Dictionary<string, Expr> subst, int line, int col)
            {
                switch (expr)
                {
                    case IdentifierExpr id:
                        if (subst.TryGetValue(id.Name, out var replacement))
                        {
                            return CloneSimpleOrWrap(replacement, line, col);
                        }
                        return new IdentifierExpr(id.Name, line, col);

                    case NilLiteralExpr:
                        return new NilLiteralExpr(line, col);
                    case BoolLiteralExpr b:
                        return new BoolLiteralExpr(b.Value, line, col);
                    case IntLiteralExpr iv:
                        return new IntLiteralExpr(iv.Value, line, col);
                    case NumberLiteralExpr nv:
                        return new NumberLiteralExpr(nv.Value, line, col);
                    case StringLiteralExpr sv:
                        return new StringLiteralExpr(sv.Value, line, col);
                    case ParenExpr p:
                        return new ParenExpr(SubstituteExpr(p.Inner, subst, line, col), line, col);
                    case UnaryExpr u:
                        return new UnaryExpr(u.Op, SubstituteExpr(u.Operand, subst, line, col), line, col);
                    case BinaryExpr b:
                        return new BinaryExpr(
                            b.Op,
                            SubstituteExpr(b.Left, subst, line, col),
                            SubstituteExpr(b.Right, subst, line, col),
                            line,
                            col);
                    case FieldAccessExpr f:
                        return new FieldAccessExpr(SubstituteExpr(f.Target, subst, line, col), f.FieldName, line, col);
                    case IndexAccessExpr idx:
                        return new IndexAccessExpr(
                            SubstituteExpr(idx.Target, subst, line, col),
                            SubstituteExpr(idx.Index, subst, line, col),
                            line,
                            col);
                    case TableConstructorExpr tbl:
                        {
                            var fields = new TableField[tbl.Fields.Count];
                            for (var i = 0; i < tbl.Fields.Count; i++)
                            {
                                var fld = tbl.Fields[i];
                                fields[i] = new TableField(
                                    fld.Kind,
                                    fld.Name,
                                    fld.Key != null ? SubstituteExpr(fld.Key, subst, line, col) : null,
                                    SubstituteExpr(fld.Value, subst, line, col),
                                    line,
                                    col);
                            }
                            return new TableConstructorExpr(fields, line, col);
                        }
                    default:
                        return expr;
                }
            }

            static Expr CloneSimpleOrWrap(Expr e, int line, int col) => e switch
            {
                NilLiteralExpr => new NilLiteralExpr(line, col),
                BoolLiteralExpr b => new BoolLiteralExpr(b.Value, line, col),
                IntLiteralExpr iv => new IntLiteralExpr(iv.Value, line, col),
                NumberLiteralExpr nv => new NumberLiteralExpr(nv.Value, line, col),
                StringLiteralExpr sv => new StringLiteralExpr(sv.Value, line, col),
                IdentifierExpr id => new IdentifierExpr(id.Name, line, col),
                _ => new ParenExpr(e, line, col),
            };

            void PopTo(int count)
            {
                if (_scope.Count > count) { _scope.RemoveRange(count, _scope.Count - count); }
            }
        }
    }
}
