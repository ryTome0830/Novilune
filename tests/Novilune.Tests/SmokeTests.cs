using System.Runtime.CompilerServices;
using Novilune;
using Xunit;

namespace Novilune.Tests
{
    public sealed class LuaValueTests
    {
        [Fact]
        public void LuaValueIsExactly16BytesOn64Bit()
        {
            if (System.IntPtr.Size == 8)
            {
                Assert.Equal(16, Unsafe.SizeOf<LuaValue>());
            }
        }

        [Fact]
        public void DefaultValueIsNilAndFalsy()
        {
            LuaValue v = default;
            Assert.True(v.IsNil);
            Assert.Equal(LuaType.Nil, v.Type);
            Assert.False(v.IsTruthy);
            Assert.True(v.LuaEquals(LuaValue.Nil));
        }

        [Fact]
        public void PrimitivesPreserveFullValuesAndLuaTruthiness()
        {
            LuaValue zero = new(0L);
            LuaValue max = new(long.MaxValue);
            LuaValue min = new(long.MinValue);
            LuaValue zeroFloat = new(0.0);
            LuaValue pi = new(3.141592653589793);
            var bTrue = LuaValue.FromBoolean(true);
            var bFalse = LuaValue.FromBoolean(false);

            Assert.True(zero.IsInteger);
            Assert.Equal(0L, zero.AsInteger);
            Assert.True(zero.IsTruthy); // 0 is truthy in Lua!

            Assert.Equal(long.MaxValue, max.AsInteger);
            Assert.Equal(long.MinValue, min.AsInteger);

            Assert.True(zeroFloat.IsNumber);
            Assert.True(zeroFloat.IsTruthy); // 0.0 is truthy in Lua!
            Assert.Equal(3.141592653589793, pi.AsNumber);

            Assert.True(bTrue.IsBoolean);
            Assert.True(bTrue.AsBoolean);
            Assert.True(bTrue.IsTruthy);

            Assert.True(bFalse.IsBoolean);
            Assert.False(bFalse.AsBoolean);
            Assert.False(bFalse.IsTruthy);
        }

        [Fact]
        public void LuaCrossTypeNumericEqualityIsExact()
        {
            Assert.True(new LuaValue(42L).LuaEquals(new LuaValue(42.0)));
            Assert.True(new LuaValue(0L).LuaEquals(new LuaValue(-0.0)));
            Assert.False(new LuaValue(42L).LuaEquals(new LuaValue(42.5)));

            // Precision boundary: (2^53 + 1) != (double)(2^53)
            var two53 = 1L << 53;
            Assert.True(new LuaValue(two53).LuaEquals(new LuaValue((double)two53)));
            Assert.False(new LuaValue(two53 + 1).LuaEquals(new LuaValue((double)two53)));

            // Boundary: long.MaxValue (2^63 - 1) != 2^63 as double
            Assert.False(new LuaValue(long.MaxValue).LuaEquals(new LuaValue(9223372036854775808.0)));
            Assert.True(new LuaValue(long.MinValue).LuaEquals(new LuaValue(-9223372036854775808.0)));

            // NaN != NaN
            Assert.False(new LuaValue(double.NaN).LuaEquals(new LuaValue(double.NaN)));
        }
    }
}
