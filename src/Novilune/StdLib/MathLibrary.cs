using System;
using System.Globalization;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3/5.5 準拠の標準 <c>math</c> ライブラリ。
    /// 乱数状態（xoshiro256**）は VM ごとに独立しているため、マルチ VM 実行や決定論的リプレイに対応できる。
    /// </summary>
    static class MathLibrary
    {
        const double RadToDeg = 180.0 / Math.PI;
        const double DegToRad = Math.PI / 180.0;

        public static void Register(NoviluneVM vm)
        {
            LuaTable mathLib = new(arrayCapacity: 0, hashCapacity: 32);

            // 定数
            mathLib.TryRawSet(new LuaValue("pi"), new LuaValue(Math.PI));
            mathLib.TryRawSet(new LuaValue("huge"), new LuaValue(double.PositiveInfinity));
            mathLib.TryRawSet(new LuaValue("maxinteger"), new LuaValue(long.MaxValue));
            mathLib.TryRawSet(new LuaValue("mininteger"), new LuaValue(long.MinValue));

            // 基本・整数・比較関数
            mathLib.TryRawSet(new LuaValue("abs"), new LuaValue((LuaNativeFunction)Abs));
            mathLib.TryRawSet(new LuaValue("ceil"), new LuaValue((LuaNativeFunction)Ceil));
            mathLib.TryRawSet(new LuaValue("floor"), new LuaValue((LuaNativeFunction)Floor));
            mathLib.TryRawSet(new LuaValue("fmod"), new LuaValue((LuaNativeFunction)Fmod));
            mathLib.TryRawSet(new LuaValue("modf"), new LuaValue((LuaNativeFunction)Modf));
            mathLib.TryRawSet(new LuaValue("max"), new LuaValue((LuaNativeFunction)Max));
            mathLib.TryRawSet(new LuaValue("min"), new LuaValue((LuaNativeFunction)Min));
            mathLib.TryRawSet(new LuaValue("tointeger"), new LuaValue((LuaNativeFunction)ToInteger));
            mathLib.TryRawSet(new LuaValue("type"), new LuaValue((LuaNativeFunction)MathType));
            mathLib.TryRawSet(new LuaValue("ult"), new LuaValue((LuaNativeFunction)Ult));

            // 指数・対数・三角関数
            mathLib.TryRawSet(new LuaValue("sqrt"), new LuaValue((LuaNativeFunction)Sqrt));
            mathLib.TryRawSet(new LuaValue("exp"), new LuaValue((LuaNativeFunction)Exp));
            mathLib.TryRawSet(new LuaValue("log"), new LuaValue((LuaNativeFunction)Log));
            mathLib.TryRawSet(new LuaValue("sin"), new LuaValue((LuaNativeFunction)Sin));
            mathLib.TryRawSet(new LuaValue("cos"), new LuaValue((LuaNativeFunction)Cos));
            mathLib.TryRawSet(new LuaValue("tan"), new LuaValue((LuaNativeFunction)Tan));
            mathLib.TryRawSet(new LuaValue("asin"), new LuaValue((LuaNativeFunction)Asin));
            mathLib.TryRawSet(new LuaValue("acos"), new LuaValue((LuaNativeFunction)Acos));
            mathLib.TryRawSet(new LuaValue("atan"), new LuaValue((LuaNativeFunction)Atan));
            mathLib.TryRawSet(new LuaValue("deg"), new LuaValue((LuaNativeFunction)Deg));
            mathLib.TryRawSet(new LuaValue("rad"), new LuaValue((LuaNativeFunction)Rad));

            // VM ごとに独立した xoshiro256** 乱数生成器をバインド
            LuaRng rng = new();
            mathLib.TryRawSet(new LuaValue("random"), new LuaValue((LuaNativeFunction)rng.Random));
            mathLib.TryRawSet(new LuaValue("randomseed"), new LuaValue((LuaNativeFunction)rng.RandomSeed));

            vm.Globals.TryRawSet(new LuaValue("math"), new LuaValue(mathLib));
        }

        // math.abs(x) — 整数は整数のまま返す（mininteger は Lua 仕様通りラップアラウンド）
        static NativeCallResult Abs(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.abs' (number expected)"); }

            if (args[0].IsInteger)
            {
                var iv = args[0].AsInteger;
                return ctx.Return(new LuaValue(iv < 0 ? unchecked(-iv) : iv));
            }

            if (TryGetNumber(args[0], out var dv))
            {
                return ctx.Return(new LuaValue(Math.Abs(dv)));
            }

            return ctx.Error("bad argument #1 to 'math.abs' (number expected)");
        }

        // math.ceil(x) — 整数範囲に収まるなら整数型で返す（Lua 5.3/5.5 準拠）
        static NativeCallResult Ceil(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.ceil' (number expected)"); }
            if (args[0].IsInteger) { return ctx.Return(args[0]); }
            if (!TryGetNumber(args[0], out var dv)) { return ctx.Error("bad argument #1 to 'math.ceil' (number expected)"); }

            return ctx.Return(ToIntOrFloat(Math.Ceiling(dv)));
        }

        // math.floor(x) — 整数範囲に収まるなら整数型で返す（Lua 5.3/5.5 準拠）
        static NativeCallResult Floor(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.floor' (number expected)"); }
            if (args[0].IsInteger) { return ctx.Return(args[0]); }
            if (!TryGetNumber(args[0], out var dv)) { return ctx.Error("bad argument #1 to 'math.floor' (number expected)"); }

            return ctx.Return(ToIntOrFloat(Math.Floor(dv)));
        }

        // math.fmod(x, y) — 0 方向切り捨ての剰余
        static NativeCallResult Fmod(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2) { return ctx.Error("bad arguments to 'math.fmod' (number expected)"); }

            if (args[0].IsInteger && args[1].IsInteger)
            {
                var x = args[0].AsInteger;
                var y = args[1].AsInteger;
                if (y == 0) { return ctx.Error("bad argument #2 to 'math.fmod' (zero)"); }
                if (y == -1) { return ctx.Return(new LuaValue(0L)); }
                return ctx.Return(new LuaValue(x % y));
            }

            if (!TryGetNumber(args[0], out var dx)) { return ctx.Error("bad argument #1 to 'math.fmod' (number expected)"); }
            if (!TryGetNumber(args[1], out var dy)) { return ctx.Error("bad argument #2 to 'math.fmod' (number expected)"); }

            return ctx.Return(new LuaValue(dx % dy));
        }

        // math.modf(x) -> intPart, fracPart
        static NativeCallResult Modf(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.modf' (number expected)"); }

            if (args[0].IsInteger)
            {
                return ctx.Return(args[0], new LuaValue(0.0));
            }

            if (!TryGetNumber(args[0], out var dv))
            {
                return ctx.Error("bad argument #1 to 'math.modf' (number expected)");
            }

            if (double.IsNaN(dv))
            {
                return ctx.Return(new LuaValue(double.NaN), new LuaValue(double.NaN));
            }

            if (double.IsInfinity(dv))
            {
                return ctx.Return(new LuaValue(dv), new LuaValue(0.0));
            }

            var intPart = Math.Truncate(dv);
            var fracPart = dv == intPart ? 0.0 : dv - intPart;
            return ctx.Return(ToIntOrFloat(intPart), new LuaValue(fracPart));
        }

        // math.max(x, ...)
        static NativeCallResult Max(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.max' (value expected)"); }

            var best = args[0];
            for (var i = 1; i < args.Length; i++)
            {
                if (!TryCompareLess(best, args[i], out var less))
                {
                    return ctx.Error($"attempt to compare {best.Type} with {args[i].Type}");
                }
                if (less) { best = args[i]; }
            }

            return ctx.Return(best);
        }

        // math.min(x, ...)
        static NativeCallResult Min(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.min' (value expected)"); }

            var best = args[0];
            for (var i = 1; i < args.Length; i++)
            {
                if (!TryCompareLess(args[i], best, out var less))
                {
                    return ctx.Error($"attempt to compare {args[i].Type} with {best.Type}");
                }
                if (less) { best = args[i]; }
            }

            return ctx.Return(best);
        }

        // math.tointeger(x) -> integer | nil
        static NativeCallResult ToInteger(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.tointeger' (value expected)"); }

            if (TryToExactInteger(args[0], out var iv))
            {
                return ctx.Return(new LuaValue(iv));
            }

            return ctx.Return(LuaValue.Nil);
        }

        // math.type(x) -> "integer" | "float" | nil
        static NativeCallResult MathType(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1) { return ctx.Error("bad argument #1 to 'math.type' (value expected)"); }

            if (args[0].IsInteger) { return ctx.Return(new LuaValue("integer")); }
            if (args[0].IsNumber) { return ctx.Return(new LuaValue("float")); }
            return ctx.Return(LuaValue.Nil);
        }

        // math.ult(m, n) — 符号なし 64-bit 整数比較
        static NativeCallResult Ult(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetIntArg(args[0], out var m))
            {
                return ctx.Error("bad argument #1 to 'math.ult' (integer expected)");
            }
            if (args.Length < 2 || !TryGetIntArg(args[1], out var n))
            {
                return ctx.Error("bad argument #2 to 'math.ult' (integer expected)");
            }

            return ctx.Return(LuaValue.FromBoolean(unchecked((ulong)m) < unchecked((ulong)n)));
        }

        static NativeCallResult Sqrt(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.sqrt' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Sqrt(x)));
        }

        static NativeCallResult Exp(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.exp' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Exp(x)));
        }

        // math.log(x [, base])
        static NativeCallResult Log(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x))
            {
                return ctx.Error("bad argument #1 to 'math.log' (number expected)");
            }

            if (args.Length < 2 || args[1].IsNil)
            {
                return ctx.Return(new LuaValue(Math.Log(x)));
            }

            if (!TryGetNumber(args[1], out var b))
            {
                return ctx.Error("bad argument #2 to 'math.log' (number expected)");
            }

            if (b == 10.0) { return ctx.Return(new LuaValue(Math.Log10(x))); }
            return ctx.Return(new LuaValue(Math.Log(x, b)));
        }

        static NativeCallResult Sin(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.sin' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Sin(x)));
        }

        static NativeCallResult Cos(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.cos' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Cos(x)));
        }

        static NativeCallResult Tan(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.tan' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Tan(x)));
        }

        static NativeCallResult Asin(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.asin' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Asin(x)));
        }

        static NativeCallResult Acos(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.acos' (number expected)"); }
            return ctx.Return(new LuaValue(Math.Acos(x)));
        }

        // math.atan(y [, x]) — Lua 5.3+ 仕様（x 省略時は 1 扱い）
        static NativeCallResult Atan(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var y))
            {
                return ctx.Error("bad argument #1 to 'math.atan' (number expected)");
            }

            if (args.Length < 2 || args[1].IsNil)
            {
                return ctx.Return(new LuaValue(Math.Atan(y)));
            }

            if (!TryGetNumber(args[1], out var x))
            {
                return ctx.Error("bad argument #2 to 'math.atan' (number expected)");
            }

            return ctx.Return(new LuaValue(Math.Atan2(y, x)));
        }

        static NativeCallResult Deg(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.deg' (number expected)"); }
            return ctx.Return(new LuaValue(x * RadToDeg));
        }

        static NativeCallResult Rad(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || !TryGetNumber(args[0], out var x)) { return ctx.Error("bad argument #1 to 'math.rad' (number expected)"); }
            return ctx.Return(new LuaValue(x * DegToRad));
        }

        // ============================================================
        // 変換・比較ヘルパ
        // ============================================================

        static LuaValue ToIntOrFloat(double d)
        {
            if (!double.IsNaN(d) && !double.IsInfinity(d)
                && d >= -9223372036854775808.0 && d < 9223372036854775808.0)
            {
                return new LuaValue((long)d);
            }
            return new LuaValue(d);
        }

        static bool TryGetNumber(LuaValue v, out double result)
        {
            if (v.TryGetDouble(out result)) { return true; }
            if (v.AsObject is string s && LuaNumberParser.TryParseLuaNumber(s, out var parsed) && parsed.TryGetDouble(out result))
            {
                return true;
            }
            result = 0.0;
            return false;
        }

        static bool TryGetIntArg(LuaValue v, out long result)
        {
            if (v.IsInteger) { result = v.AsInteger; return true; }
            if (v.IsNumber)
            {
                var d = v.AsNumber;
                if (!double.IsNaN(d) && !double.IsInfinity(d)
                    && d >= -9223372036854775808.0 && d < 9223372036854775808.0
                    && Math.Truncate(d) == d)
                {
                    result = (long)d;
                    return true;
                }
            }
            result = 0;
            return false;
        }

        static bool TryToExactInteger(LuaValue v, out long result)
        {
            if (TryGetIntArg(v, out result)) { return true; }
            if (v.AsObject is string s && LuaNumberParser.TryParseLuaNumber(s, out var parsed) && TryGetIntArg(parsed, out result))
            {
                return true;
            }

            result = 0;
            return false;
        }

        static bool TryCompareLess(LuaValue a, LuaValue b, out bool isLess)
        {
            if (a.IsInteger && b.IsInteger) { isLess = a.AsInteger < b.AsInteger; return true; }
            if (a.IsNumber && b.IsNumber) { isLess = a.AsNumber < b.AsNumber; return true; }
            if (a.IsInteger && b.IsNumber) { isLess = LuaValue.IntegerLessThanDouble(a.AsInteger, b.AsNumber); return true; }
            if (a.IsNumber && b.IsInteger) { isLess = LuaValue.DoubleLessThanInteger(a.AsNumber, b.AsInteger); return true; }
            if (a.AsObject is string s1 && b.AsObject is string s2)
            {
                isLess = LuaUtf8Bytes.CompareOrdinalBytes(s1, s2) < 0;
                return true;
            }

            isLess = false;
            return false;
        }

        // ============================================================
        // Lua 5.4/5.5 準拠 xoshiro256** 擬似乱数生成器（VM インスタンス単位）
        // ============================================================

        sealed class LuaRng
        {
            ulong _s0;
            ulong _s1;
            ulong _s2;
            ulong _s3;

            public LuaRng()
            {
                var (s1, s2) = GenerateDefaultSeeds();
                SetSeed(s1, s2);
            }

            public NativeCallResult RandomSeed(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                long s1;
                long s2;

                if (args.Length == 0 || (args[0].IsNil && (args.Length < 2 || args[1].IsNil)))
                {
                    (s1, s2) = GenerateDefaultSeeds();
                }
                else
                {
                    if (!TryGetIntArg(args[0], out s1))
                    {
                        return ctx.Error("bad argument #1 to 'math.randomseed' (integer expected)");
                    }

                    if (args.Length >= 2 && !args[1].IsNil)
                    {
                        if (!TryGetIntArg(args[1], out s2))
                        {
                            return ctx.Error("bad argument #2 to 'math.randomseed' (integer expected)");
                        }
                    }
                    else
                    {
                        s2 = 0;
                    }
                }

                SetSeed(s1, s2);
                return ctx.Return(new LuaValue(s1), new LuaValue(s2));
            }

            public NativeCallResult Random(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                if (args.Length == 0)
                {
                    // [0, 1) の一様浮動小数点数（53-bit 精度）
                    var d = (NextUInt64() >> 11) * (1.0 / (1UL << 53));
                    return ctx.Return(new LuaValue(d));
                }

                long low;
                long high;

                if (args.Length == 1)
                {
                    if (!TryGetIntArg(args[0], out high))
                    {
                        return ctx.Error("bad argument #1 to 'math.random' (integer expected)");
                    }

                    // Lua 5.4/5.5: math.random(0) は全 64-bit がランダムな整数を返す
                    if (high == 0)
                    {
                        return ctx.Return(new LuaValue(unchecked((long)NextUInt64())));
                    }

                    low = 1;
                }
                else if (args.Length == 2)
                {
                    if (!TryGetIntArg(args[0], out low))
                    {
                        return ctx.Error("bad argument #1 to 'math.random' (integer expected)");
                    }
                    if (!TryGetIntArg(args[1], out high))
                    {
                        return ctx.Error("bad argument #2 to 'math.random' (integer expected)");
                    }
                }
                else
                {
                    return ctx.Error("wrong number of arguments to 'math.random'");
                }

                if (low > high)
                {
                    return ctx.Error("bad argument #1 to 'math.random' (interval is empty)");
                }

                var span = unchecked((ulong)high - (ulong)low);
                // Lua 5.3 仕様: 区間幅が signed 64-bit 最大値 (maxinteger) を超える場合はエラー
                if (span > (ulong)long.MaxValue)
                {
                    return ctx.Error("bad argument #1 to 'math.random' (interval too large)");
                }
                var offset = NextRange(span);
                return ctx.Return(new LuaValue(unchecked((long)((ulong)low + offset))));
            }

            void SetSeed(long x, long y)
            {
                var state = unchecked((ulong)x ^ 0x9E3779B97F4A7C15UL);
                _s0 = SplitMix64(ref state);
                _s1 = SplitMix64(ref state);
                state = unchecked(state ^ (ulong)y);
                _s2 = SplitMix64(ref state);
                _s3 = SplitMix64(ref state);
                // ウォームアップ（Lua 5.4/5.5 lmathlib.c と同様に初期状態の偏りを除去）
                for (var i = 0; i < 16; i++) { _ = NextUInt64(); }
            }

            ulong NextUInt64()
            {
                var result = unchecked(RotLeft(unchecked(_s1 * 5UL), 7) * 9UL);
                var t = _s1 << 17;

                _s2 ^= _s0;
                _s3 ^= _s1;
                _s1 ^= _s2;
                _s0 ^= _s3;
                _s2 ^= t;
                _s3 = RotLeft(_s3, 45);

                return result;
            }

            // [0, range] の偏りのない一様乱数（Rejection Sampling）
            ulong NextRange(ulong range)
            {
                if (range == 0) { return 0; }
                if (range == ulong.MaxValue) { return NextUInt64(); }

                var bound = range + 1UL;
                var limit = ulong.MaxValue - (ulong.MaxValue % bound);
                ulong v;
                do
                {
                    v = NextUInt64();
                } while (v >= limit);
                return v % bound;
            }

            static (long S1, long S2) GenerateDefaultSeeds()
            {
                var bytes = Guid.NewGuid().ToByteArray();
                var s1 = BitConverter.ToInt64(bytes, 0);
                var s2 = BitConverter.ToInt64(bytes, 8);
                return (s1, s2);
            }

            static ulong SplitMix64(ref ulong x)
            {
                var z = unchecked(x += 0x9E3779B97F4A7C15UL);
                z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
                z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
                return z ^ (z >> 31);
            }

            static ulong RotLeft(ulong x, int k)
                => (x << k) | (x >> (64 - k));
        }
    }
}
