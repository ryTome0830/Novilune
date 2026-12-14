using System;
using System.Collections.Generic;

namespace Novilune
{
    public enum LuaModuleLoadKind : byte
    {
        NotFound = 0,
        Prototype = 1,
        NativeLoader = 2,
        Value = 3,
        Error = 4,
    }

    /// <summary>
    /// <see cref="ILuaModuleLoader.LoadModule"/> の解決結果。
    /// Unity の Addressables / Resources（.nlc バイナリ）や C# ネイティブモジュールを統一的に返せる。
    /// </summary>
    public readonly struct LuaModuleLoadResult
    {
        public LuaModuleLoadKind Kind { get; }
        public LuaPrototype? Prototype { get; }
        public LuaNativeFunction? NativeLoader { get; }
        public LuaValue Value { get; }
        public string? Message { get; }

        LuaModuleLoadResult(
            LuaModuleLoadKind kind,
            LuaPrototype? prototype,
            LuaNativeFunction? nativeLoader,
            LuaValue value,
            string? message)
        {
            Kind = kind;
            Prototype = prototype;
            NativeLoader = nativeLoader;
            Value = value;
            Message = message;
        }

        public static LuaModuleLoadResult NotFound(string? detail = null)
            => new(LuaModuleLoadKind.NotFound, null, null, LuaValue.Nil, detail);

        public static LuaModuleLoadResult FromPrototype(LuaPrototype prototype)
        {
            if (prototype is null) { throw new ArgumentNullException(nameof(prototype)); }
            return new(LuaModuleLoadKind.Prototype, prototype, null, LuaValue.Nil, null);
        }

        public static LuaModuleLoadResult FromNativeLoader(LuaNativeFunction loader)
        {
            if (loader is null) { throw new ArgumentNullException(nameof(loader)); }
            return new(LuaModuleLoadKind.NativeLoader, null, loader, LuaValue.Nil, null);
        }

        public static LuaModuleLoadResult FromValue(LuaValue value)
            => new(LuaModuleLoadKind.Value, null, null, value, null);

        public static LuaModuleLoadResult Error(string message)
            => new(LuaModuleLoadKind.Error, null, null, LuaValue.Nil, message ?? "Module load error.");
    }

    /// <summary>
    /// <c>require(modname)</c> のバックエンドとなるホスト側モジュールローダ。
    /// OS ファイルシステムへ直接触れずに、Unity アセットやゲーム内仮想スクリプトを安全に解決できる。
    /// </summary>
    public interface ILuaModuleLoader
    {
        LuaModuleLoadResult LoadModule(string moduleName);
    }

    /// <summary>
    /// メモリ辞書ベースの標準 <see cref="ILuaModuleLoader"/> 実装。
    /// 事前コンパイル済み <see cref="LuaPrototype"/>、.nlc バイト配列、ネイティブローダ、または直接の Lua 値を登録可能。
    /// </summary>
    public sealed class MemoryModuleLoader : ILuaModuleLoader
    {
        readonly Dictionary<string, Func<LuaModuleLoadResult>> _entries = new(StringComparer.Ordinal);

        public MemoryModuleLoader RegisterPrototype(string moduleName, LuaPrototype prototype)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            if (prototype is null) { throw new ArgumentNullException(nameof(prototype)); }
            _entries[moduleName] = () => LuaModuleLoadResult.FromPrototype(prototype);
            return this;
        }

        public MemoryModuleLoader RegisterBinary(string moduleName, byte[] nlcBytes, OpCodeScrambler? scrambler = null)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            if (nlcBytes is null) { throw new ArgumentNullException(nameof(nlcBytes)); }
            _entries[moduleName] = () =>
            {
                try
                {
                    var proto = NoviluneBinary.Load(nlcBytes, scrambler);
                    return LuaModuleLoadResult.FromPrototype(proto);
                }
                catch (Exception ex)
                {
                    return LuaModuleLoadResult.Error($"failed to load binary module '{moduleName}': {ex.Message}");
                }
            };
            return this;
        }

        public MemoryModuleLoader RegisterNativeLoader(string moduleName, LuaNativeFunction loader)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            if (loader is null) { throw new ArgumentNullException(nameof(loader)); }
            _entries[moduleName] = () => LuaModuleLoadResult.FromNativeLoader(loader);
            return this;
        }

        public MemoryModuleLoader RegisterValue(string moduleName, LuaValue value)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            _entries[moduleName] = () => LuaModuleLoadResult.FromValue(value);
            return this;
        }

        public LuaModuleLoadResult LoadModule(string moduleName)
        {
            if (_entries.TryGetValue(moduleName, out var factory))
            {
                return factory();
            }

            return LuaModuleLoadResult.NotFound();
        }
    }
}
