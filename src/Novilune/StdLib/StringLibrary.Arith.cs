using System;
using System.Globalization;

namespace Novilune
{
    // Lua 5.4 方式の文字列算術メタメソッド（StringMetatable へ登録し、数値演算の高速パスには影響させない）
    static partial class StringLibrary
    {
        enum StringArithOp : byte
        {
            Add,
            Sub,
            Mul,
            Div,
            Idiv,
            Mod,
            Pow,
        }

        static void RegisterArithMetamethods(LuaTable strMt)
        {
            strMt.TryRawSet(NoviluneVM.MetaKeys.Add, new LuaValue((LuaNativeFunction)MetaAdd));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Sub, new LuaValue((LuaNativeFunction)MetaSub));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Mul, new LuaValue((LuaNativeFunction)MetaMul));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Div, new LuaValue((LuaNativeFunction)MetaDiv));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Idiv, new LuaValue((LuaNativeFunction)MetaIdiv));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Mod, new LuaValue((LuaNativeFunction)MetaMod));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Pow, new LuaValue((LuaNativeFunction)MetaPow));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Unm, new LuaValue((LuaNativeFunction)MetaUnm));

            // Lua 5.3 互換の文字列ビット演算（"0xAA.0" & "0xFD.0" 等）
            strMt.TryRawSet(NoviluneVM.MetaKeys.Band, new LuaValue((LuaNativeFunction)MetaBand));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Bor, new LuaValue((LuaNativeFunction)MetaBor));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Bxor, new LuaValue((LuaNativeFunction)MetaBxor));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Bnot, new LuaValue((LuaNativeFunction)MetaBnot));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Shl, new LuaValue((LuaNativeFunction)MetaShl));
            strMt.TryRawSet(NoviluneVM.MetaKeys.Shr, new LuaValue((LuaNativeFunction)MetaShr));
        }

        static NativeCallResult MetaAdd(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Add, NoviluneVM.MetaKeys.Add, "add");

        static NativeCallResult MetaSub(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Sub, NoviluneVM.MetaKeys.Sub, "sub");

        static NativeCallResult MetaMul(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Mul, NoviluneVM.MetaKeys.Mul, "mul");

        static NativeCallResult MetaDiv(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Div, NoviluneVM.MetaKeys.Div, "div");

        static NativeCallResult MetaIdiv(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Idiv, NoviluneVM.MetaKeys.Idiv, "idiv");

        static NativeCallResult MetaMod(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Mod, NoviluneVM.MetaKeys.Mod, "mod");

        static NativeCallResult MetaPow(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBinaryArith(ref ctx, args, StringArithOp.Pow, NoviluneVM.MetaKeys.Pow, "pow");

        static NativeCallResult MetaUnm(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryCoerceToLuaNumber(args[0], out var num))
            {
                return ctx.Error("attempt to perform arithmetic (unm) on a string value");
            }

            return num.IsInteger
                ? ctx.Return(new LuaValue(unchecked(-num.AsInteger)))
                : ctx.Return(new LuaValue(-num.AsNumber));
        }

        static NativeCallResult MetaBand(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBitwise(ref ctx, args, 0, NoviluneVM.MetaKeys.Band, "band");

        static NativeCallResult MetaBor(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBitwise(ref ctx, args, 1, NoviluneVM.MetaKeys.Bor, "bor");

        static NativeCallResult MetaBxor(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBitwise(ref ctx, args, 2, NoviluneVM.MetaKeys.Bxor, "bxor");

        static NativeCallResult MetaShl(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBitwise(ref ctx, args, 3, NoviluneVM.MetaKeys.Shl, "shl");

        static NativeCallResult MetaShr(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => EvalStringBitwise(ref ctx, args, 4, NoviluneVM.MetaKeys.Shr, "shr");

        static NativeCallResult MetaBnot(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length >= 1 && TryCoerceToBitwiseInt(args[0], out var val))
            {
                return ctx.Return(new LuaValue(~val));
            }
            return ctx.Error("number has no integer representation (bnot)");
        }

        static NativeCallResult EvalStringBitwise(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args, int op, LuaValue eventKey, string opName)
        {
            if (args.Length >= 2 && TryCoerceToBitwiseInt(args[0], out var lhs) && TryCoerceToBitwiseInt(args[1], out var rhs))
            {
                return op switch
                {
                    0 => ctx.Return(new LuaValue(lhs & rhs)),
                    1 => ctx.Return(new LuaValue(lhs | rhs)),
                    2 => ctx.Return(new LuaValue(lhs ^ rhs)),
                    3 => ctx.Return(new LuaValue(LuaBitShiftLeft(lhs, rhs))),
                    _ => ctx.Return(new LuaValue(LuaBitShiftRight(lhs, rhs))),
                };
            }

            if (args.Length >= 2 && args[1].Type != LuaType.String)
            {
                var rhsMm = ctx.Vm.GetMetamethod(args[1], eventKey);
                if (!rhsMm.IsNil)
                {
                    if (!ctx.Vm.TryCallFunctionSingle(rhsMm, args.Slice(0, 2), out var delegated, out var err))
                    {
                        return ctx.Error(err!);
                    }
                    return ctx.Return(delegated);
                }
            }

            return ctx.Error($"number has no integer representation ({opName})");
        }

        static bool TryCoerceToBitwiseInt(LuaValue v, out long result)
        {
            if (TryCoerceToLuaNumber(v, out var num))
            {
                return TryGetInt(num, out result);
            }
            result = 0;
            return false;
        }

        static long LuaBitShiftLeft(long x, long y)
        {
            if (y < 0)
            {
                if (y == long.MinValue) { return 0; }
                return LuaBitShiftRight(x, -y);
            }
            if (y >= 64) { return 0; }
            return unchecked((long)((ulong)x << (int)y));
        }

        static long LuaBitShiftRight(long x, long y)
        {
            if (y < 0)
            {
                if (y == long.MinValue) { return 0; }
                return LuaBitShiftLeft(x, -y);
            }
            if (y >= 64) { return 0; }
            return unchecked((long)((ulong)x >> (int)y));
        }

        static NativeCallResult EvalStringBinaryArith(
            ref LuaCallContext ctx,
            ReadOnlySpan<LuaValue> args,
            StringArithOp op,
            LuaValue eventKey,
            string opName)
        {
            if (args.Length < 2)
            {
                return ctx.Error($"attempt to perform arithmetic ({opName}) on a string value");
            }

            if (TryCoerceToLuaNumber(args[0], out var lhs) && TryCoerceToLuaNumber(args[1], out var rhs))
            {
                if (op != StringArithOp.Div && op != StringArithOp.Pow && lhs.IsInteger && rhs.IsInteger)
                {
                    var a = lhs.AsInteger;
                    var b = rhs.AsInteger;
                    switch (op)
                    {
                        case StringArithOp.Add: return ctx.Return(new LuaValue(unchecked(a + b)));
                        case StringArithOp.Sub: return ctx.Return(new LuaValue(unchecked(a - b)));
                        case StringArithOp.Mul: return ctx.Return(new LuaValue(unchecked(a * b)));
                        case StringArithOp.Idiv:
                            if (b == 0) { return ctx.Error("Attempt to divide by zero."); }
                            return ctx.Return(new LuaValue(FloorDivInt(a, b)));
                        case StringArithOp.Mod:
                            if (b == 0) { return ctx.Error("Attempt to perform 'n%0'."); }
                            return ctx.Return(new LuaValue(FloorModInt(a, b)));
                    }
                }

                lhs.TryGetDouble(out var dl);
                rhs.TryGetDouble(out var dr);
                return op switch
                {
                    StringArithOp.Add => ctx.Return(new LuaValue(dl + dr)),
                    StringArithOp.Sub => ctx.Return(new LuaValue(dl - dr)),
                    StringArithOp.Mul => ctx.Return(new LuaValue(dl * dr)),
                    StringArithOp.Div => ctx.Return(new LuaValue(dl / dr)),
                    StringArithOp.Idiv => ctx.Return(new LuaValue(Math.Floor(dl / dr))),
                    StringArithOp.Mod => ctx.Return(new LuaValue(FloorModDouble(dl, dr))),
                    StringArithOp.Pow => ctx.Return(new LuaValue(Math.Pow(dl, dr))),
                    _ => ctx.Error($"Unsupported arithmetic op ({opName})."),
                };
            }

            // Lua 5.4 仕様: 右辺が別型（テーブル等）で独自メタメソッドを持つ場合は右辺へ委譲
            if (args[1].Type != LuaType.String)
            {
                var rhsMm = ctx.Vm.GetMetamethod(args[1], eventKey);
                if (!rhsMm.IsNil)
                {
                    if (!ctx.Vm.TryCallFunctionSingle(rhsMm, args.Slice(0, 2), out var delegated, out var err))
                    {
                        return ctx.Error(err!);
                    }
                    return ctx.Return(delegated);
                }
            }

            return ctx.Error($"attempt to perform arithmetic ({opName}) on a string value");
        }

        // 文字列を Lua 数値（整数優先、次に浮動小数点・16 進浮動小数点含む）へ変換
        static bool TryCoerceToLuaNumber(LuaValue v, out LuaValue result)
        {
            if (v.IsNumeric)
            {
                result = v;
                return true;
            }

            if (v.AsObject is string s)
            {
                return LuaNumberParser.TryParseLuaNumber(s, out result);
            }

            result = LuaValue.Nil;
            return false;
        }

        static long FloorDivInt(long a, long b)
        {
            if (a == long.MinValue && b == -1) { return long.MinValue; }
            var q = a / b;
            var r = a % b;
            if (r != 0 && ((r < 0) != (b < 0))) { q--; }
            return q;
        }

        static long FloorModInt(long a, long b)
        {
            if (a == long.MinValue && b == -1) { return 0; }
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
    }
}
