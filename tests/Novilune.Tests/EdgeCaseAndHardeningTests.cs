using System;
using System.Collections.Generic;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class EdgeCaseAndHardeningTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(
            string source,
            LuaCompileOptions? options = null,
            int instructionBudget = 5_000_000)
        {
            var opts = options ?? new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "edge_case_test.lua", opts);
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void ConstAttributeShadowingUpvaluesPartialInitAndMultiAssignWork()
        {
            const string src = @"
                -- 外側の <const> を内側で通常 local としてシャドーイング可能
                local x <const> = 10
                local innerVal
                do
                    local x = 20
                    x = x + 5
                    innerVal = x
                end

                -- 先頭一括 <const> の部分初期化（未指定分は nil で const 束縛）
                local <const> a, b = 100

                -- クロージャ越しに <const> を読み取るのは OK
                local function readX() return x + a end

                -- global <const> のテーブル要素変更は許可（束縛自体が不変）
                global CFG <const> = { limit = 50 }
                CFG.limit = 75

                return x, innerVal, a, b, readX(), CFG.limit
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(25L, vm.GetResult(1).AsInteger);
            Assert.Equal(100L, vm.GetResult(2).AsInteger);
            Assert.True(vm.GetResult(3).IsNil);
            Assert.Equal(110L, vm.GetResult(4).AsInteger);
            Assert.Equal(75L, vm.GetResult(5).AsInteger);

            // 各種 <const> 違反はすべてコンパイルエラー
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local x <const> = 1; local y = 2; y, x = 3, 4"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local <const> a, b = 1; b = 2"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("global G <const> = 1; local function f() G = 2 end"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("global G <const> = 1; local a; a, G = 1, 2"));
        }

        [Fact]
        public void GlobalDeclarationLexicalScopingAndCustomEnvInteractionWork()
        {
            const string src = @"
                global none

                -- ブロック内 global * はブロック脱出で再び global none に戻る
                local res1
                do
                    global *
                    temp_wild = 42
                    res1 = temp_wild
                end

                -- ブロック内 global 宣言はブロック外へ漏れない
                local res2
                do
                    global scoped_g = 99
                    res2 = scoped_g
                end

                -- global function の再帰呼び出しが global none 下で動作する
                global function fib(n)
                    if n <= 1 then return n end
                    return fib(n - 1) + fib(n - 2)
                end

                -- local _ENV 差し替えと global 宣言の併用
                local box = {}
                do
                    local _ENV = box
                    global alpha, beta = 7, 8
                    global function sum() return alpha + beta end
                end

                -- 文脈依存キーワード: 変数名・フィールド名としての global
                local global = 10
                global = global + 5
                local tbl = { global = 123 }

                return res1, res2, fib(7), box.alpha, box.beta, box.sum(), global, tbl.global
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(42L, vm.GetResult(0).AsInteger);
            Assert.Equal(99L, vm.GetResult(1).AsInteger);
            Assert.Equal(13L, vm.GetResult(2).AsInteger);
            Assert.Equal(7L, vm.GetResult(3).AsInteger);
            Assert.Equal(8L, vm.GetResult(4).AsInteger);
            Assert.Equal(15L, vm.GetResult(5).AsInteger);
            Assert.Equal(15L, vm.GetResult(6).AsInteger);
            Assert.Equal(123L, vm.GetResult(7).AsInteger);

            // do ... end 内の global * / global x は外へ漏れないこと
            Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("global none\ndo global * end\nleaked = 1"));
            Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("global none\ndo global inner = 1 end\nreturn inner"));
        }

        [Fact]
        public void NamedVarargEdgeCasesClosuresTailCallsAndReadOnlyBindingWork()
        {
            const string src = @"
                -- 0 引数・nil 穴あき・固定引数併用
                local function zero(...args)
                    return args.n, args[1]
                end

                local function withFixed(head, ...args)
                    local getter = function(idx) return args[idx], args.n end
                    return head, getter(1), getter(2), getter(3)
                end

                -- 名前付き ...args から末尾呼び出しへ展開
                local function tailForward(n, ...args)
                    if n <= 0 then
                        return args.n, args[1], args[2]
                    end
                    return tailForward(n - 1, table.unpack(args, 1, args.n))
                end

                local zN, z1 = zero()
                local h, g1, g2, g3 = withFixed('H', nil, 'mid', nil)
                local tn, t1, t2 = tailForward(200, 'A', 'B')

                return zN, z1, h, g1, g2, g3, tn, t1, t2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(0L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).IsNil);
            Assert.Equal("H", vm.GetResult(2).AsObject);
            Assert.True(vm.GetResult(3).IsNil);
            Assert.Equal("mid", vm.GetResult(4).AsObject);
            Assert.True(vm.GetResult(5).IsNil);
            Assert.Equal(2L, vm.GetResult(6).AsInteger);
            Assert.Equal("A", vm.GetResult(7).AsObject);
            Assert.Equal("B", vm.GetResult(8).AsObject);

            // 名前付き ...args 変数への再代入（直接・クロージャ越し）は禁止
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local function f(...args) args = {} end"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("local function f(...args) return function() args = nil end end"));
        }

        [Fact]
        public void ReadOnlyForControlVariableAllowsShadowingAndBlocksAllMutations()
        {
            const string src = @"
                -- ループ本体で local i としてシャドーイングするのは合法（外側の制御変数とは別変数）
                local sum = 0
                for i = 1, 4 do
                    local i = i * 10
                    i = i + 1
                    sum = sum + i
                end
                return sum
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            // 11 + 21 + 31 + 41 = 104
            Assert.Equal(104L, vm.GetResult(0).AsInteger);

            // 直接代入・多重代入・クロージャ内代入はすべて既定（Lua 5.5）でコンパイルエラー
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("for i = 1, 3 do i = 5 end"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("for i = 1, 3 do local a; a, i = 1, 2 end"));
            Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("for i = 1, 3 do local f = function() i = 9 end end"));
        }

        [Fact]
        public void TableCreateCoroutineCloseAndStringArithmeticEdgeCasesWork()
        {
            const string src = @"
                -- table.create エッジケース
                local empty = table.create(0, 0)
                local pre = table.create(16, 4)
                local preLenBefore = #pre
                pre[1] = 'a'; pre[2] = 'b'
                local preLenAfter = #pre
                local okNeg = pcall(table.create, -1)
                local okFloat = pcall(table.create, 1.5)

                -- coroutine.close: 実行中（running）と親（normal）はエラーを送出（Lua 5.4 準拠）
                local selfCloseOk, selfCloseErr
                local childCloseParentOk, childCloseParentErr
                local parentCo
                parentCo = coroutine.create(function()
                    selfCloseOk, selfCloseErr = pcall(coroutine.close, parentCo)
                    local child = coroutine.create(function()
                        childCloseParentOk, childCloseParentErr = pcall(coroutine.close, parentCo)
                    end)
                    coroutine.resume(child)
                end)
                coroutine.resume(parentCo)

                -- 文字列算術（Lua 5.4 メタメソッド方式）＋右辺テーブル委譲
                local sInt = '10' + '20'
                local sFloat = '10.5' + 2
                local sHex = '0x10' + 1
                local sNeg = -'42'
                local custom = setmetatable({ v = 5 }, {
                    __add = function(a, b) return tonumber(a) + b.v * 10 end
                })
                local sDelegated = '7' + custom
                local okBadStr = pcall(function() return 'abc' + 1 end)

                return #empty, preLenBefore, preLenAfter, okNeg, okFloat,
                       selfCloseOk, string.find(selfCloseErr, 'running coroutine') ~= nil,
                       childCloseParentOk, string.find(childCloseParentErr, 'normal coroutine') ~= nil,
                       math.type(sInt), sInt, sFloat, sHex, sNeg, sDelegated, okBadStr
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(0L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, vm.GetResult(1).AsInteger);
            Assert.Equal(2L, vm.GetResult(2).AsInteger);
            Assert.False(vm.GetResult(3).AsBoolean);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.False(vm.GetResult(5).AsBoolean);
            Assert.True(vm.GetResult(6).AsBoolean);
            Assert.False(vm.GetResult(7).AsBoolean);
            Assert.True(vm.GetResult(8).AsBoolean);
            Assert.Equal("integer", vm.GetResult(9).AsObject);
            Assert.Equal(30L, vm.GetResult(10).AsInteger);
            Assert.Equal(12.5, vm.GetResult(11).AsNumber, 9);
            Assert.Equal(17L, vm.GetResult(12).AsInteger);
            Assert.Equal(-42L, vm.GetResult(13).AsInteger);
            Assert.Equal(57L, vm.GetResult(14).AsInteger);
            Assert.False(vm.GetResult(15).AsBoolean);
        }

        [Fact]
        public void NegativeZeroConstantSeparationAndTailCallPCallYieldAndGotoUpvalueCloseWork()
        {
            const string src = @"
                -- 定数プールで +0.0 と -0.0 が混同されないこと
                local posInf = 1.0 / 0.0
                local negInf = 1.0 / (-0.0)
                local zeroDistinguished = (posInf > 0) and (negInf < 0)

                -- TailCall -> pcall -> coroutine.yield 継続
                local function innerYield(v)
                    local r = coroutine.yield(v * 2)
                    return r + 1
                end
                local function tailPCall(v)
                    return pcall(innerYield, v)
                end
                local co = coroutine.create(tailPCall)
                local ok1, y1 = coroutine.resume(co, 21)
                local ok2, pok, pval = coroutine.resume(co, 99)

                -- goto でネストループの捕捉済み Upvalue を正しく Close すること
                local fns = {}
                for i = 1, 3 do
                    local captured = i * 100
                    fns[i] = function() return captured end
                    if i == 2 then goto done end
                end
                ::done::

                return zeroDistinguished, ok1, y1, ok2, pok, pval, fns[1](), fns[2](), fns[3] == nil
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Equal(42L, vm.GetResult(2).AsInteger);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.Equal(100L, vm.GetResult(5).AsInteger);
            Assert.Equal(100L, vm.GetResult(6).AsInteger);
            Assert.Equal(200L, vm.GetResult(7).AsInteger);
            Assert.True(vm.GetResult(8).AsBoolean);
        }

        [Fact]
        public void MalformedNlcBinariesAreCleanlyRejectedWithoutCrash()
        {
            var validProto = LuaCompiler.Compile("local x = 1; return x + 2", "valid.lua");
            var validBytes = NoviluneBinary.Save(validProto);

            // 1. 不正マジック・不正バージョン
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(new byte[] { 0x1B, (byte)'L', (byte)'u', (byte)'a', 1, 0 }));
            var badVer = (byte[])validBytes.Clone();
            badVer[4] = 99;
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(badVer));

            // 2. 全プレフィックス切り詰め
            for (var len = 0; len < validBytes.Length; len++)
            {
                var truncated = new byte[len];
                Array.Copy(validBytes, truncated, len);
                Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(truncated));
            }

            // 3. 外部鍵スクランブルの誤鍵拒否
            var key1 = OpCodeScrambler.FromSeed(0x1122334455667788UL);
            var key2 = OpCodeScrambler.FromSeed(0x8877665544332211UL);
            var externalBin = NoviluneBinary.Save(validProto, key1, embedSeed: false);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(externalBin, key2));
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(externalBin, scrambler: null));

            // 4. BytecodeVerifier: 細工された不正命令バイナリをロード時に静的遮断
            var badRegProto = new LuaPrototype(
                code: new[] { Instruction.ABC(OpCode.Move, 200, 0, 0), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(badRegProto)));

            var badJumpProto = new LuaPrototype(
                code: new[] { Instruction.SignedAD(OpCode.Jump, 0, 50), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(badJumpProto)));

            var badConstProto = new LuaPrototype(
                code: new[] { Instruction.AD(OpCode.LoadConstant, 0, 99), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(badConstProto)));

            var badUpvalProto = new LuaPrototype(
                code: new[] { Instruction.ABC(OpCode.GetUpvalue, 0, 3, 0), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(badUpvalProto)));

            var missingExtraProto = new LuaPrototype(
                code: new[] { Instruction.AD(OpCode.LoadConstantExtra, 0, 0), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                constants: new[] { new LuaValue(1L) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(missingExtraProto)));

            var unknownOpProto = new LuaPrototype(
                code: new[] { new Instruction(0xFEu), Instruction.ABC(OpCode.Return, 0, 1, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(unknownOpProto)));

            var noReturnProto = new LuaPrototype(
                code: new[] { Instruction.ABC(OpCode.NoOperation, 0, 0, 0) },
                maxStackSize: 4);
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(NoviluneBinary.Save(noReturnProto)));
        }
    }
}
