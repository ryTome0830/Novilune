using System;

namespace Novilune
{
    /// <summary>
    /// Lua コルーチン（<see cref="LuaThread"/>）の生成・起動・再開・終了担当（NoviluneVM.Coroutines.cs）。
    /// </summary>
    public sealed partial class NoviluneVM
    {
        /// <summary>
        /// 共有環境と命令予算を引き継ぐ新しい <see cref="LuaThread"/> を生成する。
        /// </summary>
        internal LuaThread CreateCoroutine(LuaValue entryFunction)
        {
            var childVm = new NoviluneVM(_shared, InstructionBudget, MaxCallDepth, MaxRegisterCount, MaxStringBytes, MaxTableEntries, entryFunction);
            return childVm.Thread;
        }

        /// <summary>
        /// 初回 <c>coroutine.resume</c> 時にエントリ関数へ引数を渡して実行を開始する（共有命令予算を消費）。
        /// </summary>
        internal VmResult StartCoroutine(ReadOnlySpan<LuaValue> args)
        {
            var fnObj = Thread.EntryFunction.AsObject;

            if (fnObj is LuaNativeFunction nativeFn)
            {
                Status = VmStatus.Running;
                var ctx = new LuaCallContext(this);
                var nativeRes = nativeFn(ref ctx, args);

                if (nativeRes.Kind == NativeCallResultKind.Error)
                {
                    return Fault(nativeRes.ErrorObject, -1);
                }

                if (nativeRes.Kind == NativeCallResultKind.Yield)
                {
                    _yieldCount = nativeRes.Count;
                    _pendingResumeBase = 0;
                    _pendingResumeExpected = -1;
                    _pendingResumeCompletesRoot = true;
                    Status = VmStatus.Suspended;
                    return VmResult.Suspended(nativeRes.Count);
                }

                var nativeOut = new ReadOnlySpan<LuaValue>(_nativeResults, 0, nativeRes.Count);
                EnsureRegisterCapacity(nativeOut.Length);
                for (var i = 0; i < nativeOut.Length; i++) { _registers[i] = nativeOut[i]; }
                _resultCount = nativeOut.Length;
                _top = nativeOut.Length;
                Status = VmStatus.Completed;
                return VmResult.Completed(nativeOut.Length);
            }

            if (fnObj is LuaClosure closure)
            {
                Load(closure, args);
            }
            else if (fnObj is LuaPrototype proto)
            {
                Load(proto, args);
            }
            else
            {
                return Fault("Attempt to call a non-function value.", -1);
            }

            Status = VmStatus.Running;
            return RunUntilFrame(stopFrameCount: 0);
        }

        /// <summary>
        /// 2 回目以降の <c>coroutine.resume</c> 時に中断中のコルーチンを再開する（共有命令予算はリセットしない）。
        /// </summary>
        internal VmResult ResumeCoroutine(ReadOnlySpan<LuaValue> resumeArgs)
        {
            if (Status != VmStatus.Suspended)
            {
                return Fault("Cannot resume non-suspended coroutine.", -1);
            }

            _yieldCount = 0;

            if (_pendingResumeCompletesRoot)
            {
                _pendingResumeCompletesRoot = false;
                EnsureRegisterCapacity(resumeArgs.Length);
                for (var i = 0; i < resumeArgs.Length; i++)
                {
                    _registers[i] = resumeArgs[i];
                }

                _resultCount = resumeArgs.Length;
                _top = resumeArgs.Length;
                Status = VmStatus.Completed;
                return VmResult.Completed(resumeArgs.Length);
            }

            WriteValuesToRegisters(_pendingResumeBase, _pendingResumeExpected, resumeArgs);
            Status = VmStatus.Running;
            return RunUntilFrame(stopFrameCount: 0);
        }

        /// <summary>
        /// コルーチン終了・エラー・<c>coroutine.close</c> 時に Open Upvalue をすべて退避してフレームを解放する。
        /// </summary>
        internal void CloseCoroutine()
        {
            if (_openUpvalues.Count > 0)
            {
                CloseUpvaluesFrom(0, _registers);
            }

            _frameCount = 0;
            _top = 0;
            _yieldCount = 0;
            _resultCount = 0;
            _pendingResumeCompletesRoot = false;
            Status = VmStatus.Completed;
        }
    }
}
