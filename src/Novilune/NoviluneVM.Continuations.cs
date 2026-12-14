using System;
using System.Runtime.CompilerServices;

namespace Novilune
{
    /// <summary>
    /// フラットフレーム継続エンジン（pcall / xpcall・メタメソッド越しの Yield / Resume・エラー巻き戻し担当）。
    /// C# コールスタックを再帰させず _frames[] 上で完結させることで、
    /// Lua 5.3 準拠の pcall / xpcall / メタメソッド内からの coroutine.yield をゼロ再帰で実現する。
    /// </summary>
    public sealed partial class NoviluneVM
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int GetSafeCallBase()
        {
            var top = _top;
            if (_frameCount > 0)
            {
                ref var topFrame = ref _frames[_frameCount - 1];
                if (topFrame.Prototype is not null)
                {
                    var frameEnd = topFrame.BaseIndex + topFrame.Prototype.MaxStackSize;
                    if (frameEnd > top) { top = frameEnd; }
                }
                if (topFrame.Continuation == ContinuationKind.ConcatStep && topFrame.ContSlot + 1 > top)
                {
                    top = topFrame.ContSlot + 1;
                }
            }
            return top;
        }

        // 戻り値配列 (srcBase .. srcBase + count - 1) を dstBase へ書き戻す（重複領域に安全なコピー順を使用）
        void DeliverResultsToCaller(int dstBase, int expectedResults, int srcBase, int count)
        {
            if (expectedResults < 0)
            {
                EnsureRegisterCapacity(dstBase + count);
                if (dstBase < srcBase)
                {
                    for (var i = 0; i < count; i++) { _registers[dstBase + i] = _registers[srcBase + i]; }
                }
                else if (dstBase > srcBase)
                {
                    for (var i = count - 1; i >= 0; i--) { _registers[dstBase + i] = _registers[srcBase + i]; }
                }
                _top = dstBase + count;
                return;
            }

            EnsureRegisterCapacity(dstBase + expectedResults);
            var copyCount = Math.Min(count, expectedResults);
            if (dstBase < srcBase)
            {
                for (var i = 0; i < copyCount; i++) { _registers[dstBase + i] = _registers[srcBase + i]; }
            }
            else if (dstBase > srcBase)
            {
                for (var i = copyCount - 1; i >= 0; i--) { _registers[dstBase + i] = _registers[srcBase + i]; }
            }

            for (var i = copyCount; i < expectedResults; i++)
            {
                _registers[dstBase + i] = LuaValue.Nil;
            }
        }

        // pcall / xpcall 完了時の (true, srcBase..srcBase+count-1) を dstBase へ書き戻す
        void DeliverProtectedSuccess(int dstBase, int expectedResults, int srcBase, int count)
        {
            var total = count + 1;
            if (expectedResults < 0)
            {
                EnsureRegisterCapacity(dstBase + total);
                if (dstBase + 1 < srcBase)
                {
                    for (var i = 0; i < count; i++) { _registers[dstBase + 1 + i] = _registers[srcBase + i]; }
                }
                else if (dstBase + 1 > srcBase)
                {
                    for (var i = count - 1; i >= 0; i--) { _registers[dstBase + 1 + i] = _registers[srcBase + i]; }
                }
                _registers[dstBase] = LuaValue.True;
                _top = dstBase + total;
                return;
            }

            if (expectedResults == 0) { return; }

            EnsureRegisterCapacity(dstBase + expectedResults);
            var copyCount = Math.Min(count, expectedResults - 1);
            if (dstBase + 1 < srcBase)
            {
                for (var i = 0; i < copyCount; i++) { _registers[dstBase + 1 + i] = _registers[srcBase + i]; }
            }
            else if (dstBase + 1 > srcBase)
            {
                for (var i = copyCount - 1; i >= 0; i--) { _registers[dstBase + 1 + i] = _registers[srcBase + i]; }
            }
            _registers[dstBase] = LuaValue.True;
            for (var i = 1 + copyCount; i < expectedResults; i++)
            {
                _registers[dstBase + i] = LuaValue.Nil;
            }
        }

