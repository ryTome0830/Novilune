using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class MathAndSortSuiteTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, int instructionBudget = 5_000_000)
        {
            var opts = new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "math_sort_test.lua", opts);
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void TableMoveUnpackInsertAndSortRespectMetamethodsAnd64BitBoundaries()
        {
            const string src = @"
                local maxI, minI = math.maxinteger, math.mininteger

                -- table.unpack の minI..maxI オーバーフロー検出と境界アクセス
                local okOvf, errOvf = pcall(table.unpack, {}, minI, maxI)
                local a, b = table.unpack({ [maxI - 1] = 12, [maxI] = 23 }, maxI - 1, maxI)

                -- table.move の __index / __newindex とエラーオブジェクト伝播
                local log = {}
                local srcT = setmetatable({}, { __index = function(_, k) return k * 10 end })
                local dstT = setmetatable({}, { __newindex = function(_, k, v) log[#log + 1] = k .. '=' .. v end })
                table.move(srcT, 2, 4, 10, dstT)

                local okMany = pcall(table.move, {}, 0, maxI, 1)
                local okWrap = pcall(table.move, {}, 1, 2, maxI)

                -- table.insert の __len 非整数エラーと引数個数エラー
                local badLen = setmetatable({}, { __len = function() return 'abc' end })
                local okBadLen, errBadLen = pcall(table.insert, badLen, 1)
                local okBadArgs = pcall(table.insert, {}, 1, 2, 3)

                -- table.sort の __lt メタメソッドおよび不正比較関数検出
                local mt = { __lt = function(x, y) return x.v < y.v end }
                local items = {
                    setmetatable({ v = 30 }, mt),
                    setmetatable({ v = 10 }, mt),
                    setmetatable({ v = 20 }, mt),
                }
                table.sort(items)

                local okInvalidOrder, errInvalidOrder = pcall(table.sort, { 1, 2, 3, 4 }, function() return true end)

                return okOvf, string.find(errOvf, 'too many') ~= nil, a, b,
                       table.concat(log, ','), okMany, okWrap,
                       okBadLen, string.find(errBadLen, 'not an integer') ~= nil, okBadArgs,
                       items[1].v, items[2].v, items[3].v,
                       okInvalidOrder, string.find(errInvalidOrder, 'invalid order function') ~= nil
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.False(vm.GetResult(0).AsBoolean);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Equal(12L, vm.GetResult(2).AsInteger);
            Assert.Equal(23L, vm.GetResult(3).AsInteger);
            Assert.Equal("10=20,11=30,12=40", vm.GetResult(4).AsObject);
            Assert.False(vm.GetResult(5).AsBoolean);
            Assert.False(vm.GetResult(6).AsBoolean);
            Assert.False(vm.GetResult(7).AsBoolean);
            Assert.True(vm.GetResult(8).AsBoolean);
            Assert.False(vm.GetResult(9).AsBoolean);
            Assert.Equal(10L, vm.GetResult(10).AsInteger);
            Assert.Equal(20L, vm.GetResult(11).AsInteger);
            Assert.Equal(30L, vm.GetResult(12).AsInteger);
            Assert.False(vm.GetResult(13).AsBoolean);
            Assert.True(vm.GetResult(14).AsBoolean);
        }

        [Fact]
        public void MathRandomIntervalsBitwiseFieldErrorsAndLiteralOverflowsMatchLua53()
        {
            const string src = @"
                local maxI, minI = math.maxinteger, math.mininteger

                -- 64bit 超過リテラルの自動 float 昇格 & mininteger 読み込み
                local over = 10000000000000000000000
                local minLoaded = load('return ' .. minI)()

                -- math.huge のビット演算エラーに field 'huge' が含まれること
                local okHuge, errHuge = pcall(function() return math.huge << 1 end)

                -- math.random の区間上限チェック
                local okTooLarge1 = pcall(math.random, minI, 0)
                local okTooLarge2 = pcall(math.random, -1, maxI)
                local rFullPos = math.random(0, maxI)
                local rFullNeg = math.random(minI, -1)

                -- math.tointeger の文字列変換（16 進含む）
                local ti1 = math.tointeger('0x10')
                local ti2 = math.tointeger('34.0')
                local ti3 = math.tointeger('NaN')

                return math.type(over), minLoaded == minI,
                       okHuge, string.find(errHuge, ""field 'huge'"") ~= nil,
                       okTooLarge1, okTooLarge2, rFullPos >= 0, rFullNeg <= -1,
                       ti1, ti2, ti3
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("float", vm.GetResult(0).AsObject);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.False(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.False(vm.GetResult(5).AsBoolean);
            Assert.True(vm.GetResult(6).AsBoolean);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.Equal(16L, vm.GetResult(8).AsInteger);
            Assert.Equal(34L, vm.GetResult(9).AsInteger);
            Assert.True(vm.GetResult(10).IsNil);
        }

        // ============================================================
        // Lua 5.3.4 公式テストスイート回帰テスト（math.lua / sort.lua）
        // ============================================================

        [Fact]
        public void OfficialLua534MathSuitePasses()
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }

            var path = Path.Combine(suiteDir, "math.lua");
            if (!File.Exists(path)) { return; }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = new LuaCompileOptions();
            var proto = LuaCompiler.Compile(rawBytes, "math.lua", compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 100_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, $"math.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534SortSuitePasses()
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }

            var path = Path.Combine(suiteDir, "sort.lua");
            if (!File.Exists(path)) { return; }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = new LuaCompileOptions
            {
                IsUseOSLibrary = true,
            };
            var proto = LuaCompiler.Compile(rawBytes, "sort.lua", compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 200_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            vm.Globals.TryRawSet(new LuaValue("_soft"), LuaValue.True); // xUnit 上では 5,000 件で高速回帰
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });
            var sw = Stopwatch.StartNew();
            LuaTable osClockOnly = new(arrayCapacity: 0, hashCapacity: 2);
            osClockOnly.TryRawSet(new LuaValue("clock"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
                ctx.Return(new LuaValue(sw.Elapsed.TotalSeconds)))));
            vm.Globals.TryRawSet(new LuaValue("os"), new LuaValue(osClockOnly));
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, $"sort.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        static string? FindLua534TestSuiteDir()
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                var candidate = Path.Combine(dir, "tests", "lua-5.3.4-tests");
                if (Directory.Exists(candidate)) { return candidate; }
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }
    }
}
