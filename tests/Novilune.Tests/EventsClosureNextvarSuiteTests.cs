using System;
using System.Collections.Generic;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class EventsClosureNextvarSuiteTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(
            string source,
            LuaCompileOptions? options = null,
            int instructionBudget = 5_000_000)
        {
            var opts = options ?? new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "events_closure_nextvar_test.lua", opts);
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void ClosureCachingAndForControlVariableOptionWorkAsExpected()
        {
            const string src = @"
                local a = {}
                for i = 1, 5 do
                    a[i] = function(x) return x + a + _ENV end
                end
                local sameCached = (a[3] == a[4]) and (a[4] == a[5])

                local b = {}
                for i = 1, 5 do
                    b[i] = function(x) return i + x end
                end
                local distinctCaptured = (b[3] ~= b[4]) and (b[3](10) == 13) and (b[4](10) == 14)

                local function factory()
                    return function(x) return math.sin(_ENV[x]) end
                end
                local factoryCached = (factory() == factory())

                -- ReadOnlyForControlVariable = false で Lua 5.3 互換の制御変数書き換えを許可
                local getters = {}
                for i = 1, 3 do
                    getters[i] = { set = function(v) i = v end, get = function() return i end }
                end
                getters[1].set(99)
                local mutated = (getters[1].get() == 99) and (getters[2].get() == 2)

                return sameCached, distinctCaptured, factoryCached, mutated
            ";

            var lua53Opts = new LuaCompileOptions { ReadOnlyForControlVariable = false };
            var (res, vm) = RunLua(src, lua53Opts);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);

            // 既定（Lua 5.5 モード）では数値 for 制御変数への再代入をコンパイルエラーとして拒否
            Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("for i = 1, 3 do i = 10 end", "readonly_for.lua"));
        }

        [Fact]
        public void TableTombstoneDeletionNumericForCoercionAndIPairsMetamethodWork()
        {
            const string src = @"
                -- pairs 走査中にハッシュキーを削除しても全件走査できること（トゥームストーン）
                local t = { [{1}] = 1, [{2}] = 2, ['abc'] = 3, [100.5] = 4, [4] = 5 }
                local visited = 0
                for k, v in pairs(t) do
                    visited = visited + 1
                    assert(t[k] == v)
                    t[k] = nil
                    assert(t[k] == nil)
                end

                -- table.remove(a, #a + 1) が末尾要素を破壊しないこと
                local arr = { 10, 20, 30, 40 }
                local remOut = table.remove(arr, #arr + 1)
                local tailIntact = (remOut == nil) and (#arr == 4) and (arr[4] == 40)

                -- 数値 for の文字列・小数・無限大強制変換（Lua 5.3 forlimit 準拠）
                local cStr = 0
                for i = '10', '1', '-2' do
                    assert(math.type(i) == 'integer')
                    cStr = cStr + 1
                end

                local cFloatLim = 0
                for i = 1, '10.8' do
                    assert(math.type(i) == 'integer')
                    cFloatLim = cFloatLim + 1
                end

                local cNegLim = 0
                for i = 0, ' -3.4  ', -1 do
                    assert(math.type(i) == 'integer')
                    cNegLim = cNegLim + 1
                end

                local cHuge = 0
                for i = 1, math.huge do
                    if i > 5 then break end
                    assert(math.type(i) == 'integer')
                    cHuge = cHuge + 1
                end

                local cEmpty = 0
                for i = math.mininteger, -10e100 do cEmpty = cEmpty + 1 end
                for i = math.maxinteger, 10e100, -1 do cEmpty = cEmpty + 1 end

                local cFloatLoop = 0
                for i = 1.0, 5 do
                    assert(math.type(i) == 'float')
                    cFloatLoop = cFloatLoop + 1
                end

                -- ipairs の __index メタメソッド対応
                local virtual = setmetatable({ n = 4 }, {
                    __index = function(self, k)
                        if k <= self.n then return k * 10 end
                    end
                })
                local ipSum = 0
                for k, v in ipairs(virtual) do
                    assert(v == k * 10)
                    ipSum = ipSum + v
                end

                return visited, tailIntact, cStr, cFloatLim, cNegLim, cHuge, cEmpty, cFloatLoop, ipSum
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(5L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Equal(5L, vm.GetResult(2).AsInteger);
            Assert.Equal(10L, vm.GetResult(3).AsInteger);
            Assert.Equal(4L, vm.GetResult(4).AsInteger);
            Assert.Equal(5L, vm.GetResult(5).AsInteger);
            Assert.Equal(0L, vm.GetResult(6).AsInteger);
            Assert.Equal(5L, vm.GetResult(7).AsInteger);
            Assert.Equal(100L, vm.GetResult(8).AsInteger);
        }

        [Fact]
        public void PerTypeBasicMetatablesWorkViaHostApi()
        {
            const string src = @"
                local numIndex = (10)[3]
                local numLen = #3.45
                local boolIndex = (false)[true]
                local nilAdd1 = 10 + nil
                local nilAdd2 = nil + nil
                return numIndex, numLen, boolIndex, nilAdd1, nilAdd2
            ";

            var proto = LuaCompiler.Compile(src, "basic_mt_test.lua");
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);

            var numMt = new LuaTable();
            numMt.TryRawSet(new LuaValue("__index"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
                ctx.Return(new LuaValue(args[0].AsInteger + args[1].AsInteger)))));
            numMt.TryRawSet(new LuaValue("__len"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
                ctx.Return(new LuaValue((long)Math.Floor(args[0].AsNumber))))));
            vm.SetTypeMetatable(new LuaValue(0L), numMt);

            var boolMt = new LuaTable();
            boolMt.TryRawSet(new LuaValue("__index"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
                ctx.Return(LuaValue.FromBoolean(args[0].AsBoolean || args[1].AsBoolean)))));
            vm.SetTypeMetatable(LuaValue.True, boolMt);

            var nilMt = new LuaTable();
            nilMt.TryRawSet(new LuaValue("__add"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                var a = args[0].IsNil ? 0L : args[0].AsInteger;
                var b = args[1].IsNil ? 0L : args[1].AsInteger;
                return ctx.Return(new LuaValue(a + b));
            })));
            vm.SetTypeMetatable(LuaValue.Nil, nilMt);

            Assert.Same(numMt, vm.GetRawMetatable(new LuaValue(-99L)));
            Assert.Same(boolMt, vm.GetRawMetatable(LuaValue.False));
            Assert.Same(nilMt, vm.GetRawMetatable(LuaValue.Nil));

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(13L, vm.GetResult(0).AsInteger);
            Assert.Equal(3L, vm.GetResult(1).AsInteger);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.Equal(10L, vm.GetResult(3).AsInteger);
            Assert.Equal(0L, vm.GetResult(4).AsInteger);
        }

        // ============================================================
        // Lua 5.3.4 公式テストスイート回帰テスト（closure.lua / nextvar.lua / events.lua）
        // ============================================================

        [Fact]
        public void OfficialLua534ClosureSuitePasses()
        {
            var (lines, res, _) = RunOfficialSuite("closure.lua");
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"closure.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534NextvarSuitePasses()
        {
            var (lines, res, _) = RunOfficialSuite("nextvar.lua");
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"nextvar.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
        }

        [Fact]
        public void OfficialLua534EventsSuitePasses()
        {
            var (lines, res, vm) = RunOfficialSuite("events.lua");
            if (lines is null) { return; }
            Assert.True(res.IsSuccess, $"events.lua failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Equal("OK", lines[lines.Count - 1]);
            Assert.Equal(12L, vm!.GetResult(0).AsInteger);
        }

        static (List<string>? Lines, VmResult Result, NoviluneVM? Vm) RunOfficialSuite(string fileName)
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return (null, default, null); }

            var path = Path.Combine(suiteDir, fileName);
            if (!File.Exists(path)) { return (null, default, null); }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = new LuaCompileOptions
            {
                IsUseIOLibrary = true,
                IsUseOSLibrary = true,
                IsUseDebugLibrary = true,
                ReadOnlyForControlVariable = false,
            };
            var proto = LuaCompiler.Compile(rawBytes, fileName, compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(instructionBudget: 100_000_000, outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            RegisterOfficialTestHarness(vm);
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            return (lines, res, vm);
        }

        static void RegisterOfficialTestHarness(NoviluneVM vm)
        {
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });

            vm.Globals.TryRawSet(new LuaValue("io"), new LuaValue(new LuaTable()));

            LuaTable debugLib = new(arrayCapacity: 0, hashCapacity: 8);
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
            debugLib.TryRawSet(new LuaValue("upvalueid"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                var n = (int)args[1].AsInteger;
                if (args[0].AsObject is LuaClosure closure)
                {
                    var idx = n - 1;
                    if ((uint)idx >= (uint)closure.Upvalues.Length) { return ctx.Error("invalid upvalue index"); }
                    return ctx.Return(new LuaValue(closure.Upvalues[idx]));
                }
                if (args[0].AsObject is LuaNativeFunction nativeFn && n == 1 && nativeFn.Target is not null)
                {
                    return ctx.Return(new LuaValue(nativeFn.Target));
                }
                return ctx.Error("invalid upvalue index");
            })));
            debugLib.TryRawSet(new LuaValue("upvaluejoin"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 4
                    || args[0].AsObject is not LuaClosure c1 || !args[1].IsInteger
                    || args[2].AsObject is not LuaClosure c2 || !args[3].IsInteger)
                {
                    return ctx.Error("bad arguments to 'debug.upvaluejoin'");
                }
                var i1 = (int)args[1].AsInteger - 1;
                var i2 = (int)args[3].AsInteger - 1;
                if ((uint)i1 >= (uint)c1.Upvalues.Length || (uint)i2 >= (uint)c2.Upvalues.Length)
                {
                    return ctx.Error("invalid upvalue index");
                }
                c1.Upvalues[i1] = c2.Upvalues[i2];
                return ctx.Return();
            })));

            vm.Globals.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
            if (vm.Globals.RawGet(new LuaValue("package")).AsObject is LuaTable pkg
                && pkg.RawGet(new LuaValue("loaded")).AsObject is LuaTable loaded)
            {
                loaded.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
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
