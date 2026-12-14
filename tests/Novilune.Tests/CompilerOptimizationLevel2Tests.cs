using System;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class CompilerOptimizationLevel2Tests
    {
        static LuaPrototype CompileWithLevel(string src, int optLevel)
            => LuaCompiler.Compile(src, "opt2_test.lua", new LuaCompileOptions
            {
                OptimizationLevel = optLevel,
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
            var vm = new NoviluneVM();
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
        public void DirectReturnEliminatesRedundantMoveInFibAndLocalReturn()
        {
            const string src = @"
                local function fib(n)
                    if n <= 1 then return n end
                    return fib(n - 1) + fib(n - 2)
                end
                return fib(15)
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt2 = CompileWithLevel(src, optLevel: 2);

            // -O1 では `return n` に Move が入るが、-O2 では fib 本体から Move が 0 個になる
            Assert.True(CountOpCode(opt1.ChildPrototypes[0], OpCode.Move, includeChildren: false) > 0);
            Assert.Equal(0, CountOpCode(opt2.ChildPrototypes[0], OpCode.Move, includeChildren: false));
            Assert.True(opt2.ChildPrototypes[0].Code.Length < opt1.ChildPrototypes[0].Code.Length);

            var r1 = RunAndVerify(opt1);
            var r2 = RunAndVerify(opt2);
            Assert.Equal(610L, r2[0].AsInteger);
            Assert.Equal(r1[0].AsInteger, r2[0].AsInteger);
        }

        [Fact]
        public void DirectTableAndFieldAssignmentEliminatesRedundantMove()
        {
            const string src = @"
                local arr = {}
                for i = 1, 50 do
                    arr[i] = i
                end
                local t = {}
                t.self = t
                local sum = 0
                for i = 1, 50 do
                    sum = sum + arr[i]
                end
                return sum, (t.self == t)
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt2 = CompileWithLevel(src, optLevel: 2);

            // -O1 では arr[i]=i / t.self=t にも Move が入るが、-O2 では 2 値 return 用の 1 個のみになる
            Assert.True(CountOpCode(opt1, OpCode.Move) >= 3);
            Assert.Equal(1, CountOpCode(opt2, OpCode.Move));

            var r1 = RunAndVerify(opt1);
            var r2 = RunAndVerify(opt2);
            Assert.Equal(1275L, r2[0].AsInteger);
            Assert.True(r2[1].AsBoolean);
            Assert.Equal(r1[0], r2[0]);
        }

        [Fact]
        public void ConditionDirectLocalAndNotInversionEliminatesMoveAndNot()
        {
            const string src = @"
                local function testConds(flag, limit)
                    local acc = 0
                    if flag then
                        acc = acc + 1
                    end
                    if not flag then
                        acc = acc + 10
                    end
                    local done = false
                    local i = 0
                    while not done do
                        i = i + 1
                        if i == limit then
                            done = true
                        end
                    end
                    local ok = false
                    local j = 0
                    repeat
                        j = j + 1
                        if j == 3 then ok = true end
                    until not (not ok)
                    return acc, i, j
                end
                return testConds(false, 4)
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt2 = CompileWithLevel(src, optLevel: 2);

            // -O2 では条件判定内の Not が全消去され、Move も 3 値 return 用の 3 個だけに減る
            Assert.True(CountOpCode(opt1.ChildPrototypes[0], OpCode.Not, includeChildren: false) > 0);
            Assert.Equal(0, CountOpCode(opt2.ChildPrototypes[0], OpCode.Not, includeChildren: false));
            Assert.True(CountOpCode(opt1.ChildPrototypes[0], OpCode.Move, includeChildren: false) > 3);
            Assert.Equal(3, CountOpCode(opt2.ChildPrototypes[0], OpCode.Move, includeChildren: false));
            Assert.True(CountOpCode(opt2.ChildPrototypes[0], OpCode.JumpIfTrue, includeChildren: false) > 0);

            var r1 = RunAndVerify(opt1);
            var r2 = RunAndVerify(opt2);
            Assert.Equal(10L, r2[0].AsInteger);
            Assert.Equal(4L, r2[1].AsInteger);
            Assert.Equal(3L, r2[2].AsInteger);
            for (var k = 0; k < r1.Length; k++)
            {
                Assert.Equal(r1[k], r2[k]);
            }
        }

        [Fact]
        public void BooleanNotEqualityAndDoubleNegationSimplifySafely()
        {
            const string src = @"
                local function check(a, b, nan)
                    local r1 = not (a == b)
                    local r2 = not (a ~= b)
                    local r3 = not (not (a < b))
                    local r4 = not (not a)       -- 非真偽値なので true へ変換を維持
                    local r5 = not (nan < 1)     -- NaN 非対称性のため >= へ変換しない
                    return r1, r2, r3, r4, r5
                end
                return check(5, 10, 0.0 / 0.0)
            ";

            var opt2 = CompileWithLevel(src, optLevel: 2);
            var fn = opt2.ChildPrototypes[0];

            // r1..r3 で Not が 3 つ消え、残るのは r4 の 2 つ + r5 の 1 つ = 3 つ
            Assert.Equal(3, CountOpCode(fn, OpCode.Not, includeChildren: false));

            var res = RunAndVerify(opt2);
            Assert.True(res[0].AsBoolean);
            Assert.False(res[1].AsBoolean);
            Assert.True(res[2].AsBoolean);
            Assert.Equal(LuaType.Boolean, res[3].Type);
            Assert.True(res[3].AsBoolean);
            Assert.True(res[4].AsBoolean);
        }

        [Fact]
        public void PeepholeRemovesUnreachableCodeNopsAndThreadsJumpChains()
        {
            const string src = @"
                local function classify(x)
                    if x < 0 then
                        return -1
                    elseif x == 0 then
                        return 0
                    else
                        return 1
                    end
                end

                local function withGoto(x)
                    if x > 0 then goto pos end
                    do return -1 end
                    ::pos::
                    return x
                end

                return classify(-5), classify(0), classify(9), withGoto(-2), withGoto(7)
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt2 = CompileWithLevel(src, optLevel: 2);

            // classify: 全パスが return するため、-O2 では死んだ Jump と末尾の暗黙 Return が全消去される
            Assert.Equal(0, CountOpCode(opt2.ChildPrototypes[0], OpCode.Jump, includeChildren: false));
            Assert.True(opt2.ChildPrototypes[0].Code.Length < opt1.ChildPrototypes[0].Code.Length);

            // withGoto: 未使用の NoOperation（Close スロット）が完全除去される
            Assert.True(CountOpCode(opt1.ChildPrototypes[1], OpCode.NoOperation, includeChildren: false) > 0);
            Assert.Equal(0, CountOpCode(opt2.ChildPrototypes[1], OpCode.NoOperation, includeChildren: false));

            var r1 = RunAndVerify(opt1);
            var r2 = RunAndVerify(opt2);
            Assert.Equal(r1.Length, r2.Length);
            for (var i = 0; i < r1.Length; i++)
            {
                Assert.Equal(r1[i], r2[i]);
            }
        }
    }
}
