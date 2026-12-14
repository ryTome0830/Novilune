using System;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class CompilerOptimizationLevel3Tests
    {
        static LuaPrototype CompileWithLevel(string src, int optLevel, bool useDebug = false)
            => LuaCompiler.Compile(src, "opt3_test.lua", new LuaCompileOptions
            {
                OptimizationLevel = optLevel,
                IsUseDebugLibrary = useDebug,
            });

        static int CountOpCode(LuaPrototype proto, OpCode op, bool includeChildren = true)
        {
            var count = 0;
            for (var i = 0; i < proto.Code.Length; i++)
            {
                if (proto.Code[i].Op == op) { count++; }
            }

            if (includeChildren)
            {
                for (var i = 0; i < proto.ChildPrototypes.Length; i++)
                {
                    count += CountOpCode(proto.ChildPrototypes[i], op, includeChildren: true);
                }
            }

            return count;
        }

        static LuaValue[] RunAndVerify(LuaPrototype proto)
        {
            BytecodeVerifier.Verify(proto);
            var vm = new NoviluneVM(instructionBudget: 50_000_000);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            var values = new LuaValue[res.ResultCount];
            for (var i = 0; i < res.ResultCount; i++)
            {
                values[i] = vm.GetResult(i);
            }
            return values;
        }

        [Fact]
        public void SingleReturnLocalFunctionInlinesAndFoldsWithImmediateOpcodes()
        {
            const string src = @"
                local SCALE <const> = 3
                local function transform(x)
                    return x * SCALE - 1
                end
                local function dot2(ax, ay, bx, by)
                    return ax * bx + ay * by
                end

                local c = transform(10) -- 29 へ完全定数畳み込み
                local sum = 0
                for i = 1, 100 do
                    sum = sum + transform(i) + dot2(i, 2, 3, 4)
                end
                return c, sum
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var opt3 = CompileWithLevel(src, optLevel: 3);

            // -O2 では Call が残るが、-O3 ではトップレベルから Call が完全消去され即値命令へ畳まれる
            Assert.True(CountOpCode(opt2, OpCode.Call, includeChildren: false) >= 3);
            Assert.Equal(0, CountOpCode(opt3, OpCode.Call, includeChildren: false));
            Assert.True(CountOpCode(opt3, OpCode.MultiplyImmediateInt, includeChildren: false) >= 1);

            var r2 = RunAndVerify(opt2);
            var r3 = RunAndVerify(opt3);
            Assert.Equal(29L, r3[0].AsInteger);
            Assert.Equal(r2[1].AsInteger, r3[1].AsInteger);
        }

        [Fact]
        public void VoidHelperFunctionInlinesHygienicallyWithoutShadowingCollisions()
        {
            const string src = @"
                local function swap_xy(v)
                    local t = v.x
                    v.x = v.y
                    v.y = t
                end
                local function add_vec(v, dx, dy)
                    v.x = v.x + dx
                    v.y = v.y + dy
                end

                -- 呼び出し側に swap_xy 内のローカル名 `t` と同名の変数があっても衝突しない
                local t = { x = 10, y = 20 }
                swap_xy(t)
                for i = 1, 50 do
                    add_vec(t, 1, 2)
                end
                return t.x, t.y
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var opt3 = CompileWithLevel(src, optLevel: 3);

            Assert.True(CountOpCode(opt2, OpCode.Call, includeChildren: false) >= 2);
            Assert.Equal(0, CountOpCode(opt3, OpCode.Call, includeChildren: false));
            Assert.True(CountOpCode(opt3, OpCode.AddImmediateInt, includeChildren: false) >= 2);

            var r2 = RunAndVerify(opt2);
            var r3 = RunAndVerify(opt3);
            Assert.Equal(70L, r3[0].AsInteger);
            Assert.Equal(110L, r3[1].AsInteger);
            Assert.Equal(r2[0], r3[0]);
            Assert.Equal(r2[1], r3[1]);
        }

        [Fact]
        public void InliningPreservesSideEffectCountsMutationAndMultiReturnTruncation()
        {
            const string src = @"
                local calls = 0
                local function next_val()
                    calls = calls + 1
                    return 5
                end
                local function sq(x)
                    return x * x
                end
                -- sq は x を 2 回参照するため、副作用のある next_val() を 2 回呼んではいけない
                local r1 = sq(next_val())

                -- 再代入されるローカル関数はインライン化しない
                local function f(x) return x + 1 end
                f = function(x) return x + 100 end
                local r2 = f(7)

                -- 多値返却関数の引数は 1 値へ切り詰められる
                local function multi() return 10, 20, 30 end
                local function id(x) return x end
                local a, b = id(multi())

                return calls, r1, r2, a, b
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var opt3 = CompileWithLevel(src, optLevel: 3);

            var r2 = RunAndVerify(opt2);
            var r3 = RunAndVerify(opt3);

            Assert.Equal(1L, r3[0].AsInteger);
            Assert.Equal(25L, r3[1].AsInteger);
            Assert.Equal(107L, r3[2].AsInteger);
            Assert.Equal(10L, r3[3].AsInteger);
            Assert.True(r3[4].IsNil);

            for (var i = 0; i < r2.Length; i++)
            {
                Assert.Equal(r2[i], r3[i]);
            }
        }

        [Fact]
        public void TailSelfRecursionTransformsIntoZeroTailCallRegisterLoop()
        {
            const string src = @"
                local function sum_tail(n, acc)
                    if n <= 0 then return acc end
                    return sum_tail(n - 1, acc + n)
                end

                local function gcd(a, b)
                    if b == 0 then return a end
                    return gcd(b, a % b)
                end

                return sum_tail(10000, 0), gcd(1071, 462)
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var opt3 = CompileWithLevel(src, optLevel: 3);

            // -O2 では TailCall と自己参照 Upvalue があるが、-O3 ではどちらも 0 個になり Jump ループ化する
            Assert.Equal(1, CountOpCode(opt2.ChildPrototypes[0], OpCode.TailCall, includeChildren: false));
            Assert.Equal(0, CountOpCode(opt3.ChildPrototypes[0], OpCode.TailCall, includeChildren: false));
            Assert.Empty(opt3.ChildPrototypes[0].Upvalues);
            Assert.True(CountOpCode(opt3.ChildPrototypes[0], OpCode.Jump, includeChildren: false) >= 1);

            Assert.Equal(1, CountOpCode(opt2.ChildPrototypes[1], OpCode.TailCall, includeChildren: false));
            Assert.Equal(0, CountOpCode(opt3.ChildPrototypes[1], OpCode.TailCall, includeChildren: false));
            Assert.Empty(opt3.ChildPrototypes[1].Upvalues);

            var r2 = RunAndVerify(opt2);
            var r3 = RunAndVerify(opt3);
            Assert.Equal(50_005_000L, r3[0].AsInteger);
            Assert.Equal(21L, r3[1].AsInteger);
            Assert.Equal(r2[0], r3[0]);
            Assert.Equal(r2[1], r3[1]);
        }

        [Fact]
        public void TailRecursionPreservesCapturedParamsAndShadowedLocals()
        {
            const string src = @"
                -- パラメータが子クロージャに捕捉されている場合は各反復で独立した束縛を維持するためループ化しない
                local fns = {}
                local function collect(n)
                    if n <= 0 then return end
                    fns[#fns + 1] = function() return n end
                    return collect(n - 1)
                end
                collect(3)

                -- パラメータ名が内側ローカルでシャドーイングされている末尾呼び出しも壊さない
                local function shadowed(n, acc)
                    if n <= 0 then return acc end
                    local n = n - 1
                    return shadowed(n, acc + 1)
                end

                return fns[1](), fns[2](), fns[3](), shadowed(5, 0)
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var opt3 = CompileWithLevel(src, optLevel: 3);

            // collect はパラメータ捕捉ありのため TailCall を維持
            Assert.Equal(1, CountOpCode(opt3.ChildPrototypes[0], OpCode.TailCall, includeChildren: false));

            var r2 = RunAndVerify(opt2);
            var r3 = RunAndVerify(opt3);
            Assert.Equal(3L, r3[0].AsInteger);
            Assert.Equal(2L, r3[1].AsInteger);
            Assert.Equal(1L, r3[2].AsInteger);
            Assert.Equal(5L, r3[3].AsInteger);
            for (var i = 0; i < r2.Length; i++)
            {
                Assert.Equal(r2[i], r3[i]);
            }
        }

        [Fact]
        public void DebugLibraryOptionDisablesInliningAndTailRecLoopification()
        {
            const string src = @"
                local function sq(x) return x * x end
                local function sum_tail(n, acc)
                    if n <= 0 then return acc end
                    return sum_tail(n - 1, acc + n)
                end
                return sq(7), sum_tail(10, 0)
            ";

            var withDebug = CompileWithLevel(src, optLevel: 3, useDebug: true);
            Assert.True(CountOpCode(withDebug, OpCode.Call, includeChildren: false) >= 2);
            Assert.Equal(1, CountOpCode(withDebug.ChildPrototypes[1], OpCode.TailCall, includeChildren: false));

            var res = RunAndVerify(withDebug);
            Assert.Equal(49L, res[0].AsInteger);
            Assert.Equal(55L, res[1].AsInteger);
        }
    }
}
