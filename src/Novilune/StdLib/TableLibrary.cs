using System;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3 ベース ＋ Lua 5.5 <c>table.create</c> を備えた標準 <c>table</c> ライブラリ.
    /// table.*（__len / __index / __newindex / __lt メタメソッドおよび 64bit 整数境界に完全準拠）
    /// </summary>
    static class TableLibrary
    {
        // table.unpack の最大展開件数（サンドボックス保護）
        const ulong MaxUnpackResults = 16384UL;

        public static void Register(NoviluneVM vm)
        {
            LuaTable tableLib = new(arrayCapacity: 0, hashCapacity: 8);
            tableLib.TryRawSet(new LuaValue("create"), new LuaValue((LuaNativeFunction)Create));
            tableLib.TryRawSet(new LuaValue("insert"), new LuaValue((LuaNativeFunction)Insert));
            tableLib.TryRawSet(new LuaValue("remove"), new LuaValue((LuaNativeFunction)Remove));
            tableLib.TryRawSet(new LuaValue("unpack"), new LuaValue((LuaNativeFunction)Unpack));
            tableLib.TryRawSet(new LuaValue("pack"), new LuaValue((LuaNativeFunction)Pack));
            tableLib.TryRawSet(new LuaValue("move"), new LuaValue((LuaNativeFunction)Move));
            tableLib.TryRawSet(new LuaValue("concat"), new LuaValue((LuaNativeFunction)Concat));
            tableLib.TryRawSet(new LuaValue("sort"), new LuaValue((LuaNativeFunction)Sort));

            vm.Globals.TryRawSet(new LuaValue("table"), new LuaValue(tableLib));
        }

        // Lua 5.5: table.create(nseq [, nrec])
        static NativeCallResult Create(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetInt(args[0], out var nseq) || nseq < 0 || nseq > int.MaxValue)
            {
                return ctx.Error("bad argument #1 to 'table.create' (non-negative integer expected)");
            }

            long nrec = 0;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out nrec) || nrec < 0 || nrec > int.MaxValue)
                {
                    return ctx.Error("bad argument #2 to 'table.create' (non-negative integer expected)");
                }
            }

            var maxEntries = ctx.Vm.MaxTableEntries;
            if (nseq > maxEntries || nrec > maxEntries || nseq + nrec > maxEntries)
            {
                return ctx.Error("table size limit exceeded (memory protection)");
            }

            return ctx.Return(new LuaValue(new LuaTable((int)nseq, (int)nrec)));
        }

        // table.insert(list, [pos,] value)
        static NativeCallResult Insert(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaTable list)
            {
                return ctx.Error("bad argument #1 to 'table.insert' (table expected)");
            }

            if (args.Length != 2 && args.Length != 3)
            {
                return ctx.Error("wrong number of arguments to 'insert'");
            }

            if (!TryGetTableLength(ctx.Vm, args[0], list, out var rawLen, out var lenErr))
            {
                return ctx.Error(lenErr);
            }

            var last = unchecked(rawLen + 1);
            long pos;
            LuaValue value;

            if (args.Length == 2)
            {
                pos = last;
                value = args[1];
            }
            else
            {
                if (!TryGetInt(args[1], out pos) || pos < 1 || pos > last)
                {
                    return ctx.Error("bad argument #2 to 'table.insert' (position out of bounds)");
                }
                value = args[2];
                for (var i = last; i > pos; i--)
                {
                    if (!TryGetIntElem(ctx.Vm, args[0], list, i - 1, out var moved, out var getErr))
                    {
                        return ctx.Error(getErr);
                    }
                    if (!TrySetIntElem(ctx.Vm, args[0], list, i, moved, out var setErr))
                    {
                        return ctx.Error(setErr);
                    }
                }
            }

            if (!TrySetIntElem(ctx.Vm, args[0], list, pos, value, out var putErr))
            {
                return ctx.Error(putErr);
            }
            return ctx.Return();
        }

        // table.remove(list [, pos])
        static NativeCallResult Remove(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaTable list)
            {
                return ctx.Error("bad argument #1 to 'table.remove' (table expected)");
            }

            if (!TryGetTableLength(ctx.Vm, args[0], list, out var size, out var lenErr))
            {
                return ctx.Error(lenErr);
            }

            var pos = size;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out pos))
                {
                    return ctx.Error("bad argument #2 to 'table.remove' (integer expected)");
                }
            }

            if (pos != size && (pos < 1 || pos > size + 1))
            {
                return ctx.Error("bad argument #2 to 'table.remove' (position out of bounds)");
            }

            if (!TryGetIntElem(ctx.Vm, args[0], list, pos, out var removed, out var remErr))
            {
                return ctx.Error(remErr);
            }
            for (; pos < size; pos++)
            {
                if (!TryGetIntElem(ctx.Vm, args[0], list, pos + 1, out var nextVal, out var getErr))
                {
                    return ctx.Error(getErr);
                }
                if (!TrySetIntElem(ctx.Vm, args[0], list, pos, nextVal, out var setErr))
                {
                    return ctx.Error(setErr);
                }
            }
            if (!TrySetIntElem(ctx.Vm, args[0], list, pos, LuaValue.Nil, out var clrErr))
            {
                return ctx.Error(clrErr);
            }
            return ctx.Return(removed);
        }

        // table.unpack(list [, i [, j]]) — Zero-Allocation で直接 VM バッファへ多値展開（64bit 境界・オーバーフロー対応）
        static NativeCallResult Unpack(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaTable list)
            {
                return ctx.Error("bad argument #1 to 'table.unpack' (table expected)");
            }

            long i = 1;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out i))
                {
                    return ctx.Error("bad argument #2 to 'table.unpack' (integer expected)");
                }
            }

            long j;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out j))
                {
                    return ctx.Error("bad argument #3 to 'table.unpack' (integer expected)");
                }
            }
            else
            {
                if (!TryGetTableLength(ctx.Vm, args[0], list, out j, out var lenErr))
                {
                    return ctx.Error(lenErr);
                }
            }

            if (i > j)
            {
                return ctx.Return();
            }

            // 符号なし差分で mininteger..maxinteger 間のオーバーフローを厳密検出（Lua 5.3 ltablib.c 準拠）
            var diff = unchecked((ulong)j - (ulong)i);
            if (diff >= MaxUnpackResults)
            {
                return ctx.Error("too many results to unpack");
            }

            // j == long.MaxValue で k++ がオーバーフローしないよう k < j まで回して末尾要素を追加
            for (var k = i; k < j; k++)
            {
                if (!TryGetIntElem(ctx.Vm, args[0], list, k, out var elem, out var getErr))
                {
                    return ctx.Error(getErr);
                }
                ctx.PushResult(elem);
            }

            {
                if (!TryGetIntElem(ctx.Vm, args[0], list, j, out var lastElem, out var lastErr))
                {
                    return ctx.Error(lastErr);
                }
                ctx.PushResult(lastElem);
            }

            return ctx.Return();
        }

        // table.pack(...) -> { [1]=..., n=#args }
        static NativeCallResult Pack(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            LuaTable t = new(arrayCapacity: args.Length, hashCapacity: 1);
            for (var i = 0; i < args.Length; i++)
            {
                t.RawSetInt(i + 1, args[i]);
            }
            t.TryRawSet(new LuaValue("n"), new LuaValue(args.Length));
            return ctx.Return(new LuaValue(t));
        }

        // Lua 5.3: table.move(a1, f, e, t [, a2]) — メタメソッド・64bit オーバーフロー／ラップアラウンド完全準拠
        static NativeCallResult Move(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 4 || args[0].AsObject is not LuaTable a1)
            {
                return ctx.Error("bad argument #1 to 'table.move' (table expected)");
            }

            if (!TryGetInt(args[1], out var f) || !TryGetInt(args[2], out var e) || !TryGetInt(args[3], out var t))
            {
                return ctx.Error("bad index arguments to 'table.move' (integers expected)");
            }

            var a2Val = args[0];
            var a2 = a1;
            if (args.Length >= 5 && !args[4].IsNil)
            {
                if (args[4].AsObject is not LuaTable dest)
                {
                    return ctx.Error("bad argument #5 to 'table.move' (table expected)");
                }
                a2Val = args[4];
                a2 = dest;
            }

            if (e >= f)
            {
                // Lua 5.3 ltablib.c: e - f + 1 が signed 64bit に収まらない場合は "too many elements to move"
                if (!(f > 0 || e < long.MaxValue + f))
                {
                    return ctx.Error("too many elements to move");
                }

                var n = e - f + 1;
                if (t > long.MaxValue - n + 1)
                {
                    return ctx.Error("destination wrap around");
                }

                // 重複が無い・または後方へ移動する場合は前から、同一テーブルで前方重複するときは後ろから移動
                if (t > e || t <= f || !ReferenceEquals(a1, a2))
                {
                    for (long i = 0; i < n; i++)
                    {
                        if (!TryGetIntElem(ctx.Vm, args[0], a1, f + i, out var v, out var getErr))
                        {
                            return ctx.Error(getErr);
                        }
                        if (!TrySetIntElem(ctx.Vm, a2Val, a2, t + i, v, out var setErr))
                        {
                            return ctx.Error(setErr);
                        }
                    }
                }
                else
                {
                    for (var i = n - 1; i >= 0; i--)
                    {
                        if (!TryGetIntElem(ctx.Vm, args[0], a1, f + i, out var v, out var getErr))
                        {
                            return ctx.Error(getErr);
                        }
                        if (!TrySetIntElem(ctx.Vm, a2Val, a2, t + i, v, out var setErr))
                        {
                            return ctx.Error(setErr);
                        }
                    }
                }
            }

            return ctx.Return(a2Val);
        }

        // table.concat(list [, sep [, i [, j]]])
        static NativeCallResult Concat(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaTable list)
            {
                return ctx.Error("bad argument #1 to 'table.concat' (table expected)");
            }

            var sep = string.Empty;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (args[1].AsObject is string s) { sep = s; }
                else if (args[1].IsNumeric) { sep = args[1].ToString(); }
                else { return ctx.Error("bad argument #2 to 'table.concat' (string expected)"); }
            }

            long i = 1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out i))
                {
                    return ctx.Error("bad argument #3 to 'table.concat' (integer expected)");
                }
            }

            long j;
            if (args.Length >= 4 && !args[3].IsNil)
            {
                if (!TryGetInt(args[3], out j))
                {
                    return ctx.Error("bad argument #4 to 'table.concat' (integer expected)");
                }
            }
            else
            {
                if (!TryGetTableLength(ctx.Vm, args[0], list, out j, out var lenErr))
                {
                    return ctx.Error(lenErr);
                }
            }

            if (i > j)
            {
                return ctx.Return(new LuaValue(string.Empty));
            }

            var maxBytes = ctx.Vm.MaxStringBytes;
            var sepBytes = sep.Length > 0 ? LuaUtf8Bytes.GetByteCount(sep) : 0;
            long totalBytes = 0;
            StringBuilder sb = new();
            for (var k = i; k < j; k++)
            {
                if (!TryGetIntElem(ctx.Vm, args[0], list, k, out var elem, out var getErr))
                {
                    return ctx.Error(getErr);
                }

                string part;
                if (elem.AsObject is string es) { part = es; }
                else if (elem.IsNumeric) { part = elem.ToString(); }
                else { return ctx.Error($"invalid value ({elem.Type}) at index {k} in table for 'concat'"); }

                totalBytes += LuaUtf8Bytes.GetByteCount(part) + sepBytes;
                if (totalBytes > maxBytes)
                {
                    return ctx.Error("resulting string too large (memory protection)");
                }
                sb.Append(part);
                if (sep.Length > 0) { sb.Append(sep); }
            }

            {
                if (!TryGetIntElem(ctx.Vm, args[0], list, j, out var lastElem, out var lastErr))
                {
                    return ctx.Error(lastErr);
                }

                string lastPart;
                if (lastElem.AsObject is string es) { lastPart = es; }
                else if (lastElem.IsNumeric) { lastPart = lastElem.ToString(); }
                else { return ctx.Error($"invalid value ({lastElem.Type}) at index {j} in table for 'concat'"); }

                totalBytes += LuaUtf8Bytes.GetByteCount(lastPart);
                if (totalBytes > maxBytes)
                {
                    return ctx.Error("resulting string too large (memory protection)");
                }
                sb.Append(lastPart);
            }

            var result = sb.ToString();
            if (LuaUtf8Bytes.ContainsRawSurrogateEscape(result))
            {
                result = LuaUtf8Bytes.FromBytes(LuaUtf8Bytes.GetBytes(result));
            }
            return ctx.Return(new LuaValue(result));
        }

        // table.sort(list [, comp]) — Lua 5.3 ltablib.c 準拠（__len / __lt / 不正順序関数検出対応）
        static NativeCallResult Sort(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not LuaTable list)
            {
                return ctx.Error("bad argument #1 to 'table.sort' (table expected)");
            }

            var hasCustomComp = args.Length >= 2 && !args[1].IsNil;
            if (hasCustomComp && args[1].Type != LuaType.Function)
            {
                return ctx.Error("bad argument #2 to 'table.sort' (function expected)");
            }

            if (!TryGetTableLength(ctx.Vm, args[0], list, out var len, out var lenErr))
            {
                return ctx.Error(lenErr);
            }

            if (len <= 1) { return ctx.Return(); }
            if (len > ctx.Vm.MaxTableEntries) { return ctx.Error("array too big (memory protection)"); }

            var n = (int)len;
            var buf = new LuaValue[n];
            if (list.Metatable is null)
            {
                list.CopyRangeTo(1, n, buf);
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    if (!TryGetIntElem(ctx.Vm, args[0], list, i + 1, out buf[i], out var getErr))
                    {
                        return ctx.Error(getErr);
                    }
                }
            }

            var hasTableElem = false;
            if (!hasCustomComp)
            {
                for (var i = 0; i < n; i++)
                {
                    if (buf[i].Type == LuaType.Table)
                    {
                        hasTableElem = true;
                        break;
                    }
                }
            }

            if (!hasCustomComp && !hasTableElem)
            {
                try
                {
                    Array.Sort(buf, CompareDefault);
                }
                catch (InvalidOperationException ex)
                {
                    return ctx.Error(ex.Message);
                }
            }
            else
            {
                var compFn = hasCustomComp ? args[1] : LuaValue.Nil;
                var pair = new LuaValue[2];
                if (!TryQuickSortLua(ctx.Vm, hasCustomComp, compFn, buf, 0, n - 1, pair, out var sortErr))
                {
                    return ctx.Error(sortErr);
                }
            }

            if (list.Metatable is null)
            {
                for (var i = 0; i < n; i++)
                {
                    list.RawSetInt(i + 1, buf[i]);
                }
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    if (!TrySetIntElem(ctx.Vm, args[0], list, i + 1, buf[i], out var setErr))
                    {
                        return ctx.Error(setErr);
                    }
                }
            }

            return ctx.Return();
        }

        // Lua 5.3 ltablib.c auxsort 準拠の Hoare QuickSort（不正な比較関数を厳密検出・同一要素群でも O(N log N)）
        static bool TryQuickSortLua(
            NoviluneVM vm,
            bool hasCustomComp,
            LuaValue compFn,
            LuaValue[] arr,
            int lo,
            int hi,
            LuaValue[] pair,
            out LuaValue errorObj)
        {
            while (lo < hi)
            {
                // 2 要素の直接比較
                if (!TryCompareLess(vm, hasCustomComp, compFn, arr[hi], arr[lo], pair, out var hiLessLo, out errorObj)) { return false; }
                if (hiLessLo) { (arr[lo], arr[hi]) = (arr[hi], arr[lo]); }
                if (hi - lo == 1)
                {
                    errorObj = LuaValue.Nil;
                    return true;
                }

                // 3 点中央値ピボット（lo, mid, hi）
                var mid = lo + ((hi - lo) >> 1);
                if (!TryCompareLess(vm, hasCustomComp, compFn, arr[mid], arr[lo], pair, out var midLessLo, out errorObj)) { return false; }
                if (midLessLo)
                {
                    (arr[lo], arr[mid]) = (arr[mid], arr[lo]);
                }
                else
                {
                    if (!TryCompareLess(vm, hasCustomComp, compFn, arr[hi], arr[mid], pair, out var hiLessMid, out errorObj)) { return false; }
                    if (hiLessMid) { (arr[mid], arr[hi]) = (arr[hi], arr[mid]); }
                }

                if (hi - lo == 2)
                {
                    errorObj = LuaValue.Nil;
                    return true;
                }

                var pivot = arr[mid];
                (arr[mid], arr[hi - 1]) = (arr[hi - 1], arr[mid]);

                var left = lo;
                var right = hi - 1;
                while (true)
                {
                    while (true)
                    {
                        left++;
                        if (!TryCompareLess(vm, hasCustomComp, compFn, arr[left], pivot, pair, out var lLess, out errorObj)) { return false; }
                        if (!lLess) { break; }
                        if (left >= hi)
                        {
                            errorObj = new LuaValue("invalid order function for sorting");
                            return false;
                        }
                    }

                    while (true)
                    {
                        right--;
                        if (!TryCompareLess(vm, hasCustomComp, compFn, pivot, arr[right], pair, out var pLess, out errorObj)) { return false; }
                        if (!pLess) { break; }
                        if (right <= lo)
                        {
                            errorObj = new LuaValue("invalid order function for sorting");
                            return false;
                        }
                    }

                    if (right < left) { break; }
                    (arr[left], arr[right]) = (arr[right], arr[left]);
                }

                (arr[left], arr[hi - 1]) = (arr[hi - 1], arr[left]);

                // 小さい区間を再帰し、大きい区間は末尾ループで処理してスタック深さを O(log N) に制限
                if (left - lo < hi - left)
                {
                    if (!TryQuickSortLua(vm, hasCustomComp, compFn, arr, lo, left - 1, pair, out errorObj)) { return false; }
                    lo = left + 1;
                }
                else
                {
                    if (!TryQuickSortLua(vm, hasCustomComp, compFn, arr, left + 1, hi, pair, out errorObj)) { return false; }
                    hi = left - 1;
                }
            }

            errorObj = LuaValue.Nil;
            return true;
        }

        static bool TryCompareLess(
            NoviluneVM vm,
            bool hasCustomComp,
            LuaValue compFn,
            LuaValue a,
            LuaValue b,
            LuaValue[] pair,
            out bool result,
            out LuaValue errorObj)
        {
            if (hasCustomComp)
            {
                pair[0] = a;
                pair[1] = b;
                if (!vm.TryCallFunctionSingle(compFn, pair, out var res, out _))
                {
                    result = false;
                    errorObj = vm.LastErrorObject;
                    return false;
                }
                result = res.IsTruthy;
                errorObj = LuaValue.Nil;
                return true;
            }

            if (!vm.TryLessThanWithMetatable(a, b, out result, out _))
            {
                errorObj = vm.LastErrorObject;
                return false;
            }

            errorObj = LuaValue.Nil;
            return true;
        }

        // ============================================================
        // メタメソッド対応テーブル操作ヘルパ（メタテーブル無し時は Raw 高速パス）
        // ============================================================

        static bool TryGetTableLength(NoviluneVM vm, LuaValue tableVal, LuaTable table, out long length, out LuaValue errorObj)
        {
            if (table.Metatable is null)
            {
                length = table.RawLength();
                errorObj = LuaValue.Nil;
                return true;
            }

            if (vm.TryUnaryMetamethod(tableVal, NoviluneVM.MetaKeys.Len, out var mmRes, out var handled, out var mmErr))
            {
                if (TryGetInt(mmRes, out length))
                {
                    errorObj = LuaValue.Nil;
                    return true;
                }
                length = 0;
                errorObj = new LuaValue("object length is not an integer");
                return false;
            }

            if (handled)
            {
                length = 0;
                errorObj = vm.LastErrorObject;
                return false;
            }

            length = table.RawLength();
            errorObj = LuaValue.Nil;
            return true;
        }

        static bool TryGetIntElem(NoviluneVM vm, LuaValue tableVal, LuaTable table, long index, out LuaValue result, out LuaValue errorObj)
        {
            var raw = table.RawGetInt(index);
            if (!raw.IsNil || table.Metatable is null)
            {
                result = raw;
                errorObj = LuaValue.Nil;
                return true;
            }

            if (!vm.TryIndexWithMetatable(tableVal, new LuaValue(index), out result, out _))
            {
                errorObj = vm.LastErrorObject;
                return false;
            }

            errorObj = LuaValue.Nil;
            return true;
        }

        static bool TrySetIntElem(NoviluneVM vm, LuaValue tableVal, LuaTable table, long index, LuaValue value, out LuaValue errorObj)
        {
            if (table.Metatable is null || !table.RawGetInt(index).IsNil)
            {
                table.RawSetInt(index, value);
                errorObj = LuaValue.Nil;
                return true;
            }

            if (!vm.TryNewIndexWithMetatable(tableVal, new LuaValue(index), value, out _))
            {
                errorObj = vm.LastErrorObject;
                return false;
            }

            errorObj = LuaValue.Nil;
            return true;
        }

        static int CompareDefault(LuaValue a, LuaValue b)
        {
            if (a.IsInteger && b.IsInteger) { return a.AsInteger.CompareTo(b.AsInteger); }
            if (a.IsNumber && b.IsNumber) { return a.AsNumber.CompareTo(b.AsNumber); }
            if (a.IsInteger && b.IsNumber)
            {
                if (LuaValue.IntegerEqualsDouble(a.AsInteger, b.AsNumber)) { return 0; }
                return LuaValue.IntegerLessThanDouble(a.AsInteger, b.AsNumber) ? -1 : 1;
            }
            if (a.IsNumber && b.IsInteger)
            {
                if (LuaValue.IntegerEqualsDouble(b.AsInteger, a.AsNumber)) { return 0; }
                return LuaValue.DoubleLessThanInteger(a.AsNumber, b.AsInteger) ? -1 : 1;
            }
            if (a.AsObject is string s1 && b.AsObject is string s2)
            {
                return LuaUtf8Bytes.CompareOrdinalBytes(s1, s2);
            }

            throw new InvalidOperationException($"attempt to compare {a.Type} with {b.Type}");
        }

        static bool TryGetInt(LuaValue v, out long value)
        {
            if (v.IsInteger) { value = v.AsInteger; return true; }
            if (v.IsNumber)
            {
                var d = v.AsNumber;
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
    }
}
