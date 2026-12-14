using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class CoroutineLibraryTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, int instructionBudget = 1_000_000)
        {
            var proto = LuaCompiler.Compile(source, "coroutine_test.lua");
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void CoroutineCreateResumeYieldAndStatusWorkBidirectionally()
        {
            const string src = @"
                local co = coroutine.create(function(a, b)
                    local r1, r2 = coroutine.yield(a + b, a * b)
                    return r1 .. ':' .. r2, coroutine.status(coroutine.running())
                end)

                local t = type(co)
                local s0 = coroutine.status(co)
                local ok1, y1, y2 = coroutine.resume(co, 6, 7)
                local s1 = coroutine.status(co)
                local ok2, f1, f2 = coroutine.resume(co, 'hello', 'world')
                local s2 = coroutine.status(co)
                local ok3, err3 = coroutine.resume(co)

                return t, s0, ok1, y1, y2, s1, ok2, f1, f2, s2, ok3, err3
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("thread", vm.GetResult(0).AsObject);
            Assert.Equal("suspended", vm.GetResult(1).AsObject);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.Equal(13L, vm.GetResult(3).AsInteger);
            Assert.Equal(42L, vm.GetResult(4).AsInteger);
            Assert.Equal("suspended", vm.GetResult(5).AsObject);
            Assert.True(vm.GetResult(6).AsBoolean);
            Assert.Equal("hello:world", vm.GetResult(7).AsObject);
            Assert.Equal("running", vm.GetResult(8).AsObject);
            Assert.Equal("dead", vm.GetResult(9).AsObject);
            Assert.False(vm.GetResult(10).AsBoolean);
            Assert.Contains("dead coroutine", (string)vm.GetResult(11).AsObject!);
        }

        [Fact]
        public void CoroutineSharesLiveOpenUpvaluesWithParentThread()
        {
            const string src = @"
                local x = 0
                local co = coroutine.create(function()
                    x = x + 1
                    coroutine.yield(x)
                    x = x + 5
                    return x
                end)

                local ok1, a = coroutine.resume(co)
                local mid = x
                x = 100
                local ok2, b = coroutine.resume(co)
                local fin = x

                return ok1, a, mid, ok2, b, fin
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Equal(1L, vm.GetResult(1).AsInteger);
            Assert.Equal(1L, vm.GetResult(2).AsInteger);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.Equal(105L, vm.GetResult(4).AsInteger);
            Assert.Equal(105L, vm.GetResult(5).AsInteger);
        }

        [Fact]
        public void NestedCoroutinesTrackRunningNormalAndIsYieldable()
        {
            const string src = @"
                local mainThread, isMainAtRoot = coroutine.running()
                local rootYieldable = coroutine.isyieldable()
                local co1StatusInsideCo2
                local co2IsMain
                local co2Yieldable
                local metaYieldable

                local mtObj = setmetatable({}, {
                    __tostring = function()
                        metaYieldable = coroutine.isyieldable()
                        return 'mt'
                    end
                })

                local co1
                co1 = coroutine.create(function()
                    local co2 = coroutine.create(function()
                        local cur, isMain = coroutine.running()
                        co2IsMain = isMain
                        co2Yieldable = coroutine.isyieldable()
                        co1StatusInsideCo2 = coroutine.status(co1)
                        local _ = tostring(mtObj)
                        return coroutine.yield('from_co2')
                    end)
                    local okA, vA = coroutine.resume(co2)
                    coroutine.yield('co1_saw_' .. vA)
                    local okB, vB = coroutine.resume(co2, 'final_payload')
                    return okA and okB, vB
                end)

                local ok1, y1 = coroutine.resume(co1)
                local ok2, bothOk, finalVal = coroutine.resume(co1)

                return type(mainThread), isMainAtRoot, rootYieldable,
                       co1StatusInsideCo2, co2IsMain, co2Yieldable, metaYieldable,
                       ok1, y1, ok2, bothOk, finalVal
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("thread", vm.GetResult(0).AsObject);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.False(vm.GetResult(2).AsBoolean);
            Assert.Equal("normal", vm.GetResult(3).AsObject);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.True(vm.GetResult(5).AsBoolean);
            Assert.False(vm.GetResult(6).AsBoolean);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.Equal("co1_saw_from_co2", vm.GetResult(8).AsObject);
            Assert.True(vm.GetResult(9).AsBoolean);
            Assert.True(vm.GetResult(10).AsBoolean);
            Assert.Equal("final_payload", vm.GetResult(11).AsObject);
        }

        [Fact]
        public void CoroutineWrapWorksAsGeneratorIteratorAndPropagatesErrors()
        {
            const string src = @"
                local function range(n)
                    return coroutine.wrap(function()
                        for i = 1, n do
                            coroutine.yield(i, i * i)
                        end
                    end)
                end

                local sum = 0
                for i, sq in range(5) do
                    sum = sum + sq
                end

                local badWrap = coroutine.wrap(function()
                    error('wrapped_boom')
                end)
                local ok, err = pcall(badWrap)

                return sum, ok, err
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            // 1 + 4 + 9 + 16 + 25 = 55
            Assert.Equal(55L, vm.GetResult(0).AsInteger);
            Assert.False(vm.GetResult(1).AsBoolean);
            Assert.EndsWith("wrapped_boom", (string)vm.GetResult(2).AsObject!);
        }

        [Fact]
        public void CoroutineCloseHandlesSuspendedAndErroredThreadsAndEnforcesBudget()
        {
            const string src = @"
                local captured
                local co = coroutine.create(function()
                    local secret = 42
                    captured = function() return secret end
                    coroutine.yield('paused')
                end)
                coroutine.resume(co)
                local closeOk1 = coroutine.close(co)
                local statusAfterClose = coroutine.status(co)

                local errCo = coroutine.create(function()
                    error('boom_co')
                end)
                local rOk, rErr = coroutine.resume(errCo)
                local closeErrOk, closeErrMsg = coroutine.close(errCo)
                local closeErrAgain = coroutine.close(errCo)

                -- メインスレッドからの coroutine.yield はエラー
                local mainYieldOk, mainYieldErr = pcall(coroutine.yield, 1)

                return closeOk1, statusAfterClose, captured(),
                       rOk, rErr, closeErrOk, closeErrMsg, closeErrAgain,
                       mainYieldOk, mainYieldErr
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Equal("dead", vm.GetResult(1).AsObject);
            Assert.Equal(42L, vm.GetResult(2).AsInteger);
            Assert.False(vm.GetResult(3).AsBoolean);
            Assert.EndsWith("boom_co", (string)vm.GetResult(4).AsObject!);
            Assert.False(vm.GetResult(5).AsBoolean);
            Assert.EndsWith("boom_co", (string)vm.GetResult(6).AsObject!);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.False(vm.GetResult(8).AsBoolean);
            Assert.Contains("outside a coroutine", (string)vm.GetResult(9).AsObject!);

            // コルーチン内の無限ループも共有 InstructionBudget を突破できないこと
            var (budgetRes, _) = RunLua(@"
                local co = coroutine.create(function()
                    while true do end
                end)
                coroutine.resume(co)
            ", instructionBudget: 2_000);
            Assert.False(budgetRes.IsSuccess);
            Assert.Contains("budget", budgetRes.ErrorMessage);
        }
    }
}
