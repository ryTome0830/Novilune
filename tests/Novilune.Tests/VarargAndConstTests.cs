using System;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class VarargAndConstTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, ReadOnlySpan<LuaValue> args = default, LuaCompileOptions? options = null)
        {
            var proto = LuaCompiler.Compile(source, "vararg_const_test.lua", options);
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto, args);
            return (res, vm);
        }

        [Fact]
        public void VarargBasicExpansionForwardingTableAndTruncationWork()
        {
            const string src = @"
                local function collect(first, ...)
                    local a, b, c = ...
                    local packed = { 100, ... }
                    local count = select('#', ...)
                    local single = (...)
                    return first, a, b, c, #packed, packed[1], packed[2], packed[3], count, single
                end

                return collect(1, 20, 30)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10, res.ResultCount);
            Assert.Equal(1L, vm.GetResult(0).AsInteger);
            Assert.Equal(20L, vm.GetResult(1).AsInteger);
            Assert.Equal(30L, vm.GetResult(2).AsInteger);
            Assert.True(vm.GetResult(3).IsNil);
            Assert.Equal(3L, vm.GetResult(4).AsInteger);
            Assert.Equal(100L, vm.GetResult(5).AsInteger);
            Assert.Equal(20L, vm.GetResult(6).AsInteger);
            Assert.Equal(30L, vm.GetResult(7).AsInteger);
            Assert.Equal(2L, vm.GetResult(8).AsInteger);
            Assert.Equal(20L, vm.GetResult(9).AsInteger);
        }

        [Fact]
        public void VarargReturnAndZeroArgsWork()
        {
            const string src = @"
                local function pass(...)
                    return ...
                end

                local function prepend(head, ...)
                    return head, ...
                end

                local function countZero(a, ...)
                    return a, select('#', ...), #{ ... }
                end

                local r1, r2, r3 = pass(7, 8, 9)
                local p1, p2, p3 = prepend('x', 1, 2)
                local z1, z2, z3 = countZero(42)
                local emptyCount = select('#', pass())
                return r1, r2, r3, p1, p2, p3, z1, z2, z3, emptyCount
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(7L, vm.GetResult(0).AsInteger);
            Assert.Equal(8L, vm.GetResult(1).AsInteger);
            Assert.Equal(9L, vm.GetResult(2).AsInteger);
            Assert.Equal("x", vm.GetResult(3).AsObject);
            Assert.Equal(1L, vm.GetResult(4).AsInteger);
            Assert.Equal(2L, vm.GetResult(5).AsInteger);
            Assert.Equal(42L, vm.GetResult(6).AsInteger);
            Assert.Equal(0L, vm.GetResult(7).AsInteger);
            Assert.Equal(0L, vm.GetResult(8).AsInteger);
            Assert.Equal(0L, vm.GetResult(9).AsInteger);
        }

        [Fact]
        public void VarargTailCallWorksWithoutStackGrowth()
        {
            const string src = @"
                local function sumTail(acc, ...)
                    local n = select('#', ...)
                    if n == 0 then
                        return acc
                    end
                    local head = (...)
                    return sumTail(acc + head, select(2, ...))
                end

                return sumTail(0, 10, 20, 30, 40)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(100L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void RootChunkReceivesVarargsFromExecute()
        {
            const string src = @"
                local a, b, c = ...
                return select('#', ...), a + b, c
            ";

            var args = new[]
            {
                new LuaValue(15L),
                new LuaValue(27L),
                new LuaValue("novilune"),
            };

            var (res, vm) = RunLua(src, args);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(3L, vm.GetResult(0).AsInteger);
            Assert.Equal(42L, vm.GetResult(1).AsInteger);
            Assert.Equal("novilune", vm.GetResult(2).AsObject);
        }

        [Fact]
        public void NamedVarargTablePopulatesElementsAndCountAndWorksOnMethods()
        {
            const string src = @"
                local function sumWithBias(bias, ...args)
                    local total = bias
                    for i, v in ipairs(args) do
                        total = total + v
                    end
                    return total, args.n, #args, args[1], args[3]
                end

                local function withHoles(...args)
                    return args.n, args[1], args[2], args[3]
                end

                local obj = { scale = 10 }
                function obj:scaledSum(...nums)
                    local s = 0
                    for i = 1, nums.n do
                        s = s + nums[i]
                    end
                    return s * self.scale
                end

                local t, n, len, a1, a3 = sumWithBias(5, 10, 20, 30)
                local hn, h1, h2, h3 = withHoles(1, nil, 3)
                local ms = obj:scaledSum(2, 3, 4)
                return t, n, len, a1, a3, hn, h1, h2, h3, ms
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(65L, vm.GetResult(0).AsInteger);
            Assert.Equal(3L, vm.GetResult(1).AsInteger);
            Assert.Equal(3L, vm.GetResult(2).AsInteger);
            Assert.Equal(10L, vm.GetResult(3).AsInteger);
            Assert.Equal(30L, vm.GetResult(4).AsInteger);
            Assert.Equal(3L, vm.GetResult(5).AsInteger);
            Assert.Equal(1L, vm.GetResult(6).AsInteger);
            Assert.True(vm.GetResult(7).IsNil);
            Assert.Equal(3L, vm.GetResult(8).AsInteger);
            Assert.Equal(90L, vm.GetResult(9).AsInteger);
        }

        [Fact]
        public void NamedVarargVariableIsReadOnlyEvenInClosure()
        {
            const string directSrc = @"
                local function f(...args)
                    args = {}
                end
            ";
            var ex1 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(directSrc));
            Assert.Contains("read-only", ex1.Message);

            const string closureSrc = @"
                local function f(...args)
                    return function()
                        args = nil
                    end
                end
            ";
            var ex2 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(closureSrc));
            Assert.Contains("read-only", ex2.Message);
        }

        [Fact]
        public void VarargOutsideVarargFunctionIsCompileError()
        {
            const string src = @"
                local function f(a, b)
                    return ...
                end
            ";

            var ex = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(src));
            Assert.Contains("...", ex.Message);
        }

        [Fact]
        public void ConstLocalAllowsReadsAndTableMutationButBlocksReassignment()
        {
            const string okSrc = @"
                local x <const> = 42
                local <const> a, b = 10, 20
                local t <const> = { v = 1 }
                t.v = 99
                local function reader()
                    return x + a + b + t.v
                end
                return reader()
            ";

            var (res, vm) = RunLua(okSrc);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(171L, vm.GetResult(0).AsInteger);

            const string directReassign = @"
                local x <const> = 1
                x = 2
            ";
            var ex1 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(directReassign));
            Assert.Contains("read-only", ex1.Message);

            const string closureReassign = @"
                local x <const> = 1
                local function f()
                    x = 2
                end
            ";
            var ex2 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(closureReassign));
            Assert.Contains("read-only", ex2.Message);

            const string prefixReassign = @"
                local <const> a, b = 1, 2
                b = 3
            ";
            var ex3 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(prefixReassign));
            Assert.Contains("read-only", ex3.Message);
        }

        [Fact]
        public void ConstGlobalInitializesOnceAndBlocksLaterAssignment()
        {
            const string okSrc = @"
                global PI <const> = 3.14
                global <const> MAX_HP, MAX_MP = 100, 50
                local function total()
                    return MAX_HP + MAX_MP
                end
                return PI, total()
            ";

            var (res, vm) = RunLua(okSrc);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(3.14, vm.GetResult(0).AsNumber, 6);
            Assert.Equal(150L, vm.GetResult(1).AsInteger);

            const string badDirect = @"
                global PI <const> = 3.14
                PI = 4
            ";
            var ex1 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(badDirect));
            Assert.Contains("read-only", ex1.Message);

            const string badInClosure = @"
                global <const> LIMIT = 10
                local function mutate()
                    LIMIT = 20
                end
            ";
            var ex2 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(badInClosure));
            Assert.Contains("read-only", ex2.Message);
        }

        [Fact]
        public void CloseAttributeAndUnknownAttributeThrowClearCompileErrors()
        {
            var exCloseLocal = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local f <close> = nil"));
            Assert.Contains("<close>", exCloseLocal.Message);

            var exCloseGlobal = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("global f <close> = nil"));
            Assert.Contains("<close>", exCloseGlobal.Message);

            var exUnknown = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local x <readonly> = 1"));
            Assert.Contains("<readonly>", exUnknown.Message);
        }
    }
}
