using System.Text;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class TableCompilerEndToEndTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, int maxCallDepth = 256)
        {
            var proto = LuaCompiler.Compile(source, "table_test.lua");
            NoviluneVM vm = new(maxCallDepth: maxCallDepth);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void TableConstructorsPositionalNamedIndexedAndMultiReturn()
        {
            const string src = @"
                local function pair()
                    return 20, 30
                end

                local t1 = { 10, pair() }
                local t2 = { 10, (pair()) }
                local t3 = { name = 'alice'; ['hp'] = 100, [1 + 1] = 200, }

                return #t1, t1[1], t1[2], t1[3], #t2, t2[3], t3.name, t3.hp, t3[2]
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(3L, vm.GetResult(0).AsInteger);
            Assert.Equal(10L, vm.GetResult(1).AsInteger);
            Assert.Equal(20L, vm.GetResult(2).AsInteger);
            Assert.Equal(30L, vm.GetResult(3).AsInteger);
            Assert.Equal(2L, vm.GetResult(4).AsInteger);
            Assert.True(vm.GetResult(5).IsNil);
            Assert.Equal("alice", vm.GetResult(6).AsObject);
            Assert.Equal(100L, vm.GetResult(7).AsInteger);
            Assert.Equal(200L, vm.GetResult(8).AsInteger);
        }

        [Fact]
        public void TableConstructorFlushesSetListAcrossMultipleBatches()
        {
            // Build a 120-element table literal (> 2 * FieldsPerFlush = 100)
            StringBuilder sb = new("local t = {");
            for (var i = 1; i <= 120; i++)
            {
                if (i > 1) { sb.Append(','); }
                sb.Append(i);
            }
            sb.Append("}\nreturn #t, t[1], t[50], t[51], t[120]");

            var (res, vm) = RunLua(sb.ToString());
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(120L, vm.GetResult(0).AsInteger);
            Assert.Equal(1L, vm.GetResult(1).AsInteger);
            Assert.Equal(50L, vm.GetResult(2).AsInteger);
            Assert.Equal(51L, vm.GetResult(3).AsInteger);
            Assert.Equal(120L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void NestedFieldIndexAccessAndSwapSafeMultiAssign()
        {
            const string src = @"
                local state = {
                    flags = { a = 1, b = 2 },
                    arr = { 10, 20 },
                }
                state.flags.a, state.flags.b = state.flags.b, state.flags.a

                local i = 1
                state.arr[i], i = 99, 2

                return state.flags.a, state.flags.b, state.arr[1], state.arr[2], i
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(2L, vm.GetResult(0).AsInteger);
            Assert.Equal(1L, vm.GetResult(1).AsInteger);
            Assert.Equal(99L, vm.GetResult(2).AsInteger);
            Assert.Equal(20L, vm.GetResult(3).AsInteger);
            Assert.Equal(2L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void MethodDefinitionsChainedCallsTailCallsAndOmittedParens()
        {
            const string src = @"
                local counter = { value = 0 }
                function counter:add(n)
                    self.value = self.value + n
                    return self
                end

                function counter:countdown(n)
                    if n == 0 then
                        return self.value
                    end
                    self.value = self.value + 1
                    return self:countdown(n - 1)
                end

                local function menu(opts)
                    return opts.id .. ':' .. opts.cost
                end

                local speaker = { prefix = 'alice:' }
                function speaker:say(key)
                    return self.prefix .. key
                end

                counter:add(3):add(7)
                local total = counter:countdown(500)
                local choice = menu { id = 'wake', cost = 5 }
                local line = speaker:say 'ch01.001'
                return total, choice, line
            ";

            // MaxCallDepth = 4 proves `return self:countdown(n - 1)` compiles to TailCall!
            var (res, vm) = RunLua(src, maxCallDepth: 4);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(510L, vm.GetResult(0).AsInteger);
            Assert.Equal("wake:5", vm.GetResult(1).AsObject);
            Assert.Equal("alice:ch01.001", vm.GetResult(2).AsObject);
        }

        [Fact]
        public void LengthAndConcatenationFollowLua55Semantics()
        {
            const string src = @"
                local s = 'a' .. 'b' .. 'c'
                local mixed = 'n=' .. 1 + 2         -- '+' (9) > '..' (8) -> 'n=3'
                local eq = ('n=' .. 1 + 2 == 'n=3') -- '..' (8) > '==' (3) -> true
                local asciiLen = #'hello'
                local utf8Len = #'日本語'            -- 9 UTF-8 bytes
                return s, mixed, eq, asciiLen, utf8Len
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("abc", vm.GetResult(0).AsObject);
            Assert.Equal("n=3", vm.GetResult(1).AsObject);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.Equal(5L, vm.GetResult(3).AsInteger);
            Assert.Equal(9L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void InvalidTableOperationsFaultCleanly()
        {
            var (nilIndex, _) = RunLua("local t = nil; return t.x");
            Assert.Equal(VmStatus.Faulted, nilIndex.Status);

            var (nilKey, _) = RunLua("local t = {}; t[nil] = 1");
            Assert.Equal(VmStatus.Faulted, nilKey.Status);

            var (nanKey, _) = RunLua("local t = {}; t[0 / 0] = 1");
            Assert.Equal(VmStatus.Faulted, nanKey.Status);
        }
    }
}
