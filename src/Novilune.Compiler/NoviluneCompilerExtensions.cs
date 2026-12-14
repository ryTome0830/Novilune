using System;

namespace Novilune.Compiler
{
    /// <summary>
    /// <see cref="LuaCompiler"/> を <see cref="NoviluneVM.TextCompiler"/> へ接続するアダプタ。
    /// コーディングゲームや REPL で Lua の <c>load()</c> による動的コンパイルを有効化する際に使用する。
    /// </summary>
    public sealed class LuaTextCompilerAdapter : ILuaTextCompiler
    {
        readonly LuaCompileOptions? _options;

        public LuaTextCompilerAdapter(LuaCompileOptions? options = null)
        {
            _options = options;
        }

        public LuaTextCompileResult Compile(string source, string chunkName)
        {
            try
            {
                var proto = LuaCompiler.Compile(source, chunkName, _options);
                return LuaTextCompileResult.Success(proto);
            }
            catch (LuaCompileException ex)
            {
                return LuaTextCompileResult.Failure(ex.Message);
            }
        }
    }

    /// <summary>
    /// <see cref="NoviluneVM"/> へコンパイラ機能をオプトイン接続するための拡張メソッド。
    /// </summary>
    public static class NoviluneCompilerExtensions
    {
        /// <summary>
        /// VM の <c>load()</c> によるテキスト Lua ソースの動的コンパイルを有効化する。
        /// </summary>
        public static NoviluneVM EnableTextLoad(this NoviluneVM vm, LuaCompileOptions? options = null)
        {
            if (vm is null) { throw new ArgumentNullException(nameof(vm)); }
            vm.TextCompiler = new LuaTextCompilerAdapter(options);
            return vm;
        }
    }
}
