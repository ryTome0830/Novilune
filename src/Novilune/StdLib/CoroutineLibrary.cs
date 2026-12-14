using System;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3/5.4/5.5 準拠の標準 <c>coroutine</c> ライブラリ。
    /// create / resume / yield / wrap / status / running / isyieldable / close を提供する。
    /// </summary>
    static class CoroutineLibrary
    {
        public static void Register(NoviluneVM vm)
        {
            LuaTable coLib = new(arrayCapacity: 0, hashCapacity: 8);
            coLib.TryRawSet(new LuaValue("create"), new LuaValue((LuaNativeFunction)Create));
            coLib.TryRawSet(new LuaValue("resume"), new LuaValue((LuaNativeFunction)Resume));
            coLib.TryRawSet(new LuaValue("yield"), new LuaValue((LuaNativeFunction)Yield));
            coLib.TryRawSet(new LuaValue("wrap"), new LuaValue((LuaNativeFunction)Wrap));
            coLib.TryRawSet(new LuaValue("status"), new LuaValue((LuaNativeFunction)Status));
            coLib.TryRawSet(new LuaValue("running"), new LuaValue((LuaNativeFunction)Running));
            coLib.TryRawSet(new LuaValue("isyieldable"), new LuaValue((LuaNativeFunction)IsYieldable));
            coLib.TryRawSet(new LuaValue("close"), new LuaValue((LuaNativeFunction)Close));

            vm.Globals.TryRawSet(new LuaValue("coroutine"), new LuaValue(coLib));
        }

        // coroutine.create(f) -> thread
        static NativeCallResult Create(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].Type != LuaType.Function)
            {
                return ctx.Error("bad argument #1 to 'coroutine.create' (function expected)");
            }

            var thread = ctx.Vm.CreateCoroutine(args[0]);
            return ctx.Return(new LuaValue(thread));
        }

        // coroutine.resume(co [, val1, ...]) -> ok: boolean, results... | errorMessage
        static NativeCallResult Resume(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaThread co)
            {
                return ctx.Error("bad argument #1 to 'coroutine.resume' (thread expected)");
            }

            var resumeArgs = args.Length > 1 ? args.Slice(1) : ReadOnlySpan<LuaValue>.Empty;
            return ResumeThread(ref ctx, co, resumeArgs, returnStatusFlag: true);
        }

        // coroutine.yield(...) -> resumeArgs...
        static NativeCallResult Yield(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!ctx.Vm.IsYieldable)
            {
                var msg = ctx.Vm.Thread.IsMain
                    ? "attempt to yield from outside a coroutine"
                    : "attempt to yield across a metamethod/C-call boundary";
                return ctx.Error(msg);
            }

            for (var i = 0; i < args.Length; i++)
            {
                ctx.PushResult(args[i]);
            }
            return ctx.Yield();
        }

        // coroutine.wrap(f) -> function(...)
        static NativeCallResult Wrap(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].Type != LuaType.Function)
            {
                return ctx.Error("bad argument #1 to 'coroutine.wrap' (function expected)");
            }

            var co = ctx.Vm.CreateCoroutine(args[0]);
            LuaNativeFunction wrapper = (ref LuaCallContext c, ReadOnlySpan<LuaValue> a)
                => ResumeThread(ref c, co, a, returnStatusFlag: false);
            return ctx.Return(new LuaValue(wrapper));
        }

        // coroutine.status(co) -> "suspended" | "running" | "normal" | "dead"
        static NativeCallResult Status(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaThread co)
            {
                return ctx.Error("bad argument #1 to 'coroutine.status' (thread expected)");
            }

            return ctx.Return(new LuaValue(co.StatusName));
        }

        // coroutine.running() -> thread, isMain: boolean
        static NativeCallResult Running(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => ctx.Return(new LuaValue(ctx.Vm.Thread), LuaValue.FromBoolean(ctx.Vm.Thread.IsMain));

        // coroutine.isyieldable([co]) -> boolean
        static NativeCallResult IsYieldable(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length >= 1 && !args[0].IsNil)
            {
                if (args[0].AsObject is not LuaThread target)
                {
                    return ctx.Error("bad argument #1 to 'coroutine.isyieldable' (thread expected)");
                }
                return ctx.Return(LuaValue.FromBoolean(target.Vm.IsYieldable));
            }

            return ctx.Return(LuaValue.FromBoolean(ctx.Vm.IsYieldable));
        }

        // coroutine.close(co) -> true | (false, errorMessage)
        static NativeCallResult Close(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaThread co)
            {
                return ctx.Error("bad argument #1 to 'coroutine.close' (thread expected)");
            }

            if (co.Status == CoroutineStatus.Running || co.Status == CoroutineStatus.Normal)
            {
                return ctx.Error($"cannot close a {co.StatusName} coroutine");
            }

            co.Vm.CloseCoroutine();
            co.Status = CoroutineStatus.Dead;

            if (co.LastError.HasValue)
            {
                var err = co.LastError.Value;
                co.LastError = null;
                return ctx.Return(LuaValue.False, err);
            }

            return ctx.Return(LuaValue.True);
        }

        static NativeCallResult ResumeThread(
            ref LuaCallContext ctx,
            LuaThread co,
            ReadOnlySpan<LuaValue> resumeArgs,
            bool returnStatusFlag)
        {
            if (co.Status == CoroutineStatus.Dead)
            {
                const string deadMsg = "cannot resume dead coroutine";
                return returnStatusFlag
                    ? ctx.Return(LuaValue.False, new LuaValue(deadMsg))
                    : ctx.Error(deadMsg);
            }

            if (co.Status != CoroutineStatus.Suspended)
            {
                const string activeMsg = "cannot resume non-suspended coroutine";
                return returnStatusFlag
                    ? ctx.Return(LuaValue.False, new LuaValue(activeMsg))
                    : ctx.Error(activeMsg);
            }

            const int maxResumeDepth = 200;
            if (ctx.Vm.SharedResumeDepth >= maxResumeDepth)
            {
                const string overflowMsg = "C stack overflow";
                return returnStatusFlag
                    ? ctx.Return(LuaValue.False, new LuaValue(overflowMsg))
                    : ctx.Error(overflowMsg);
            }

            var callerThread = ctx.Vm.Thread;
            var prevCallerStatus = callerThread.Status;
            callerThread.Status = CoroutineStatus.Normal;
            co.Status = CoroutineStatus.Running;
            ctx.Vm.SharedResumeDepth++;

            VmResult res;
            try
            {
                if (!co.HasStarted)
                {
                    co.HasStarted = true;
                    res = co.Vm.StartCoroutine(resumeArgs);
                }
                else
                {
                    res = co.Vm.ResumeCoroutine(resumeArgs);
                }
            }
            finally
            {
                ctx.Vm.SharedResumeDepth--;
                callerThread.Status = prevCallerStatus;
            }

            if (res.Status == VmStatus.Suspended)
            {
                co.Status = CoroutineStatus.Suspended;
                if (returnStatusFlag) { ctx.PushResult(LuaValue.True); }
                var yielded = co.Vm.GetYieldValues();
                for (var i = 0; i < yielded.Length; i++) { ctx.PushResult(yielded[i]); }
                return ctx.Return();
            }

            if (res.Status == VmStatus.Completed)
            {
                co.Status = CoroutineStatus.Dead;
                if (returnStatusFlag) { ctx.PushResult(LuaValue.True); }
                var returned = co.Vm.GetResults();
                for (var i = 0; i < returned.Length; i++) { ctx.PushResult(returned[i]); }
                return ctx.Return();
            }

            // Faulted
            co.Vm.CloseCoroutine();
            co.Status = CoroutineStatus.Dead;

            // 命令予算超過はサンドボックス保護のためコルーチン境界でも捕捉させない
            if (ctx.Vm.RemainingBudget <= 0)
            {
                return ctx.Error(res.ErrorMessage ?? "Instruction budget exceeded.");
            }

            var errObj = res.ErrorObject;
            co.LastError = errObj;
            return returnStatusFlag
                ? ctx.Return(LuaValue.False, errObj)
                : ctx.Error(errObj);
        }
    }
}
