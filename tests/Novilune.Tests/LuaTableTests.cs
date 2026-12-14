using System;
using Novilune;
using Xunit;

namespace Novilune.Tests
{
    public sealed class LuaTableTests
    {
        [Fact]
        public void ArrayPartAndHashPartCoexistCleanly()
        {
            LuaTable t = new();
            Assert.Equal(0L, t.RawLength());

            Assert.True(t.TryRawSet(new LuaValue(1L), new LuaValue(10L)));
            Assert.True(t.TryRawSet(new LuaValue(2L), new LuaValue(20L)));
            Assert.True(t.TryRawSet(new LuaValue("name"), new LuaValue("alice")));

            Assert.Equal(10L, t.RawGet(new LuaValue(1L)).AsInteger);
            Assert.Equal(10L, t.RawGet(new LuaValue(1.0)).AsInteger); // float 1.0 == int 1
            Assert.Equal(20L, t.RawGetInt(2).AsInteger);
            Assert.Equal("alice", t.RawGet(new LuaValue("name")).AsObject);
            Assert.True(t.RawGet(new LuaValue("missing")).IsNil);
            Assert.Equal(2L, t.RawLength());
        }

        [Fact]
        public void RejectsNilAndNaNKeysAndDeletesOnNilValue()
        {
            LuaTable t = new();
            Assert.False(t.TryRawSet(LuaValue.Nil, new LuaValue(1L)));
            Assert.False(t.TryRawSet(new LuaValue(double.NaN), new LuaValue(1L)));

            Assert.True(t.TryRawSet(new LuaValue("k"), new LuaValue(42L)));
            Assert.Equal(1, t.HashCount);

            Assert.True(t.TryRawSet(new LuaValue("k"), LuaValue.Nil));
            Assert.Equal(0, t.HashCount);
            Assert.True(t.RawGet(new LuaValue("k")).IsNil);
        }

        [Fact]
        public void MigratesHashIntegerKeysIntoArrayOnGrowth()
        {
            LuaTable t = new();
            // Key 3 goes into hash initially (array is empty)
            Assert.True(t.TryRawSet(new LuaValue(3L), new LuaValue(300L)));
            Assert.Equal(1, t.HashCount);
            Assert.Equal(0L, t.RawLength());

            // Filling 1 and 2 grows array to 4 and migrates key 3 out of hash into array
            Assert.True(t.TryRawSet(new LuaValue(1L), new LuaValue(100L)));
            Assert.True(t.TryRawSet(new LuaValue(2L), new LuaValue(200L)));
            Assert.Equal(0, t.HashCount);
            Assert.Equal(3L, t.RawLength());
            Assert.Equal(300L, t.RawGetInt(3).AsInteger);
        }

        [Fact]
        public void RawLengthHandlesFullArrayTrailingNilsAndHashContinuation()
        {
            // Array with trailing nils
            LuaTable t1 = new(arrayCapacity: 8);
            t1.RawSetInt(1, new LuaValue(1L));
            t1.RawSetInt(2, new LuaValue(2L));
            t1.RawSetInt(3, new LuaValue(3L));
            Assert.Equal(3L, t1.RawLength());

            // Deleting last element shrinks border
            t1.RawSetInt(3, LuaValue.Nil);
            Assert.Equal(2L, t1.RawLength());

            // Continuation from full array into hash (e.g., pre-populated out-of-order)
            LuaTable t2 = new(arrayCapacity: 2);
            t2.RawSetInt(1, new LuaValue(10L));
            t2.RawSetInt(2, new LuaValue(20L));
            // Bypass sequential growth by setting 4 then 3 into hash
            Assert.True(t2.TryRawSet(new LuaValue(4.0), new LuaValue(40L))); // integral double normalized
            Assert.True(t2.TryRawSet(new LuaValue(3L), new LuaValue(30L)));
            Assert.Equal(4L, t2.RawLength());
            Assert.Equal(40L, t2.RawGetInt(4).AsInteger);
        }

        [Fact]
        public void CopyRangeToSupportsFastArrayAndHybridSpanCopyWithZeroAllocation()
        {
            LuaTable t = new(arrayCapacity: 4);
            t.RawSetInt(1, new LuaValue(10L));
            t.RawSetInt(2, new LuaValue(20L));
            t.RawSetInt(3, new LuaValue(30L));
            t.RawSetInt(4, new LuaValue(40L));

            var dst = new LuaValue[3];
            // Warmup
            t.CopyRangeTo(2, 3, dst);

            var before = GC.GetAllocatedBytesForCurrentThread();
            t.CopyRangeTo(2, 3, dst);
            var after = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(0L, after - before);
            Assert.Equal(20L, dst[0].AsInteger);
            Assert.Equal(30L, dst[1].AsInteger);
            Assert.Equal(40L, dst[2].AsInteger);
        }
    }
}
