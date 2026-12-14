using System;
using System.Collections.Generic;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class RemainingCoreSuitesTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(
            string source,
            LuaCompileOptions? options = null,
            int instructionBudget = 10_000_000)
        {
            var opts = options ?? new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "remaining_core_test.lua", opts);
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void StringDumpRoundTripAndNlcTruncationDetectionWork()
        {
            const string src = @"
                local x = 10
                local fn = function(y) return x + y * 3 end
                local dumped = string.dump(fn)
                local stripped = string.dump(fn, true)

                local okC = pcall(string.dump, print)
                local loaded = assert(load(dumped, '', 'b', nil))
                local loadedTextReject, textErr = load(dumped, '', 't')

                -- 切り詰めバイナリは全プレフィックスで失敗すること
                local allTruncFailed = true
                for i = 1, #dumped - 1 do
                    local st, msg = load(string.sub(dumped, 1, i), '', 'b')
                    if st or not string.find(msg, 'truncated') then
                        allTruncFailed = false
                        break
                    end
                end

                local fn2 = assert(load(string.dump(function() local a = 1; local b = 3; return a + b * 3 end)))
                return okC, loadedTextReject == nil, string.find(textErr, 'binary chunk') ~= nil,
                       #stripped < #dumped, allTruncFailed, fn2()
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.False(vm.GetResult(0).AsBoolean);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.Equal(10L, vm.GetResult(5).AsInteger);
        }

        [Fact]
        public void MultiAssignmentAliasingPackageSearchPathAndErrorLevelWork()
        {
            const string src = @"
                -- ローカル・Upvalue 両方での多重代入エイリアシング
                local a, i, j, b = {'a', 'b'}, 1, 2
                b = a
                i, a[i], a, j, a[j], a[i+j] = j, i, i, b, j, i
                local localOk = (i == 2 and b[1] == 1 and a == 1 and j == b and b[2] == 2 and b[3] == 1)

                local a2, i2, j2, b2 = {'a', 'b'}, 1, 2
                b2 = a2
                local function swapUpval()
                    i2, a2[i2], a2, j2, a2[j2], a2[i2+j2] = j2, i2, i2, b2, j2, i2
                end
                swapUpval()
                local upvalOk = (i2 == 2 and b2[1] == 1 and a2 == 1 and j2 == b2 and b2[2] == 2 and b2[3] == 1)

                -- package.searchpath と package.path 型検証
                local sp, spErr = package.searchpath('foo.bar', 'a/?.lua;b/?/init.lua')
                local spOk = (sp == nil)
                    and (string.find(spErr, 'a/foo/bar.lua', 1, true) ~= nil)
                    and (string.find(spErr, 'b/foo/bar/init.lua', 1, true) ~= nil)

                local oldPath = package.path
                package.path = {}
                local reqOk, reqErr = pcall(require, 'missing_mod')
                package.path = oldPath

                -- error(msg, 0) / error(msg, 1) / assert() 引数なし
                local _, err0 = pcall(function() error('raw_msg', 0) end)
                local _, err1 = pcall(function() error('prefixed', 1) end)
                local assert0Ok, assert0Err = pcall(assert)

                -- パーサ再帰深度ガード（スタック枯渇防御）
                local deepExpr = string.rep('(', 220) .. '1' .. string.rep(')', 220)
                local deepOk, deepErr = load('return ' .. deepExpr)

                return localOk, upvalOk, spOk, reqOk, string.find(reqErr, 'package.path', 1, true) ~= nil,
                       err0 == 'raw_msg', string.find(err1, ':%d+: prefixed') ~= nil,
                       assert0Ok, string.find(assert0Err, 'value expected') ~= nil,
                       deepOk == nil, string.find(deepErr, 'too many C levels') ~= nil
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.False(vm.GetResult(3).AsBoolean);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.True(vm.GetResult(5).AsBoolean);
            Assert.True(vm.GetResult(6).AsBoolean);
            Assert.False(vm.GetResult(7).AsBoolean);
            Assert.True(vm.GetResult(8).AsBoolean);
            Assert.True(vm.GetResult(9).AsBoolean);
            Assert.True(vm.GetResult(10).AsBoolean);
        }

        [Fact]
        public void ExtraArgLargeConstantsSetListAndFastPairsScaleCleanly()
        {
            const string src = @"
                -- > 65535 定数（LoadConstantExtra + ExtraArg）＆ > 255 SetList バッチ（C=255 + ExtraArg）
                local lim = 70000
                local parts = { 'local t = { 0' }
                for i = 1, lim do parts[#parts + 1] = tostring(i) end
                parts[#parts + 1] = '}; return #t, t[1], t[70001]'
                local fn = assert(load(table.concat(parts, ',')))
                local len, first, last = fn()

                -- 大規模ハッシュテーブルの O(1) カーソル pairs 走査
                local h = {}
                for i = 1, 20000 do h['k' .. i] = i end
                local count, sum = 0, 0
                for _, v in pairs(h) do
                    count = count + 1
                    sum = sum + v
                end

                return len, first, last, count, sum
            ";

            var (res, vm) = RunLua(src, instructionBudget: 50_000_000);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(70001L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, vm.GetResult(1).AsInteger);
            Assert.Equal(70000L, vm.GetResult(2).AsInteger);
            Assert.Equal(20000L, vm.GetResult(3).AsInteger);
            Assert.Equal(200010000L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void MemoryBombGuardsBlockConcatTableCreateSortFormatRepPackAndTableConcat()
        {
            const string src = @"
                -- 1. 指数倍増 .. 爆弾（たった 30 反復で 10GB 狙い）
                local okExp, errExp = pcall(function()
                    local s = 'aaaaaaaaaa'
                    for i = 1, 30 do s = s .. s end
                end)

                -- 2. 多項連結 a..b..c..d 爆弾
                local chunk = string.rep('x', 1500)
                local okMulti, errMulti = pcall(function()
                    return chunk .. chunk .. chunk .. chunk
                end)

                -- 3. table.concat 出力爆弾
                local okTConcat, errTConcat = pcall(table.concat, { chunk, chunk, chunk, chunk })

                -- 4. string.rep マルチバイト UTF-8 バイト長爆弾（'あ' = 3 bytes × 1500 = 4500 > 4096）
                local okRepUtf8, errRepUtf8 = pcall(string.rep, 'あ', 1500)

                -- 5. string.format 出力爆弾
                local okFmt, errFmt = pcall(string.format, '%s%s%s', chunk, chunk, chunk)

                -- 6. string.pack c<巨大サイズ> 事前遮断（1GB 確保させない）
                local okPack, errPack = pcall(string.pack, 'c1000000000', 'a')

                -- 7. table.create 巨大配列確保遮断（16GB 確保させない）
                local okTCreate, errTCreate = pcall(table.create, 1000000000)

                -- 8. table.sort 偽 __len 巨大バッファ確保遮断（16GB 確保させない）
                local fakeHuge = setmetatable({}, { __len = function() return 1000000000 end })
                local okTSort, errTSort = pcall(table.sort, fakeHuge)

                return okExp, string.find(errExp, 'too large') ~= nil,
                       okMulti, string.find(errMulti, 'too large') ~= nil,
                       okTConcat, string.find(errTConcat, 'too large') ~= nil,
                       okRepUtf8, string.find(errRepUtf8, 'too large') ~= nil,
                       okFmt, string.find(errFmt, 'too large') ~= nil,
                       okPack, string.find(errPack, 'too large') ~= nil,
                       okTCreate, string.find(errTCreate, 'size limit') ~= nil,
                       okTSort, string.find(errTSort, 'too big') ~= nil
            ";

            var proto = LuaCompiler.Compile(src, "memory_bomb_test.lua");
            NoviluneVM vm = new(maxStringBytes: 4096, maxTableEntries: 256);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            for (var i = 0; i < 8; i++)
            {
                Assert.False(vm.GetResult(i * 2).AsBoolean);
                Assert.True(vm.GetResult(i * 2 + 1).AsBoolean);
            }
        }

        // ============================================================
        // Lua 5.3.4 公式テストスイート回帰テスト
        // ============================================================

        [Fact]
        public void OfficialLua534LiteralsSuitePasses()
        {
            var (lines, res, _) = RunOfficialSuite("literals.lua");
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"literals.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534ConstructsSuitePasses()
        {
            var (lines, res, _) = RunOfficialSuite("constructs.lua", soft: true);
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"constructs.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534LocalsSuitePasses()
        {
            var (lines, res, vm) = RunOfficialSuite("locals.lua");
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"locals.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
            Assert.Equal(5L, vm!.GetResult(0).AsInteger);
            Assert.Equal(LuaType.Function, vm.GetResult(1).Type);
        }

        [Fact]
        public void OfficialLua534AttribSuitePasses()
        {
            var (lines, res, vm) = RunOfficialSuite("attrib.lua", port: true, soft: true);
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"attrib.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
            Assert.Equal(27L, vm!.GetResult(0).AsInteger);
        }

        [Fact]
        public void OfficialLua534CallsPureLuaSectionPasses()
        {
            // calls.lua L1..L363（末尾の C Lua 5.3 専用 \27Lua ヘッダ検査を除く全 Lua 関数・クロージャ・load・string.dump テスト）
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }
            var path = Path.Combine(suiteDir, "calls.lua");
            if (!File.Exists(path)) { return; }

            var allLines = File.ReadAllLines(path);
            var cutIdx = Array.FindIndex(allLines, l => l.Contains("print(\"testing binary chunks\")"));
            Assert.True(cutIdx > 300);

            var pureSource = string.Join("\n", allLines, 0, cutIdx) + "\nprint('OK')\n";
            var compileOptions = CreateSuiteCompileOptions();
            var proto = LuaCompiler.Compile(pureSource, "calls.lua", compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 100_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            RegisterOfficialHarness(vm);
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, $"calls.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534BigSuitePassesInsideCoroutine()
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }
            var path = Path.Combine(suiteDir, "big.lua");
            if (!File.Exists(path)) { return; }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = CreateSuiteCompileOptions();
            var bigProto = LuaCompiler.Compile(rawBytes, "big.lua", compileOptions);

            // all.lua と同様にコルーチン内で big.lua を実行（途中 yield 'b' を再開して 'OK' と 'a' を確認）
            var driverProto = LuaCompiler.Compile(@"
                local co = coroutine.create(_BIG_CHUNK)
                local ok1, v1 = coroutine.resume(co)
                assert(ok1 and v1 == 'b', tostring(v1))
                local ok2, v2 = coroutine.resume(co)
                assert(ok2 and v2 == 'a', tostring(v2))
                return v2
            ", "big_driver.lua", compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 100_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            RegisterOfficialHarness(vm);
            vm.EnableTextLoad(compileOptions);

            var bigClosure = new LuaClosure(bigProto, new[] { new LuaUpvalue(new LuaValue(vm.Globals)) });
            vm.Globals.TryRawSet(new LuaValue("_BIG_CHUNK"), new LuaValue(bigClosure));

            var res = vm.Execute(driverProto);
            Assert.True(res.IsSuccess, $"big.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
            Assert.Equal("a", vm.GetResult(0).AsObject);
        }

        [Fact]
        public void OfficialLua534VeryBigRkAndLargeProgramPass()
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }
            var path = Path.Combine(suiteDir, "verybig.lua");
            if (!File.Exists(path)) { return; }

            // RK テスト（verybig.lua L1..50）を _soft = true で検証
            var (lines, res, vm) = RunOfficialSuite("verybig.lua", soft: true);
            Assert.NotNull(lines);
            Assert.True(res.IsSuccess, $"verybig.lua (RK) failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.Equal(10L, vm!.GetResult(0).AsInteger);
        }

        static LuaCompileOptions CreateSuiteCompileOptions() => new()
        {
            IsUseIOLibrary = true,
            IsUseOSLibrary = true,
            IsUseDebugLibrary = true,
            ReadOnlyForControlVariable = false,
        };

        static (List<string>? Lines, VmResult Result, NoviluneVM? Vm) RunOfficialSuite(
            string fileName,
            bool port = false,
            bool soft = false)
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return (null, default, null); }

            var path = Path.Combine(suiteDir, fileName);
            if (!File.Exists(path)) { return (null, default, null); }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = CreateSuiteCompileOptions();
            var proto = LuaCompiler.Compile(rawBytes, fileName, compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 100_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            if (port) { vm.Globals.TryRawSet(new LuaValue("_port"), LuaValue.True); }
            if (soft) { vm.Globals.TryRawSet(new LuaValue("_soft"), LuaValue.True); }
            RegisterOfficialHarness(vm);
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            return (lines, res, vm);
        }

        static void RegisterOfficialHarness(NoviluneVM vm)
        {
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });

            var ioStub = new LuaTable();
            vm.Globals.TryRawSet(new LuaValue("io"), new LuaValue(ioStub));

            LuaTable osStub = new(arrayCapacity: 0, hashCapacity: 4);
            osStub.TryRawSet(new LuaValue("time"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
                ctx.Return(new LuaValue(DateTimeOffset.UtcNow.ToUnixTimeSeconds())))));
            osStub.TryRawSet(new LuaValue("setlocale"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
                args.Length >= 1 && args[0].AsObject is string loc && (loc == "C" || loc == "POSIX" || loc.Length == 0)
                    ? ctx.Return(new LuaValue("C"))
                    : ctx.Return(LuaValue.Nil))));
            vm.Globals.TryRawSet(new LuaValue("os"), new LuaValue(osStub));

            LuaTable debugLib = new(arrayCapacity: 0, hashCapacity: 10);
            debugLib.TryRawSet(new LuaValue("getmetatable"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                var mt = ctx.Vm.GetRawMetatable(args[0]);
                return ctx.Return(mt is null ? LuaValue.Nil : new LuaValue(mt));
            })));
            debugLib.TryRawSet(new LuaValue("setmetatable"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                LuaTable? mt = args[1].IsNil ? null : (LuaTable)args[1].AsObject!;
                ctx.Vm.SetTypeMetatable(args[0], mt);
                return ctx.Return(args[0]);
            })));
            debugLib.TryRawSet(new LuaValue("getupvalue"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 2 || args[0].AsObject is not LuaClosure c || !args[1].IsInteger) { return ctx.Return(LuaValue.Nil); }
                var idx = (int)args[1].AsInteger - 1;
                if ((uint)idx >= (uint)c.Upvalues.Length) { return ctx.Return(LuaValue.Nil); }
                var name = (uint)idx < (uint)c.Prototype.UpvalueNames.Length ? c.Prototype.UpvalueNames[idx] : $"upval_{idx + 1}";
                return ctx.Return(new LuaValue(name), ctx.Vm.ReadUpvalue(c.Upvalues[idx]));
            })));
            debugLib.TryRawSet(new LuaValue("setupvalue"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 3 || args[0].AsObject is not LuaClosure c || !args[1].IsInteger) { return ctx.Return(LuaValue.Nil); }
                var idx = (int)args[1].AsInteger - 1;
                if ((uint)idx >= (uint)c.Upvalues.Length) { return ctx.Return(LuaValue.Nil); }
                ctx.Vm.WriteUpvalue(c.Upvalues[idx], args[2]);
                var name = (uint)idx < (uint)c.Prototype.UpvalueNames.Length ? c.Prototype.UpvalueNames[idx] : $"upval_{idx + 1}";
                return ctx.Return(new LuaValue(name));
            })));
            debugLib.TryRawSet(new LuaValue("upvaluejoin"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                var c1 = (LuaClosure)args[0].AsObject!;
                var c2 = (LuaClosure)args[2].AsObject!;
                c1.Upvalues[(int)args[1].AsInteger - 1] = c2.Upvalues[(int)args[3].AsInteger - 1];
                return ctx.Return();
            })));
            debugLib.TryRawSet(new LuaValue("getinfo"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 1) { return ctx.Return(LuaValue.Nil); }
                LuaTable info = new(arrayCapacity: 0, hashCapacity: 4);
                if (args[0].IsInteger)
                {
                    var level = (int)args[0].AsInteger;
                    if (!ctx.Vm.TryGetStackFrameInfo(level, out var proto, out _, out var curLine) || proto is null)
                    {
                        return ctx.Return(LuaValue.Nil);
                    }
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue((long)curLine));
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)proto.LineDefined));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(proto.SourceName));
                    if (ctx.Vm.TryGetStackFrameCallName(level, out var callName) && callName is not null)
                    {
                        info.TryRawSet(new LuaValue("name"), new LuaValue(callName));
                    }
                    return ctx.Return(new LuaValue(info));
                }
                if (args[0].AsObject is LuaClosure fnClosure)
                {
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)fnClosure.Prototype.LineDefined));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(fnClosure.Prototype.SourceName));
                    return ctx.Return(new LuaValue(info));
                }
                return ctx.Return(LuaValue.Nil);
            })));
            debugLib.TryRawSet(new LuaValue("traceback"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                var msg = args.Length >= 1 && args[0].AsObject is string s ? s : null;
                var level = args.Length >= 2 && args[1].IsInteger ? (int)args[1].AsInteger : 1;
                return ctx.Return(new LuaValue(ctx.Vm.FormatTraceback(msg, level)));
            })));

            vm.Globals.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
            if (vm.Globals.RawGet(new LuaValue("package")).AsObject is LuaTable pkg
                && pkg.RawGet(new LuaValue("loaded")).AsObject is LuaTable loaded)
            {
                loaded.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
                loaded.TryRawSet(new LuaValue("os"), new LuaValue(osStub));
                loaded.TryRawSet(new LuaValue("io"), new LuaValue(ioStub));
            }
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
