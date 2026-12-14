using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    // 式（Expression）のコンパイル担当: リテラル・単項・二項・ビット演算・短絡論理・連結・テーブル構築
    public sealed partial class LuaCompiler
    {
        // 式を評価して指定レジスタ targetReg へ結果を書き込む
        void CompileExprToReg(FuncContext ctx, Expr expr, byte targetReg)
        {
            if (expr.Line > 0) { ctx.CurrentLine = expr.Line; }
            switch (expr)
            {
                case NilLiteralExpr _:
                    ctx.Emit(Instruction.ABC(OpCode.LoadNil, targetReg, 0, 0));
                    break;

                case BoolLiteralExpr b:
                    ctx.Emit(Instruction.ABC(OpCode.LoadBoolean, targetReg, b.Value ? (byte)1 : (byte)0, 0));
                    break;

                case IntLiteralExpr i:
                    // 16-bit 符号付き範囲なら定数プールを使わず LoadInteger で即ロード
                    if (i.Value >= short.MinValue && i.Value <= short.MaxValue)
                    {
                        ctx.Emit(Instruction.SignedAD(OpCode.LoadInteger, targetReg, (short)i.Value));
                    }
                    else
                    {
                        var idx = ctx.AddConstant(new LuaValue(i.Value), i.Line, i.Column);
                        ctx.EmitLoadConstant(targetReg, idx);
                    }
                    break;

                case NumberLiteralExpr n:
                    {
                        var idx = ctx.AddConstant(new LuaValue(n.Value), n.Line, n.Column);
                        ctx.EmitLoadConstant(targetReg, idx);
                        break;
                    }

                case StringLiteralExpr s:
                    {
                        var idx = ctx.AddConstant(new LuaValue(s.Value), s.Line, s.Column);
                        ctx.EmitLoadConstant(targetReg, idx);
                        break;
                    }

                case IdentifierExpr id:
                    {
                        var resolved = ResolveVariable(ctx, id.Name, id);
                        switch (resolved.Kind)
                        {
                            case ResolvedVarKind.Local:
                                if (resolved.Index != targetReg)
                                {
                                    ctx.Emit(Instruction.ABC(OpCode.Move, targetReg, resolved.Index, 0));
                                }
                                break;
                            case ResolvedVarKind.Upvalue:
                                ctx.Emit(Instruction.ABC(OpCode.GetUpvalue, targetReg, resolved.Index, 0));
                                break;
                            case ResolvedVarKind.Global:
                                EmitGetGlobal(ctx, targetReg, resolved.Index, id.Name, id.Line, id.Column);
                                break;
                            case ResolvedVarKind.GlobalLocalEnv:
                                EmitGetField(ctx, targetReg, resolved.Index, id.Name, id.Line, id.Column);
                                break;
                        }
                        break;
                    }

                case ParenExpr paren:
                    // 括弧で包まれた式は常に 1 値として評価（多値切り詰め）
                    CompileExprToReg(ctx, paren.Inner, targetReg);
                    break;

                case VarargExpr vararg:
                    CompileVararg(ctx, vararg, targetReg, expectedResults: 1);
                    break;

                case UnaryExpr unary:
                    {
                        var saved = ctx.FreeReg;
                        var operandReg = CompileExprToTempOrLocal(ctx, unary.Operand);
                        var op = unary.Op switch
                        {
                            UnaryOp.Negate => OpCode.Negate,
                            UnaryOp.Not => OpCode.Not,
                            UnaryOp.Length => OpCode.Length,
                            UnaryOp.BitwiseNot => OpCode.BitwiseNot,
                            _ => throw ctx.Error($"Unsupported unary operator '{unary.Op}'.", unary),
                        };
                        ctx.Emit(Instruction.ABC(op, targetReg, operandReg, 0));
                        ctx.FreeReg = saved;
                        break;
                    }

                case BinaryExpr binary:
                    CompileBinary(ctx, binary, targetReg);
                    break;

                case CallExpr call:
                    CompileCall(ctx, call, targetReg, expectedResults: 1);
                    break;

                case MethodCallExpr methodCall:
                    CompileMethodCall(ctx, methodCall, targetReg, expectedResults: 1);
                    break;

                case FieldAccessExpr fieldAccess:
                    {
                        var saved = ctx.FreeReg;
                        var tblReg = CompileExprToTempOrLocal(ctx, fieldAccess.Target);
                        EmitGetField(ctx, targetReg, tblReg, fieldAccess.FieldName, fieldAccess.Line, fieldAccess.Column);
                        ctx.FreeReg = saved;
                        break;
                    }

                case IndexAccessExpr indexAccess:
                    {
                        var saved = ctx.FreeReg;
                        var tblReg = CompileExprToTempOrLocal(ctx, indexAccess.Target);
                        var keyReg = CompileExprToTempOrLocal(ctx, indexAccess.Index);
                        ctx.Emit(Instruction.ABC(OpCode.GetTable, targetReg, tblReg, keyReg));
                        ctx.FreeReg = saved;
                        break;
                    }

                case TableConstructorExpr tableCtor:
                    CompileTableConstructor(ctx, tableCtor, targetReg);
                    break;

                case FunctionExpr func:
                    EmitClosure(ctx, func, targetReg);
                    break;

                default:
                    throw ctx.Error($"Unsupported expression '{expr.GetType().Name}'.", expr);
            }
        }

        // ローカル変数ならコピーせず既存レジスタをそのまま返し、それ以外は一時レジスタへ評価
        byte CompileExprToTempOrLocal(FuncContext ctx, Expr expr)
        {
            if (expr is IdentifierExpr id && ctx.TryResolveLocal(id.Name, out var local))
            {
                return local.Register;
            }

            var temp = ctx.AllocTemp(expr.Line, expr.Column);
            CompileExprToReg(ctx, expr, temp);
            return temp;
        }

        void CompileBinary(FuncContext ctx, BinaryExpr expr, byte targetReg)
        {
            // 短絡評価: `a and b` は a が偽なら b を評価せず a を残す
            if (expr.Op == BinaryOp.And)
            {
                // targetReg が生存中のローカル変数の場合、右辺評価前に上書きされないよう一時レジスタ経由にする
                var savedLog = ctx.FreeReg;
                var evalReg = targetReg < ctx.Locals.Count ? ctx.AllocTemp(expr.Line, expr.Column) : targetReg;
                CompileExprToReg(ctx, expr.Left, evalReg);
                var jmpPc = ctx.Emit(Instruction.SignedAD(OpCode.JumpIfFalse, evalReg, 0));
                CompileExprToReg(ctx, expr.Right, evalReg);
                ctx.PatchJump(jmpPc, ctx.Code.Count, expr);
                if (evalReg != targetReg)
                {
                    ctx.Emit(Instruction.ABC(OpCode.Move, targetReg, evalReg, 0));
                    ctx.FreeReg = savedLog;
                }
                return;
            }

            // 短絡評価: `a or b` は a が真なら b を評価せず a を残す
            if (expr.Op == BinaryOp.Or)
            {
                var savedLog = ctx.FreeReg;
                var evalReg = targetReg < ctx.Locals.Count ? ctx.AllocTemp(expr.Line, expr.Column) : targetReg;
                CompileExprToReg(ctx, expr.Left, evalReg);
                var jmpPc = ctx.Emit(Instruction.SignedAD(OpCode.JumpIfTrue, evalReg, 0));
                CompileExprToReg(ctx, expr.Right, evalReg);
                ctx.PatchJump(jmpPc, ctx.Code.Count, expr);
                if (evalReg != targetReg)
                {
                    ctx.Emit(Instruction.ABC(OpCode.Move, targetReg, evalReg, 0));
                    ctx.FreeReg = savedLog;
                }
                return;
            }

            if (expr.Op == BinaryOp.Concat)
            {
                CompileConcat(ctx, expr, targetReg);
                return;
            }

            if (_options.OptimizationLevel >= 1 && TryCompileImmediateBinary(ctx, expr, targetReg))
            {
                return;
            }

            var saved = ctx.FreeReg;
            var leftReg = CompileExprToTempOrLocal(ctx, expr.Left);
            var rightReg = CompileExprToTempOrLocal(ctx, expr.Right);

            switch (expr.Op)
            {
                case BinaryOp.Add: ctx.Emit(Instruction.ABC(OpCode.Add, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Subtract: ctx.Emit(Instruction.ABC(OpCode.Subtract, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Multiply: ctx.Emit(Instruction.ABC(OpCode.Multiply, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Divide: ctx.Emit(Instruction.ABC(OpCode.Divide, targetReg, leftReg, rightReg)); break;
                case BinaryOp.FloorDivide: ctx.Emit(Instruction.ABC(OpCode.FloorDivide, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Modulo: ctx.Emit(Instruction.ABC(OpCode.Modulo, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Power: ctx.Emit(Instruction.ABC(OpCode.Power, targetReg, leftReg, rightReg)); break;
                case BinaryOp.BitwiseAnd: ctx.Emit(Instruction.ABC(OpCode.BitwiseAnd, targetReg, leftReg, rightReg)); break;
                case BinaryOp.BitwiseOr: ctx.Emit(Instruction.ABC(OpCode.BitwiseOr, targetReg, leftReg, rightReg)); break;
                case BinaryOp.BitwiseXor: ctx.Emit(Instruction.ABC(OpCode.BitwiseXor, targetReg, leftReg, rightReg)); break;
                case BinaryOp.ShiftLeft: ctx.Emit(Instruction.ABC(OpCode.ShiftLeft, targetReg, leftReg, rightReg)); break;
                case BinaryOp.ShiftRight: ctx.Emit(Instruction.ABC(OpCode.ShiftRight, targetReg, leftReg, rightReg)); break;
                case BinaryOp.Equal: ctx.Emit(Instruction.ABC(OpCode.Equal, targetReg, leftReg, rightReg)); break;
                case BinaryOp.NotEqual: ctx.Emit(Instruction.ABC(OpCode.NotEqual, targetReg, leftReg, rightReg)); break;
                case BinaryOp.LessThan: ctx.Emit(Instruction.ABC(OpCode.LessThan, targetReg, leftReg, rightReg)); break;
                case BinaryOp.LessThanOrEqual: ctx.Emit(Instruction.ABC(OpCode.LessThanOrEqual, targetReg, leftReg, rightReg)); break;
                // > / >= は左右を入れ替えて LessThan / LessThanOrEqual に統一
                case BinaryOp.GreaterThan: ctx.Emit(Instruction.ABC(OpCode.LessThan, targetReg, rightReg, leftReg)); break;
                case BinaryOp.GreaterThanOrEqual: ctx.Emit(Instruction.ABC(OpCode.LessThanOrEqual, targetReg, rightReg, leftReg)); break;
                default:
                    throw ctx.Error($"Unsupported binary operator '{expr.Op}'.", expr);
            }

            ctx.FreeReg = saved;
        }

        // Level 1 最適化: 即値オペランドを持つ二項演算を 1 命令の即値命令へ直接コンパイルする。
        // メタメソッドの引数順 (lhs, rhs) を厳密に維持するため、非対称な算術・比較命令は右辺即値のみ変換する。
        bool TryCompileImmediateBinary(FuncContext ctx, BinaryExpr expr, byte targetReg)
        {
            switch (expr.Op)
            {
                case BinaryOp.Add:
                    if (TryExtractSByteLiteral(expr.Right, out var addImm))
                    {
                        EmitImmediateOp(ctx, OpCode.AddImmediateInt, targetReg, expr.Left, unchecked((byte)addImm));
                        return true;
                    }
                    if (TryExtractNumberLiteral(expr.Right, out var addNum))
                    {
                        var kIdx = ctx.AddConstant(new LuaValue(addNum), expr.Right.Line, expr.Right.Column);
                        if (kIdx <= byte.MaxValue)
                        {
                            EmitImmediateOp(ctx, OpCode.AddImmediateNumber, targetReg, expr.Left, (byte)kIdx);
                            return true;
                        }
                    }
                    return false;

                case BinaryOp.Subtract:
                    if (TryExtractSByteLiteral(expr.Right, out var subImm))
                    {
                        EmitImmediateOp(ctx, OpCode.SubtractImmediateInt, targetReg, expr.Left, unchecked((byte)subImm));
                        return true;
                    }
                    return false;

                case BinaryOp.Multiply:
                    if (TryExtractSByteLiteral(expr.Right, out var mulImm))
                    {
                        EmitImmediateOp(ctx, OpCode.MultiplyImmediateInt, targetReg, expr.Left, unchecked((byte)mulImm));
                        return true;
                    }
                    return false;

                case BinaryOp.LessThan:
                    if (TryExtractSByteLiteral(expr.Right, out var ltImm))
                    {
                        EmitImmediateOp(ctx, OpCode.LessThanImmediateInt, targetReg, expr.Left, unchecked((byte)ltImm));
                        return true;
                    }
                    return false;

                case BinaryOp.LessThanOrEqual:
                    if (TryExtractSByteLiteral(expr.Right, out var leImm))
                    {
                        EmitImmediateOp(ctx, OpCode.LessThanOrEqualImmediateInt, targetReg, expr.Left, unchecked((byte)leImm));
                        return true;
                    }
                    return false;

                // Lua 仕様上 `a > b` は `b < a`、`a >= b` は `b <= a` と等価（左辺即値は副作用なし）
                case BinaryOp.GreaterThan:
                    if (TryExtractSByteLiteral(expr.Left, out var gtImm))
                    {
                        EmitImmediateOp(ctx, OpCode.LessThanImmediateInt, targetReg, expr.Right, unchecked((byte)gtImm));
                        return true;
                    }
                    return false;

                case BinaryOp.GreaterThanOrEqual:
                    if (TryExtractSByteLiteral(expr.Left, out var geImm))
                    {
                        EmitImmediateOp(ctx, OpCode.LessThanOrEqualImmediateInt, targetReg, expr.Right, unchecked((byte)geImm));
                        return true;
                    }
                    return false;

                // 整数との == は Lua 仕様上 __eq を一切呼ばないため、左右どちらの即値でも安全
                case BinaryOp.Equal:
                    if (TryExtractSByteLiteral(expr.Right, out var eqImmR))
                    {
                        EmitImmediateOp(ctx, OpCode.EqualImmediateInt, targetReg, expr.Left, unchecked((byte)eqImmR));
                        return true;
                    }
                    if (TryExtractSByteLiteral(expr.Left, out var eqImmL))
                    {
                        EmitImmediateOp(ctx, OpCode.EqualImmediateInt, targetReg, expr.Right, unchecked((byte)eqImmL));
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }

        void EmitImmediateOp(FuncContext ctx, OpCode op, byte targetReg, Expr operand, byte immOperand)
        {
            var saved = ctx.FreeReg;
            var operandReg = CompileExprToTempOrLocal(ctx, operand);
            ctx.Emit(Instruction.ABC(op, targetReg, operandReg, immOperand));
            ctx.FreeReg = saved;
        }

        static bool TryExtractSByteLiteral(Expr expr, out sbyte value)
        {
            while (expr is ParenExpr p)
            {
                expr = p.Inner;
            }

            if (expr is IntLiteralExpr intLit && intLit.Value >= sbyte.MinValue && intLit.Value <= sbyte.MaxValue)
            {
                value = (sbyte)intLit.Value;
                return true;
            }

            value = 0;
            return false;
        }

        static bool TryExtractNumberLiteral(Expr expr, out double value)
        {
            while (expr is ParenExpr p)
            {
                expr = p.Inner;
            }

            if (expr is NumberLiteralExpr numLit)
            {
                value = numLit.Value;
                return true;
            }

            value = 0;
            return false;
        }

        // `a .. b .. c` の右結合チェーンを平坦化して 1 回の Concatenate 命令で連結する
        void CompileConcat(FuncContext ctx, BinaryExpr root, byte targetReg)
        {
            var parts = new List<Expr>();
            Expr current = root;
            while (current is BinaryExpr bin && bin.Op == BinaryOp.Concat)
            {
                parts.Add(bin.Left);
                current = bin.Right;
            }
            parts.Add(current);

            var saved = ctx.FreeReg;
            var startReg = (byte)ctx.FreeReg;
            for (var i = 0; i < parts.Count; i++)
            {
                ctx.AllocTemp(parts[i].Line, parts[i].Column);
            }

            for (var i = 0; i < parts.Count; i++)
            {
                CompileExprToReg(ctx, parts[i], (byte)(startReg + i));
            }

            var endReg = (byte)(startReg + parts.Count - 1);
            ctx.Emit(Instruction.ABC(OpCode.Concatenate, targetReg, startReg, endReg));
            ctx.FreeReg = saved;
        }

        // テーブルコンストラクタ: 位置要素は FieldsPerFlush(50) 件ごとに SetList で一括投入
        void CompileTableConstructor(FuncContext ctx, TableConstructorExpr expr, byte targetReg)
        {
            var positionalCount = 0;
            var hashCount = 0;
            for (var i = 0; i < expr.Fields.Count; i++)
            {
                if (expr.Fields[i].Kind == TableFieldKind.Positional) { positionalCount++; }
                else { hashCount++; }
            }

            var saved = ctx.FreeReg;
            // 位置要素がある場合、または targetReg が生存中のローカル変数でフィールド式から参照されうる場合は一時レジスタを確保
            var tableReg = (positionalCount > 0 || (hashCount > 0 && targetReg < ctx.Locals.Count))
                ? ctx.AllocTemp(expr.Line, expr.Column)
                : targetReg;

            var arrayHint = (byte)Math.Min(positionalCount, byte.MaxValue);
            var hashHint = (byte)Math.Min(hashCount, byte.MaxValue);
            ctx.Emit(Instruction.ABC(OpCode.NewTable, tableReg, arrayHint, hashHint));

            var batchIndex = 0;
            var pending = 0;

            for (var i = 0; i < expr.Fields.Count; i++)
            {
                var field = expr.Fields[i];
                var isLastField = i == expr.Fields.Count - 1;

                switch (field.Kind)
                {
                    case TableFieldKind.Positional:
                        {
                            var slot = (byte)(tableReg + 1 + pending);
                            if (ctx.FreeReg <= slot)
                            {
                                ctx.FreeReg = slot + 1;
                                ctx.TrackMaxStack();
                            }

                            // 末尾の位置要素が関数呼出または ... なら多値展開（SetList B=0）
                            if (isLastField && IsMultiReturnExpr(field.Value))
                            {
                                CompileMultiReturn(ctx, field.Value, slot, expectedResults: -1);
                                ctx.EmitSetList(tableReg, 0, batchIndex);
                                pending = 0;
                                ctx.FreeReg = tableReg + 1;
                            }
                            else
                            {
                                CompileExprToReg(ctx, field.Value, slot);
                                pending++;
                                if (pending == NoviluneVM.FieldsPerFlush)
                                {
                                    ctx.EmitSetList(tableReg, (byte)pending, batchIndex);
                                    batchIndex++;
                                    pending = 0;
                                    ctx.FreeReg = tableReg + 1;
                                }
                            }
                            break;
                        }

                    case TableFieldKind.Named:
                        {
                            var fieldSaved = ctx.FreeReg;
                            var valReg = CompileExprToTempOrLocal(ctx, field.Value);
                            EmitSetField(ctx, tableReg, field.Name!, valReg, field.Line, field.Column);
                            ctx.FreeReg = fieldSaved;
                            break;
                        }

                    case TableFieldKind.Indexed:
                        {
                            var fieldSaved = ctx.FreeReg;
                            var keyReg = CompileExprToTempOrLocal(ctx, field.Key!);
                            var valReg = CompileExprToTempOrLocal(ctx, field.Value);
                            ctx.Emit(Instruction.ABC(OpCode.SetTable, tableReg, keyReg, valReg));
                            ctx.FreeReg = fieldSaved;
                            break;
                        }
                }
            }

            if (pending > 0)
            {
                ctx.EmitSetList(tableReg, (byte)pending, batchIndex);
            }

            if (tableReg != targetReg)
            {
                ctx.Emit(Instruction.ABC(OpCode.Move, targetReg, tableReg, 0));
            }

            ctx.FreeReg = saved;
        }
    }
}
