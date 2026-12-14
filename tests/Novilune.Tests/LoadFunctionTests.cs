using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class LoadFunctionTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(
            string source,
            bool enableTextLoad = true,
            LuaCompileOptions? loadCompileOptions = null,
            OpCodeScrambler? binaryScrambler = null,
            LuaTable? extraGlobals = null)
        {
            var proto = LuaCompiler.Compile(source, "load_test.lua");
            NoviluneVM vm = new(globals: extraGlobals);
            NoviluneStdLib.Register(vm);
            if (enableTextLoad)
            {
                vm.EnableTextLoad(loadCompileOptions);
            }
            vm.BinaryLoadScrambler = binaryScrambler;
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void LoadCompilesTextChunksSupportsVarargsAndReturnsNilErrOnSyntaxError()
        {
            const string src = @"
                local fn, err = load('local a, b = ...; return a + b, a * b', 'calc.lua', 't')
                assert(fn ~= nil, err)
                local sum, prod = fn(6, 7)

                local badFn, badErr = load('return 1 + * 2', 'broken.lua')
                local forbiddenFn, forbiddenErr = load('return io.open(""x"")', 'sandbox.lua')

                return sum, prod, badFn == nil, badErr ~= nil, forbiddenFn == nil, forbiddenErr
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(13L, vm.GetResult(0).AsInteger);
            Assert.Equal(42L, vm.GetResult(1).AsInteger);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.Contains("io", (string)vm.GetResult(5).AsObject!);
        }

        [Fact]
        public void LoadSupportsCustomEnvSandboxingAndExplicitNilEnv()
        {
            const string src = @"
                outerSecret = 999
                local env = { x = 10, y = 32 }
                local fn = assert(load('z = x + y; return z, outerSecret', 'sandbox', 't', env))
                local z, leaked = fn()

                -- 第 4 引数に明示 nil を渡すと _ENV = nil になりグローバル参照は失敗する
                local nilEnvFn = assert(load('return someGlobal', 'nilenv', 't', nil))
                local okNilEnv = pcall(nilEnvFn)

                return z, env.z, leaked == nil, okNilEnv
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(42L, vm.GetResult(0).AsInteger);
            Assert.Equal(42L, vm.GetResult(1).AsInteger);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.False(vm.GetResult(3).AsBoolean);
        }

        [Fact]
        public void LoadSupportsReaderFunctionAndRejectsInvalidReaderReturn()
        {
            const string src = @"
                local parts = { 'local s = 0; ', 'for i = 1, 5 do ', 's = s + i ', 'end; return s' }
                local idx = 0
                local fn = assert(load(function()
                    idx = idx + 1
                    return parts[idx]
                end))

                local badFn, badErr = load(function() return {} end)
                return fn(), badFn == nil, badErr
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(15L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Contains("reader function must return a string", (string)vm.GetResult(2).AsObject!);
        }

        [Fact]
        public void LoadSupportsBinaryChunksModeChecksAndDisabledTextCompiler()
        {
            var scrambler = OpCodeScrambler.FromSeed(0xABCD_1234_5678UL);
            var targetProto = LuaCompiler.Compile("local x = ...; return x * 3 + 1", "bin_chunk.lua");
            var nlcBytes = NoviluneBinary.Save(targetProto, scrambler, embedSeed: false);
            var binLuaStr = NoviluneBinary.ToBinaryLuaString(nlcBytes);

            var globals = new LuaTable(0, 4);
            globals.TryRawSet(new LuaValue("BIN_CHUNK"), new LuaValue(binLuaStr));

            // TextCompiler 未接続（AOT 配布構成）: テキストは拒否、バイナリはロード可能
            const string src = @"
                local txtFn, txtErr = load('return 1', 't', 't')
                local rejBinFn, rejBinErr = load(BIN_CHUNK, 'b', 't')
                local rejTxtFn, rejTxtErr = load('return 1', 't', 'b')
                local binFn, binErr = load(BIN_CHUNK, 'b', 'b')
                assert(binFn ~= nil, binErr)

                return txtFn == nil, txtErr, rejBinFn == nil, rejBinErr, rejTxtFn == nil, rejTxtErr, binFn(10)
            ";

            var (res, vm) = RunLua(src, enableTextLoad: false, binaryScrambler: scrambler, extraGlobals: globals);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Contains("disabled", (string)vm.GetResult(1).AsObject!);
            Assert.True(vm.GetResult(2).AsBoolean);
            Assert.Contains("binary chunk", (string)vm.GetResult(3).AsObject!);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.Contains("text chunk", (string)vm.GetResult(5).AsObject!);
            Assert.Equal(31L, vm.GetResult(6).AsInteger);
        }
    }
}
