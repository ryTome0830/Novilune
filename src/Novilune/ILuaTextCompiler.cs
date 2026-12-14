using System;

namespace Novilune
{
    /// <summary>
    /// <see cref="ILuaTextCompiler.Compile"/> の結果（成功プロトタイプ、または構文／コンパイルエラー文字列）。
    /// </summary>
    public readonly struct LuaTextCompileResult
    {
        public bool IsSuccess { get; }
        public LuaPrototype? Prototype { get; }
        public string? ErrorMessage { get; }

        LuaTextCompileResult(bool isSuccess, LuaPrototype? prototype, string? errorMessage)
        {
            IsSuccess = isSuccess;
            Prototype = prototype;
            ErrorMessage = errorMessage;
        }

        public static LuaTextCompileResult Success(LuaPrototype prototype)
        {
            if (prototype is null) { throw new ArgumentNullException(nameof(prototype)); }
            return new(true, prototype, null);
        }

        public static LuaTextCompileResult Failure(string errorMessage)
            => new(false, null, errorMessage ?? "Compile error.");
    }

    /// <summary>
    /// Lua 組み込み <c>load()</c> へテキストコンパイラを差し込むための依存逆転ポート。
    /// コア VM（Novilune.dll）を Novilune.Compiler.dll から完全に分離したまま動的コンパイルをオプトイン有効化できる。
    /// </summary>
    public interface ILuaTextCompiler
    {
        LuaTextCompileResult Compile(string source, string chunkName);
    }
}
