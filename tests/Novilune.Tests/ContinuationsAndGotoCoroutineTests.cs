using System;
using System.Collections.Generic;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class ContinuationsAndGotoCoroutineTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, int instructionBudget = 5_000_000)
        {
            var opts = new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "cont_goto_co_test.lua", opts);
            NoviluneVM vm = new(instructionBudget: instructionBudget);
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        // ============================================================
        // フラット継続: pcall / xpcall / メタメソッド越しの Yield + 任意エラーオブジェクト
        // ============================================================

        [Fact]
        public void CoroutineYieldsAcrossPCallXPCallAndPropagatesArbitraryErrorObjects()
        {
            const string src = @"
                local function f(a, b)
                    a = coroutine.yield(a)
                    error({ sum = a + b })
                end
                local function handler(errObj)
                    return errObj.sum * 2
                end

                local co = coroutine.wrap(function()
                    coroutine.yield(xpcall(f, handler, 10, 20))
                    return 'done'
                end)

                local y1 = co()
                local ok, handled = co(100)
                local fin = co()

                -- pcall 越しでも任意関数オブジェクトがそのまま返る
                local marker = function() end
                local ok2, errFn = pcall(function() error(marker) end)

                return y1, ok, handled, fin, ok2, errFn == marker
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.False(vm.GetResult(1).AsBoolean);
            Assert.Equal(240L, vm.GetResult(2).AsInteger);
            Assert.Equal("done", vm.GetResult(3).AsObject);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.True(vm.GetResult(5).AsBoolean);
        }

        [Fact]
        public void CoroutineYieldsInsideArithmeticComparisonConcatIndexAndNewIndexMetamethods()
        {
            const string src = @"
                local log = {}
                local mt = {
                    __add = function(a, b) coroutine.yield('add'); return a.v + b.v end,
                    __lt = function(a, b) coroutine.yield('lt'); return a.v < b.v end,
                    __concat = function(a, b)
                        coroutine.yield('concat')
                        local av = type(a) == 'table' and a.v or a
                        local bv = type(b) == 'table' and b.v or b
                        return av .. bv
                    end,
                    __index = function(t, k) coroutine.yield('idx:' .. k); return t.store[k] end,
                    __newindex = function(t, k, v) coroutine.yield('nidx:' .. k); t.store[k] = v end,
                }
                local function box(v) return setmetatable({ v = v, store = {} }, mt) end

                local co = coroutine.create(function()
                    local a, b = box(10), box(20)
                    local s = a + b
                    local le = a <= b -- __le 未定義時は not (b < a) 経由で __lt を呼ぶ
                    local cat = 'x' .. a .. b .. 'y'
                    a.key = 99
                    local got = a.key
                    return s, le, cat, got
                end)

                local r1, r2, r3, r4
                while true do
                    local ok, v1, v2, v3, v4 = coroutine.resume(co)
                    assert(ok, v1)
                    if coroutine.status(co) == 'dead' then
                        r1, r2, r3, r4 = v1, v2, v3, v4
                        break
                    end
                    log[#log + 1] = v1
                end

                return table.concat(log, ','), r1, r2, r3, r4
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("add,lt,concat,concat,nidx:key,idx:key", vm.GetResult(0).AsObject);
            Assert.Equal(30L, vm.GetResult(1).AsInteger);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.Equal("x1020y", vm.GetResult(3).AsObject);
            Assert.Equal(99L, vm.GetResult(4).AsInteger);
        }

        // ============================================================
        // 語彙的 _ENV・短絡評価ローカル保護・弱参照テーブル・LineInfo
        // ============================================================

        [Fact]
        public void LexicalEnvShortCircuitLocalSafetyWeakTablesAndLineInfoWork()
        {
            const string src = @"
                -- 短絡評価 and/or で左辺評価がローカル変数を破壊しないこと
                local function unwrap(a)
                    a = type(a) == 'table' and a.x or a
                    return a
                end
                local u1 = unwrap({ x = 42 })
                local u2 = unwrap(7)

                -- テーブルコンストラクタでの自己参照ローカル保護
                local node = { v = 1 }
                node = { prev = node, v = 2 }

                -- 語彙的 local _ENV
                local custom = { val = 123 }
                local envRead
                do
                    local _ENV = custom
                    envRead = function() return val end
                end

                -- 弱参照テーブル (__mode = 'kv')
                local weak = setmetatable({}, { __mode = 'kv' })
                local obj = {}
                weak[1] = obj
                local beforeGc = weak[1] == obj
                obj = nil
                collectgarbage()
                local afterGc = weak[1] == nil

                return u1, u2, node.v, node.prev.v, envRead(), beforeGc, afterGc
            ";

            var proto = LuaCompiler.Compile(src, "lexical_weak_line_test.lua");
            Assert.Equal(proto.Code.Length, proto.LineInfo.Length);
            Assert.Contains(proto.LineInfo, line => line > 1);

            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(42L, vm.GetResult(0).AsInteger);
            Assert.Equal(7L, vm.GetResult(1).AsInteger);
            Assert.Equal(2L, vm.GetResult(2).AsInteger);
            Assert.Equal(1L, vm.GetResult(3).AsInteger);
            Assert.Equal(123L, vm.GetResult(4).AsInteger);
            Assert.True(vm.GetResult(5).AsBoolean);
            Assert.True(vm.GetResult(6).AsBoolean);
        }

        [Fact]
        public void InfiniteCoroutineRecursionFailsCleanlyWithoutStackOverflow()
        {
            const string src = @"
                local a
                a = function(fn) coroutine.wrap(fn)(fn) end
                local ok, err = pcall(a, a)
                return ok, err
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.False(vm.GetResult(0).AsBoolean);
            Assert.Contains("stack overflow", (string)vm.GetResult(1).AsObject!, StringComparison.OrdinalIgnoreCase);
        }

        // ============================================================
        // Lua 5.3.4 公式テストスイート回帰テスト（goto.lua / coroutine.lua）
        // ============================================================

        [Theory]
        [InlineData("goto.lua", "OK")]
        [InlineData("coroutine.lua", "skipping coroutine API tests")]
        public void OfficialLua534GotoAndCoroutineSuitesPass(string scriptFileName, string expectedLastFragment)
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null) { return; }

            var path = Path.Combine(suiteDir, scriptFileName);
            if (!File.Exists(path)) { return; }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = new LuaCompileOptions
            {
                IsUseOSLibrary = true,
                IsUseDebugLibrary = true,
            };
            var proto = LuaCompiler.Compile(rawBytes, scriptFileName, compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(
                instructionBudget: 100_000_000,
                outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            vm.Globals.TryRawSet(new LuaValue("_port"), LuaValue.True);
            RegisterTestOnlyDebugAndGc(vm);
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, $"{scriptFileName} failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.Contains(expectedLastFragment, lines[lines.Count - 1], StringComparison.OrdinalIgnoreCase);
        }

        static void RegisterTestOnlyDebugAndGc(NoviluneVM vm)
        {
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });

            LuaTable debugLib = new(arrayCapacity: 0, hashCapacity: 4);
            debugLib.TryRawSet(new LuaValue("upvalueid"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 2 || args[0].AsObject is not LuaClosure closure || !args[1].IsInteger)
                {
                    return ctx.Return(LuaValue.Nil);
                }
                var idx = (int)args[1].AsInteger - 1;
                return (uint)idx < (uint)closure.Upvalues.Length
                    ? ctx.Return(new LuaValue(closure.Upvalues[idx]))
                    : ctx.Return(LuaValue.Nil);
            })));
            debugLib.TryRawSet(new LuaValue("setupvalue"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 3 || args[0].AsObject is not LuaClosure closure || !args[1].IsInteger)
                {
                    return ctx.Return(LuaValue.Nil);
                }
                var idx = (int)args[1].AsInteger - 1;
                if ((uint)idx >= (uint)closure.Upvalues.Length) { return ctx.Return(LuaValue.Nil); }
                closure.Upvalues[idx].Set(Array.Empty<LuaValue>(), args[2]);
                return ctx.Return(new LuaValue($"upval_{idx + 1}"));
            })));
            debugLib.TryRawSet(new LuaValue("getinfo"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                LuaThread? targetThread = null;
                var argIdx = 0;
                if (args.Length > 0 && args[0].AsObject is LuaThread thr)
                {
                    targetThread = thr;
                    argIdx = 1;
                }
                if (argIdx >= args.Length) { return ctx.Return(LuaValue.Nil); }

                var target = args[argIdx];
                LuaTable info = new(arrayCapacity: 0, hashCapacity: 4);
                if (target.IsInteger)
                {
                    var level = (int)target.AsInteger;
                    var ok = targetThread is not null
                        ? targetThread.TryGetStackFrameInfo(level, out var proto, out _, out var curLine)
                        : ctx.Vm.TryGetStackFrameInfo(level, out proto, out _, out curLine);
                    if (!ok || proto is null) { return ctx.Return(LuaValue.Nil); }
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue((long)curLine));
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)proto.LineDefined));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(proto.SourceName));
                    return ctx.Return(new LuaValue(info));
                }
                if (target.AsObject is LuaClosure fnClosure)
                {
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)fnClosure.Prototype.LineDefined));
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue(-1L));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(fnClosure.Prototype.SourceName));
                    return ctx.Return(new LuaValue(info));
                }
                return ctx.Return(LuaValue.Nil);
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
