using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    /// <summary>
    /// コンパイラ最適化パス（Level 1: 定数畳み込み・&lt;const&gt; および実質不変ローカル変数の定数伝播・DCE）。
    /// - 再代入されないローカル変数を字句スコープ単位で厳密トレース（クロージャ内代入・シャドーイングを考慮）
    /// - ゼロ除算・NaN・文字列算術メタメソッド・多値切り詰め等の Lua セマンティクスを 100% 保持
    /// - 定数分岐・到達不能文・畳み込み後の未使用純粋定数ローカルを安全に除去（DCE）
    /// </summary>
    static partial class LuaOptimizer
    {
        const int MaxFoldedConcatBytes = 4096;

        sealed class VarBinding
        {
            public readonly string Name;
            public readonly bool IsDeclaredConst;
            public readonly int FunctionDepth;
            public bool IsMutated;
            public bool IsCapturedByChild;
            public Expr? ConstantExpr;

            public VarBinding(string name, bool isDeclaredConst, int functionDepth)
            {
                Name = name;
                IsDeclaredConst = isDeclaredConst;
                FunctionDepth = functionDepth;
            }
        }

        public static BlockStmt Optimize(BlockStmt chunk, LuaCompileOptions options)
        {
            var result = RunLevel1Pass(chunk, options);

            if (options.OptimizationLevel >= 3)
            {
                result = InlineSmallLocalFunctions(result, options, out var didInline);
                if (didInline)
                {
                    // インライン展開で露出した定数式・不要分岐・未使用ローカルを再畳み込み＆DCE
                    result = RunLevel1Pass(result, options);
                }

                result = LoopifyTailSelfRecursion(result, options);
            }

            return result;
        }

        static BlockStmt RunLevel1Pass(BlockStmt chunk, LuaCompileOptions options)
        {
            var declBindings = new Dictionary<LocalDeclStmt, VarBinding[]>();
            var analyzer = new MutationAnalyzer(declBindings);
            analyzer.AnalyzeBlock(chunk);

            var rewriter = new ConstantFolder(declBindings, options);
            var folded = rewriter.RewriteBlock(chunk);
            return EliminateDeadCode(folded, options);
        }

        static bool IsMultiReturnExpr(Expr expr)
            => expr is CallExpr || expr is MethodCallExpr || expr is VarargExpr;

        static bool IsPrimitiveConstant(Expr expr)
            => expr is NilLiteralExpr
            || expr is BoolLiteralExpr
            || expr is IntLiteralExpr
            || expr is NumberLiteralExpr
            || expr is StringLiteralExpr;

        static Expr UnwrapConstantParen(Expr expr)
        {
            while (expr is ParenExpr p && IsPrimitiveConstant(p.Inner))
            {
                expr = p.Inner;
            }
            return expr;
        }

        static Expr UnwrapSingleValueParen(Expr expr)
        {
            while (expr is ParenExpr p && !IsMultiReturnExpr(p.Inner))
            {
                expr = p.Inner;
            }
            return expr;
        }

        // ============================================================
        // Pass 1: 全関数の字句スコープを走査し、再代入・クロージャ捕捉の有無を厳密解析
        // ============================================================
        sealed class MutationAnalyzer
        {
            readonly Dictionary<LocalDeclStmt, VarBinding[]> _declBindings;
            readonly List<VarBinding> _scope = new();
            int _funcDepth;

            public MutationAnalyzer(Dictionary<LocalDeclStmt, VarBinding[]> declBindings)
                => _declBindings = declBindings;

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
                        {
                            for (var i = 0; i < decl.Initializers.Count; i++)
                            {
                                AnalyzeExpr(decl.Initializers[i]);
                            }

                            var bindings = new VarBinding[decl.Names.Count];
                            for (var i = 0; i < decl.Names.Count; i++)
                            {
                                var isConst = i < decl.Attributes.Count && decl.Attributes[i] == VarAttribute.Const;
                                var b = new VarBinding(decl.Names[i], isConst, _funcDepth);
                                bindings[i] = b;
                                _scope.Add(b);
                            }
                            _declBindings[decl] = bindings;
                            break;
                        }

                    case LocalFunctionStmt lf:
                        {
                            var b = new VarBinding(lf.Name, isDeclaredConst: false, _funcDepth) { IsMutated = true };
                            _scope.Add(b);
                            AnalyzeFunction(lf.Function);
                            break;
                        }

                    case GlobalDeclStmt gd:
                        for (var i = 0; i < gd.Initializers.Count; i++)
                        {
                            AnalyzeExpr(gd.Initializers[i]);
                        }
                        break;

                    case GlobalFunctionStmt gf:
                        AnalyzeFunction(gf.Function);
                        break;

                    case AssignStmt assign:
                        for (var i = 0; i < assign.Targets.Count; i++)
                        {
                            var target = assign.Targets[i];
                            if (target is IdentifierExpr id)
                            {
                                var binding = Resolve(id.Name);
                                if (binding is not null)
                                {
                                    binding.IsMutated = true;
                                    if (binding.FunctionDepth < _funcDepth)
                                    {
                                        binding.IsCapturedByChild = true;
                                    }
                                }
                            }
                            else
                            {
                                AnalyzeExpr(target);
                            }
                        }
                        for (var i = 0; i < assign.Values.Count; i++)
                        {
                            AnalyzeExpr(assign.Values[i]);
                        }
                        break;

                    case CallStmt call:
                        AnalyzeExpr(call.Call);
                        break;

                    case IfStmt ifStmt:
                        for (var i = 0; i < ifStmt.Branches.Count; i++)
                        {
                            AnalyzeExpr(ifStmt.Branches[i].Condition);
                            AnalyzeBlock(ifStmt.Branches[i].Body);
                        }
                        if (ifStmt.ElseBody is not null)
                        {
                            AnalyzeBlock(ifStmt.ElseBody);
                        }
                        break;

                    case WhileStmt w:
                        AnalyzeExpr(w.Condition);
                        AnalyzeBlock(w.Body);
                        break;

                    case RepeatStmt rep:
                        {
                            // Lua 仕様: repeat 本体で宣言した local は until 条件式から参照可能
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
                            if (nf.Step is not null) { AnalyzeExpr(nf.Step); }

                            var saved = _scope.Count;
                            _scope.Add(new VarBinding(nf.VariableName, isDeclaredConst: false, _funcDepth) { IsMutated = true });
                            AnalyzeBlock(nf.Body);
                            PopTo(saved);
                            break;
                        }

                    case GenericForStmt gf:
                        {
                            for (var i = 0; i < gf.Iterators.Count; i++)
                            {
                                AnalyzeExpr(gf.Iterators[i]);
                            }

                            var saved = _scope.Count;
                            for (var i = 0; i < gf.VariableNames.Count; i++)
                            {
                                _scope.Add(new VarBinding(gf.VariableNames[i], isDeclaredConst: false, _funcDepth) { IsMutated = true });
                            }
                            AnalyzeBlock(gf.Body);
                            PopTo(saved);
                            break;
                        }

                    case ReturnStmt ret:
                        for (var i = 0; i < ret.Values.Count; i++)
                        {
                            AnalyzeExpr(ret.Values[i]);
                        }
                        break;

                    case BreakStmt:
                    case LabelStmt:
                    case GotoStmt:
                        break;
                }
            }

            void AnalyzeFunction(FunctionExpr fn)
            {
                var saved = _scope.Count;
                _funcDepth++;
                for (var i = 0; i < fn.Parameters.Count; i++)
                {
                    _scope.Add(new VarBinding(fn.Parameters[i], isDeclaredConst: false, _funcDepth) { IsMutated = true });
                }
                if (fn.VarargName is not null)
                {
                    _scope.Add(new VarBinding(fn.VarargName, isDeclaredConst: true, _funcDepth) { IsMutated = true });
                }
                AnalyzeBlock(fn.Body);
                _funcDepth--;
                PopTo(saved);
            }

            void AnalyzeExpr(Expr expr)
            {
                switch (expr)
                {
                    case IdentifierExpr id:
                        {
                            var b = Resolve(id.Name);
                            if (b is not null && b.FunctionDepth < _funcDepth)
                            {
                                b.IsCapturedByChild = true;
                            }
                            break;
                        }

                    case ParenExpr p:
                        AnalyzeExpr(p.Inner);
                        break;

                    case UnaryExpr u:
                        AnalyzeExpr(u.Operand);
                        break;

                    case BinaryExpr bin:
                        AnalyzeExpr(bin.Left);
                        AnalyzeExpr(bin.Right);
                        break;

                    case CallExpr call:
                        AnalyzeExpr(call.Callee);
                        for (var i = 0; i < call.Arguments.Count; i++) { AnalyzeExpr(call.Arguments[i]); }
                        break;

                    case MethodCallExpr mcall:
                        AnalyzeExpr(mcall.Receiver);
                        for (var i = 0; i < mcall.Arguments.Count; i++) { AnalyzeExpr(mcall.Arguments[i]); }
                        break;

                    case FieldAccessExpr fa:
                        AnalyzeExpr(fa.Target);
                        break;

                    case IndexAccessExpr ia:
                        AnalyzeExpr(ia.Target);
                        AnalyzeExpr(ia.Index);
                        break;

                    case TableConstructorExpr tc:
                        for (var i = 0; i < tc.Fields.Count; i++)
                        {
                            if (tc.Fields[i].Key is not null) { AnalyzeExpr(tc.Fields[i].Key!); }
                            AnalyzeExpr(tc.Fields[i].Value);
                        }
                        break;

                    case FunctionExpr fn:
                        AnalyzeFunction(fn);
                        break;
                }
            }

            VarBinding? Resolve(string name)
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
                if (_scope.Count > count)
                {
                    _scope.RemoveRange(count, _scope.Count - count);
                }
            }
        }

        // ============================================================
        // Pass 2: 定数伝播 & 定数畳み込みリライター
        // ============================================================
        sealed class ConstantFolder
        {
            readonly Dictionary<LocalDeclStmt, VarBinding[]> _declBindings;
            readonly LuaCompileOptions _options;
            readonly List<VarBinding> _scope = new();
            int _funcDepth;

            public ConstantFolder(Dictionary<LocalDeclStmt, VarBinding[]> declBindings, LuaCompileOptions options)
            {
                _declBindings = declBindings;
                _options = options;
            }

            public BlockStmt RewriteBlock(BlockStmt block)
            {
                var saved = _scope.Count;
                var list = new List<Stmt>(block.Statements.Count);
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    list.Add(RewriteStmt(block.Statements[i]));
                }
                PopTo(saved);
                return new BlockStmt(list, block.Line, block.Column);
            }

            Stmt RewriteStmt(Stmt stmt)
            {
                switch (stmt)
                {
                    case DoStmt d:
                        return new DoStmt(RewriteBlock(d.Body), d.Line, d.Column);

                    case LocalDeclStmt decl:
                        {
                            var inits = new List<Expr>(decl.Initializers.Count);
                            for (var i = 0; i < decl.Initializers.Count; i++)
                            {
                                inits.Add(RewriteExpr(decl.Initializers[i]));
                            }

                            var lastIsMulti = inits.Count > 0 && IsMultiReturnExpr(inits[inits.Count - 1]);
                            var bindings = _declBindings[decl];

                            for (var i = 0; i < bindings.Length; i++)
                            {
                                var b = bindings[i];
                                if (b.IsDeclaredConst || !b.IsMutated)
                                {
                                    if (i < inits.Count)
                                    {
                                        var isTailMulti = i == inits.Count - 1 && lastIsMulti;
                                        if (!isTailMulti)
                                        {
                                            var unwrapped = UnwrapConstantParen(inits[i]);
                                            if (IsPrimitiveConstant(unwrapped))
                                            {
                                                b.ConstantExpr = unwrapped;
                                            }
                                        }
                                    }
                                    else if (!lastIsMulti)
                                    {
                                        // 初期値省略ローカルは暗黙 nil 定数
                                        b.ConstantExpr = new NilLiteralExpr(decl.Line, decl.Column);
                                    }
                                }
                                _scope.Add(b);
                            }

                            return new LocalDeclStmt(decl.Names, decl.Attributes, inits, decl.Line, decl.Column);
                        }

                    case LocalFunctionStmt lf:
                        {
                            _scope.Add(new VarBinding(lf.Name, isDeclaredConst: false, _funcDepth) { IsMutated = true });
                            return new LocalFunctionStmt(lf.Name, RewriteFunction(lf.Function), lf.Line, lf.Column);
                        }

                    case GlobalDeclStmt gd:
                        {
                            var inits = RewriteExprList(gd.Initializers);
                            return new GlobalDeclStmt(gd.Kind, gd.Names, gd.Attributes, inits, gd.Line, gd.Column);
                        }

                    case GlobalFunctionStmt gf:
                        return new GlobalFunctionStmt(gf.Name, RewriteFunction(gf.Function), gf.Line, gf.Column);

                    case AssignStmt assign:
                        {
                            var targets = new List<Expr>(assign.Targets.Count);
                            for (var i = 0; i < assign.Targets.Count; i++)
                            {
                                var t = assign.Targets[i];
                                targets.Add(t is IdentifierExpr ? t : RewriteAssignTarget(t));
                            }
                            var values = RewriteExprList(assign.Values);
                            return new AssignStmt(targets, values, assign.Line, assign.Column);
                        }

                    case CallStmt call:
                        return new CallStmt(RewriteExpr(call.Call), call.Line, call.Column);

                    case IfStmt ifStmt:
                        {
                            var branches = new List<IfBranch>(ifStmt.Branches.Count);
                            for (var i = 0; i < ifStmt.Branches.Count; i++)
                            {
                                var br = ifStmt.Branches[i];
                                branches.Add(new IfBranch(RewriteExpr(br.Condition), RewriteBlock(br.Body)));
                            }
                            var elseBody = ifStmt.ElseBody is not null ? RewriteBlock(ifStmt.ElseBody) : null;
                            return new IfStmt(branches, elseBody, ifStmt.Line, ifStmt.Column);
                        }

                    case WhileStmt w:
                        return new WhileStmt(RewriteExpr(w.Condition), RewriteBlock(w.Body), w.Line, w.Column);

                    case RepeatStmt rep:
                        {
                            var saved = _scope.Count;
                            var stmts = new List<Stmt>(rep.Body.Statements.Count);
                            for (var i = 0; i < rep.Body.Statements.Count; i++)
                            {
                                stmts.Add(RewriteStmt(rep.Body.Statements[i]));
                            }
                            var cond = RewriteExpr(rep.Condition);
                            PopTo(saved);
                            return new RepeatStmt(new BlockStmt(stmts, rep.Body.Line, rep.Body.Column), cond, rep.Line, rep.Column);
                        }

                    case NumericForStmt nf:
                        {
                            var init = RewriteExpr(nf.Init);
                            var limit = RewriteExpr(nf.Limit);
                            var step = nf.Step is not null ? RewriteExpr(nf.Step) : null;
                            var saved = _scope.Count;
                            _scope.Add(new VarBinding(nf.VariableName, isDeclaredConst: false, _funcDepth) { IsMutated = true });
                            var body = RewriteBlock(nf.Body);
                            PopTo(saved);
                            return new NumericForStmt(nf.VariableName, init, limit, step, body, nf.Line, nf.Column);
                        }

                    case GenericForStmt gf:
                        {
                            var iters = RewriteExprList(gf.Iterators);
                            var saved = _scope.Count;
                            for (var i = 0; i < gf.VariableNames.Count; i++)
                            {
                                _scope.Add(new VarBinding(gf.VariableNames[i], isDeclaredConst: false, _funcDepth) { IsMutated = true });
                            }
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

            Expr RewriteAssignTarget(Expr target)
            {
                if (target is FieldAccessExpr fa)
                {
                    return new FieldAccessExpr(RewriteExpr(fa.Target), fa.FieldName, fa.Line, fa.Column);
                }
                if (target is IndexAccessExpr ia)
                {
                    return new IndexAccessExpr(RewriteExpr(ia.Target), RewriteExpr(ia.Index), ia.Line, ia.Column);
                }
                return RewriteExpr(target);
            }

            FunctionExpr RewriteFunction(FunctionExpr fn)
            {
                var saved = _scope.Count;
                _funcDepth++;
                for (var i = 0; i < fn.Parameters.Count; i++)
                {
                    _scope.Add(new VarBinding(fn.Parameters[i], isDeclaredConst: false, _funcDepth) { IsMutated = true });
                }
                if (fn.VarargName is not null)
                {
                    _scope.Add(new VarBinding(fn.VarargName, isDeclaredConst: true, _funcDepth) { IsMutated = true });
                }
                var body = RewriteBlock(fn.Body);
                _funcDepth--;
                PopTo(saved);
                return new FunctionExpr(fn.Parameters, body, fn.Line, fn.Column, fn.IsVararg, fn.VarargName);
            }

            List<Expr> RewriteExprList(IReadOnlyList<Expr> list)
            {
                var res = new List<Expr>(list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    res.Add(RewriteExpr(list[i]));
                }
                return res;
            }

            Expr RewriteExpr(Expr expr)
            {
                switch (expr)
                {
                    case NilLiteralExpr:
                    case BoolLiteralExpr:
                    case IntLiteralExpr:
                    case NumberLiteralExpr:
                    case StringLiteralExpr:
                    case VarargExpr:
                        return expr;

                    case IdentifierExpr id:
                        {
                            var b = Resolve(id.Name);
                            if (b is not null && b.ConstantExpr is not null)
                            {
                                // debug ライブラリ有効時は非 <const> の Upvalue 捕捉を維持（debug.upvaluejoin 等との互換性保護）
                                if (b.FunctionDepth < _funcDepth && !b.IsDeclaredConst && _options.IsUseDebugLibrary)
                                {
                                    return id;
                                }
                                return CloneConstant(b.ConstantExpr, id.Line, id.Column);
                            }
                            return id;
                        }

                    case ParenExpr p:
                        {
                            var inner = RewriteExpr(p.Inner);
                            if (IsPrimitiveConstant(inner))
                            {
                                return CloneConstant(inner, p.Line, p.Column);
                            }
                            return new ParenExpr(inner, p.Line, p.Column);
                        }

                    case UnaryExpr u:
                        {
                            var operand = RewriteExpr(u.Operand);
                            return TryFoldUnary(u.Op, operand, u.Line, u.Column, _options.OptimizationLevel)
                                ?? new UnaryExpr(u.Op, operand, u.Line, u.Column);
                        }

                    case BinaryExpr bin:
                        {
                            var left = RewriteExpr(bin.Left);
                            var right = RewriteExpr(bin.Right);
                            return TryFoldBinary(bin.Op, left, right, bin.Line, bin.Column) ?? new BinaryExpr(bin.Op, left, right, bin.Line, bin.Column);
                        }

                    case CallExpr call:
                        return new CallExpr(RewriteExpr(call.Callee), RewriteExprList(call.Arguments), call.Line, call.Column);

                    case MethodCallExpr mcall:
                        return new MethodCallExpr(RewriteExpr(mcall.Receiver), mcall.MethodName, RewriteExprList(mcall.Arguments), mcall.Line, mcall.Column);

                    case FieldAccessExpr fa:
                        return new FieldAccessExpr(RewriteExpr(fa.Target), fa.FieldName, fa.Line, fa.Column);

                    case IndexAccessExpr ia:
                        return new IndexAccessExpr(RewriteExpr(ia.Target), RewriteExpr(ia.Index), ia.Line, ia.Column);

                    case TableConstructorExpr tc:
                        {
                            var fields = new List<TableField>(tc.Fields.Count);
                            for (var i = 0; i < tc.Fields.Count; i++)
                            {
                                var f = tc.Fields[i];
                                var k = f.Key is not null ? RewriteExpr(f.Key) : null;
                                var v = RewriteExpr(f.Value);
                                fields.Add(new TableField(f.Kind, f.Name, k, v, f.Line, f.Column));
                            }
                            return new TableConstructorExpr(fields, tc.Line, tc.Column);
                        }

                    case FunctionExpr fn:
                        return RewriteFunction(fn);

                    default:
                        return expr;
                }
            }

            static Expr? TryFoldUnary(UnaryOp op, Expr operand, int line, int col, int optLevel)
            {
                operand = UnwrapConstantParen(operand);
                switch (op)
                {
                    case UnaryOp.Negate:
                        if (operand is IntLiteralExpr iv) { return new IntLiteralExpr(unchecked(-iv.Value), line, col); }
                        if (operand is NumberLiteralExpr nv) { return new NumberLiteralExpr(-nv.Value, line, col); }
                        return null;

                    case UnaryOp.Not:
                        if (operand is NilLiteralExpr) { return new BoolLiteralExpr(true, line, col); }
                        if (operand is BoolLiteralExpr bv) { return new BoolLiteralExpr(!bv.Value, line, col); }
                        if (IsPrimitiveConstant(operand)) { return new BoolLiteralExpr(false, line, col); }
                        if (optLevel >= 2)
                        {
                            var inner = UnwrapSingleValueParen(operand);
                            if (inner is BinaryExpr bin)
                            {
                                // Lua 仕様上 `not (a == b)` は `a ~= b`、`not (a ~= b)` は `a == b` と厳密等価
                                // （注: `<` / `<=` は NaN で非対称のため反転しない）
                                if (bin.Op == BinaryOp.Equal)
                                {
                                    return new BinaryExpr(BinaryOp.NotEqual, bin.Left, bin.Right, line, col);
                                }
                                if (bin.Op == BinaryOp.NotEqual)
                                {
                                    return new BinaryExpr(BinaryOp.Equal, bin.Left, bin.Right, line, col);
                                }
                            }
                            else if (inner is UnaryExpr innerNot && innerNot.Op == UnaryOp.Not)
                            {
                                var innerMost = UnwrapSingleValueParen(innerNot.Operand);
                                if (AlwaysProducesBoolean(innerMost))
                                {
                                    return innerMost;
                                }
                            }
                        }
                        return null;

                    case UnaryOp.Length:
                        if (operand is StringLiteralExpr sv)
                        {
                            return new IntLiteralExpr(LuaUtf8Bytes.GetByteCount(sv.Value), line, col);
                        }
                        return null;

                    case UnaryOp.BitwiseNot:
                        if (TryAsExactInt64(operand, out var bits))
                        {
                            return new IntLiteralExpr(~bits, line, col);
                        }
                        return null;

                    default:
                        return null;
                }
            }

            static Expr? TryFoldBinary(BinaryOp op, Expr left, Expr right, int line, int col)
            {
                var lConst = UnwrapConstantParen(left);
                var rConst = UnwrapConstantParen(right);

                // 短絡論理演算の定数左辺畳み込み（右辺が多値返却の場合は ParenExpr で 1 値切り詰めを保持）
                if (op == BinaryOp.And && IsPrimitiveConstant(lConst))
                {
                    if (IsFalsyConstant(lConst)) { return CloneConstant(lConst, line, col); }
                    return IsMultiReturnExpr(right) ? new ParenExpr(right, line, col) : right;
                }
                if (op == BinaryOp.Or && IsPrimitiveConstant(lConst))
                {
                    if (!IsFalsyConstant(lConst)) { return CloneConstant(lConst, line, col); }
                    return IsMultiReturnExpr(right) ? new ParenExpr(right, line, col) : right;
                }

                // 算術演算（数値リテラル同士のみ畳み込み。文字列算術は __add 改変可能性があるため実行時解決）
                if (IsNumericConstant(lConst) && IsNumericConstant(rConst))
                {
                    if (op == BinaryOp.Add || op == BinaryOp.Subtract || op == BinaryOp.Multiply
                        || op == BinaryOp.Divide || op == BinaryOp.FloorDivide || op == BinaryOp.Modulo || op == BinaryOp.Power)
                    {
                        return TryFoldArithmetic(op, lConst, rConst, line, col);
                    }
                }

                // ビット演算（64bit 厳密整数化できる場合のみ）
                if (op == BinaryOp.BitwiseAnd || op == BinaryOp.BitwiseOr || op == BinaryOp.BitwiseXor
                    || op == BinaryOp.ShiftLeft || op == BinaryOp.ShiftRight)
                {
                    if (TryAsExactInt64(lConst, out var li) && TryAsExactInt64(rConst, out var ri))
                    {
                        var val = op switch
                        {
                            BinaryOp.BitwiseAnd => li & ri,
                            BinaryOp.BitwiseOr => li | ri,
                            BinaryOp.BitwiseXor => li ^ ri,
                            BinaryOp.ShiftLeft => ShiftLeft64(li, ri),
                            _ => ShiftRight64(li, ri),
                        };
                        return new IntLiteralExpr(val, line, col);
                    }
                    return null;
                }

                // 文字列連結（定数プール肥大防止のため 4KB 以下のみ）
                if (op == BinaryOp.Concat && lConst is StringLiteralExpr ls && rConst is StringLiteralExpr rs)
                {
                    if (LuaUtf8Bytes.GetByteCount(ls.Value) + LuaUtf8Bytes.GetByteCount(rs.Value) <= MaxFoldedConcatBytes)
                    {
                        return new StringLiteralExpr(LuaUtf8Bytes.Concat(ls.Value, rs.Value), line, col);
                    }
                    return null;
                }

                // 定数比較
                if (IsPrimitiveConstant(lConst) && IsPrimitiveConstant(rConst))
                {
                    if (op == BinaryOp.Equal || op == BinaryOp.NotEqual)
                    {
                        var eq = ConstantToLuaValue(lConst).LuaEquals(ConstantToLuaValue(rConst));
                        return new BoolLiteralExpr(op == BinaryOp.Equal ? eq : !eq, line, col);
                    }

                    if (op == BinaryOp.LessThan || op == BinaryOp.LessThanOrEqual
                        || op == BinaryOp.GreaterThan || op == BinaryOp.GreaterThanOrEqual)
                    {
                        if (TryCompareConstants(op, lConst, rConst, out var cmpResult))
                        {
                            return new BoolLiteralExpr(cmpResult, line, col);
                        }
                    }
                }

                return null;
            }

            static Expr? TryFoldArithmetic(BinaryOp op, Expr l, Expr r, int line, int col)
            {
                if (l is IntLiteralExpr li && r is IntLiteralExpr ri)
                {
                    var a = li.Value;
                    var b = ri.Value;
                    switch (op)
                    {
                        case BinaryOp.Add: return new IntLiteralExpr(unchecked(a + b), line, col);
                        case BinaryOp.Subtract: return new IntLiteralExpr(unchecked(a - b), line, col);
                        case BinaryOp.Multiply: return new IntLiteralExpr(unchecked(a * b), line, col);
                        case BinaryOp.FloorDivide:
                            if (b == 0) { return null; } // ゼロ除算は実行時エラー維持（死コード保護）
                            return new IntLiteralExpr(FloorDivInt64(a, b), line, col);
                        case BinaryOp.Modulo:
                            if (b == 0) { return null; }
                            return new IntLiteralExpr(FloorModInt64(a, b), line, col);
                        case BinaryOp.Divide:
                            if (b == 0) { return null; }
                            return new NumberLiteralExpr((double)a / (double)b, line, col);
                        case BinaryOp.Power:
                            {
                                var p = Math.Pow(a, b);
                                return double.IsNaN(p) ? null : new NumberLiteralExpr(p, line, col);
                            }
                    }
                }

                var da = l is IntLiteralExpr li2 ? (double)li2.Value : ((NumberLiteralExpr)l).Value;
                var db = r is IntLiteralExpr ri2 ? (double)ri2.Value : ((NumberLiteralExpr)r).Value;
                if ((op == BinaryOp.Divide || op == BinaryOp.FloorDivide || op == BinaryOp.Modulo) && db == 0.0)
                {
                    return null;
                }

                double dRes = op switch
                {
                    BinaryOp.Add => da + db,
                    BinaryOp.Subtract => da - db,
                    BinaryOp.Multiply => da * db,
                    BinaryOp.Divide => da / db,
                    BinaryOp.FloorDivide => Math.Floor(da / db),
                    BinaryOp.Modulo => FloorModDouble(da, db),
                    BinaryOp.Power => Math.Pow(da, db),
                    _ => double.NaN,
                };

                return double.IsNaN(dRes) ? null : new NumberLiteralExpr(dRes, line, col);
            }

            static bool TryCompareConstants(BinaryOp op, Expr l, Expr r, out bool result)
            {
                if (l is StringLiteralExpr ls && r is StringLiteralExpr rs)
                {
                    var cmp = LuaUtf8Bytes.CompareOrdinalBytes(ls.Value, rs.Value);
                    result = op switch
                    {
                        BinaryOp.LessThan => cmp < 0,
                        BinaryOp.LessThanOrEqual => cmp <= 0,
                        BinaryOp.GreaterThan => cmp > 0,
                        _ => cmp >= 0,
                    };
                    return true;
                }

                if (IsNumericConstant(l) && IsNumericConstant(r))
                {
                    var lv = ConstantToLuaValue(l);
                    var rv = ConstantToLuaValue(r);
                    result = op switch
                    {
                        BinaryOp.LessThan => LuaLess(lv, rv),
                        BinaryOp.LessThanOrEqual => LuaLessOrEqual(lv, rv),
                        BinaryOp.GreaterThan => LuaLess(rv, lv),
                        _ => LuaLessOrEqual(rv, lv),
                    };
                    return true;
                }

                result = false;
                return false;
            }

            static bool LuaLess(LuaValue a, LuaValue b)
            {
                if (a.IsInteger && b.IsInteger) { return a.AsInteger < b.AsInteger; }
                if (a.IsNumber && b.IsNumber) { return a.AsNumber < b.AsNumber; }
                if (a.IsInteger && b.IsNumber) { return IntegerLessThanDouble(a.AsInteger, b.AsNumber); }
                return DoubleLessThanInteger(a.AsNumber, b.AsInteger);
            }

            static bool LuaLessOrEqual(LuaValue a, LuaValue b)
            {
                if (a.IsInteger && b.IsInteger) { return a.AsInteger <= b.AsInteger; }
                if (a.IsNumber && b.IsNumber) { return a.AsNumber <= b.AsNumber; }
                if (a.IsInteger && b.IsNumber) { return !double.IsNaN(b.AsNumber) && !DoubleLessThanInteger(b.AsNumber, a.AsInteger); }
                return !double.IsNaN(a.AsNumber) && !IntegerLessThanDouble(b.AsInteger, a.AsNumber);
            }

            static bool IntegerLessThanDouble(long i, double d)
            {
                if (double.IsNaN(d)) { return false; }
                if (d >= 9223372036854775808.0) { return true; }
                if (d < -9223372036854775808.0) { return false; }
                var floored = Math.Floor(d);
                return floored == d ? i < (long)d : i <= (long)floored;
            }

            static bool DoubleLessThanInteger(double d, long i)
            {
                if (double.IsNaN(d)) { return false; }
                if (d < -9223372036854775808.0) { return true; }
                if (d >= 9223372036854775808.0) { return false; }
                var ceiled = Math.Ceiling(d);
                return ceiled == d ? (long)d < i : (long)ceiled <= i;
            }

            static LuaValue ConstantToLuaValue(Expr e) => e switch
            {
                NilLiteralExpr => LuaValue.Nil,
                BoolLiteralExpr b => LuaValue.FromBoolean(b.Value),
                IntLiteralExpr i => new LuaValue(i.Value),
                NumberLiteralExpr n => new LuaValue(n.Value),
                StringLiteralExpr s => new LuaValue(s.Value),
                _ => LuaValue.Nil,
            };

            static bool IsNumericConstant(Expr e) => e is IntLiteralExpr || e is NumberLiteralExpr;
            static bool IsFalsyConstant(Expr e) => e is NilLiteralExpr || (e is BoolLiteralExpr b && !b.Value);

            static bool AlwaysProducesBoolean(Expr e) => e switch
            {
                BoolLiteralExpr => true,
                UnaryExpr u when u.Op == UnaryOp.Not => true,
                BinaryExpr b when b.Op == BinaryOp.Equal
                    || b.Op == BinaryOp.NotEqual
                    || b.Op == BinaryOp.LessThan
                    || b.Op == BinaryOp.LessThanOrEqual
                    || b.Op == BinaryOp.GreaterThan
                    || b.Op == BinaryOp.GreaterThanOrEqual => true,
                _ => false,
            };

            static bool TryAsExactInt64(Expr e, out long value)
            {
                if (e is IntLiteralExpr iv) { value = iv.Value; return true; }
                if (e is NumberLiteralExpr nv)
                {
                    var d = nv.Value;
                    if (!double.IsNaN(d) && !double.IsInfinity(d)
                        && d >= -9223372036854775808.0 && d < 9223372036854775808.0
                        && Math.Truncate(d) == d)
                    {
                        value = (long)d;
                        return true;
                    }
                }
                value = 0;
                return false;
            }

            static long FloorDivInt64(long a, long b)
            {
                if (a == long.MinValue && b == -1) { return long.MinValue; }
                var q = a / b;
                var r = a % b;
                if (r != 0 && ((r < 0) != (b < 0))) { q--; }
                return q;
            }

            static long FloorModInt64(long a, long b)
            {
                if (a == long.MinValue && b == -1) { return 0L; }
                var r = a % b;
                if (r != 0 && ((r < 0) != (b < 0))) { r += b; }
                return r;
            }

            static double FloorModDouble(double a, double b)
            {
                var r = a % b;
                if (r != 0.0 && ((r < 0.0) != (b < 0.0))) { r += b; }
                return r;
            }

            static long ShiftLeft64(long x, long y)
                => y < 0 ? (y <= -64 ? 0L : (long)((ulong)x >> (int)(-y)))
                         : (y >= 64 ? 0L : (long)((ulong)x << (int)y));

            static long ShiftRight64(long x, long y)
                => y < 0 ? (y <= -64 ? 0L : (long)((ulong)x << (int)(-y)))
                         : (y >= 64 ? 0L : (long)((ulong)x >> (int)y));

            static Expr CloneConstant(Expr c, int line, int col) => c switch
            {
                NilLiteralExpr => new NilLiteralExpr(line, col),
                BoolLiteralExpr b => new BoolLiteralExpr(b.Value, line, col),
                IntLiteralExpr i => new IntLiteralExpr(i.Value, line, col),
                NumberLiteralExpr n => new NumberLiteralExpr(n.Value, line, col),
                StringLiteralExpr s => new StringLiteralExpr(s.Value, line, col),
                _ => c,
            };

            VarBinding? Resolve(string name)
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
                if (_scope.Count > count)
                {
                    _scope.RemoveRange(count, _scope.Count - count);
                }
            }
        }
    }
}
