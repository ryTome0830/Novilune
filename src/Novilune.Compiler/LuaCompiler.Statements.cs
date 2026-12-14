using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    // 文（Statement）のコンパイル担当: local・代入・if・while・repeat・数値 for・break・return
    public sealed partial class LuaCompiler
    {
        enum AssignTargetKind : byte
        {
            Local,
            Upvalue,
            Global,
            Field,
            Index,
        }

        readonly struct CompiledAssignTarget
        {
            public readonly AssignTargetKind Kind;
            public readonly byte TargetReg;
            public readonly byte KeyReg;
            public readonly string? FieldName;
            public readonly int Line;
            public readonly int Column;

            public CompiledAssignTarget(AssignTargetKind kind, byte targetReg, byte keyReg, string? fieldName, int line, int column)
            {
                Kind = kind;
                TargetReg = targetReg;
                KeyReg = keyReg;
                FieldName = fieldName;
                Line = line;
                Column = column;
            }
        }

        void CompileBlock(FuncContext ctx, BlockStmt block)
        {
            var savedLocals = ctx.Locals.Count;
            var savedFreeReg = ctx.FreeReg;
            var savedLabels = ctx.Labels.Count;
            var blockId = ctx.PushBlock();
            ctx.PushGlobalScope();
            CompileBlockStatements(ctx, block, blockBaseLocals: savedLocals, allowTrailingEndLabels: true);
            ctx.PopGlobalScope();
            ctx.ExitBlock(blockId, savedLabels, savedLocals);
            ctx.PopLocals(savedLocals, savedFreeReg);
        }

        void CompileBlockStatements(FuncContext ctx, BlockStmt block, int blockBaseLocals, bool allowTrailingEndLabels)
        {
            // Lua 5.3+ ルール: ブロック末尾に連続するラベル（後続に実行文が無い）はローカルスコープ終端扱いとし、
            // 手前で宣言されたローカル変数を跨ぐ goto を許可する
            var trailingLabelStart = block.Statements.Count;
            if (allowTrailingEndLabels)
            {
                while (trailingLabelStart > 0 && block.Statements[trailingLabelStart - 1] is LabelStmt)
                {
                    trailingLabelStart--;
                }
            }

            for (var i = 0; i < block.Statements.Count; i++)
            {
                var stmt = block.Statements[i];
                if (stmt.Line > 0) { ctx.CurrentLine = stmt.Line; }
                if (stmt is LabelStmt label)
                {
                    var effectiveLocals = i >= trailingLabelStart ? blockBaseLocals : ctx.Locals.Count;
                    CompileLabel(ctx, label, effectiveLocals);
                }
                else
                {
                    CompileStmt(ctx, stmt);
                }
            }
        }

        void CompileStmt(FuncContext ctx, Stmt stmt)
        {
            switch (stmt)
            {
                case DoStmt doStmt:
                    CompileBlock(ctx, doStmt.Body);
                    break;

                case LocalDeclStmt localDecl:
                    CompileLocalDecl(ctx, localDecl);
                    break;

                case LocalFunctionStmt localFunc:
                    CompileLocalFunction(ctx, localFunc);
                    break;

                case GlobalDeclStmt globalDecl:
                    CompileGlobalDecl(ctx, globalDecl);
                    break;

                case GlobalFunctionStmt globalFunc:
                    CompileGlobalFunction(ctx, globalFunc);
                    break;

                case AssignStmt assign:
                    CompileAssign(ctx, assign);
                    break;

                case CallStmt callStmt:
                    {
                        var saved = ctx.FreeReg;
                        var reg = ctx.AllocTemp(callStmt.Line, callStmt.Column);
                        CompileMultiReturn(ctx, callStmt.Call, reg, expectedResults: 0);
                        ctx.FreeReg = saved;
                        break;
                    }

                case IfStmt ifStmt:
                    CompileIf(ctx, ifStmt);
                    break;

                case WhileStmt whileStmt:
                    CompileWhile(ctx, whileStmt);
                    break;

                case RepeatStmt repeatStmt:
                    CompileRepeat(ctx, repeatStmt);
                    break;

                case NumericForStmt forStmt:
                    CompileNumericFor(ctx, forStmt);
                    break;

                case GenericForStmt genericForStmt:
                    CompileGenericFor(ctx, genericForStmt);
                    break;

                case BreakStmt breakStmt:
                    CompileBreak(ctx, breakStmt);
                    break;

                case LabelStmt labelStmt:
                    CompileLabel(ctx, labelStmt, ctx.Locals.Count);
                    break;

                case GotoStmt gotoStmt:
                    CompileGoto(ctx, gotoStmt);
                    break;

                case ReturnStmt retStmt:
                    CompileReturn(ctx, retStmt);
                    break;

                default:
                    throw ctx.Error($"Unsupported statement '{stmt.GetType().Name}'.", stmt);
            }
        }

        // local a, b = expr1, expr2（右辺評価が終わってから名前を登録するため `local x = x + 1` が外側の x を参照できる）
        void CompileLocalDecl(FuncContext ctx, LocalDeclStmt stmt)
        {
            var nameCount = stmt.Names.Count;
            for (var i = 0; i < stmt.Attributes.Count; i++)
            {
                if (stmt.Attributes[i] == VarAttribute.Close)
                {
                    throw ctx.Error("'<close>' attribute is not yet supported (planned after metatable support).", stmt);
                }
            }

            var initCount = stmt.Initializers.Count;
            var baseReg = (byte)ctx.FreeReg;

            for (var i = 0; i < nameCount; i++)
            {
                ctx.AllocTemp(stmt.Line, stmt.Column);
            }

            if (initCount == 0)
            {
                ctx.Emit(Instruction.ABC(OpCode.LoadNil, baseReg, (byte)(nameCount - 1), 0));
            }
            else
            {
                for (var i = 0; i < initCount; i++)
                {
                    var isLast = i == initCount - 1;
                    if (i < nameCount)
                    {
                        var targetReg = (byte)(baseReg + i);
                        if (isLast && IsMultiReturnExpr(stmt.Initializers[i]))
                        {
                            var needed = nameCount - i;
                            CompileMultiReturn(ctx, stmt.Initializers[i], targetReg, expectedResults: needed);
                            initCount = nameCount;
                            break;
                        }

                        CompileExprToReg(ctx, stmt.Initializers[i], targetReg);
                    }
                    else
                    {
                        // 余った右辺式も副作用のため評価してから破棄
                        var saved = ctx.FreeReg;
                        var discard = ctx.AllocTemp(stmt.Initializers[i].Line, stmt.Initializers[i].Column);
                        CompileExprToReg(ctx, stmt.Initializers[i], discard);
                        ctx.FreeReg = saved;
                    }
                }

                if (initCount < nameCount)
                {
                    var nilStart = (byte)(baseReg + initCount);
                    var nilExtra = (byte)(nameCount - initCount - 1);
                    ctx.Emit(Instruction.ABC(OpCode.LoadNil, nilStart, nilExtra, 0));
                }
            }

            for (var i = 0; i < nameCount; i++)
            {
                var isConst = i < stmt.Attributes.Count && stmt.Attributes[i] == VarAttribute.Const;
                ctx.RegisterExistingLocal(stmt.Names[i], (byte)(baseReg + i), isReadOnly: isConst);
            }

            ctx.FreeReg = baseReg + nameCount;
        }

        void CompileLocalFunction(FuncContext ctx, LocalFunctionStmt stmt)
        {
            // 先にローカル登録してから本体をコンパイル（再帰呼び出しは自然な Upvalue 捕捉になる）
            var reg = ctx.DeclareLocal(stmt.Name, isReadOnly: false, stmt.Line, stmt.Column);
            EmitClosure(ctx, stmt.Function, reg);
        }

        // Lua 5.5 global 宣言文: global * / global none / global a, b [= expr1, expr2]
        void CompileGlobalDecl(FuncContext ctx, GlobalDeclStmt stmt)
        {
            switch (stmt.Kind)
            {
                case GlobalDeclKind.Wildcard:
                    ctx.SetCurrentGlobalWildcard(allowAll: true);
                    break;

                case GlobalDeclKind.None:
                    ctx.SetCurrentGlobalWildcard(allowAll: false);
                    break;

                case GlobalDeclKind.Names:
                    for (var i = 0; i < stmt.Attributes.Count; i++)
                    {
                        if (stmt.Attributes[i] == VarAttribute.Close)
                        {
                            throw ctx.Error("'<close>' attribute is not supported on global variables.", stmt);
                        }
                    }

                    for (var i = 0; i < stmt.Names.Count; i++)
                    {
                        if (IsGlobalForbidden(stmt.Names[i]))
                        {
                            throw ctx.Error($"Declaration of global '{stmt.Names[i]}' is forbidden by compile options.", stmt);
                        }
                        var isConst = i < stmt.Attributes.Count && stmt.Attributes[i] == VarAttribute.Const;
                        ctx.DeclareGlobalName(stmt.Names[i], isReadOnly: isConst);
                    }

                    if (stmt.Initializers.Count > 0)
                    {
                        var targets = new List<Expr>(stmt.Names.Count);
                        for (var i = 0; i < stmt.Names.Count; i++)
                        {
                            targets.Add(new IdentifierExpr(stmt.Names[i], stmt.Line, stmt.Column));
                        }
                        CompileAssign(ctx, new AssignStmt(targets, stmt.Initializers, stmt.Line, stmt.Column), allowReadOnlyTargets: true);
                    }
                    break;
            }
        }

        // Lua 5.5 `global function foo(...) ... end`
        void CompileGlobalFunction(FuncContext ctx, GlobalFunctionStmt stmt)
        {
            if (IsGlobalForbidden(stmt.Name))
            {
                throw ctx.Error($"Declaration of global '{stmt.Name}' is forbidden by compile options.", stmt);
            }
            ctx.DeclareGlobalName(stmt.Name);
            var saved = ctx.FreeReg;
            var tempReg = ctx.AllocTemp(stmt.Line, stmt.Column);
            EmitClosure(ctx, stmt.Function, tempReg);
            if (ctx.TryResolveLocal(EnvUpvalueName, out var localEnv))
            {
                EmitSetField(ctx, localEnv.Register, stmt.Name, tempReg, stmt.Line, stmt.Column);
            }
            else
            {
                var envIdx = ResolveEnvUpvalue(ctx);
                EmitSetGlobal(ctx, envIdx, stmt.Name, tempReg, stmt.Line, stmt.Column);
            }
            ctx.FreeReg = saved;
        }

        // 代入文（多重代入 `a, b = b, a` や `t.a, t.b = t.b, t.a` でスワップが壊れないよう全右辺を一時評価してから書き込む）
        void CompileAssign(FuncContext ctx, AssignStmt stmt, bool allowReadOnlyTargets = false)
        {
            var targetCount = stmt.Targets.Count;
            var valueCount = stmt.Values.Count;

            // 単独識別子代入 `x = expr` の高速パス
            if (targetCount == 1 && valueCount == 1 && stmt.Targets[0] is IdentifierExpr singleId)
            {
                var resolved = ResolveVariable(ctx, singleId.Name, singleId);
                if (resolved.IsReadOnly && !allowReadOnlyTargets)
                {
                    throw ctx.Error($"Cannot assign to read-only variable '{singleId.Name}'.", singleId);
                }

                if (resolved.Kind == ResolvedVarKind.Local)
                {
                    CompileExprToReg(ctx, stmt.Values[0], resolved.Index);
                    return;
                }

                var singleSaved = ctx.FreeReg;
                var valReg = CompileExprToTempOrLocal(ctx, stmt.Values[0]);
                if (resolved.Kind == ResolvedVarKind.Upvalue)
                {
                    ctx.Emit(Instruction.ABC(OpCode.SetUpvalue, valReg, resolved.Index, 0));
                }
                else if (resolved.Kind == ResolvedVarKind.GlobalLocalEnv)
                {
                    EmitSetField(ctx, resolved.Index, singleId.Name, valReg, singleId.Line, singleId.Column);
                }
                else
                {
                    EmitSetGlobal(ctx, resolved.Index, singleId.Name, valReg, singleId.Line, singleId.Column);
                }
                ctx.FreeReg = singleSaved;
                return;
            }

            // Level 2 最適化: 単独フィールド／インデックス代入（`t.f = v`, `t[k] = v`）で右辺の一時 Move を省く
            if (_options.OptimizationLevel >= 2 && targetCount == 1 && valueCount == 1)
            {
                if (stmt.Targets[0] is FieldAccessExpr singleField)
                {
                    var singleSaved = ctx.FreeReg;
                    var tblReg = CompileExprToTempOrLocal(ctx, singleField.Target);
                    var valReg = CompileExprToTempOrLocal(ctx, stmt.Values[0]);
                    EmitSetField(ctx, tblReg, singleField.FieldName, valReg, singleField.Line, singleField.Column);
                    ctx.FreeReg = singleSaved;
                    return;
                }

                if (stmt.Targets[0] is IndexAccessExpr singleIndex)
                {
                    var singleSaved = ctx.FreeReg;
                    var tblReg = CompileExprToTempOrLocal(ctx, singleIndex.Target);
                    var keyReg = CompileExprToTempOrLocal(ctx, singleIndex.Index);
                    var valReg = CompileExprToTempOrLocal(ctx, stmt.Values[0]);
                    ctx.Emit(Instruction.ABC(OpCode.SetTable, tblReg, keyReg, valReg));
                    ctx.FreeReg = singleSaved;
                    return;
                }
            }

            var savedFree = ctx.FreeReg;

            // 先に左辺のテーブル・キー式をすべて評価しておく
            var targets = new CompiledAssignTarget[targetCount];
            for (var i = 0; i < targetCount; i++)
            {
                var target = stmt.Targets[i];
                if (target is IdentifierExpr id)
                {
                    var resolved = ResolveVariable(ctx, id.Name, id);
                    if (resolved.IsReadOnly && !allowReadOnlyTargets)
                    {
                        throw ctx.Error($"Cannot assign to read-only variable '{id.Name}'.", id);
                    }

                    targets[i] = resolved.Kind switch
                    {
                        ResolvedVarKind.Local => new CompiledAssignTarget(AssignTargetKind.Local, resolved.Index, 0, null, id.Line, id.Column),
                        ResolvedVarKind.Upvalue => new CompiledAssignTarget(AssignTargetKind.Upvalue, resolved.Index, 0, null, id.Line, id.Column),
                        ResolvedVarKind.GlobalLocalEnv => new CompiledAssignTarget(AssignTargetKind.Field, resolved.Index, 0, id.Name, id.Line, id.Column),
                        _ => new CompiledAssignTarget(AssignTargetKind.Global, resolved.Index, 0, id.Name, id.Line, id.Column),
                    };
                }
                else if (target is FieldAccessExpr field)
                {
                    byte tblReg;
                    if (targetCount > 1)
                    {
                        tblReg = ctx.AllocTemp(field.Target.Line, field.Target.Column);
                        CompileExprToReg(ctx, field.Target, tblReg);
                    }
                    else
                    {
                        tblReg = CompileExprToTempOrLocal(ctx, field.Target);
                    }
                    targets[i] = new CompiledAssignTarget(AssignTargetKind.Field, tblReg, 0, field.FieldName, field.Line, field.Column);
                }
                else if (target is IndexAccessExpr index)
                {
                    byte tblReg;
                    byte keyReg;
                    if (targetCount > 1)
                    {
                        tblReg = ctx.AllocTemp(index.Target.Line, index.Target.Column);
                        CompileExprToReg(ctx, index.Target, tblReg);
                        keyReg = ctx.AllocTemp(index.Index.Line, index.Index.Column);
                        CompileExprToReg(ctx, index.Index, keyReg);
                    }
                    else
                    {
                        tblReg = CompileExprToTempOrLocal(ctx, index.Target);
                        keyReg = CompileExprToTempOrLocal(ctx, index.Index);
                    }
                    targets[i] = new CompiledAssignTarget(AssignTargetKind.Index, tblReg, keyReg, null, index.Line, index.Column);
                }
                else
                {
                    throw ctx.Error("Invalid assignment target.", target);
                }
            }

            // 右辺をすべて一時レジスタへ評価してから各ターゲットへ書き込む
            var tempBase = (byte)ctx.FreeReg;
            for (var i = 0; i < targetCount; i++)
            {
                ctx.AllocTemp(stmt.Line, stmt.Column);
            }

            var filled = 0;
            for (var i = 0; i < valueCount; i++)
            {
                var isLast = i == valueCount - 1;
                if (i < targetCount)
                {
                    var tempReg = (byte)(tempBase + i);
                    if (isLast && IsMultiReturnExpr(stmt.Values[i]))
                    {
                        var needed = targetCount - i;
                        CompileMultiReturn(ctx, stmt.Values[i], tempReg, expectedResults: needed);
                        filled = targetCount;
                        break;
                    }

                    CompileExprToReg(ctx, stmt.Values[i], tempReg);
                    filled++;
                }
                else
                {
                    var extraSaved = ctx.FreeReg;
                    var discard = ctx.AllocTemp(stmt.Values[i].Line, stmt.Values[i].Column);
                    CompileExprToReg(ctx, stmt.Values[i], discard);
                    ctx.FreeReg = extraSaved;
                }
            }

            if (filled < targetCount)
            {
                ctx.Emit(Instruction.ABC(OpCode.LoadNil, (byte)(tempBase + filled), (byte)(targetCount - filled - 1), 0));
            }

            for (var i = 0; i < targetCount; i++)
            {
                var valReg = (byte)(tempBase + i);
                var t = targets[i];
                switch (t.Kind)
                {
                    case AssignTargetKind.Local:
                        ctx.Emit(Instruction.ABC(OpCode.Move, t.TargetReg, valReg, 0));
                        break;
                    case AssignTargetKind.Upvalue:
                        ctx.Emit(Instruction.ABC(OpCode.SetUpvalue, valReg, t.TargetReg, 0));
                        break;
                    case AssignTargetKind.Global:
                        EmitSetGlobal(ctx, t.TargetReg, t.FieldName!, valReg, t.Line, t.Column);
                        break;
                    case AssignTargetKind.Field:
                        EmitSetField(ctx, t.TargetReg, t.FieldName!, valReg, t.Line, t.Column);
                        break;
                    case AssignTargetKind.Index:
                        ctx.Emit(Instruction.ABC(OpCode.SetTable, t.TargetReg, t.KeyReg, valReg));
                        break;
                }
            }

            ctx.FreeReg = savedFree;
        }

        void CompileIf(FuncContext ctx, IfStmt stmt)
        {
            var endJumps = new List<int>();

            for (var i = 0; i < stmt.Branches.Count; i++)
            {
                var branch = stmt.Branches[i];
                var falseJumpPc = EmitConditionalJump(ctx, branch.Condition, jumpOnFalse: true, offset: 0);

                CompileBlock(ctx, branch.Body);

                var hasFollowing = i < stmt.Branches.Count - 1 || stmt.ElseBody != null;
                if (hasFollowing)
                {
                    endJumps.Add(ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, 0)));
                }

                ctx.PatchJump(falseJumpPc, ctx.Code.Count, branch.Condition);
            }

            if (stmt.ElseBody != null)
            {
                CompileBlock(ctx, stmt.ElseBody);
            }

            var endPc = ctx.Code.Count;
            for (var i = 0; i < endJumps.Count; i++)
            {
                ctx.PatchJump(endJumps[i], endPc, stmt);
            }
        }

        void CompileWhile(FuncContext ctx, WhileStmt stmt)
        {
            var loopStart = ctx.Code.Count;
            var loop = ctx.PushLoop();

            var exitJumpPc = EmitConditionalJump(ctx, stmt.Condition, jumpOnFalse: true, offset: 0);

            CompileBlock(ctx, stmt.Body);

            var backOffset = loopStart - (ctx.Code.Count + 1);
            ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, ctx.CheckedShortOffset(backOffset, stmt)));

            var exitPc = ctx.Code.Count;
            ctx.PatchJump(exitJumpPc, exitPc, stmt);
            ctx.PopLoopAndPatchBreaks(loop, exitPc, stmt);
        }

        // repeat ... until cond（Lua 仕様: until 条件式から repeat 本体内の local を参照可能）
        void CompileRepeat(FuncContext ctx, RepeatStmt stmt)
        {
            var loopStart = ctx.Code.Count;
            var loop = ctx.PushLoop();
            var savedLocals = ctx.Locals.Count;
            var savedFree = ctx.FreeReg;
            var savedLabels = ctx.Labels.Count;
            var blockId = ctx.PushBlock();
            ctx.PushGlobalScope();

            // until 条件式が本体内ローカルを参照するため、本体末尾のラベルはブロック末尾ラベル扱いしない
            CompileBlockStatements(ctx, stmt.Body, blockBaseLocals: savedLocals, allowTrailingEndLabels: false);

            var condSaved = ctx.FreeReg;
            var jumpOnFalse = true;
            var condExpr = stmt.Condition;
            byte condReg;
            if (_options.OptimizationLevel >= 2)
            {
                condExpr = UnwrapNegatedCondition(condExpr, ref jumpOnFalse);
                condReg = CompileExprToTempOrLocal(ctx, condExpr);
            }
            else
            {
                condReg = ctx.AllocTemp(stmt.Condition.Line, stmt.Condition.Column);
                CompileExprToReg(ctx, stmt.Condition, condReg);
            }

            // ループ内のローカルがクロージャに捕捉されていれば、各反復の終わりに Close してから戻る
            ctx.EmitCloseIfCaptured(savedLocals);

            var backOffset = loopStart - (ctx.Code.Count + 1);
            var condOp = jumpOnFalse ? OpCode.JumpIfFalse : OpCode.JumpIfTrue;
            ctx.Emit(Instruction.SignedAD(condOp, condReg, ctx.CheckedShortOffset(backOffset, stmt.Condition)));
            ctx.FreeReg = condSaved;

            ctx.PopGlobalScope();
            ctx.ExitBlock(blockId, savedLabels, savedLocals);
            // すでに直前で Close 済みなのでローカル枠のみ解放
            if (ctx.Locals.Count > savedLocals)
            {
                ctx.Locals.RemoveRange(savedLocals, ctx.Locals.Count - savedLocals);
            }
            ctx.FreeReg = savedFree;
            ctx.PopLoopAndPatchBreaks(loop, ctx.Code.Count, stmt);
        }

        // 数値 for ループ: 4 連続レジスタ [init, limit, step, i(読み取り専用)] を使用
        void CompileNumericFor(FuncContext ctx, NumericForStmt stmt)
        {
            var savedLocals = ctx.Locals.Count;
            var savedFree = ctx.FreeReg;

            var baseReg = ctx.AllocTemp(stmt.Line, stmt.Column);
            var limitReg = ctx.AllocTemp(stmt.Line, stmt.Column);
            var stepReg = ctx.AllocTemp(stmt.Line, stmt.Column);
            var varReg = ctx.AllocTemp(stmt.Line, stmt.Column);

            CompileExprToReg(ctx, stmt.Init, baseReg);
            CompileExprToReg(ctx, stmt.Limit, limitReg);
            if (stmt.Step != null)
            {
                CompileExprToReg(ctx, stmt.Step, stepReg);
            }
            else
            {
                ctx.Emit(Instruction.SignedAD(OpCode.LoadInteger, stepReg, 1));
            }

            var prepPc = ctx.Emit(Instruction.SignedAD(OpCode.NumericForPrepare, baseReg, 0));
            var bodyStart = ctx.Code.Count;

            var loop = ctx.PushLoop();
            ctx.RegisterExistingLocal("(for index)", baseReg, isReadOnly: true);
            ctx.RegisterExistingLocal("(for limit)", limitReg, isReadOnly: true);
            ctx.RegisterExistingLocal("(for step)", stepReg, isReadOnly: true);
            var varLocalIndex = ctx.Locals.Count;
            ctx.RegisterExistingLocal(stmt.VariableName, varReg, isReadOnly: _options.ReadOnlyForControlVariable);

            CompileBlock(ctx, stmt.Body);

            // ループ変数 i がクロージャに捕捉されていれば、各反復ごとに Close して値を固定する
            if (ctx.Locals[varLocalIndex].IsCaptured)
            {
                ctx.Emit(Instruction.ABC(OpCode.CloseUpvalues, varReg, 0, 0));
            }

            var backOffset = bodyStart - (ctx.Code.Count + 1);
            ctx.Emit(Instruction.SignedAD(OpCode.NumericForLoop, baseReg, ctx.CheckedShortOffset(backOffset, stmt)));

            var exitPc = ctx.Code.Count;
            ctx.PatchJump(prepPc, exitPc, stmt);
            ctx.PopLoopAndPatchBreaks(loop, exitPc, stmt);
            ctx.PopLocals(savedLocals, savedFree);
        }

        // 汎用 for ループ: R[base]=iter, R[base+1]=state, R[base+2]=ctrl, R[base+3..]=ループ変数群
        void CompileGenericFor(FuncContext ctx, GenericForStmt stmt)
        {
            var savedLocals = ctx.Locals.Count;
            var savedFree = ctx.FreeReg;
            var varCount = stmt.VariableNames.Count;

            var baseReg = ctx.AllocTemp(stmt.Line, stmt.Column);  // (for generator)
            var stateReg = ctx.AllocTemp(stmt.Line, stmt.Column); // (for state)
            var ctrlReg = ctx.AllocTemp(stmt.Line, stmt.Column);  // (for control)

            // イテレータ式リストを 3 スロット [iter, state, ctrl] へ展開
            var filled = 0;
            for (var i = 0; i < stmt.Iterators.Count; i++)
            {
                var isLast = i == stmt.Iterators.Count - 1;
                if (i < 3)
                {
                    var slot = (byte)(baseReg + i);
                    if (isLast && IsMultiReturnExpr(stmt.Iterators[i]))
                    {
                        CompileMultiReturn(ctx, stmt.Iterators[i], slot, expectedResults: 3 - i);
                        filled = 3;
                        break;
                    }

                    CompileExprToReg(ctx, stmt.Iterators[i], slot);
                    filled++;
                }
                else
                {
                    var discardSaved = ctx.FreeReg;
                    var discard = ctx.AllocTemp(stmt.Iterators[i].Line, stmt.Iterators[i].Column);
                    CompileExprToReg(ctx, stmt.Iterators[i], discard);
                    ctx.FreeReg = discardSaved;
                }
            }

            if (filled < 3)
            {
                ctx.Emit(Instruction.ABC(OpCode.LoadNil, (byte)(baseReg + filled), (byte)(3 - filled - 1), 0));
            }

            // ループ変数用スロット（Lua クロージャ呼び出し時の引数枠も兼ねて最低 3 スロット確保）
            var reservedVarSlots = varCount < 3 ? 3 : varCount;
            for (var i = 0; i < reservedVarSlots; i++)
            {
                ctx.AllocTemp(stmt.Line, stmt.Column);
            }

            var initJumpPc = ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, 0));
            var bodyStart = ctx.Code.Count;

            var loop = ctx.PushLoop();
            ctx.RegisterExistingLocal("(for generator)", baseReg, isReadOnly: true);
            ctx.RegisterExistingLocal("(for state)", stateReg, isReadOnly: true);
            ctx.RegisterExistingLocal("(for control)", ctrlReg, isReadOnly: true);

            var firstVarLocalIndex = ctx.Locals.Count;
            for (var i = 0; i < varCount; i++)
            {
                ctx.RegisterExistingLocal(stmt.VariableNames[i], (byte)(baseReg + 3 + i), isReadOnly: false);
            }

            CompileBlock(ctx, stmt.Body);

            // ループ変数がクロージャに捕捉されていれば毎反復ごとに Close して値を固定する
            ctx.EmitCloseIfCaptured(firstVarLocalIndex);

            var callPc = ctx.Code.Count;
            ctx.PatchJump(initJumpPc, callPc, stmt);

            ctx.Emit(Instruction.ABC(OpCode.GenericForCall, baseReg, 0, (byte)varCount));
            var backOffset = bodyStart - (ctx.Code.Count + 1);
            ctx.Emit(Instruction.SignedAD(OpCode.GenericForLoop, baseReg, ctx.CheckedShortOffset(backOffset, stmt)));

            var exitPc = ctx.Code.Count;
            ctx.PopLoopAndPatchBreaks(loop, exitPc, stmt);
            ctx.PopLocals(savedLocals, savedFree);
        }

        void CompileBreak(FuncContext ctx, BreakStmt stmt)
        {
            if (ctx.Loops.Count == 0)
            {
                throw ctx.Error("No loop to break.", stmt);
            }

            var loop = ctx.Loops.Peek();
            ctx.EmitCloseIfCaptured(loop.BaseLocalCount);
            var jmpPc = ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, 0));
            loop.BreakJumps.Add(jmpPc);
        }

        // ::label:: 宣言 — 同一ブロック内重複チェック＋待機中の前方 goto を解決する
        // （Lua 5.3 仕様: 内側ブロックは外側ブロックと同名のラベルをシャドーイング可能）
        void CompileLabel(FuncContext ctx, LabelStmt stmt, int labelLocalCount)
        {
            var curBlock = ctx.CurrentBlockId;
            if (ctx.TryFindLabelInBlock(stmt.Name, curBlock, out _))
            {
                throw ctx.Error($"label '{stmt.Name}' already defined.", stmt);
            }

            var labelPc = ctx.Code.Count;
            ctx.Labels.Add(new LabelInfo(stmt.Name, labelPc, labelLocalCount, curBlock));

            for (var i = ctx.PendingGotos.Count - 1; i >= 0; i--)
            {
                var g = ctx.PendingGotos[i];
                if (g.BlockId != curBlock || !string.Equals(g.Name, stmt.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                // Lua 仕様: ローカル変数のスコープ内へ飛び込む goto は禁止
                if (g.LocalCount < labelLocalCount)
                {
                    var localName = ctx.Locals[g.LocalCount].Name;
                    throw ctx.Error($"<goto {stmt.Name}> jumps into the scope of local '{localName}'.", g.Node);
                }

                // ブロック末尾ラベル等で g.LocalCount > labelLocalCount の場合も Upvalue Close を確認
                for (var l = labelLocalCount; l < g.LocalCount && l < ctx.Locals.Count; l++)
                {
                    if (ctx.Locals[l].IsCaptured)
                    {
                        g.NeedsClose = true;
                        if (ctx.Locals[l].Register < g.MinCapturedReg) { g.MinCapturedReg = ctx.Locals[l].Register; }
                    }
                }

                if (g.NeedsClose)
                {
                    ctx.Code[g.CloseSlotPc] = Instruction.ABC(OpCode.CloseUpvalues, g.MinCapturedReg, 0, 0);
                }

                ctx.PatchJump(g.JumpPc, labelPc, g.Node);
                ctx.PendingGotos.RemoveAt(i);
            }
        }

        // goto label — 同一ブロックに既出のラベルがあれば即後方ジャンプ、それ以外は現ブロックで保留（内側シャドーイング優先）
        void CompileGoto(FuncContext ctx, GotoStmt stmt)
        {
            if (ctx.TryFindLabelInBlock(stmt.LabelName, ctx.CurrentBlockId, out var label))
            {
                if (ctx.Locals.Count > label.LocalCount)
                {
                    ctx.EmitCloseIfCaptured(label.LocalCount);
                }

                var offset = label.Pc - (ctx.Code.Count + 1);
                ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, ctx.CheckedShortOffset(offset, stmt)));
                return;
            }

            // 前方ジャンプまたは外側ブロックへのジャンプ: ブロック脱出時・ラベル到達時に解決
            var closeSlotPc = ctx.Emit(Instruction.ABC(OpCode.NoOperation, 0, 0, 0));
            var jumpPc = ctx.Emit(Instruction.SignedAD(OpCode.Jump, 0, 0));
            ctx.PendingGotos.Add(new PendingGoto(stmt.LabelName, stmt, closeSlotPc, jumpPc, ctx.CurrentBlockId, ctx.Locals.Count));
        }

        // return 文（単独の関数／メソッド呼出は自動で TailCall 最適化）
        void CompileReturn(FuncContext ctx, ReturnStmt stmt)
        {
            var count = stmt.Values.Count;
            if (count == 0)
            {
                ctx.Emit(Instruction.ABC(OpCode.Return, 0, 1, 0));
                return;
            }

            if (count == 1 && (stmt.Values[0] is CallExpr || stmt.Values[0] is MethodCallExpr))
            {
                var saved = ctx.FreeReg;
                var callBase = ctx.AllocTemp(stmt.Values[0].Line, stmt.Values[0].Column);
                if (stmt.Values[0] is CallExpr tailCall)
                {
                    CompileTailCall(ctx, tailCall, callBase);
                }
                else if (stmt.Values[0] is MethodCallExpr methodTailCall)
                {
                    CompileMethodTailCall(ctx, methodTailCall, callBase);
                }
                ctx.FreeReg = saved;
                return;
            }

            // Level 2 最適化: 単独非多値 return（`return x` 等）ではローカルレジスタを直接返却して Move を省く
            if (_options.OptimizationLevel >= 2 && count == 1 && !IsMultiReturnExpr(stmt.Values[0]))
            {
                var saved = ctx.FreeReg;
                var retReg = CompileExprToTempOrLocal(ctx, stmt.Values[0]);
                ctx.Emit(Instruction.ABC(OpCode.Return, retReg, 2, 0));
                ctx.FreeReg = saved;
                return;
            }

            var savedFree = ctx.FreeReg;
            var retBase = (byte)ctx.FreeReg;
            for (var i = 0; i < count; i++)
            {
                ctx.AllocTemp(stmt.Values[i].Line, stmt.Values[i].Column);
            }

            var openReturn = false;
            for (var i = 0; i < count; i++)
            {
                var slot = (byte)(retBase + i);
                var isLast = i == count - 1;
                if (isLast && IsMultiReturnExpr(stmt.Values[i]))
                {
                    CompileMultiReturn(ctx, stmt.Values[i], slot, expectedResults: -1);
                    openReturn = true;
                }
                else
                {
                    CompileExprToReg(ctx, stmt.Values[i], slot);
                }
            }

            var b = openReturn ? (byte)0 : (byte)(count + 1);
            ctx.Emit(Instruction.ABC(OpCode.Return, retBase, b, 0));
            ctx.FreeReg = savedFree;
        }

        // 条件分岐命令の生成（Level 2 では `not cond` の反転による Not 命令削減とローカル直接判定を実施）
        int EmitConditionalJump(FuncContext ctx, Expr condition, bool jumpOnFalse, short offset)
        {
            var saved = ctx.FreeReg;
            byte condReg;
            if (_options.OptimizationLevel >= 2)
            {
                var inner = UnwrapNegatedCondition(condition, ref jumpOnFalse);
                condReg = CompileExprToTempOrLocal(ctx, inner);
            }
            else
            {
                condReg = ctx.AllocTemp(condition.Line, condition.Column);
                CompileExprToReg(ctx, condition, condReg);
            }

            var op = jumpOnFalse ? OpCode.JumpIfFalse : OpCode.JumpIfTrue;
            var pc = ctx.Emit(Instruction.SignedAD(op, condReg, offset));
            ctx.FreeReg = saved;
            return pc;
        }

        static Expr UnwrapNegatedCondition(Expr expr, ref bool jumpOnFalse)
        {
            while (true)
            {
                if (expr is ParenExpr p && !IsMultiReturnExpr(p.Inner))
                {
                    expr = p.Inner;
                    continue;
                }
                if (expr is UnaryExpr u && u.Op == UnaryOp.Not)
                {
                    jumpOnFalse = !jumpOnFalse;
                    expr = u.Operand;
                    continue;
                }
                return expr;
            }
        }
    }
}
