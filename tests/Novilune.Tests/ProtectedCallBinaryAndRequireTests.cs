using System;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class ProtectedCallBinaryAndRequireTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(
            string source,
            ILuaModuleLoader? loader = null,
            int instructionBudget = 1_000_000)
        {
            var proto = LuaCompiler.Compile(source, "pcall_bin_req_test.lua");
            NoviluneVM vm = new(instructionBudget: instructionBudget, moduleLoader: loader);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        // ============================================================
        // pcall / xpcall
        // ============================================================

        [Fact]
        public void PCallAndXPCallHandleSuccessMultiReturnErrorsAndHandlers()
        {
            const string src = @"
                local function multi(a, b)
                    return a + b, a * b, 'ok'
                end

                local function boom(tag)
                    error('exploded:' .. tag)
                end

                local ok1, s, p, msg = pcall(multi, 6, 7)
                local ok2, err2 = pcall(boom, 'A')
                local ok3, err3 = pcall(function() return 1 + 'bad' end)

                local ok4, xval = xpcall(function(x) return x * 10 end, function(e) return 'H:' .. e end, 4)
                local ok5, xerr = xpcall(boom, function(e) return 'HANDLED[' .. e .. ']' end, 'B')
                local ok6, xbad = xpcall(boom, function() error('handler failed') end, 'C')

                return ok1, s, p, msg, ok2, err2, ok3, err3 ~= nil, ok4, xval, ok5, xerr, ok6, xbad
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Equal(13L, vm.GetResult(1).AsInteger);
            Assert.Equal(42L, vm.GetResult(2).AsInteger);
            Assert.Equal("ok", vm.GetResult(3).AsObject);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.EndsWith("exploded:A", (string)vm.GetResult(5).AsObject!);
            Assert.False(vm.GetResult(6).AsBoolean);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.True(vm.GetResult(8).AsBoolean);
            Assert.Equal(40L, vm.GetResult(9).AsInteger);
            Assert.False(vm.GetResult(10).AsBoolean);
            Assert.StartsWith("HANDLED[", (string)vm.GetResult(11).AsObject!);
            Assert.EndsWith("exploded:B]", (string)vm.GetResult(11).AsObject!);
            Assert.False(vm.GetResult(12).AsBoolean);
            Assert.Equal("error in error handling", vm.GetResult(13).AsObject);
        }

        [Fact]
        public void PCallCannotBypassInstructionBudgetSandbox()
        {
            const string src = @"
                while true do
                    pcall(function()
                        while true do end
                    end)
                end
            ";

            var (res, _) = RunLua(src, instructionBudget: 2_000);
            Assert.False(res.IsSuccess);
            Assert.Contains("budget", res.ErrorMessage);
        }

        // ============================================================
        // table.sort カスタム比較関数 & string.gsub 関数置換
        // ============================================================

        [Fact]
        public void TableSortSupportsCustomLuaComparatorForSmallAndLargeLists()
        {
            const string src = @"
                local small = { 3, 1, 4, 1, 5, 9, 2 }
                table.sort(small, function(a, b) return a > b end)

                local records = {
                    { name = 'C', score = 30 },
                    { name = 'A', score = 90 },
                    { name = 'B', score = 60 },
                }
                table.sort(records, function(x, y) return x.score > y.score end)

                -- 40 要素（挿入ソート閾値を超えて QuickSort パスを通る）
                local large = {}
                for i = 1, 40 do
                    large[i] = (i * 17) % 40
                end
                table.sort(large, function(a, b) return a > b end)

                local sortedDesc = true
                for i = 1, 39 do
                    if large[i] < large[i + 1] then
                        sortedDesc = false
                        break
                    end
                end

                return small[1], small[7], records[1].name, records[2].name, records[3].name, sortedDesc, large[1], large[40]
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(9L, vm.GetResult(0).AsInteger);
            Assert.Equal(1L, vm.GetResult(1).AsInteger);
            Assert.Equal("A", vm.GetResult(2).AsObject);
            Assert.Equal("B", vm.GetResult(3).AsObject);
            Assert.Equal("C", vm.GetResult(4).AsObject);
            Assert.True(vm.GetResult(5).AsBoolean);
            Assert.Equal(39L, vm.GetResult(6).AsInteger);
            Assert.Equal(0L, vm.GetResult(7).AsInteger);
        }

        [Fact]
        public void StringGSubSupportsFunctionReplacementWithCapturesAndKeepOriginal()
        {
            const string src = @"
                local r1, c1 = string.gsub('a=3, b=10, c=7', '(%a+)=(%d+)', function(k, v)
                    local n = tonumber(v)
                    if n < 5 then return nil end -- nil 返却時は元の文字列を保持
                    return string.upper(k) .. ':' .. (n * 2)
                end)

                local r2, c2 = string.gsub('hello world', '%w+', function(w)
                    return '[' .. w:upper() .. ']'
                end, 1)

                return r1, c1, r2, c2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("a=3, B:20, C:14", vm.GetResult(0).AsObject);
            Assert.Equal(3L, vm.GetResult(1).AsInteger);
            Assert.Equal("[HELLO] world", vm.GetResult(2).AsObject);
            Assert.Equal(1L, vm.GetResult(3).AsInteger);
        }

        // ============================================================
        // .nlc バイナリシリアライザ & OpCode シャッフル
        // ============================================================

        [Fact]
        public void BinarySerializerRoundTripsPlainEmbeddedSeedAndExternalKeyScrambledChunks()
        {
            const string src = @"
                local function makeAccumulator(base)
                    local acc = base
                    return function(...nums)
                        for i = 1, nums.n do
                            acc = acc + nums[i]
                        end
                        return acc, 'ok', 3.5, true
                    end
                end

                local fn = makeAccumulator(100)
                fn(10, 20)
                return fn(5, 7)
            ";

            var original = LuaCompiler.Compile(src, "secret_script.lua");

            // 1. プレーン（シャッフルなし）
            var plainBytes = NoviluneBinary.Save(original);
            var loadedPlain = NoviluneBinary.Load(plainBytes);
            Assert.Equal("secret_script.lua", loadedPlain.SourceName);
            VerifyBinaryResult(loadedPlain);

            // 2. シード埋め込みシャッフル（デバッグ名 strip 付き）
            var scrambler1 = OpCodeScrambler.FromSeed(0xCAFE_BABE_1234_5678UL);
            var embeddedBytes = NoviluneBinary.Save(original, scrambler1, embedSeed: true, stripDebugInfo: true);
            Assert.NotEqual(plainBytes, embeddedBytes);
            var loadedEmbedded = NoviluneBinary.Load(embeddedBytes);
            Assert.Equal("<binary>", loadedEmbedded.SourceName);
            VerifyBinaryResult(loadedEmbedded);

            // 3. 外部秘密鍵シャッフル（鍵無し・誤鍵は拒否、正鍵のみ復元可能）
            var buildSecret = OpCodeScrambler.FromSeed(0xDEAD_BEEF_9999_0001UL);
            var wrongSecret = OpCodeScrambler.FromSeed(0x1111_2222_3333_4444UL);
            var protectedBytes = NoviluneBinary.Save(original, buildSecret, embedSeed: false, stripDebugInfo: true);

            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(protectedBytes));
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(protectedBytes, wrongSecret));

            var loadedProtected = NoviluneBinary.Load(protectedBytes, buildSecret);
            VerifyBinaryResult(loadedProtected);

            // 4. 破損・切り詰め・不正マジックを安全に拒否
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(new byte[] { 0, 1, 2, 3, 4, 5 }));
            Assert.Throws<InvalidDataException>(() => NoviluneBinary.Load(plainBytes.AsSpan(0, 12)));
        }

        static void VerifyBinaryResult(LuaPrototype proto)
        {
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(142L, vm.GetResult(0).AsInteger);
            Assert.Equal("ok", vm.GetResult(1).AsObject);
            Assert.Equal(3.5, vm.GetResult(2).AsNumber, 6);
            Assert.True(vm.GetResult(3).AsBoolean);
        }

        // ============================================================
        // require / package / MemoryModuleLoader
        // ============================================================

        [Fact]
        public void RequireLoadsScrambledBinaryNativePreloadAndCachesModules()
        {
            var scrambler = OpCodeScrambler.FromSeed(424242UL);

            var mathExtProto = LuaCompiler.Compile(@"
                local M = {}
                M.loadCount = 1
                function M.double(x) return x * 2 end
                return M
            ", "math_ext.lua");
            var mathExtNlc = NoviluneBinary.Save(mathExtProto, scrambler, embedSeed: false);

            var sideEffectProto = LuaCompiler.Compile(@"
                globalSideEffect = (globalSideEffect or 0) + 1
            ", "side_effect.lua");

            var loader = new MemoryModuleLoader()
                .RegisterBinary("game.math_ext", mathExtNlc, scrambler)
                .RegisterPrototype("game.side_effect", sideEffectProto)
                .RegisterNativeLoader("engine.info", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
                {
                    var tbl = new LuaTable(0, 2);
                    tbl.TryRawSet(new LuaValue("name"), args[0]);
                    tbl.TryRawSet(new LuaValue("version"), new LuaValue(1L));
                    return ctx.Return(new LuaValue(tbl));
                });

            const string mainSrc = @"
                package.preload['custom.preload'] = function(name)
                    return { id = name, val = 77 }
                end

                local m1 = require('game.math_ext')
                local m2 = require('game.math_ext') -- キャッシュ済みインスタンスを返す
                local se1 = require('game.side_effect') -- nil 返却時は true をキャッシュ
                local se2 = require('game.side_effect')
                local eng = require('engine.info')
                local pre = require('custom.preload')
                local stdMathSame = (require('math') == math)

                return m1 == m2, m1.double(21), se1, se2, globalSideEffect, eng.name, eng.version, pre.val, stdMathSame
            ";

            var (res, vm) = RunLua(mainSrc, loader);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Equal(42L, vm.GetResult(1).AsInteger);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.Equal(1L, vm.GetResult(4).AsInteger);
            Assert.Equal("engine.info", vm.GetResult(5).AsObject);
            Assert.Equal(1L, vm.GetResult(6).AsInteger);
            Assert.Equal(77L, vm.GetResult(7).AsInteger);
            Assert.True(vm.GetResult(8).AsBoolean);
        }

        [Fact]
        public void RequireDetectsCircularDependencyAndMissingModuleCleanly()
        {
            var loader = new MemoryModuleLoader()
                .RegisterPrototype("mod.a", LuaCompiler.Compile("return require('mod.b')", "a.lua"))
                .RegisterPrototype("mod.b", LuaCompiler.Compile("return require('mod.a')", "b.lua"));

            const string src = @"
                local ok1, err1 = pcall(require, 'mod.a')
                local ok2, err2 = pcall(require, 'mod.missing')
                return ok1, err1, ok2, err2
            ";

            var (res, vm) = RunLua(src, loader);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.False(vm.GetResult(0).AsBoolean);
            Assert.Contains("loop", (string)vm.GetResult(1).AsObject!);
            Assert.False(vm.GetResult(2).AsBoolean);
            Assert.Contains("not found", (string)vm.GetResult(3).AsObject!);
        }
    }
}
