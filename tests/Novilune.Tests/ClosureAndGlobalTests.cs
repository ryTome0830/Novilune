using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class ClosureAndGlobalTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, LuaCompileOptions? options = null, LuaTable? globals = null)
        {
            var proto = LuaCompiler.Compile(source, "closure_test.lua", options);
            NoviluneVM vm = new(globals: globals);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void ClosuresPreserveIndependentClosedUpvalues()
        {
            const string src = @"
                local function make_counter(start)
                    local count = start
                    return function()
                        count = count + 1
                        return count
                    end
                end

                local c1 = make_counter(0)
                local c2 = make_counter(100)
                return c1(), c1(), c2(), c1(), c2()
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(1L, vm.GetResult(0).AsInteger);
            Assert.Equal(2L, vm.GetResult(1).AsInteger);
            Assert.Equal(101L, vm.GetResult(2).AsInteger);
            Assert.Equal(3L, vm.GetResult(3).AsInteger);
            Assert.Equal(102L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void SiblingClosuresShareTheSameUpvalueInstance()
        {
            const string src = @"
                local function make_box(initial)
                    local value = initial
                    local function get() return value end
                    local function add(n) value = value + n end
                    return get, add
                end

                local get, add = make_box(10)
                add(5)
                local a = get()
                add(20)
                local b = get()
                return a, b
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(15L, vm.GetResult(0).AsInteger);
            Assert.Equal(35L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void MultiLevelNestedClosuresChainUpvaluesAcrossFrames()
        {
            const string src = @"
                local function outer(a)
                    return function(b)
                        return function(c)
                            return a + b + c
                        end
                    end
                end

                return outer(100)(20)(3)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(123L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void ForLoopClosuresCaptureDistinctValuesPerIteration()
        {
            const string src = @"
                local funcs = {}
                for i = 1, 4 do
                    funcs[i] = function()
                        return i * 10
                    end
                end
                return funcs[1](), funcs[2](), funcs[3](), funcs[4]()
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(20L, vm.GetResult(1).AsInteger);
            Assert.Equal(30L, vm.GetResult(2).AsInteger);
            Assert.Equal(40L, vm.GetResult(3).AsInteger);
        }

        [Fact]
        public void MutualRecursionWorksViaSharedUpvalues()
        {
            const string src = @"
                local is_even, is_odd
                is_even = function(n)
                    if n == 0 then return true end
                    return is_odd(n - 1)
                end
                is_odd = function(n)
                    if n == 0 then return false end
                    return is_even(n - 1)
                end
                return is_even(10), is_odd(10), is_even(7), is_odd(7)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.False(vm.GetResult(1).AsBoolean);
            Assert.False(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);
        }

        [Fact]
        public void GlobalsInteractWithHostInjectedEnvAcrossNestedClosures()
        {
            LuaTable flags = new();
            flags.TryRawSet(new LuaValue("affection"), new LuaValue(5L));

            LuaTable globals = new();
            globals.TryRawSet(new LuaValue("flags"), new LuaValue(flags));

            const string src = @"
                function run_event()
                    local function boost(delta)
                        flags.affection = flags.affection + delta
                    end
                    boost(3)
                    boost(2)
                    return flags.affection
                end

                result_global = run_event()
                return result_global
            ";

            var (res, vm) = RunLua(src, globals: globals);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(10L, flags.RawGet(new LuaValue("affection")).AsInteger);
            Assert.Equal(10L, vm.Globals.RawGet(new LuaValue("result_global")).AsInteger);
        }

        [Fact]
        public void Lua55GlobalDeclarationsAndStrictModePreventTypos()
        {
            const string validSrc = @"
                global none
                global flags, counter = { score = 10 }, 1
                global function add_score(n)
                    flags.score = flags.score + n
                    counter = counter + 1
                end

                do
                    global *
                    temp_global = 99
                end

                add_score(5)
                return flags.score, counter
            ";

            var (res, vm) = RunLua(validSrc);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(15L, vm.GetResult(0).AsInteger);
            Assert.Equal(2L, vm.GetResult(1).AsInteger);
            Assert.Equal(99L, vm.Globals.RawGet(new LuaValue("temp_global")).AsInteger);

            // Undeclared global under `global none` must fail at compile time
            var ex = Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("global none\nflogs = 1", "typo.lua"));
            Assert.Contains("flogs", ex.Message);

            // Strict mode via LuaCompileOptions with PredeclaredGlobals
            LuaCompileOptions strictOpts = new()
            {
                DefaultGlobalMode = LuaGlobalMode.Strict,
                PredeclaredGlobals = new[] { "flags" },
            };
            LuaTable hostGlobals = new();
            LuaTable hostFlags = new();
            hostFlags.TryRawSet(new LuaValue("ok"), LuaValue.True);
            hostGlobals.TryRawSet(new LuaValue("flags"), new LuaValue(hostFlags));

            var (strictRes, strictVm) = RunLua("return flags.ok", strictOpts, hostGlobals);
            Assert.True(strictRes.IsSuccess, strictRes.ErrorMessage);
            Assert.True(strictVm.GetResult(0).AsBoolean);

            Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("return unknown_sym", "strict.lua", strictOpts));

            // Context-sensitive: `local global = 42` still works as a normal identifier
            var (identRes, identVm) = RunLua("local global = 42; return global");
            Assert.True(identRes.IsSuccess, identRes.ErrorMessage);
            Assert.Equal(42L, identVm.GetResult(0).AsInteger);
        }

        [Fact]
        public void ClosureCannotMutateReadOnlyForLoopVariable()
        {
            const string src = @"
                for i = 1, 3 do
                    local f = function() i = 99 end
                    f()
                end
            ";

            var ex = Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile(src, "for_ro_upval.lua"));
            Assert.Contains("read-only", ex.Message);
        }
    }
}
