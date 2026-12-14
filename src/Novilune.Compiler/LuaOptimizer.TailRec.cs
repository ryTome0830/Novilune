using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    static partial class LuaOptimizer
    {
        // ============================================================
        // Level 3 Pass B: 末尾自己再帰のループ化（新規 OpCode なし）
        //   `local function f(p1, p2) ... return f(e1, e2) end`
        //   を関数先頭の内部ラベル `::\x01tco::` と並列代入 `p1, p2 = e1, e2; goto \x01tco` へ変換。
        //   - TailCall / GetUpvalue / フレーム再構築を完全消滅させ、純粋なレジスタジャンプへ落とす。
        //   - パラメータが子クロージャへ捕捉されている関数や、再代入される関数、
        //     呼び出し箇所で関数名・パラメータ名がシャドーイングされている場合は安全にスキップする。
        // ============================================================
        const string TcoLabelName = "\x01tco";

        static BlockStmt LoopifyTailSelfRecursion(BlockStmt chunk, LuaCompileOptions options)
        {
            if (options.IsUseDebugLibrary)
            {
                return chunk;
            }

            var funcMutated = new Dictionary<AstNode, bool>();
            new InlineMutationAnalyzer(funcMutated).AnalyzeBlock(chunk);

            return new TailRecursionLoopifier(funcMutated).RewriteBlock(chunk);
        }

        sealed class TailRecursionLoopifier
        {
            readonly Dictionary<AstNode, bool> _mutated;

            public TailRecursionLoopifier(Dictionary<AstNode, bool> mutated) => _mutated = mutated;

            public BlockStmt RewriteBlock(BlockStmt block)
            {
                var stmts = new List<Stmt>(block.Statements.Count);
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    stmts.Add(RewriteStmt(block.Statements[i]));
                }
                return new BlockStmt(stmts, block.Line, block.Column);
            }

            Stmt RewriteStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case LocalFunctionStmt lf:
                        {
                            var rewrittenFn = RewriteFunctionExpr(lf.Function);
                            if (_mutated.TryGetValue(lf, out var isMut) && !isMut)
                            {
                                rewrittenFn = TryTransformTailSelfRecursion(lf.Name, rewrittenFn);
                            }
                            return new LocalFunctionStmt(lf.Name, rewrittenFn, lf.Line, lf.Column);
                        }

                    case DoStmt d:
                        return new DoStmt(RewriteBlock(d.Body), d.Line, d.Column);
                    case LocalDeclStmt decl:
                        return new LocalDeclStmt(decl.Names, decl.Attributes, RewriteExprList(decl.Initializers), decl.Line, decl.Column);
                    case GlobalDeclStmt gd:
                        return new GlobalDeclStmt(gd.Kind, gd.Names, gd.Attributes, RewriteExprList(gd.Initializers), gd.Line, gd.Column);
                    case GlobalFunctionStmt gf:
                        return new GlobalFunctionStmt(gf.Name, RewriteFunctionExpr(gf.Function), gf.Line, gf.Column);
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

            FunctionExpr RewriteFunctionExpr(FunctionExpr fn)
                => new FunctionExpr(fn.Parameters, RewriteBlock(fn.Body), fn.Line, fn.Column, fn.IsVararg, fn.VarargName);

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
                    case FunctionExpr fn: return RewriteFunctionExpr(fn);
                    case ParenExpr p: return new ParenExpr(RewriteExpr(p.Inner), p.Line, p.Column);
                    case UnaryExpr u: return new UnaryExpr(u.Op, RewriteExpr(u.Operand), u.Line, u.Column);
                    case BinaryExpr b: return new BinaryExpr(b.Op, RewriteExpr(b.Left), RewriteExpr(b.Right), b.Line, b.Column);
                    case CallExpr c: return new CallExpr(RewriteExpr(c.Callee), RewriteExprList(c.Arguments), c.Line, c.Column);
                    case MethodCallExpr m: return new MethodCallExpr(RewriteExpr(m.Receiver), m.MethodName, RewriteExprList(m.Arguments), m.Line, m.Column);
                    case FieldAccessExpr f: return new FieldAccessExpr(RewriteExpr(f.Target), f.FieldName, f.Line, f.Column);
                    case IndexAccessExpr idx: return new IndexAccessExpr(RewriteExpr(idx.Target), RewriteExpr(idx.Index), idx.Line, idx.Column);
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

            static FunctionExpr TryTransformTailSelfRecursion(string funcName, FunctionExpr fn)
            {
                if (fn.IsVararg || fn.VarargName != null)
                {
                    return fn;
                }

                // パラメータに重複名や関数名自身のシャドーイングがある場合はスキップ
                var paramSet = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < fn.Parameters.Count; i++)
                {
                    var p = fn.Parameters[i];
                    if (string.Equals(p, funcName, StringComparison.Ordinal) || !paramSet.Add(p))
                    {
                        return fn;
                    }
                }

                // いずれかのパラメータが子クロージャに捕捉されている場合は、反復ごとに新束縛が必要なためスキップ
                if (AnyParamCapturedByChildClosure(fn.Body, paramSet))
                {
                    return fn;
                }

                var shadowed = new Dictionary<string, int>(StringComparer.Ordinal);
                var transformedCount = 0;
                var rewrittenBody = RewriteTailReturnsInBlock(fn.Body, funcName, fn.Parameters, paramSet, shadowed, ref transformedCount);
                if (transformedCount == 0)
                {
                    return fn;
                }

                var stmts = new List<Stmt>(rewrittenBody.Statements.Count + 1);
                stmts.Add(new LabelStmt(TcoLabelName, fn.Line, fn.Column));
                stmts.AddRange(rewrittenBody.Statements);
                return new FunctionExpr(fn.Parameters, new BlockStmt(stmts, fn.Body.Line, fn.Body.Column), fn.Line, fn.Column, fn.IsVararg, fn.VarargName);
            }

            static BlockStmt RewriteTailReturnsInBlock(
                BlockStmt block,
                string funcName,
                IReadOnlyList<string> parameters,
                HashSet<string> paramSet,
                Dictionary<string, int> shadowed,
                ref int transformedCount)
            {
                var addedShadows = new List<string>();
                var stmts = new List<Stmt>(block.Statements.Count);

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    var s = block.Statements[i];
                    switch (s)
                    {
                        case ReturnStmt ret:
                            if (TryRewriteTailReturn(ret, funcName, parameters, shadowed, stmts))
                            {
                                transformedCount++;
                            }
                            else
                            {
                                stmts.Add(ret);
                            }
                            break;

                        case LocalDeclStmt decl:
                            stmts.Add(decl);
                            for (var k = 0; k < decl.Names.Count; k++)
                            {
                                TrackShadow(decl.Names[k], funcName, paramSet, shadowed, addedShadows);
                            }
                            break;

                        case LocalFunctionStmt lf:
                            TrackShadow(lf.Name, funcName, paramSet, shadowed, addedShadows);
                            stmts.Add(lf);
                            break;

                        case DoStmt d:
                            stmts.Add(new DoStmt(
                                RewriteTailReturnsInBlock(d.Body, funcName, parameters, paramSet, shadowed, ref transformedCount),
                                d.Line, d.Column));
                            break;

                        case IfStmt ifs:
                            {
                                var branches = new IfBranch[ifs.Branches.Count];
                                for (var b = 0; b < ifs.Branches.Count; b++)
                                {
                                    branches[b] = new IfBranch(
                                        ifs.Branches[b].Condition,
                                        RewriteTailReturnsInBlock(ifs.Branches[b].Body, funcName, parameters, paramSet, shadowed, ref transformedCount));
                                }
                                var elseBody = ifs.ElseBody != null
                                    ? RewriteTailReturnsInBlock(ifs.ElseBody, funcName, parameters, paramSet, shadowed, ref transformedCount)
                                    : null;
                                stmts.Add(new IfStmt(branches, elseBody, ifs.Line, ifs.Column));
                                break;
                            }

                        case WhileStmt w:
                            stmts.Add(new WhileStmt(
                                w.Condition,
                                RewriteTailReturnsInBlock(w.Body, funcName, parameters, paramSet, shadowed, ref transformedCount),
                                w.Line, w.Column));
                            break;

                        case RepeatStmt rep:
                            stmts.Add(new RepeatStmt(
                                RewriteTailReturnsInBlock(rep.Body, funcName, parameters, paramSet, shadowed, ref transformedCount),
                                rep.Condition,
                                rep.Line, rep.Column));
                            break;

                        case NumericForStmt nf:
                            {
                                var forShadows = new List<string>();
                                TrackShadow(nf.VariableName, funcName, paramSet, shadowed, forShadows);
                                var body = RewriteTailReturnsInBlock(nf.Body, funcName, parameters, paramSet, shadowed, ref transformedCount);
                                Unshadow(forShadows, shadowed);
                                stmts.Add(new NumericForStmt(nf.VariableName, nf.Init, nf.Limit, nf.Step, body, nf.Line, nf.Column));
                                break;
                            }

                        case GenericForStmt gf:
                            {
                                var forShadows = new List<string>();
                                for (var k = 0; k < gf.VariableNames.Count; k++)
                                {
                                    TrackShadow(gf.VariableNames[k], funcName, paramSet, shadowed, forShadows);
                                }
                                var body = RewriteTailReturnsInBlock(gf.Body, funcName, parameters, paramSet, shadowed, ref transformedCount);
                                Unshadow(forShadows, shadowed);
                                stmts.Add(new GenericForStmt(gf.VariableNames, gf.Iterators, body, gf.Line, gf.Column));
                                break;
                            }

                        default:
                            stmts.Add(s);
                            break;
                    }
                }

                Unshadow(addedShadows, shadowed);
                return new BlockStmt(stmts, block.Line, block.Column);
            }

            static bool TryRewriteTailReturn(
                ReturnStmt ret,
                string funcName,
                IReadOnlyList<string> parameters,
                Dictionary<string, int> shadowed,
                List<Stmt> output)
            {
                if (ret.Values.Count != 1
                    || ret.Values[0] is not CallExpr call
                    || call.Callee is not IdentifierExpr calleeId
                    || !string.Equals(calleeId.Name, funcName, StringComparison.Ordinal))
                {
                    return false;
                }

                // 関数名またはいずれかのパラメータ名がシャドーイングされている箇所は書き換えない
                if (shadowed.Count > 0)
                {
                    return false;
                }

                var paramCount = parameters.Count;
                if (paramCount == 0)
                {
                    if (call.Arguments.Count > 0)
                    {
                        return false;
                    }
                    output.Add(new GotoStmt(TcoLabelName, ret.Line, ret.Column));
                    return true;
                }

                // 2 引数で第 2 引数が第 1 パラメータに依存しない場合は逐次代入に落とし、一時 Move 2 命令を削減
                if (paramCount == 2
                    && call.Arguments.Count == 2
                    && !IsMultiReturnExpr(call.Arguments[0])
                    && !IsMultiReturnExpr(call.Arguments[1])
                    && !ExprMentionsIdentifier(call.Arguments[1], parameters[0]))
                {
                    output.Add(new AssignStmt(
                        new Expr[] { new IdentifierExpr(parameters[0], ret.Line, ret.Column) },
                        new Expr[] { call.Arguments[0] },
                        ret.Line, ret.Column));
                    output.Add(new AssignStmt(
                        new Expr[] { new IdentifierExpr(parameters[1], ret.Line, ret.Column) },
                        new Expr[] { call.Arguments[1] },
                        ret.Line, ret.Column));
                    output.Add(new GotoStmt(TcoLabelName, ret.Line, ret.Column));
                    return true;
                }

                var targets = new Expr[paramCount];
                for (var i = 0; i < paramCount; i++)
                {
                    targets[i] = new IdentifierExpr(parameters[i], ret.Line, ret.Column);
                }

                IReadOnlyList<Expr> values = call.Arguments.Count == 0
                    ? new Expr[] { new NilLiteralExpr(ret.Line, ret.Column) }
                    : call.Arguments;

                output.Add(new AssignStmt(targets, values, ret.Line, ret.Column));
                output.Add(new GotoStmt(TcoLabelName, ret.Line, ret.Column));
                return true;
            }

            static void TrackShadow(
                string name,
                string funcName,
                HashSet<string> paramSet,
                Dictionary<string, int> shadowed,
                List<string> added)
            {
                if (string.Equals(name, funcName, StringComparison.Ordinal) || paramSet.Contains(name))
                {
                    shadowed.TryGetValue(name, out var prev);
                    shadowed[name] = prev + 1;
                    added.Add(name);
                }
            }

            static void Unshadow(List<string> added, Dictionary<string, int> shadowed)
            {
                for (var i = 0; i < added.Count; i++)
                {
                    var name = added[i];
                    var next = shadowed[name] - 1;
                    if (next <= 0) { shadowed.Remove(name); }
                    else { shadowed[name] = next; }
                }
            }

            static bool AnyParamCapturedByChildClosure(BlockStmt body, HashSet<string> paramSet)
            {
                if (paramSet.Count == 0) { return false; }
                return ScanBlockForChildCapture(body, paramSet, insideChildClosure: false);
            }

            static bool ScanBlockForChildCapture(BlockStmt block, HashSet<string> paramSet, bool insideChildClosure)
            {
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (ScanStmtForChildCapture(block.Statements[i], paramSet, insideChildClosure))
                    {
                        return true;
                    }
                }
                return false;
            }

            static bool ScanStmtForChildCapture(Stmt stmt, HashSet<string> paramSet, bool insideChildClosure)
            {
                switch (stmt)
                {
                    case DoStmt d: return ScanBlockForChildCapture(d.Body, paramSet, insideChildClosure);
                    case LocalDeclStmt decl: return ScanExprListForChildCapture(decl.Initializers, paramSet, insideChildClosure);
                    case LocalFunctionStmt lf: return ScanBlockForChildCapture(lf.Function.Body, paramSet, insideChildClosure: true);
                    case GlobalDeclStmt gd: return ScanExprListForChildCapture(gd.Initializers, paramSet, insideChildClosure);
                    case GlobalFunctionStmt gf: return ScanBlockForChildCapture(gf.Function.Body, paramSet, insideChildClosure: true);
                    case AssignStmt assign:
                        return ScanExprListForChildCapture(assign.Targets, paramSet, insideChildClosure)
                            || ScanExprListForChildCapture(assign.Values, paramSet, insideChildClosure);
                    case CallStmt call: return ScanExprForChildCapture(call.Call, paramSet, insideChildClosure);
                    case IfStmt ifs:
                        for (var i = 0; i < ifs.Branches.Count; i++)
                        {
                            if (ScanExprForChildCapture(ifs.Branches[i].Condition, paramSet, insideChildClosure)
                                || ScanBlockForChildCapture(ifs.Branches[i].Body, paramSet, insideChildClosure))
                            {
                                return true;
                            }
                        }
                        return ifs.ElseBody != null && ScanBlockForChildCapture(ifs.ElseBody, paramSet, insideChildClosure);
                    case WhileStmt w:
                        return ScanExprForChildCapture(w.Condition, paramSet, insideChildClosure)
                            || ScanBlockForChildCapture(w.Body, paramSet, insideChildClosure);
                    case RepeatStmt rep:
                        return ScanBlockForChildCapture(rep.Body, paramSet, insideChildClosure)
                            || ScanExprForChildCapture(rep.Condition, paramSet, insideChildClosure);
                    case NumericForStmt nf:
                        return ScanExprForChildCapture(nf.Init, paramSet, insideChildClosure)
                            || ScanExprForChildCapture(nf.Limit, paramSet, insideChildClosure)
                            || (nf.Step != null && ScanExprForChildCapture(nf.Step, paramSet, insideChildClosure))
                            || ScanBlockForChildCapture(nf.Body, paramSet, insideChildClosure);
                    case GenericForStmt gf:
                        return ScanExprListForChildCapture(gf.Iterators, paramSet, insideChildClosure)
                            || ScanBlockForChildCapture(gf.Body, paramSet, insideChildClosure);
                    case ReturnStmt ret:
                        return ScanExprListForChildCapture(ret.Values, paramSet, insideChildClosure);
                    default:
                        return false;
                }
            }

            static bool ScanExprListForChildCapture(IReadOnlyList<Expr> list, HashSet<string> paramSet, bool insideChildClosure)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (ScanExprForChildCapture(list[i], paramSet, insideChildClosure)) { return true; }
                }
                return false;
            }

            static bool ScanExprForChildCapture(Expr expr, HashSet<string> paramSet, bool insideChildClosure)
            {
                switch (expr)
                {
                    case IdentifierExpr id:
                        return insideChildClosure && paramSet.Contains(id.Name);
                    case FunctionExpr fn:
                        return ScanBlockForChildCapture(fn.Body, paramSet, insideChildClosure: true);
                    case ParenExpr p: return ScanExprForChildCapture(p.Inner, paramSet, insideChildClosure);
                    case UnaryExpr u: return ScanExprForChildCapture(u.Operand, paramSet, insideChildClosure);
                    case BinaryExpr b:
                        return ScanExprForChildCapture(b.Left, paramSet, insideChildClosure)
                            || ScanExprForChildCapture(b.Right, paramSet, insideChildClosure);
                    case CallExpr c:
                        return ScanExprForChildCapture(c.Callee, paramSet, insideChildClosure)
                            || ScanExprListForChildCapture(c.Arguments, paramSet, insideChildClosure);
                    case MethodCallExpr m:
                        return ScanExprForChildCapture(m.Receiver, paramSet, insideChildClosure)
                            || ScanExprListForChildCapture(m.Arguments, paramSet, insideChildClosure);
                    case FieldAccessExpr f: return ScanExprForChildCapture(f.Target, paramSet, insideChildClosure);
                    case IndexAccessExpr idx:
                        return ScanExprForChildCapture(idx.Target, paramSet, insideChildClosure)
                            || ScanExprForChildCapture(idx.Index, paramSet, insideChildClosure);
                    case TableConstructorExpr tbl:
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            if ((fld.Key != null && ScanExprForChildCapture(fld.Key, paramSet, insideChildClosure))
                                || ScanExprForChildCapture(fld.Value, paramSet, insideChildClosure))
                            {
                                return true;
                            }
                        }
                        return false;
                    default:
                        return false;
                }
            }

            static bool ExprMentionsIdentifier(Expr expr, string name)
            {
                switch (expr)
                {
                    case IdentifierExpr id: return string.Equals(id.Name, name, StringComparison.Ordinal);
                    case ParenExpr p: return ExprMentionsIdentifier(p.Inner, name);
                    case UnaryExpr u: return ExprMentionsIdentifier(u.Operand, name);
                    case BinaryExpr b: return ExprMentionsIdentifier(b.Left, name) || ExprMentionsIdentifier(b.Right, name);
                    case CallExpr c:
                        if (ExprMentionsIdentifier(c.Callee, name)) { return true; }
                        for (var i = 0; i < c.Arguments.Count; i++)
                        {
                            if (ExprMentionsIdentifier(c.Arguments[i], name)) { return true; }
                        }
                        return false;
                    case MethodCallExpr m:
                        if (ExprMentionsIdentifier(m.Receiver, name)) { return true; }
                        for (var i = 0; i < m.Arguments.Count; i++)
                        {
                            if (ExprMentionsIdentifier(m.Arguments[i], name)) { return true; }
                        }
                        return false;
                    case FieldAccessExpr f: return ExprMentionsIdentifier(f.Target, name);
                    case IndexAccessExpr idx: return ExprMentionsIdentifier(idx.Target, name) || ExprMentionsIdentifier(idx.Index, name);
                    case TableConstructorExpr tbl:
                        for (var i = 0; i < tbl.Fields.Count; i++)
                        {
                            var fld = tbl.Fields[i];
                            if ((fld.Key != null && ExprMentionsIdentifier(fld.Key, name))
                                || ExprMentionsIdentifier(fld.Value, name))
                            {
                                return true;
                            }
                        }
                        return false;
                    case FunctionExpr:
                        return true; // 保守的に依存扱い
                    default:
                        return false;
                }
            }
        }
    }
}