        // pcall / xpcall 失敗時の (false, errVal) を dstBase へ書き戻す
        void DeliverProtectedFailure(int dstBase, int expectedResults, LuaValue errVal)
        {
            if (expectedResults < 0)
            {
                EnsureRegisterCapacity(dstBase + 2);
                _registers[dstBase] = LuaValue.False;
                _registers[dstBase + 1] = errVal;
                _top = dstBase + 2;
                return;
            }

            if (expectedResults == 0) { return; }

            EnsureRegisterCapacity(dstBase + expectedResults);
            _registers[dstBase] = LuaValue.False;
            if (expectedResults >= 2)
            {
                _registers[dstBase + 1] = errVal;
                for (var i = 2; i < expectedResults; i++) { _registers[dstBase + i] = LuaValue.Nil; }
            }
        }

        /// <summary>
        /// _registers[callBase] に配置された呼び出し対象（Lua関数・ネイティブ関数・pcall/xpcall・__call テーブル）を
        /// フラットフレーム方式で起動する。
        /// 戻り値 true かつ pushedLuaFrame == true なら新規 Lua フレームが積まれている。
        /// 戻り値 true かつ pushedLuaFrame == false ならネイティブ呼び出しが即完了し結果が returnBase へ書き込まれている。
        /// 戻り値 false なら terminalResult（Fault または Suspended）が確定している。
        /// </summary>
        bool TryDispatchCallFlat(
            int callBase,
            int argCount,
            int returnBase,
            int expectedResults,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            while (true)
            {
                var fnObj = _registers[callBase].AsObject;
                if (fnObj is not LuaNativeFunction && fnObj is not LuaClosure && fnObj is not LuaPrototype)
                {
                    if (!TryResolveCallMetamethod(callBase, ref argCount, out var callErr))
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault(callErr!, currentPc);
                        return false;
                    }
                    fnObj = _registers[callBase].AsObject;
                }

                // pcall / xpcall はセンチネルフレームを積んで内側の関数へフラットに委譲（Yield 対応）
                if (ReferenceEquals(fnObj, NoviluneStdLib.PCallDelegate)
                    || ReferenceEquals(fnObj, NoviluneStdLib.XPCallDelegate))
                {
                    var isXpcall = ReferenceEquals(fnObj, NoviluneStdLib.XPCallDelegate);
                    if (!isXpcall && argCount < 1)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault("bad argument #1 to 'pcall' (value expected)", currentPc);
                        return false;
                    }
                    if (isXpcall && (argCount < 2 || _registers[callBase + 2].Type != LuaType.Function))
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault("bad argument #2 to 'xpcall' (function expected)", currentPc);
                        return false;
                    }
                    if (_frameCount >= MaxCallDepth)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault("Call stack overflow.", currentPc);
                        return false;
                    }

                    var targetFn = _registers[callBase + 1];
                    var msgh = isXpcall ? _registers[callBase + 2] : LuaValue.Nil;
                    var argOffset = isXpcall ? 3 : 2;
                    var innerArgCount = argCount - (isXpcall ? 2 : 1);

                    var innerCallBase = Math.Max(GetSafeCallBase(), callBase + argCount + 1);
                    if (innerCallBase + innerArgCount + 2 > MaxRegisterCount)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault("Register stack overflow.", currentPc);
                        return false;
                    }

                    EnsureRegisterCapacity(innerCallBase + innerArgCount + 2);
                    EnsureFrameCapacity(_frameCount + 1);

                    _registers[innerCallBase] = targetFn;
                    for (var i = 0; i < innerArgCount; i++)
                    {
                        _registers[innerCallBase + 1 + i] = _registers[callBase + argOffset + i];
                    }

                    _frames[_frameCount++] = new CallFrame
                    {
                        Prototype = null!,
                        Closure = null,
                        BaseIndex = innerCallBase,
                        Pc = 0,
                        ReturnBase = returnBase,
                        ExpectedResults = expectedResults,
                        Continuation = ContinuationKind.ProtectedCall,
                        ContFlag = isXpcall,
                        ContSlot = innerCallBase,
                        ContHandler = msgh,
                    };
                    _top = innerCallBase + innerArgCount + 1;

                    callBase = innerCallBase;
                    argCount = innerArgCount;
                    returnBase = innerCallBase;
                    expectedResults = -1;
                    continue;
                }

                // 通常の C# ネイティブ関数
                if (fnObj is LuaNativeFunction nativeFn)
                {
                    var ctx = new LuaCallContext(this);
                    var callArgs = new ReadOnlySpan<LuaValue>(_registers, callBase + 1, argCount);
                    var nativeRes = nativeFn(ref ctx, callArgs);

                    if (nativeRes.Kind == NativeCallResultKind.Error)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault(nativeRes.ErrorObject, currentPc);
                        return false;
                    }

                    if (nativeRes.Kind == NativeCallResultKind.Yield)
                    {
                        if (stopFrameCount > 0)
                        {
                            pushedLuaFrame = false;
                            terminalResult = Fault("Attempt to yield across a metamethod/C-call boundary.", currentPc);
                            return false;
                        }

                        _yieldCount = nativeRes.Count;
                        _pendingResumeBase = returnBase;
                        _pendingResumeExpected = expectedResults;
                        _pendingResumeCompletesRoot = (_frameCount == 0);
                        Status = VmStatus.Suspended;
                        pushedLuaFrame = false;
                        terminalResult = VmResult.Suspended(nativeRes.Count);
                        return false;
                    }

                    var nativeOut = new ReadOnlySpan<LuaValue>(_nativeResults, 0, nativeRes.Count);
                    WriteValuesToRegisters(returnBase, expectedResults, nativeOut);
                    Array.Clear(_nativeResults, 0, nativeRes.Count);
                    return TryCompleteSentinelFrames(stopFrameCount, nativeRes.Count, out pushedLuaFrame, out terminalResult);
                }

                // Lua クロージャ / プロトタイプ: フレームを積んでフラット実行へ移行
                LuaClosure? calleeClosure = null;
                LuaPrototype callee;
                if (fnObj is LuaClosure c)
                {
                    calleeClosure = c;
                    callee = c.Prototype;
                }
                else if (fnObj is LuaPrototype p)
                {
                    callee = p;
                }
                else
                {
                    pushedLuaFrame = false;
                    terminalResult = Fault("Attempt to call a non-function value.", currentPc);
                    return false;
                }

                if (_frameCount >= MaxCallDepth)
                {
                    pushedLuaFrame = false;
                    terminalResult = Fault("Call stack overflow.", currentPc);
                    return false;
                }

                var newBase = callBase + 1;
                var varargBase = 0;
                var varargCount = 0;
                var fixedCount = argCount;

                if (callee.IsVararg && argCount > callee.NumParams)
                {
                    varargBase = callBase + 1 + callee.NumParams;
                    varargCount = argCount - callee.NumParams;
                    newBase = callBase + 1 + argCount;
                    fixedCount = callee.NumParams;
                }

                var frameSize = Math.Max((int)callee.MaxStackSize, fixedCount);
                if (newBase + frameSize > MaxRegisterCount)
                {
                    pushedLuaFrame = false;
                    terminalResult = Fault("Register stack overflow.", currentPc);
                    return false;
                }

                EnsureRegisterCapacity(newBase + frameSize);
                EnsureFrameCapacity(_frameCount + 1);

                if (varargCount > 0)
                {
                    for (var i = 0; i < fixedCount; i++)
                    {
                        _registers[newBase + i] = _registers[callBase + 1 + i];
                    }
                }

                for (var i = fixedCount; i < frameSize; i++)
                {
                    _registers[newBase + i] = LuaValue.Nil;
                }

                _frames[_frameCount++] = new CallFrame
                {
                    Prototype = callee,
                    Closure = calleeClosure,
                    BaseIndex = newBase,
                    Pc = 0,
                    ReturnBase = returnBase,
                    ExpectedResults = expectedResults,
                    VarargBase = varargBase,
                    VarargCount = varargCount,
                };
                _top = newBase + frameSize;
                pushedLuaFrame = true;
                terminalResult = null;
                return true;
            }
        }

        /// <summary>
        /// 直前フレームの戻り後（またはネイティブ関数完了後）に、トップフレームの継続処理
        /// （ProtectedCall / XpcallHandler / CompareBool / ConcatStep）を連鎖的に解決する。
        /// </summary>
        bool TryCompleteSentinelFrames(
            int stopFrameCount,
            int lastResultCount,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            while (_frameCount > stopFrameCount)
            {
                ref var topFrame = ref _frames[_frameCount - 1];
                switch (topFrame.Continuation)
                {
                    case ContinuationKind.None:
                        pushedLuaFrame = false;
                        terminalResult = null;
                        return true;

                    case ContinuationKind.ProtectedCall:
                        {
                            var dstBase = topFrame.ReturnBase;
                            var expected = topFrame.ExpectedResults;
                            var srcBase = topFrame.ContSlot;
                            var closeFrom = topFrame.BaseIndex;
                            _frameCount--;

                            if (_openUpvalues.Count > 0)
                            {
                                CloseUpvaluesFrom(closeFrom, _registers);
                            }

                            var totalOut = lastResultCount + 1;
                            if (_frameCount == stopFrameCount)
                            {
                                if (stopFrameCount == 0)
                                {
                                    DeliverProtectedSuccess(0, -1, srcBase, lastResultCount);
                                    _resultCount = totalOut;
                                    _top = totalOut;
                                    Status = VmStatus.Completed;
                                    pushedLuaFrame = false;
                                    terminalResult = VmResult.Completed(totalOut);
                                    return false;
                                }

                                DeliverProtectedSuccess(dstBase, expected, srcBase, lastResultCount);
                                pushedLuaFrame = false;
                                terminalResult = VmResult.Completed(totalOut);
                                return false;
                            }

                            DeliverProtectedSuccess(dstBase, expected, srcBase, lastResultCount);
                            lastResultCount = totalOut;
                            continue;
                        }

                    case ContinuationKind.XpcallHandler:
                        {
                            var dstBase = topFrame.ReturnBase;
                            var expected = topFrame.ExpectedResults;
                            var handledVal = lastResultCount > 0 ? _registers[topFrame.ContSlot] : LuaValue.Nil;
                            var closeFrom = topFrame.BaseIndex;
                            var unwindTarget = topFrame.ContReg;
                            _frameCount = unwindTarget;

                            if (_openUpvalues.Count > 0)
                            {
                                CloseUpvaluesFrom(closeFrom, _registers);
                            }

                            if (_frameCount == stopFrameCount)
                            {
                                if (stopFrameCount == 0)
                                {
                                    DeliverProtectedFailure(0, -1, handledVal);
                                    _resultCount = 2;
                                    _top = 2;
                                    Status = VmStatus.Completed;
                                    pushedLuaFrame = false;
                                    terminalResult = VmResult.Completed(2);
                                    return false;
                                }

                                DeliverProtectedFailure(dstBase, expected, handledVal);
                                pushedLuaFrame = false;
                                terminalResult = VmResult.Completed(2);
                                return false;
                            }

                            DeliverProtectedFailure(dstBase, expected, handledVal);
                            lastResultCount = 2;
                            continue;
                        }

                    case ContinuationKind.CompareBool:
                        {
                            var reg = topFrame.ContReg;
                            var invert = topFrame.ContFlag;
                            topFrame.Continuation = ContinuationKind.None;
                            _registers[reg] = LuaValue.FromBoolean(_registers[reg].IsTruthy ^ invert);
                            pushedLuaFrame = false;
                            terminalResult = null;
                            return true;
                        }

                    case ContinuationKind.ConcatStep:
                        {
                            var destReg = topFrame.ContReg;
                            var accSlot = topFrame.ContSlot;
                            var start = topFrame.ContStart;
                            var nextIdx = topFrame.ContIndex;
                            var pc = topFrame.Pc > 0 ? topFrame.Pc - 1 : 0;
                            topFrame.Continuation = ContinuationKind.None;
                            return TryRunConcatStep(destReg, accSlot, start, nextIdx, stopFrameCount, pc, out pushedLuaFrame, out terminalResult);
                        }
                }
            }

            // stopFrameCount に到達（末尾呼び出し pcall/xpcall の直後など）
            pushedLuaFrame = false;
            terminalResult = null;
            return true;
        }

        /// <summary>
        /// Fault 発生時に最も内側の ProtectedCall / XpcallHandler フレームまでスタックを巻き戻す。
        /// 捕捉先が見つからなければ false を返す。
        /// </summary>
        bool TryUnwindProtectedCall(LuaValue errorObject, int stopFrameCount, out VmResult? immediateResult)
        {
            while (true)
            {
                // stopFrameCount より上に ProtectedCall / XpcallHandler があるか探索
                var foundIdx = -1;
                for (var i = _frameCount - 1; i >= stopFrameCount; i--)
                {
                    var cont = _frames[i].Continuation;
                    if (cont == ContinuationKind.ProtectedCall || cont == ContinuationKind.XpcallHandler)
                    {
                        foundIdx = i;
                        break;
                    }
                }

                if (foundIdx < 0)
                {
                    immediateResult = null;
                    return false;
                }

                Status = VmStatus.Running;
                ref var protFrame = ref _frames[foundIdx];

                // xpcall のメッセージハンドラ自体がエラーを出した場合
                if (protFrame.Continuation == ContinuationKind.XpcallHandler)
                {
                    var dstBase = protFrame.ReturnBase;
                    var expected = protFrame.ExpectedResults;
                    var closeFrom = protFrame.BaseIndex;
                    var unwindTarget = protFrame.ContReg;
                    if (_openUpvalues.Count > 0)
                    {
                        CloseUpvaluesFrom(closeFrom, _registers);
                    }
                    _frameCount = unwindTarget;

                    var handlerErr = new LuaValue("error in error handling");
                    if (_frameCount == stopFrameCount)
                    {
                        if (stopFrameCount == 0)
                        {
                            DeliverProtectedFailure(0, -1, handlerErr);
                            _resultCount = 2;
                            _top = 2;
                            Status = VmStatus.Completed;
                            immediateResult = VmResult.Completed(2);
                            return true;
                        }

                        DeliverProtectedFailure(dstBase, expected, handlerErr);
                        immediateResult = VmResult.Completed(2);
                        return true;
                    }

                    DeliverProtectedFailure(dstBase, expected, handlerErr);
                    if (!TryCompleteSentinelFrames(stopFrameCount, 2, out _, out immediateResult))
                    {
                        return true;
                    }
                    immediateResult = null;
                    return true;
                }

                // pcall（ハンドラ無し）: 巻き戻して Open Upvalue をクローズ
                if (!protFrame.ContFlag)
                {
                    var unwindBase = protFrame.BaseIndex;
                    if (_openUpvalues.Count > 0)
                    {
                        CloseUpvaluesFrom(unwindBase, _registers);
                    }

                    var dstBase = protFrame.ReturnBase;
                    var expected = protFrame.ExpectedResults;
                    _frameCount = foundIdx;

                    if (_frameCount == stopFrameCount)
                    {
                        if (stopFrameCount == 0)
                        {
                            DeliverProtectedFailure(0, -1, errorObject);
                            _resultCount = 2;
                            _top = 2;
                            Status = VmStatus.Completed;
                            immediateResult = VmResult.Completed(2);
                            return true;
                        }

                        DeliverProtectedFailure(dstBase, expected, errorObject);
                        immediateResult = VmResult.Completed(2);
                        return true;
                    }

                    DeliverProtectedFailure(dstBase, expected, errorObject);
                    if (!TryCompleteSentinelFrames(stopFrameCount, 2, out _, out immediateResult))
                    {
                        return true;
                    }
                    immediateResult = null;
                    return true;
                }

                // xpcall: Lua 5.3 準拠 — エラー発生時のコールスタックを保持したまま最上位で msgh(errorObject) を起動し、
                // 完了後に foundIdx まで一括巻き戻しする（debug.traceback がエラー発生元フレームをそのまま見えるようにする）
                var msgh = protFrame.ContHandler;
                var protBase = protFrame.BaseIndex;
                var protRetBase = protFrame.ReturnBase;
                var protExpected = protFrame.ExpectedResults;
                var msghCallBase = GetSafeCallBase();

                EnsureFrameCapacity(_frameCount + 1);
                EnsureRegisterCapacity(msghCallBase + 3);
                _frames[_frameCount] = new CallFrame
                {
                    Prototype = null!,
                    Closure = null,
                    BaseIndex = protBase,
                    Pc = 0,
                    ReturnBase = protRetBase,
                    ExpectedResults = protExpected,
                    Continuation = ContinuationKind.XpcallHandler,
                    ContSlot = msghCallBase,
                    ContReg = foundIdx,
                    ContHandler = msgh,
                };
                _frameCount++;

                _registers[msghCallBase] = msgh;
                _registers[msghCallBase + 1] = errorObject;
                _top = msghCallBase + 2;

                if (!TryDispatchCallFlat(
                        msghCallBase,
                        argCount: 1,
                        returnBase: msghCallBase,
                        expectedResults: 1,
                        stopFrameCount: stopFrameCount,
                        currentPc: -1,
                        out _,
                        out var termRes))
                {
                    if (termRes!.Value.Status == VmStatus.Faulted)
                    {
                        if (_shared.RemainingBudget <= 0)
                        {
                            immediateResult = termRes;
                            return true;
                        }
                        // msgh の即座エラー: XpcallHandler がエラー捕捉して "error in error handling" を返す
                        errorObject = termRes.Value.ErrorObject;
                        continue;
                    }

                    // msgh 内で Yield した場合
                    immediateResult = termRes;
                    return true;
                }

                immediateResult = null;
                return true;
            }
        }

        // ============================================================
        // フラットフレーム方式のメタメソッド起動ヘルパ群（Yield 対応）
        // ============================================================

        bool TryInvokeMetamethodFlat(
            LuaValue mm,
            LuaValue arg0,
            LuaValue arg1,
            LuaValue arg2,
            int argCount,
            int returnBase,
            int expectedResults,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var callBase = GetSafeCallBase();
            if (callBase + argCount + 2 > MaxRegisterCount)
            {
                pushedLuaFrame = false;
                terminalResult = Fault("Register stack overflow.", currentPc);
                return false;
            }

            EnsureRegisterCapacity(callBase + argCount + 2);
            _registers[callBase] = mm;
            if (argCount >= 1) { _registers[callBase + 1] = arg0; }
            if (argCount >= 2) { _registers[callBase + 2] = arg1; }
            if (argCount >= 3) { _registers[callBase + 3] = arg2; }
            _top = callBase + argCount + 1;

            return TryDispatchCallFlat(
                callBase,
                argCount,
                returnBase,
                expectedResults,
                stopFrameCount,
                currentPc,
                out pushedLuaFrame,
                out terminalResult);
        }

        // 二項演算メタメソッド（__add..__pow, __band..__shr）
        bool TryStartBinaryMetamethodFlat(
            LuaValue lhs,
            LuaValue rhs,
            LuaValue eventKey,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool handled,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var mm = GetMetamethod(lhs, eventKey);
            if (mm.IsNil) { mm = GetMetamethod(rhs, eventKey); }
            if (mm.IsNil)
            {
                handled = false;
                pushedLuaFrame = false;
                terminalResult = null;
                return true;
            }

            handled = true;
            return TryInvokeMetamethodFlat(mm, lhs, rhs, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
        }

        // 単項演算メタメソッド（__unm, __bnot, __len）
        bool TryStartUnaryMetamethodFlat(
            LuaValue operand,
            LuaValue eventKey,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool handled,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var mm = GetMetamethod(operand, eventKey);
            if (mm.IsNil)
            {
                handled = false;
                pushedLuaFrame = false;
                terminalResult = null;
                return true;
            }

            handled = true;
            return TryInvokeMetamethodFlat(mm, operand, operand, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
        }

        // __eq メタメソッド（Equal / NotEqual）
        bool TryStartEqualMetamethodFlat(
            LuaValue lhs,
            LuaValue rhs,
            bool invert,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var mm = GetMetamethod(lhs, MetaKeys.Eq);
            if (mm.IsNil) { mm = GetMetamethod(rhs, MetaKeys.Eq); }
            if (mm.IsNil)
            {
                _registers[destAbs] = LuaValue.FromBoolean(invert);
                pushedLuaFrame = false;
                terminalResult = null;
                return true;
            }

            ref var curFrame = ref _frames[_frameCount - 1];
            curFrame.Continuation = ContinuationKind.CompareBool;
            curFrame.ContReg = destAbs;
            curFrame.ContFlag = invert;

            if (!TryInvokeMetamethodFlat(mm, lhs, rhs, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult))
            {
                return false;
            }

            // ネイティブメタメソッドで即完了した場合はここで CompareBool を確定済みだが念のため確認
            return true;
        }

        // __lt メタメソッド
        bool TryStartLessThanMetamethodFlat(
            LuaValue lhs,
            LuaValue rhs,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var mm = GetMetamethod(lhs, MetaKeys.Lt);
            if (mm.IsNil) { mm = GetMetamethod(rhs, MetaKeys.Lt); }
            if (mm.IsNil)
            {
                pushedLuaFrame = false;
                terminalResult = Fault("Attempt to compare incompatible values.", currentPc);
                return false;
            }

            ref var curFrame = ref _frames[_frameCount - 1];
            curFrame.Continuation = ContinuationKind.CompareBool;
            curFrame.ContReg = destAbs;
            curFrame.ContFlag = false;

            return TryInvokeMetamethodFlat(mm, lhs, rhs, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
        }

        // __le メタメソッド（Lua 5.3 準拠: 未定義時は not (rhs < lhs) へフォールバック）
        bool TryStartLessOrEqualMetamethodFlat(
            LuaValue lhs,
            LuaValue rhs,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var mm = GetMetamethod(lhs, MetaKeys.Le);
            if (mm.IsNil) { mm = GetMetamethod(rhs, MetaKeys.Le); }
            if (!mm.IsNil)
            {
                ref var curFrame = ref _frames[_frameCount - 1];
                curFrame.Continuation = ContinuationKind.CompareBool;
                curFrame.ContReg = destAbs;
                curFrame.ContFlag = false;
                return TryInvokeMetamethodFlat(mm, lhs, rhs, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
            }

            var lt = GetMetamethod(lhs, MetaKeys.Lt);
            if (lt.IsNil) { lt = GetMetamethod(rhs, MetaKeys.Lt); }
            if (!lt.IsNil)
            {
                ref var curFrame = ref _frames[_frameCount - 1];
                curFrame.Continuation = ContinuationKind.CompareBool;
                curFrame.ContReg = destAbs;
                curFrame.ContFlag = true; // not (rhs < lhs)
                return TryInvokeMetamethodFlat(lt, rhs, lhs, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
            }

            pushedLuaFrame = false;
            terminalResult = Fault("Attempt to compare incompatible values.", currentPc);
            return false;
        }

        // __index メタメソッド（テーブル連鎖＋関数呼び出し Yield 対応）
        bool TryStartIndexMetamethodFlat(
            LuaValue target,
            LuaValue key,
            int destAbs,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var cur = target;
            for (var depth = 0; depth < MaxMetaChainDepth; depth++)
            {
                LuaValue mm;
                if (cur.AsObject is LuaTable table)
                {
                    var raw = table.RawGet(key);
                    if (!raw.IsNil)
                    {
                        _registers[destAbs] = raw;
                        pushedLuaFrame = false;
                        terminalResult = null;
                        return true;
                    }

                    mm = table.Metatable is null ? LuaValue.Nil : table.Metatable.RawGet(MetaKeys.Index);
                    if (mm.IsNil)
                    {
                        _registers[destAbs] = LuaValue.Nil;
                        pushedLuaFrame = false;
                        terminalResult = null;
                        return true;
                    }
                }
                else
                {
                    mm = GetMetamethod(cur, MetaKeys.Index);
                    if (mm.IsNil)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault(FormatIndexError(cur, currentPc), currentPc);
                        return false;
                    }
                }

                if (mm.Type == LuaType.Function)
                {
                    return TryInvokeMetamethodFlat(mm, cur, key, LuaValue.Nil, 2, destAbs, 1, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
                }

                cur = mm;
            }

            pushedLuaFrame = false;
            terminalResult = Fault("'__index' chain too long; possible loop", currentPc);
            return false;
        }

        // __newindex メタメソッド（テーブル連鎖＋関数呼び出し Yield 対応）
        bool TryStartNewIndexMetamethodFlat(
            in LuaValue target,
            in LuaValue key,
            in LuaValue value,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            var cur = target;
            for (var depth = 0; depth < MaxMetaChainDepth; depth++)
            {
                LuaValue mm;
                if (cur.AsObject is LuaTable table)
                {
                    if (!table.RawGet(key).IsNil)
                    {
                        if (!table.TryRawSet(key, value))
                        {
                            pushedLuaFrame = false;
                            terminalResult = Fault("Table index is nil or NaN.", currentPc);
                            return false;
                        }
                        pushedLuaFrame = false;
                        terminalResult = null;
                        return true;
                    }

                    mm = table.Metatable is null ? LuaValue.Nil : table.Metatable.RawGet(MetaKeys.NewIndex);
                    if (mm.IsNil)
                    {
                        if (!table.TryRawSet(key, value))
                        {
                            pushedLuaFrame = false;
                            terminalResult = Fault("Table index is nil or NaN.", currentPc);
                            return false;
                        }
                        pushedLuaFrame = false;
                        terminalResult = null;
                        return true;
                    }
                }
                else
                {
                    mm = GetMetamethod(cur, MetaKeys.NewIndex);
                    if (mm.IsNil)
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault(FormatIndexError(cur, currentPc), currentPc);
                        return false;
                    }
                }

                if (mm.Type == LuaType.Function)
                {
                    return TryInvokeMetamethodFlat(mm, cur, key, value, 3, GetSafeCallBase(), 0, stopFrameCount, currentPc, out pushedLuaFrame, out terminalResult);
                }

                cur = mm;
            }

            pushedLuaFrame = false;
            terminalResult = Fault("'__newindex' chain too long; possible loop", currentPc);
            return false;
        }

        // __concat の右結合連結ループ（各ステップで Lua __concat をフラット実行・Yield 対応）
        bool TryRunConcatStep(
            int destAbs,
            int accSlot,
            int startAbs,
            int curIdx,
            int stopFrameCount,
            int currentPc,
            out bool pushedLuaFrame,
            out VmResult? terminalResult)
        {
            while (curIdx >= startAbs)
            {
                var lhs = _registers[curIdx];
                var rhs = _registers[accSlot];

                if (TryToConcatString(lhs, out var ls) && TryToConcatString(rhs, out var rs))
                {
                    if (ExceedsStringLimit(ls, rs))
                    {
                        pushedLuaFrame = false;
                        terminalResult = Fault("resulting string too large (memory protection)", currentPc);
                        return false;
                    }
                    _registers[accSlot] = new LuaValue(LuaUtf8Bytes.Concat(ls, rs));
                    curIdx--;
                    continue;
                }

                var mm = GetMetamethod(lhs, MetaKeys.Concat);
                if (mm.IsNil) { mm = GetMetamethod(rhs, MetaKeys.Concat); }
                if (mm.IsNil)
                {
                    pushedLuaFrame = false;
                    terminalResult = Fault("Attempt to concatenate a non-string value.", currentPc);
                    return false;
                }

                ref var curFrame = ref _frames[_frameCount - 1];
                curFrame.Continuation = ContinuationKind.ConcatStep;
                curFrame.ContReg = destAbs;
                curFrame.ContSlot = accSlot;
                curFrame.ContStart = startAbs;
                curFrame.ContIndex = curIdx - 1;

                var callBase = Math.Max(GetSafeCallBase(), accSlot + 1);
                if (callBase + 4 > MaxRegisterCount)
                {
                    pushedLuaFrame = false;
                    terminalResult = Fault("Register stack overflow.", currentPc);
                    return false;
                }

                EnsureRegisterCapacity(callBase + 4);
                _registers[callBase] = mm;
                _registers[callBase + 1] = lhs;
                _registers[callBase + 2] = rhs;
                _top = callBase + 3;

                return TryDispatchCallFlat(
                    callBase,
                    argCount: 2,
                    returnBase: accSlot,
                    expectedResults: 1,
                    stopFrameCount: stopFrameCount,
                    currentPc: currentPc,
                    out pushedLuaFrame,
                    out terminalResult);
            }

            _registers[destAbs] = _registers[accSlot];
            pushedLuaFrame = false;
            terminalResult = null;
            return true;
        }
    }
}
