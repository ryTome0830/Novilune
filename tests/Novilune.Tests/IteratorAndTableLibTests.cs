using System;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class IteratorAndTableLibTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLuaWithStdLib(string source)
        {
            var proto = LuaCompiler.Compile(source, "stdlib_test.lua");
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void IPairsIteratesSequentialElementsSupportsBreakAndClosureCapture()
        {
            const string src = @"
                local arr = { 10, 20, 30, 40 }
                local sum = 0
                local funcs = {}
                for i, v in ipairs(arr) do
                    sum = sum + i * v
                    funcs[i] = function() return i + v end
                    if i == 3 then
                        break
                    end
                end
                return sum, funcs[1](), funcs[2](), funcs[3]()
            ";

            var (res, vm) = RunLuaWithStdLib(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            // 1*10 + 2*20 + 3*30 = 140
            Assert.Equal(140L, vm.GetResult(0).AsInteger);
            Assert.Equal(11L, vm.GetResult(1).AsInteger);
            Assert.Equal(22L, vm.GetResult(2).AsInteger);
            Assert.Equal(33L, vm.GetResult(3).AsInteger);
        }

        [Fact]
        public void PairsIteratesBothArrayAndHashParts()
        {
            const string src = @"
                local t = { 10, 20, a = 100, b = 200 }
                local count = 0
                local sum = 0
                for k, v in pairs(t) do
                    count = count + 1
                    sum = sum + v
                end
                return count, sum
            ";

            var (res, vm) = RunLuaWithStdLib(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(4L, vm.GetResult(0).AsInteger);
            Assert.Equal(330L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void CustomLuaClosureIteratorWorksInGenericFor()
        {
            const string src = @"
                local function squares(limit)
                    local i = 0
                    return function()
                        i = i + 1
                        if i <= limit then
                            return i, i * i
                        end
                    end
                end

                local sumIdx = 0
                local sumSq = 0
                for k, sq in squares(4) do
                    sumIdx = sumIdx + k
                    sumSq = sumSq + sq
                end
                return sumIdx, sumSq
            ";

            var (res, vm) = RunLuaWithStdLib(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger); // 1+2+3+4
            Assert.Equal(30L, vm.GetResult(1).AsInteger); // 1+4+9+16
        }

        [Fact]
        public void TableLibraryOperationsWorkEndToEnd()
        {
            const string src = @"
                local t = table.create(4, 2)
                table.insert(t, 30)
                table.insert(t, 10)
                table.insert(t, 2, 20) -- { 30, 20, 10 }
                local removed = table.remove(t, 2) -- removes 20 -> { 30, 10 }
                table.insert(t, 25)
                table.sort(t) -- { 10, 25, 30 }

                local a, b, c = table.unpack(t)
                local packed = table.pack(a, b, c)
                local joined = table.concat(t, '-')

                -- Overlapping move right within same table: {1,2,3,4} -> {1,1,2,3}
                local m = { 1, 2, 3, 4 }
                table.move(m, 1, 3, 2)
                local moved = table.concat(m, ',')

                return removed, a, b, c, packed.n, joined, moved
            ";

            var (res, vm) = RunLuaWithStdLib(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(20L, vm.GetResult(0).AsInteger);
            Assert.Equal(10L, vm.GetResult(1).AsInteger);
            Assert.Equal(25L, vm.GetResult(2).AsInteger);
            Assert.Equal(30L, vm.GetResult(3).AsInteger);
            Assert.Equal(3L, vm.GetResult(4).AsInteger);
            Assert.Equal("10-25-30", vm.GetResult(5).AsObject);
            Assert.Equal("1,1,2,3", vm.GetResult(6).AsObject);
        }

        [Fact]
        public void BaseLibraryHelpersWork()
        {
            const string src = @"
                local t = { x = 1 }
                local mt = { tag = 'custom' }
                setmetatable(t, mt)

                local tNum = type(42)
                local tTbl = type(t)
                local s = tostring(123)
                local n1 = tonumber('456')
                local n2 = tonumber('ff', 16)
                local cnt = select('#', 10, 20, 30)
                local s2 = select(2, 10, 20, 30)
                local ok = assert(true, 'should not fail')
                local gotMt = getmetatable(t).tag
                local eq = rawequal(1, 1.0)
                return tNum, tTbl, s, n1, n2, cnt, s2, ok, gotMt, eq
            ";

            var (res, vm) = RunLuaWithStdLib(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("number", vm.GetResult(0).AsObject);
            Assert.Equal("table", vm.GetResult(1).AsObject);
            Assert.Equal("123", vm.GetResult(2).AsObject);
            Assert.Equal(456L, vm.GetResult(3).AsInteger);
            Assert.Equal(255L, vm.GetResult(4).AsInteger);
            Assert.Equal(3L, vm.GetResult(5).AsInteger);
            Assert.Equal(20L, vm.GetResult(6).AsInteger);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.Equal("custom", vm.GetResult(8).AsObject);
            Assert.True(vm.GetResult(9).AsBoolean);
        }

        [Fact]
        public void IPairsAndTableUnpackRunWithZeroAllocation()
        {
            const string src = @"
                local function run(arr)
                    local s = 0
                    for i, v in ipairs(arr) do
                        s = s + v
                    end
                    local a, b = table.unpack(arr, 1, 2)
                    return s + a + b
                end
                return run
            ";

            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var root = LuaCompiler.Compile(src, "zero_alloc_iter.lua");
            Assert.True(vm.Execute(root).IsSuccess);
            var runFn = (LuaClosure)vm.GetResult(0).AsObject!;

            LuaTable arr = new(arrayCapacity: 4);
            arr.RawSetInt(1, new LuaValue(10L));
            arr.RawSetInt(2, new LuaValue(20L));
            arr.RawSetInt(3, new LuaValue(30L));
            arr.RawSetInt(4, new LuaValue(40L));
            LuaValue[] args = { new LuaValue(arr) };

            // Warmup JIT
            Assert.True(vm.Execute(runFn, args).IsSuccess);
            Assert.Equal(130L, vm.GetResult(0).AsInteger);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var res = vm.Execute(runFn, args);
            var after = GC.GetAllocatedBytesForCurrentThread();

            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(130L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, after - before);
        }
    }
}
