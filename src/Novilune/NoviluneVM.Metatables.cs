using System;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// メタテーブル解決・メタメソッド実行・内部同期コール担当（NoviluneVM.Metatables.cs）。
    /// 通常テーブル（Metatable == null）のホットパスには一切割り込まず、フォールバック時のみ動作する。
    /// </summary>
    public sealed partial class NoviluneVM
    {
        const int MaxMetaChainDepth = 200; // 本家 Lua の MAXTAGLOOP=200 と同じ連鎖上限

        internal static class MetaKeys
        {
            public static readonly LuaValue Index = new("__index");
            public static readonly LuaValue NewIndex = new("__newindex");
            public static readonly LuaValue Call = new("__call");
            public static readonly LuaValue Len = new("__len");
            public static readonly LuaValue ToStringKey = new("__tostring");
            public static readonly LuaValue Metatable = new("__metatable");
            public static readonly LuaValue Pairs = new("__pairs");
            public static readonly LuaValue Name = new("__name");

            public static readonly LuaValue Add = new("__add");
            public static readonly LuaValue Sub = new("__sub");
            public static readonly LuaValue Mul = new("__mul");
            public static readonly LuaValue Div = new("__div");
            public static readonly LuaValue Idiv = new("__idiv");
            public static readonly LuaValue Mod = new("__mod");
            public static readonly LuaValue Pow = new("__pow");
            public static readonly LuaValue Unm = new("__unm");
            public static readonly LuaValue Concat = new("__concat");

            public static readonly LuaValue Band = new("__band");
            public static readonly LuaValue Bor = new("__bor");
            public static readonly LuaValue Bxor = new("__bxor");
            public static readonly LuaValue Bnot = new("__bnot");
            public static readonly LuaValue Shl = new("__shl");
            public static readonly LuaValue Shr = new("__shr");

            public static readonly LuaValue Eq = new("__eq");
            public static readonly LuaValue Lt = new("__lt");
            public static readonly LuaValue Le = new("__le");
        }

        /// <summary>
        /// 値に紐づく生のメタテーブルを返す（テーブル個別・各基本型共通メタテーブル対応）。
        /// </summary>
        internal LuaTable? GetMetatable(LuaValue value)
        {
            if (value.IsNil) { return _shared.NilMetatable; }
            if (value.IsNumeric) { return _shared.NumberMetatable; }
            if (value.IsBoolean) { return _shared.BooleanMetatable; }
            if (value.AsObject is LuaTable table) { return table.Metatable; }
            if (value.AsObject is string) { return _shared.StringMetatable; }
            if (value.AsObject is LuaClosure || value.AsObject is LuaNativeFunction || value.AsObject is LuaPrototype)
            {
                return _shared.FunctionMetatable;
            }
            if (value.AsObject is LuaThread) { return _shared.ThreadMetatable; }
            return null;
        }

        /// <summary>
        /// ホスト側から任意の値の生メタテーブル（__metatable 保護を無視）を取得する。
        /// </summary>
        public LuaTable? GetRawMetatable(LuaValue value) => GetMetatable(value);

        /// <summary>
        /// ホスト側から任意の値（テーブルまたは基本型）のメタテーブルを設定する。
        /// </summary>
        public void SetTypeMetatable(LuaValue value, LuaTable? metatable)
        {
            if (value.IsNil) { _shared.NilMetatable = metatable; return; }
            if (value.IsNumeric) { _shared.NumberMetatable = metatable; return; }
            if (value.IsBoolean) { _shared.BooleanMetatable = metatable; return; }
            if (value.AsObject is LuaTable table) { table.Metatable = metatable; return; }
            if (value.AsObject is string) { _shared.StringMetatable = metatable; return; }
            if (value.AsObject is LuaClosure || value.AsObject is LuaNativeFunction || value.AsObject is LuaPrototype)
            {
                _shared.FunctionMetatable = metatable;
                return;
            }
            if (value.AsObject is LuaThread) { _shared.ThreadMetatable = metatable; }
        }

        /// <summary>
        /// 値のメタテーブルから指定メタメソッドを生参照する（無ければ Nil）。
        /// </summary>
        internal LuaValue GetMetamethod(LuaValue value, LuaValue eventKey)
        {
            var mt = GetMetatable(value);
            return mt is null ? LuaValue.Nil : mt.RawGet(eventKey);
        }

        // ============================================================
        // 内部同期呼び出し（メタメソッド・tostring・pairs 等の共通基盤）
        // ============================================================

        /// <summary>
        /// ルートチャンク用プロトタイプへ _ENV（既定は Globals、または load の第 4 引数 env）を接続したクロージャを生成する。
        /// </summary>
        internal LuaClosure CreateRootClosure(LuaPrototype prototype, LuaValue? customEnv = null)
        {
            if (prototype.Upvalues.Length == 0)
            {
                return new LuaClosure(prototype, Array.Empty<LuaUpvalue>());
            }

            var upvalues = new LuaUpvalue[prototype.Upvalues.Length];
            upvalues[0] = customEnv.HasValue ? new LuaUpvalue(customEnv.Value) : _shared.EnvUpvalue;
            for (var i = 1; i < upvalues.Length; i++)
            {
                upvalues[i] = new LuaUpvalue(LuaValue.Nil);
            }
            return new LuaClosure(prototype, upvalues);
        }

        /// <summary>
        /// pcall / xpcall 用の保護呼び出し。
        /// 成功時は (true, 戻り値群...)、捕捉可能なエラー時は (false, エラー値) を outCtx へ書き込む。
        /// ただし命令予算超過（InstructionBudget）はサンドボックス保護のため捕捉不可とする。
        /// </summary>
        internal NativeCallResult TryProtectedCall(
            LuaValue fnVal,
            ReadOnlySpan<LuaValue> args,
            ref LuaCallContext outCtx,
            LuaValue? messageHandler = null)
        {
            var savedStatus = Status;
            if (TryCallFunctionInternal(fnVal, args, expectedResults: -1, out var retBase, out var count, out var error))
            {
                // 注意: _registers[retBase .. retBase + count - 1] から outCtx (_nativeResults) へコピー
                outCtx.PushResult(LuaValue.True);
                for (var i = 0; i < count; i++)
                {
                    outCtx.PushResult(_registers[retBase + i]);
                }
                return outCtx.Return();
            }

            // 命令予算超過は無限ループ保護のため pcall でも握り潰せないようにする
            if (_shared.RemainingBudget <= 0)
            {
                return outCtx.Error(error ?? "Instruction budget exceeded.");
            }

            // エラー捕捉成功: VM ステータスを実行中へ復帰
            Status = savedStatus;
            var errVal = _lastErrorObject;

            if (messageHandler.HasValue)
            {
                var msghArgs = new[] { errVal };
                if (TryCallFunctionSingle(messageHandler.Value, msghArgs, out var handledVal, out _))
                {
                    return outCtx.Return(LuaValue.False, handledVal);
                }

                // メッセージハンドラ自体がエラーを出した場合（Lua 標準メッセージ）
                if (_shared.RemainingBudget <= 0)
                {
                    return outCtx.Error("Instruction budget exceeded.");
                }
                Status = savedStatus;
                return outCtx.Return(LuaValue.False, new LuaValue("error in error handling"));
            }

            return outCtx.Return(LuaValue.False, errVal);
        }

        internal bool TryCallFunctionSingle(LuaValue fnVal, ReadOnlySpan<LuaValue> args, out LuaValue result, out string? error)
        {
            if (!TryCallFunctionInternal(fnVal, args, expectedResults: 1, out var retBase, out var count, out error))
            {
                result = LuaValue.Nil;
                return false;
            }

            result = count > 0 ? _registers[retBase] : LuaValue.Nil;
            return true;
        }

        internal bool TryCallFunctionNoResult(LuaValue fnVal, ReadOnlySpan<LuaValue> args, out string? error)
            => TryCallFunctionInternal(fnVal, args, expectedResults: 0, out _, out _, out error);

        internal bool TryCallFunctionMulti(LuaValue fnVal, ReadOnlySpan<LuaValue> args, Span<LuaValue> destination, out int written, out string? error)
        {
            if (!TryCallFunctionInternal(fnVal, args, expectedResults: destination.Length, out var retBase, out var count, out error))
            {
                written = 0;
                return false;
            }

            written = Math.Min(count, destination.Length);
            for (var i = 0; i < written; i++)
            {
                destination[i] = _registers[retBase + i];
            }
            return true;
        }

        bool TryCallFunctionInternal(
            LuaValue fnVal,
            ReadOnlySpan<LuaValue> args,
            int expectedResults,
            out int resultBase,
            out int resultCount,
            out string? error)
        {
            var savedTop = _top;
            var savedFrameCount = _frameCount;

            // 呼び出し元フレームのアクティブレジスタ領域より後ろに安全にフレームを配置する
            var callBase = savedFrameCount > 0 ? GetSafeCallBase() : 0;

            var argCount = args.Length;
            if (callBase + 1 + argCount > MaxRegisterCount)
            {
                resultBase = 0;
                resultCount = 0;
                error = "Register stack overflow.";
                return false;
            }

            EnsureRegisterCapacity(callBase + 1 + argCount);
            _registers[callBase] = fnVal;
            for (var i = 0; i < argCount; i++)
            {
                _registers[callBase + 1 + i] = args[i];
            }

            // __call 連鎖の解決
            if (!TryResolveCallMetamethod(callBase, ref argCount, out error))
            {
                _top = savedTop;
                resultBase = 0;
                resultCount = 0;
                return false;
            }

            var fnObj = _registers[callBase].AsObject;

            // C# ネイティブ関数
            if (fnObj is LuaNativeFunction nativeFn)
            {
                var ctx = new LuaCallContext(this);
                var callArgs = new ReadOnlySpan<LuaValue>(_registers, callBase + 1, argCount);
                var nativeRes = nativeFn(ref ctx, callArgs);
                if (nativeRes.Kind == NativeCallResultKind.Error)
                {
                    _top = savedTop;
                    resultBase = 0;
                    resultCount = 0;
                    _lastErrorObject = nativeRes.ErrorObject;
                    error = nativeRes.ErrorMessage ?? "Native function error.";
                    return false;
                }

                if (nativeRes.Kind == NativeCallResultKind.Yield)
                {
                    _top = savedTop;
                    resultBase = 0;
                    resultCount = 0;
                    error = "Attempt to yield across a metamethod/C-call boundary.";
                    return false;
                }

                var nativeOut = new ReadOnlySpan<LuaValue>(_nativeResults, 0, nativeRes.Count);
                WriteValuesToRegisters(callBase, expectedResults, nativeOut);
                _top = savedTop;
                resultBase = callBase;
                resultCount = expectedResults < 0 ? nativeOut.Length : Math.Min(nativeOut.Length, expectedResults);
                error = null;
                return true;
            }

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
                _top = savedTop;
                resultBase = 0;
                resultCount = 0;
                error = "Attempt to call a non-function value.";
                return false;
            }

            if (_frameCount >= MaxCallDepth)
            {
                _top = savedTop;
                resultBase = 0;
                resultCount = 0;
                error = "Call stack overflow.";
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
                _top = savedTop;
                resultBase = 0;
                resultCount = 0;
                error = "Register stack overflow.";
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

            _frames[_frameCount] = new CallFrame
            {
                Prototype = callee,
                Closure = calleeClosure,
                BaseIndex = newBase,
                Pc = 0,
                ReturnBase = callBase,
                ExpectedResults = expectedResults,
                VarargBase = varargBase,
                VarargCount = varargCount,
            };
            _frameCount++;
            _top = newBase + frameSize;

            if (savedFrameCount == 0)
            {
                Status = VmStatus.Running;
                _shared.RemainingBudget = InstructionBudget;
            }

            _nonYieldableDepth++;
            VmResult vmRes;
            try
            {
                vmRes = RunUntilFrame(savedFrameCount);
            }
            finally
            {
                _nonYieldableDepth--;
            }
            if (!vmRes.IsSuccess)
            {
                if (_openUpvalues.Count > 0)
                {
                    CloseUpvaluesFrom(callBase, _registers);
                }
                _frameCount = savedFrameCount;
                _top = savedTop;
                resultBase = 0;
                resultCount = 0;
                _lastErrorObject = vmRes.ErrorObject;
                error = vmRes.ErrorMessage ?? "Metamethod execution error.";
                return false;
            }

            _top = savedTop;
            resultBase = callBase;
            resultCount = expectedResults < 0 ? vmRes.ResultCount : Math.Min(vmRes.ResultCount, expectedResults);
            error = null;
            return true;
        }

        // ============================================================
        // __call 解決（Call / TailCall / 内部コール共通、スタック上で self を先頭挿入）
        // ============================================================

        bool TryResolveCallMetamethod(int funcAbs, ref int argCount, out string? error)
        {
            for (var depth = 0; depth < MaxMetaChainDepth; depth++)
            {
                var fnObj = _registers[funcAbs].AsObject;
                if (fnObj is LuaNativeFunction || fnObj is LuaClosure || fnObj is LuaPrototype)
                {
                    error = null;
                    return true;
                }

                var mm = GetMetamethod(_registers[funcAbs], MetaKeys.Call);
                if (mm.IsNil)
                {
                    error = "Attempt to call a non-function value.";
                    return false;
                }

                // self を引数先頭へ押し出し、呼び出し対象を __call へ差し替える
                var needed = funcAbs + argCount + 2;
                if (needed > MaxRegisterCount)
                {
                    error = "Register stack overflow (__call).";
                    return false;
                }

                EnsureRegisterCapacity(needed);
                for (var i = argCount; i >= 0; i--)
                {
                    _registers[funcAbs + i + 1] = _registers[funcAbs + i];
                }
                _registers[funcAbs] = mm;
                argCount++;
            }

            error = "'__call' chain too long; possible loop";
            return false;
        }

        // ============================================================
        // __index / __newindex
        // ============================================================

        internal bool TryIndexWithMetatable(LuaValue target, LuaValue key, out LuaValue result, out string? error)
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
                        result = raw;
                        error = null;
                        return true;
                    }

                    mm = table.Metatable is null ? LuaValue.Nil : table.Metatable.RawGet(MetaKeys.Index);
                    if (mm.IsNil)
                    {
                        result = LuaValue.Nil;
                        error = null;
                        return true;
                    }
                }
                else
                {
                    mm = GetMetamethod(cur, MetaKeys.Index);
                    if (mm.IsNil)
                    {
                        result = LuaValue.Nil;
                        error = "Attempt to index a non-table value.";
                        _lastErrorObject = new LuaValue(error);
                        return false;
                    }
                }

                if (mm.Type == LuaType.Function)
                {
                    var callArgs = new[] { cur, key };
                    return TryCallFunctionSingle(mm, callArgs, out result, out error);
                }

                cur = mm;
            }

            result = LuaValue.Nil;
            error = "'__index' chain too long; possible loop";
            _lastErrorObject = new LuaValue(error);
            return false;
        }

        internal bool TryNewIndexWithMetatable(LuaValue target, LuaValue key, LuaValue value, out string? error)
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
                            error = "Table index is nil or NaN.";
                            _lastErrorObject = new LuaValue(error);
                            return false;
                        }
                        error = null;
                        return true;
                    }

                    mm = table.Metatable is null ? LuaValue.Nil : table.Metatable.RawGet(MetaKeys.NewIndex);
                    if (mm.IsNil)
                    {
                        if (!table.TryRawSet(key, value))
                        {
                            error = "Table index is nil or NaN.";
                            _lastErrorObject = new LuaValue(error);
                            return false;
                        }
                        error = null;
                        return true;
                    }
                }
                else
                {
                    mm = GetMetamethod(cur, MetaKeys.NewIndex);
                    if (mm.IsNil)
                    {
                        error = "Attempt to index a non-table value.";
                        _lastErrorObject = new LuaValue(error);
                        return false;
                    }
                }

                if (mm.Type == LuaType.Function)
                {
                    var callArgs = new[] { cur, key, value };
                    return TryCallFunctionNoResult(mm, callArgs, out error);
                }

                cur = mm;
            }

            error = "'__newindex' chain too long; possible loop";
            _lastErrorObject = new LuaValue(error);
            return false;
        }

        // ============================================================
        // 演算子・比較・連結・tostring メタメソッド
        // ============================================================

        bool TryBinaryMetamethod(LuaValue lhs, LuaValue rhs, LuaValue eventKey, out LuaValue result, out bool handled, out string? error)
        {
            var mm = GetMetamethod(lhs, eventKey);
            if (mm.IsNil)
            {
                mm = GetMetamethod(rhs, eventKey);
                if (mm.IsNil)
                {
                    result = LuaValue.Nil;
                    handled = false;
                    error = null;
                    return false;
                }
            }

            handled = true;
            var callArgs = new[] { lhs, rhs };
            return TryCallFunctionSingle(mm, callArgs, out result, out error);
        }

        internal bool TryUnaryMetamethod(LuaValue operand, LuaValue eventKey, out LuaValue result, out bool handled, out string? error)
        {
            var mm = GetMetamethod(operand, eventKey);
            if (mm.IsNil)
            {
                result = LuaValue.Nil;
                handled = false;
                error = null;
                return false;
            }

            handled = true;
            // Lua 仕様: 単項メタメソッドには (op, op) の 2 引数を渡す
            var callArgs = new[] { operand, operand };
            return TryCallFunctionSingle(mm, callArgs, out result, out error);
        }

        bool TryEqualWithMetatable(LuaValue lhs, LuaValue rhs, out bool isEqual, out string? error)
        {
            if (lhs.LuaEquals(rhs))
            {
                isEqual = true;
                error = null;
                return true;
            }

            // Lua 5.3/5.5: __eq は異なる参照のテーブル同士（または userdata 同士）のみ呼ばれる
            if (lhs.Type != LuaType.Table || rhs.Type != LuaType.Table)
            {
                isEqual = false;
                error = null;
                return true;
            }

            var mm = GetMetamethod(lhs, MetaKeys.Eq);
            if (mm.IsNil)
            {
                mm = GetMetamethod(rhs, MetaKeys.Eq);
                if (mm.IsNil)
                {
                    isEqual = false;
                    error = null;
                    return true;
                }
            }

            var callArgs = new[] { lhs, rhs };
            if (!TryCallFunctionSingle(mm, callArgs, out var res, out error))
            {
                isEqual = false;
                return false;
            }

            isEqual = res.IsTruthy;
            return true;
        }

        internal bool TryLessThanWithMetatable(LuaValue lhs, LuaValue rhs, out bool result, out string? error)
        {
            if (TryLuaLessThan(lhs, rhs, out result))
            {
                error = null;
                return true;
            }

            if (TryBinaryMetamethod(lhs, rhs, MetaKeys.Lt, out var mmRes, out var handled, out error))
            {
                result = mmRes.IsTruthy;
                return true;
            }

            if (!handled)
            {
                error = "Attempt to compare incompatible values (<).";
                _lastErrorObject = new LuaValue(error);
            }
            result = false;
            return false;
        }

        bool TryLessThanOrEqualWithMetatable(LuaValue lhs, LuaValue rhs, out bool result, out string? error)
        {
            if (TryLuaLessThanOrEqual(lhs, rhs, out result))
            {
                error = null;
                return true;
            }

            // 1. __le があれば直接呼ぶ
            if (TryBinaryMetamethod(lhs, rhs, MetaKeys.Le, out var leRes, out var leHandled, out error))
            {
                result = leRes.IsTruthy;
                return true;
            }
            if (leHandled)
            {
                result = false;
                return false;
            }

            // 2. Lua 5.3/5.5 フォールバック: __le が無ければ `not (rhs < lhs)` として __lt を試す
            if (TryBinaryMetamethod(rhs, lhs, MetaKeys.Lt, out var ltRes, out var ltHandled, out error))
            {
                result = !ltRes.IsTruthy;
                return true;
            }

            if (!ltHandled)
            {
                error = "Attempt to compare incompatible values (<=).";
            }
            result = false;
            return false;
        }

        // 右結合連結のメタメソッドフォールバック（R[start..end] を右から連結）
        bool TryConcatWithMetatable(int start, int end, out LuaValue result, out string? error)
        {
            var acc = _registers[end];
            for (var i = end - 1; i >= start; i--)
            {
                var lhs = _registers[i];
                if (TryToConcatString(lhs, out var s1) && TryToConcatString(acc, out var s2))
                {
                    acc = new LuaValue(LuaUtf8Bytes.Concat(s1, s2));
                }
                else
                {
                    if (!TryBinaryMetamethod(lhs, acc, MetaKeys.Concat, out acc, out var handled, out error))
                    {
                        if (!handled)
                        {
                            error = "Attempt to concatenate a non-string/non-numeric value.";
                        }
                        result = LuaValue.Nil;
                        return false;
                    }
                }
            }

            result = acc;
            error = null;
            return true;
        }

        // tostring() / print() 向け: __tostring メタメソッドおよび __name に対応した文字列化
        internal bool TryToLuaString(LuaValue value, out string result, out string? error)
        {
            var mm = GetMetamethod(value, MetaKeys.ToStringKey);
            if (!mm.IsNil)
            {
                var callArgs = new[] { value };
                if (!TryCallFunctionSingle(mm, callArgs, out var mmRes, out error))
                {
                    result = string.Empty;
                    return false;
                }

                if (mmRes.AsObject is string s)
                {
                    result = s;
                    return true;
                }

                if (mmRes.IsNumeric)
                {
                    result = mmRes.ToString();
                    return true;
                }

                result = string.Empty;
                error = "'__tostring' must return a string";
                return false;
            }

            var nameVal = GetMetamethod(value, MetaKeys.Name);
            if (nameVal.AsObject is string typeName && value.Type == LuaType.Table)
            {
                result = $"{typeName}: 0x{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value.AsObject!):X8}";
                error = null;
                return true;
            }

            result = value.ToString();
            error = null;
            return true;
        }
    }
}
