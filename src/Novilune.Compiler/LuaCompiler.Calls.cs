namespace Novilune.Compiler
{
    // 関数呼出・メソッド呼出・末尾呼出およびフィールド読み書き命令の発行担当
    public sealed partial class LuaCompiler
    {
        static bool IsMultiReturnExpr(Expr expr)
            => expr is CallExpr || expr is MethodCallExpr || expr is VarargExpr;

        // 子関数をコンパイルして ChildPrototypes へ登録し、Closure 命令を発行する
        void EmitClosure(FuncContext ctx, FunctionExpr func, byte targetReg)
        {
            var proto = CompileFunction(ctx, func.Parameters, func.Body, func.IsVararg, func.VarargName, lineDefined: func.Line);
            if (ctx.ChildPrototypes.Count >= ushort.MaxValue)
            {
                throw ctx.Error("Function exceeds maximum child prototype count (65535).", func);
            }

            var protoIdx = (ushort)ctx.ChildPrototypes.Count;
            ctx.ChildPrototypes.Add(proto);
            ctx.Emit(Instruction.AD(OpCode.Closure, targetReg, protoIdx));
        }

        // グローバル読み取り: _ENV[name]（定数 0..255 なら GetTableUpvalue 1 命令）
        void EmitGetGlobal(FuncContext ctx, byte targetReg, byte envUpvalIdx, string name, int line, int column)
        {
            var keyIdx = ctx.AddConstant(new LuaValue(name), line, column);
            if (keyIdx <= byte.MaxValue)
            {
                ctx.Emit(Instruction.ABC(OpCode.GetTableUpvalue, targetReg, envUpvalIdx, (byte)keyIdx));
            }
            else
            {
                var saved = ctx.FreeReg;
                var tblReg = ctx.AllocTemp(line, column);
                var keyReg = ctx.AllocTemp(line, column);
                ctx.Emit(Instruction.ABC(OpCode.GetUpvalue, tblReg, envUpvalIdx, 0));
                ctx.EmitLoadConstant(keyReg, keyIdx);
                ctx.Emit(Instruction.ABC(OpCode.GetTable, targetReg, tblReg, keyReg));
                ctx.FreeReg = saved;
            }
        }

        // グローバル書き込み: _ENV[name] = value（定数 0..255 なら SetTableUpvalue 1 命令）
        void EmitSetGlobal(FuncContext ctx, byte envUpvalIdx, string name, byte valueReg, int line, int column)
        {
            var keyIdx = ctx.AddConstant(new LuaValue(name), line, column);
            if (keyIdx <= byte.MaxValue)
            {
                ctx.Emit(Instruction.ABC(OpCode.SetTableUpvalue, envUpvalIdx, (byte)keyIdx, valueReg));
            }
            else
            {
                var saved = ctx.FreeReg;
                var tblReg = ctx.AllocTemp(line, column);
                var keyReg = ctx.AllocTemp(line, column);
                ctx.Emit(Instruction.ABC(OpCode.GetUpvalue, tblReg, envUpvalIdx, 0));
                ctx.EmitLoadConstant(keyReg, keyIdx);
                ctx.Emit(Instruction.ABC(OpCode.SetTable, tblReg, keyReg, valueReg));
                ctx.FreeReg = saved;
            }
        }

        void CompileMultiReturn(FuncContext ctx, Expr expr, byte targetReg, int expectedResults)
        {
            if (expr is CallExpr call)
            {
                CompileCall(ctx, call, targetReg, expectedResults);
            }
            else if (expr is MethodCallExpr methodCall)
            {
                CompileMethodCall(ctx, methodCall, targetReg, expectedResults);
            }
            else if (expr is VarargExpr vararg)
            {
                CompileVararg(ctx, vararg, targetReg, expectedResults);
            }
            else
            {
                throw ctx.Error($"Expected call or vararg expression, found '{expr.GetType().Name}'.", expr);
            }
        }

        void CompileVararg(FuncContext ctx, VarargExpr vararg, byte targetReg, int expectedResults)
        {
            if (!ctx.IsVararg)
            {
                throw ctx.Error("Cannot use '...' outside a vararg function.", vararg);
            }

            // expectedResults < 0 は B=0（全展開＋_top更新）、それ以外は B=expectedResults+1
            var b = expectedResults < 0 ? (byte)0 : (byte)(expectedResults + 1);
            ctx.Emit(Instruction.ABC(OpCode.LoadVariableArguments, targetReg, b, 0));
        }

        // 定数番号が 0..255 なら GetField、超える場合は LoadConstant + GetTable にフォールバック
        void EmitGetField(FuncContext ctx, byte targetReg, byte tableReg, string fieldName, int line, int column)
        {
            var keyIdx = ctx.AddConstant(new LuaValue(fieldName), line, column);
            if (keyIdx <= byte.MaxValue)
            {
                ctx.Emit(Instruction.ABC(OpCode.GetField, targetReg, tableReg, (byte)keyIdx));
            }
            else
            {
                var saved = ctx.FreeReg;
                var keyReg = ctx.AllocTemp(line, column);
                ctx.EmitLoadConstant(keyReg, keyIdx);
                ctx.Emit(Instruction.ABC(OpCode.GetTable, targetReg, tableReg, keyReg));
                ctx.FreeReg = saved;
            }
        }

        // 定数番号が 0..255 なら SetField、超える場合は LoadConstant + SetTable にフォールバック
        void EmitSetField(FuncContext ctx, byte tableReg, string fieldName, byte valueReg, int line, int column)
        {
            var keyIdx = ctx.AddConstant(new LuaValue(fieldName), line, column);
            if (keyIdx <= byte.MaxValue)
            {
                ctx.Emit(Instruction.ABC(OpCode.SetField, tableReg, (byte)keyIdx, valueReg));
            }
            else
            {
                var saved = ctx.FreeReg;
                var keyReg = ctx.AllocTemp(line, column);
                ctx.EmitLoadConstant(keyReg, keyIdx);
                ctx.Emit(Instruction.ABC(OpCode.SetTable, tableReg, keyReg, valueReg));
                ctx.FreeReg = saved;
            }
        }

        // 通常関数呼出: R[callBase]=関数, R[callBase+1..]=引数 -> 返り値が R[callBase..] に戻る
        void CompileCall(FuncContext ctx, CallExpr call, byte targetReg, int expectedResults)
        {
            var saved = ctx.FreeReg;
            var inPlace = targetReg >= ctx.Locals.Count && (expectedResults <= 1 || targetReg + expectedResults <= ctx.FreeReg);
            var callBase = inPlace ? targetReg : ctx.AllocTemp(call.Line, call.Column);

            if (ctx.FreeReg <= callBase)
            {
                ctx.FreeReg = callBase + 1;
                ctx.TrackMaxStack();
            }

            CompileExprToReg(ctx, call.Callee, callBase);

            var argCount = call.Arguments.Count;
            var openArgs = false;
            for (var i = 0; i < argCount; i++)
            {
                var argReg = (byte)(callBase + 1 + i);
                if (ctx.FreeReg <= argReg)
                {
                    ctx.FreeReg = argReg + 1;
                    ctx.TrackMaxStack();
                }

                var isLast = i == argCount - 1;
                if (isLast && IsMultiReturnExpr(call.Arguments[i]))
                {
                    CompileMultiReturn(ctx, call.Arguments[i], argReg, expectedResults: -1);
                    openArgs = true;
                }
                else
                {
                    CompileExprToReg(ctx, call.Arguments[i], argReg);
                }
            }

            var b = openArgs ? (byte)0 : (byte)(argCount + 1);
            var c = expectedResults < 0 ? (byte)0 : (byte)(expectedResults + 1);
            ctx.Emit(Instruction.ABC(OpCode.Call, callBase, b, c));

            if (!inPlace && expectedResults > 0)
            {
                for (var i = 0; i < expectedResults; i++)
                {
                    ctx.Emit(Instruction.ABC(OpCode.Move, (byte)(targetReg + i), (byte)(callBase + i), 0));
                }
            }

            ctx.FreeReg = saved;
        }

        // メソッド呼出 obj:m(args): GetSelf で R[callBase]=関数, R[callBase+1]=self をセットしてから Call
        void CompileMethodCall(FuncContext ctx, MethodCallExpr call, byte targetReg, int expectedResults)
        {
            var saved = ctx.FreeReg;
            var inPlace = targetReg >= ctx.Locals.Count && (expectedResults <= 1 || targetReg + expectedResults <= ctx.FreeReg);
            var callBase = inPlace ? targetReg : ctx.AllocTemp(call.Line, call.Column);

            if (ctx.FreeReg <= callBase + 1)
            {
                ctx.FreeReg = callBase + 2;
                ctx.TrackMaxStack();
            }

            EmitGetSelf(ctx, callBase, call.Receiver, call.MethodName, call.Line, call.Column);

            var argCount = call.Arguments.Count;
            var openArgs = false;
            for (var i = 0; i < argCount; i++)
            {
                var argReg = (byte)(callBase + 2 + i);
                if (ctx.FreeReg <= argReg)
                {
                    ctx.FreeReg = argReg + 1;
                    ctx.TrackMaxStack();
                }

                var isLast = i == argCount - 1;
                if (isLast && IsMultiReturnExpr(call.Arguments[i]))
                {
                    CompileMultiReturn(ctx, call.Arguments[i], argReg, expectedResults: -1);
                    openArgs = true;
                }
                else
                {
                    CompileExprToReg(ctx, call.Arguments[i], argReg);
                }
            }

            var b = openArgs ? (byte)0 : (byte)(argCount + 2);
            var c = expectedResults < 0 ? (byte)0 : (byte)(expectedResults + 1);
            ctx.Emit(Instruction.ABC(OpCode.Call, callBase, b, c));

            if (!inPlace && expectedResults > 0)
            {
                for (var i = 0; i < expectedResults; i++)
                {
                    ctx.Emit(Instruction.ABC(OpCode.Move, (byte)(targetReg + i), (byte)(callBase + i), 0));
                }
            }

            ctx.FreeReg = saved;
        }

        void CompileTailCall(FuncContext ctx, CallExpr call, byte callBase)
        {
            CompileExprToReg(ctx, call.Callee, callBase);

            var argCount = call.Arguments.Count;
            var openArgs = false;
            for (var i = 0; i < argCount; i++)
            {
                var argReg = (byte)(callBase + 1 + i);
                if (ctx.FreeReg <= argReg)
                {
                    ctx.FreeReg = argReg + 1;
                    ctx.TrackMaxStack();
                }

                var isLast = i == argCount - 1;
                if (isLast && IsMultiReturnExpr(call.Arguments[i]))
                {
                    CompileMultiReturn(ctx, call.Arguments[i], argReg, expectedResults: -1);
                    openArgs = true;
                }
                else
                {
                    CompileExprToReg(ctx, call.Arguments[i], argReg);
                }
            }

            var b = openArgs ? (byte)0 : (byte)(argCount + 1);
            ctx.Emit(Instruction.ABC(OpCode.TailCall, callBase, b, 0));
        }

        void CompileMethodTailCall(FuncContext ctx, MethodCallExpr call, byte callBase)
        {
            if (ctx.FreeReg <= callBase + 1)
            {
                ctx.FreeReg = callBase + 2;
                ctx.TrackMaxStack();
            }

            EmitGetSelf(ctx, callBase, call.Receiver, call.MethodName, call.Line, call.Column);

            var argCount = call.Arguments.Count;
            var openArgs = false;
            for (var i = 0; i < argCount; i++)
            {
                var argReg = (byte)(callBase + 2 + i);
                if (ctx.FreeReg <= argReg)
                {
                    ctx.FreeReg = argReg + 1;
                    ctx.TrackMaxStack();
                }

                var isLast = i == argCount - 1;
                if (isLast && IsMultiReturnExpr(call.Arguments[i]))
                {
                    CompileMultiReturn(ctx, call.Arguments[i], argReg, expectedResults: -1);
                    openArgs = true;
                }
                else
                {
                    CompileExprToReg(ctx, call.Arguments[i], argReg);
                }
            }

            var b = openArgs ? (byte)0 : (byte)(argCount + 2);
            ctx.Emit(Instruction.ABC(OpCode.TailCall, callBase, b, 0));
        }

        void EmitGetSelf(FuncContext ctx, byte callBase, Expr receiver, string methodName, int line, int column)
        {
            var saved = ctx.FreeReg;
            var recvReg = CompileExprToTempOrLocal(ctx, receiver);
            var keyIdx = ctx.AddConstant(new LuaValue(methodName), line, column);
            if (keyIdx <= byte.MaxValue)
            {
                ctx.Emit(Instruction.ABC(OpCode.GetSelf, callBase, recvReg, (byte)keyIdx));
            }
            else
            {
                ctx.Emit(Instruction.ABC(OpCode.Move, (byte)(callBase + 1), recvReg, 0));
                ctx.EmitLoadConstant(callBase, keyIdx);
                ctx.Emit(Instruction.ABC(OpCode.GetTable, callBase, (byte)(callBase + 1), callBase));
            }
            ctx.FreeReg = saved;
        }
    }
}
