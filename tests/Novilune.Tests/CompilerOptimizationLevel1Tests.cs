using System;
using System.Collections.Generic;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class CompilerOptimizationLevel1Tests
    {
        static LuaPrototype CompileWithLevel(string src, int optLevel, bool useDebug = false)
            => LuaCompiler.Compile(src, "opt_test.lua", new LuaCompileOptions
            {
                OptimizationLevel = optLevel,
                IsUseDebugLibrary = useDebug,
            });

        static bool ContainsOpCode(LuaPrototype proto, OpCode op, bool includeChildren = true)
        {
            for (var i = 0; i < proto.Code.Length; i++)
            {
                if (proto.Code[i].Op == op) { return true; }
            }

            if (includeChildren)
            {
                for (var i = 0; i < proto.ChildPrototypes.Length; i++)
                {
                    if (ContainsOpCode(proto.ChildPrototypes[i], op, includeChildren: true))
                    {
                        return true;
                    }
                }
            }

            return false;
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
        public void ConstantFoldingEliminatesPureConstantExpressions()
        {
            const string src = @"
                local a = (10 + 20) * 3 - 40 // 5 + (17 % 5)
                local b = 2 ^ 10
                local c = (0xF0 & 0x3C) | (0x01 << 3)
                local d = ~0
                local e = #'hello' + (-(-7))
                local f = 'novi' .. 'lune' .. '!'
                local g = (10 < 20) and (5 <= 5.0) and (not false)
                local h = (false or nil or 42)
                return a, b, c, d, e, f, g, h
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            // -O1 では二項算術・ビット演算・連結・Length がすべてコンパイル時に畳み込まれる
            Assert.False(ContainsOpCode(opt1, OpCode.Add));
            Assert.False(ContainsOpCode(opt1, OpCode.Subtract));
            Assert.False(ContainsOpCode(opt1, OpCode.Multiply));
            Assert.False(ContainsOpCode(opt1, OpCode.FloorDivide));
            Assert.False(ContainsOpCode(opt1, OpCode.Modulo));
            Assert.False(ContainsOpCode(opt1, OpCode.Power));
            Assert.False(ContainsOpCode(opt1, OpCode.BitwiseAnd));
            Assert.False(ContainsOpCode(opt1, OpCode.BitwiseOr));
            Assert.False(ContainsOpCode(opt1, OpCode.BitwiseNot));
            Assert.False(ContainsOpCode(opt1, OpCode.ShiftLeft));
            Assert.False(ContainsOpCode(opt1, OpCode.Concatenate));
            Assert.False(ContainsOpCode(opt1, OpCode.Length));

            // -O0 では未最適化のため演算命令が残る
            Assert.True(ContainsOpCode(opt0, OpCode.Add));
            Assert.True(ContainsOpCode(opt0, OpCode.Concatenate));

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);

            Assert.Equal(r0.Length, r1.Length);
            for (var i = 0; i < r0.Length; i++)
            {
                Assert.Equal(r0[i], r1[i]);
            }

            Assert.Equal(84L, r1[0].AsInteger);
            Assert.Equal(1024.0, r1[1].AsNumber);
            Assert.Equal(56L, r1[2].AsInteger);
            Assert.Equal(-1L, r1[3].AsInteger);
            Assert.Equal(12L, r1[4].AsInteger);
            Assert.Equal("novilune!", r1[5].AsObject);
            Assert.True(r1[6].AsBoolean);
            Assert.Equal(42L, r1[7].AsInteger);
        }

        [Fact]
        public void ConstAndEffectivelyConstVariablesPropagateAndFoldTransitively()
        {
            const string src = @"
                local BASE <const> = 10
                local SCALE <const> = BASE * 3 + 2   -- 32
                local step = 4                       -- <const> なしだが再代入なし
                local offset = step * 2 - 1          -- 7
                return SCALE + offset
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            Assert.False(ContainsOpCode(opt1, OpCode.Add));
            Assert.False(ContainsOpCode(opt1, OpCode.AddImmediateInt));
            Assert.False(ContainsOpCode(opt1, OpCode.Multiply));
            Assert.False(ContainsOpCode(opt1, OpCode.MultiplyImmediateInt));

            var res = RunAndVerify(opt1);
            Assert.Single(res);
            Assert.Equal(39L, res[0].AsInteger);
        }

        [Fact]
        public void EffectivelyConstTracingProducesImmediateOpcodesInLoops()
        {
            const string src = @"
                local stride = 3
                local bias = 2
                local limit = 50
                local sum = 0
                for i = 1, 100 do
                    if i <= limit then
                        sum = sum + (i * stride - bias)
                    end
                end
                return sum
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            Assert.True(ContainsOpCode(opt1, OpCode.LessThanOrEqualImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.MultiplyImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.SubtractImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.MultiplyImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.SubtractImmediateInt));

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);
            Assert.Equal(r0[0].AsInteger, r1[0].AsInteger);
            // sum_{i=1..50} (3i - 2) = 3 * 1275 - 100 = 3725
            Assert.Equal(3725L, r1[0].AsInteger);
        }

        [Fact]
        public void MutatedVariablesAreNeverFoldedAcrossAssignmentsLoopsOrClosures()
        {
            const string src = @"
                local a = 10
                local before = a + 1
                a = 20
                local after = a + 1

                local b = 5
                local function bump()
                    b = b + 100
                end
                local b1 = b
                bump()
                local b2 = b

                local c = 1
                local acc = 0
                repeat
                    acc = acc + c
                    c = c + 1
                until c == 5

                return before, after, b1, b2, acc
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var r1 = RunAndVerify(opt1);

            Assert.Equal(11L, r1[0].AsInteger);
            Assert.Equal(21L, r1[1].AsInteger);
            Assert.Equal(5L, r1[2].AsInteger);
            Assert.Equal(105L, r1[3].AsInteger);
            Assert.Equal(10L, r1[4].AsInteger);
        }

        [Fact]
        public void ShadowingPreservesExactMutationTrackingPerBinding()
        {
            const string src = @"
                local x = 10
                local r1
                do
                    local x = 3
                    x = x + 4
                    r1 = x
                end
                -- 外側の x は一切再代入されていないため畳み込まれても値が一致する
                local r2 = x * 5

                local y = 1
                y = 2
                local r3
                do
                    local y = 9
                    r3 = y * 3
                end
                return r1, r2, r3, y
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var r1 = RunAndVerify(opt1);
            Assert.Equal(7L, r1[0].AsInteger);
            Assert.Equal(50L, r1[1].AsInteger);
            Assert.Equal(27L, r1[2].AsInteger);
            Assert.Equal(2L, r1[3].AsInteger);
        }

        [Fact]
        public void AllSevenImmediateOpcodesAreEmittedAndVerified()
        {
            const string src = @"
                local function work(x)
                    local a = x + 5
                    local b = x + 1.5
                    local c = x - 3
                    local d = x * 4
                    local e = (x < 10)
                    local f = (x <= 10)
                    local g = (x == 7)
                    local h = (7 == x)
                    local i = (20 > x)
                    local j = (20 >= x)
                    return a, b, c, d, e, f, g, h, i, j
                end
                return work(7)
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            Assert.True(ContainsOpCode(opt1, OpCode.AddImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.AddImmediateNumber));
            Assert.True(ContainsOpCode(opt1, OpCode.SubtractImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.MultiplyImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.LessThanImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.LessThanOrEqualImmediateInt));
            Assert.True(ContainsOpCode(opt1, OpCode.EqualImmediateInt));

            // -O0 では即値命令を一切出力しない
            Assert.False(ContainsOpCode(opt0, OpCode.AddImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.AddImmediateNumber));
            Assert.False(ContainsOpCode(opt0, OpCode.SubtractImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.MultiplyImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.LessThanImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.LessThanOrEqualImmediateInt));
            Assert.False(ContainsOpCode(opt0, OpCode.EqualImmediateInt));

            var disasm = BytecodeDisassembler.Disassemble(opt1);
            Assert.Contains("AddImmediateInt", disasm);
            Assert.Contains("AddImmediateNumber", disasm);
            Assert.Contains("SubtractImmediateInt", disasm);
            Assert.Contains("MultiplyImmediateInt", disasm);
            Assert.Contains("LessThanImmediateInt", disasm);
            Assert.Contains("LessThanOrEqualImmediateInt", disasm);
            Assert.Contains("EqualImmediateInt", disasm);

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);
            Assert.Equal(r0.Length, r1.Length);
            for (var k = 0; k < r0.Length; k++)
            {
                Assert.Equal(r0[k], r1[k]);
            }
        }

        [Fact]
        public void ImmediateOpcodesPreserveMetamethodSemanticsAndArgumentOrder()
        {
            const string src = @"
                local log = {}
                local mt = {
                    __add = function(a, b)
                        local sa = type(a) == 'table' and a.name or tostring(a)
                        local sb = type(b) == 'table' and b.name or tostring(b)
                        log[#log + 1] = 'add:' .. sa .. ',' .. sb
                        return sa .. '+' .. sb
                    end,
                    __sub = function(a, b)
                        log[#log + 1] = 'sub:' .. a.name .. ',' .. tostring(b)
                        return 'sub_ok'
                    end,
                    __mul = function(a, b)
                        log[#log + 1] = 'mul:' .. a.name .. ',' .. tostring(b)
                        return 'mul_ok'
                    end,
                    __lt = function(a, b)
                        local sa = type(a) == 'table' and a.name or tostring(a)
                        local sb = type(b) == 'table' and b.name or tostring(b)
                        log[#log + 1] = 'lt:' .. sa .. ',' .. sb
                        return true
                    end,
                    __le = function(a, b)
                        local sa = type(a) == 'table' and a.name or tostring(a)
                        local sb = type(b) == 'table' and b.name or tostring(b)
                        log[#log + 1] = 'le:' .. sa .. ',' .. sb
                        return true
                    end,
                }
                local obj = setmetatable({ name = 'OBJ' }, mt)
                local r1 = obj + 1
                local r2 = 1 + obj
                local r3 = obj + 2.5
                local r4 = obj - 3
                local r5 = obj * 4
                local r6 = obj < 5
                local r7 = obj <= 6
                local r8 = 7 > obj
                local r9 = 8 >= obj
                local r10 = (obj == 1)
                local r11 = (1 == obj)
                return table.concat(log, ';'), r1, r2, r4, r5, r10, r11
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);

            Assert.Equal(r0[0].AsObject, r1[0].AsObject);
            Assert.Equal(
                "add:OBJ,1;add:1,OBJ;add:OBJ,2.5;sub:OBJ,3;mul:OBJ,4;lt:OBJ,5;le:OBJ,6;lt:OBJ,7;le:OBJ,8",
                r1[0].AsObject);
            Assert.Equal("OBJ+1", r1[1].AsObject);
            Assert.Equal("1+OBJ", r1[2].AsObject);
            Assert.Equal("sub_ok", r1[3].AsObject);
            Assert.Equal("mul_ok", r1[4].AsObject);
            Assert.False(r1[5].AsBoolean);
            Assert.False(r1[6].AsBoolean);
        }

        [Fact]
        public void UnsafeConstantCasesAreNotFoldedAndPreserveRuntimeSemantics()
        {
            // 1. 0 による整数除算・剰余はコンパイル時に畳み込まず実行時エラーを維持
            var divZero = CompileWithLevel("local x = 10 // 0; return x", optLevel: 1);
            var vm1 = new NoviluneVM();
            var res1 = vm1.Execute(divZero);
            Assert.False(res1.IsSuccess);

            var modZero = CompileWithLevel("local x = 10 % 0; return x", optLevel: 1);
            var vm2 = new NoviluneVM();
            var res2 = vm2.Execute(modZero);
            Assert.False(res2.IsSuccess);

            // 2. 短絡評価で右辺が多値関数の場合、1 値への切り捨てを維持
            const string multiRetSrc = @"
                local function f() return 10, 20, 30 end
                local a, b = 3 and f()
                local c, d = false or f()
                return a, b, c, d
            ";
            var mr = RunAndVerify(CompileWithLevel(multiRetSrc, optLevel: 1));
            Assert.Equal(10L, mr[0].AsInteger);
            Assert.True(mr[1].IsNil);
            Assert.Equal(10L, mr[2].AsInteger);
            Assert.True(mr[3].IsNil);

            // 3. 浮動小数 NaN・ゼロ除算の IEEE 754 挙動を保持
            const string nanSrc = @"
                local inf = 1.0 / 0.0
                local nan = 0.0 / 0.0
                return inf == math.huge, nan ~= nan, nan == nan
            ";
            var nr = RunAndVerify(CompileWithLevel(nanSrc, optLevel: 1));
            Assert.True(nr[0].AsBoolean);
            Assert.True(nr[1].AsBoolean);
            Assert.False(nr[2].AsBoolean);
        }

        [Fact]
        public void DebugLibraryOptionProtectsNonConstUpvaluesWhileFoldingConstUpvalues()
        {
            const string src = @"
                local a = 10
                local B <const> = 20
                local function getA() return a end
                local function getB() return B end
                return getA(), getB()
            ";

            var withDebug = CompileWithLevel(src, optLevel: 1, useDebug: true);
            var withoutDebug = CompileWithLevel(src, optLevel: 1, useDebug: false);

            // withDebug: getA は non-<const> の upvalue を保持するが、getB (<const>) は畳み込まれる
            Assert.Single(withDebug.ChildPrototypes[0].Upvalues);
            Assert.Empty(withDebug.ChildPrototypes[1].Upvalues);

            // withoutDebug: どちらも非破壊定数として畳み込まれるため upvalue 0 個
            Assert.Empty(withoutDebug.ChildPrototypes[0].Upvalues);
            Assert.Empty(withoutDebug.ChildPrototypes[1].Upvalues);

            var r1 = RunAndVerify(withDebug);
            var r2 = RunAndVerify(withoutDebug);
            Assert.Equal(10L, r1[0].AsInteger);
            Assert.Equal(20L, r1[1].AsInteger);
            Assert.Equal(10L, r2[0].AsInteger);
            Assert.Equal(20L, r2[1].AsInteger);
        }

        [Fact]
        public void DeadConstantLocalsInsideLoopsAreEliminated()
        {
            const string src = @"
                local sum = 0
                for i = 1, 100 do
                    local stride = 3
                    local bias = 1
                    local scale = 2 * 2 + 1
                    sum = sum + (i * stride - bias) + (scale * 2 - 4)
                end
                return sum
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            // ループ本体（NumericForPrepare と NumericForLoop の間）に LoadInteger が一切残らないこと
            var prepPc = -1;
            var loopPc = -1;
            for (var i = 0; i < opt1.Code.Length; i++)
            {
                if (opt1.Code[i].Op == OpCode.NumericForPrepare) { prepPc = i; }
                if (opt1.Code[i].Op == OpCode.NumericForLoop) { loopPc = i; }
            }
            Assert.True(prepPc >= 0 && loopPc > prepPc);
            for (var i = prepPc + 1; i < loopPc; i++)
            {
                Assert.NotEqual(OpCode.LoadInteger, opt1.Code[i].Op);
                Assert.NotEqual(OpCode.LoadConstant, opt1.Code[i].Op);
            }

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);
            Assert.Equal(r0[0].AsInteger, r1[0].AsInteger);
        }

        [Fact]
        public void ConstantBranchesAndWhileFalseAreEliminated()
        {
            const string src = @"
                local DEBUG <const> = false
                local x = 10
                if DEBUG then
                    x = x + 999
                elseif 1 == 2 then
                    x = x + 888
                else
                    x = x + 5
                end
                if true then
                    x = x + 1
                else
                    x = x - 100
                end
                while false do
                    x = 0
                end
                return x
            ";

            var opt1 = CompileWithLevel(src, optLevel: 1);
            var opt0 = CompileWithLevel(src, optLevel: 0);

            // すべての定数分岐と while false が除去され、分岐命令が 0 個になること
            Assert.False(ContainsOpCode(opt1, OpCode.JumpIfFalse));
            Assert.False(ContainsOpCode(opt1, OpCode.JumpIfTrue));
            Assert.False(ContainsOpCode(opt1, OpCode.Jump));

            var r1 = RunAndVerify(opt1);
            var r0 = RunAndVerify(opt0);
            Assert.Equal(16L, r1[0].AsInteger);
            Assert.Equal(r0[0].AsInteger, r1[0].AsInteger);
        }

        [Fact]
        public void UnreachableCodeAfterReturnIsEliminatedWhilePreservingGotoLabels()
        {
            const string deadAfterReturn = @"
                local function f(n)
                    do return n + 1 end
                    local dead1 = 123
                    local dead2 = 456
                    return dead1 + dead2
                end
                return f(41)
            ";

            var p1 = CompileWithLevel(deadAfterReturn, optLevel: 1);
            // 子関数 f の到達不能な dead1 / dead2 / 2 回目の return はすべて除去される
            Assert.False(ContainsOpCode(p1.ChildPrototypes[0], OpCode.LoadInteger, includeChildren: false));
            Assert.False(ContainsOpCode(p1.ChildPrototypes[0], OpCode.Add, includeChildren: false));
            Assert.Equal(42L, RunAndVerify(p1)[0].AsInteger);

            const string gotoPreserved = @"
                local x = 1
                goto done
                x = 999
                ::done::
                return x
            ";
            var p2 = CompileWithLevel(gotoPreserved, optLevel: 1);
            Assert.Equal(1L, RunAndVerify(p2)[0].AsInteger);
        }

        [Fact]
        public void DeadCodeEliminationPreservesSideEffectsAndCompileErrors()
        {
            // 1. 未使用ローカルでも初期化式に副作用があれば絶対に消さない
            const string sideEffectSrc = @"
                local called = 0
                local function touch()
                    called = called + 1
                    return 99
                end
                local unused = touch()
                return called
            ";
            Assert.Equal(1L, RunAndVerify(CompileWithLevel(sideEffectSrc, optLevel: 1))[0].AsInteger);

            // 2. if false 内の禁止グローバル参照は依然としてコンパイルエラー
            Assert.Throws<LuaCompileException>(() => CompileWithLevel("if false then os.exit() end", optLevel: 1));

            // 3. 未使用の <close> 宣言も未対応コンパイルエラーを維持
            Assert.Throws<LuaCompileException>(() => CompileWithLevel("local x <close> = 1", optLevel: 1));
        }
    }
}
