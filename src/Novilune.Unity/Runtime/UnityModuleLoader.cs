#nullable enable
using System;
using System.Collections.Generic;
using Novilune.Compiler;
using UnityEngine;

namespace Novilune.Unity
{
    /// <summary>
    /// Unity 向け require ローダ（OS ファイルシステムへ一切アクセスせず IL2CPP / WebGL / Mobile 安全）。
    /// 1. 事前登録済みのインメモリモジュール（.nlc / .lua / LuaPrototype / NativeLoader）
    /// 2. 任意の Resources 配下 TextAsset（.nlc バイナリまたは .lua ソース）
    /// の順で解決する。
    /// </summary>
    public sealed class UnityModuleLoader : ILuaModuleLoader
    {
        readonly Dictionary<string, LuaPrototype> _prototypes = new Dictionary<string, LuaPrototype>(StringComparer.Ordinal);
        readonly Dictionary<string, LuaNativeFunction> _nativeLoaders = new Dictionary<string, LuaNativeFunction>(StringComparer.Ordinal);
        readonly Dictionary<string, byte[]> _rawBinaries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        readonly Dictionary<string, string> _luaSources = new Dictionary<string, string>(StringComparer.Ordinal);

        readonly string? _resourcesRoot;
        readonly LuaCompileOptions _compileOptions;
        readonly OpCodeScrambler? _scrambler;
        readonly bool _allowRuntimeCompile;

        public UnityModuleLoader(
            string? resourcesRoot = null,
            LuaCompileOptions? compileOptions = null,
            OpCodeScrambler? scrambler = null,
            bool allowRuntimeCompile = true)
        {
            _resourcesRoot = string.IsNullOrEmpty(resourcesRoot)
                ? null
                : resourcesRoot!.Trim('/').Replace('\\', '/');
            _compileOptions = compileOptions ?? new LuaCompileOptions();
            _scrambler = scrambler;
            _allowRuntimeCompile = allowRuntimeCompile;
        }

        public void RegisterPrototype(string moduleName, LuaPrototype prototype)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            _prototypes[moduleName] = prototype ?? throw new ArgumentNullException(nameof(prototype));
        }

        public void RegisterNativeLoader(string moduleName, LuaNativeFunction loader)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            _nativeLoaders[moduleName] = loader ?? throw new ArgumentNullException(nameof(loader));
        }

        public void RegisterBinary(string moduleName, byte[] nlcBytes)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            _rawBinaries[moduleName] = nlcBytes ?? throw new ArgumentNullException(nameof(nlcBytes));
        }

        public void RegisterSource(string moduleName, string luaSource)
        {
            if (string.IsNullOrEmpty(moduleName)) { throw new ArgumentException("Module name cannot be empty.", nameof(moduleName)); }
            _luaSources[moduleName] = luaSource ?? throw new ArgumentNullException(nameof(luaSource));
        }

        /// <summary>
        /// コンパイル／ロード済みプロトタイプキャッシュを破棄する（ドメインリロード・ホットリロード用）。
        /// </summary>
        public void ClearCache() => _prototypes.Clear();

        public LuaModuleLoadResult LoadModule(string moduleName)
        {
            if (string.IsNullOrEmpty(moduleName))
            {
                return LuaModuleLoadResult.NotFound("empty module name");
            }

            if (_prototypes.TryGetValue(moduleName, out var proto))
            {
                return LuaModuleLoadResult.FromPrototype(proto);
            }

            if (_nativeLoaders.TryGetValue(moduleName, out var native))
            {
                return LuaModuleLoadResult.FromNativeLoader(native);
            }

            if (_rawBinaries.TryGetValue(moduleName, out var bin))
            {
                return LoadFromBytes(moduleName, bin);
            }

            if (_luaSources.TryGetValue(moduleName, out var src))
            {
                return CompileSource(moduleName, src);
            }

            if (_resourcesRoot != null)
            {
                // パストラバーサル抑止（.. を含むモジュール名は拒否）
                if (moduleName.Contains(".."))
                {
                    return LuaModuleLoadResult.Error($"Invalid module name '{moduleName}'.");
                }

                var relPath = moduleName.Replace('.', '/');
                var assetPath = $"{_resourcesRoot}/{relPath}";
                var asset = Resources.Load<TextAsset>(assetPath);
                if (asset != null)
                {
                    return LoadFromBytes(moduleName, asset.bytes);
                }
            }

            return LuaModuleLoadResult.NotFound($"no Unity module '{moduleName}'");
        }

        LuaModuleLoadResult LoadFromBytes(string moduleName, byte[] bytes)
        {
            try
            {
                if (IsNoviluneBinary(bytes))
                {
                    var loaded = NoviluneBinary.Load(bytes, _scrambler);
                    _prototypes[moduleName] = loaded;
                    return LuaModuleLoadResult.FromPrototype(loaded);
                }

                if (!_allowRuntimeCompile)
                {
                    return LuaModuleLoadResult.Error($"Runtime Lua compilation is disabled for module '{moduleName}'.");
                }

                var compiled = LuaCompiler.Compile(bytes, moduleName, _compileOptions);
                _prototypes[moduleName] = compiled;
                return LuaModuleLoadResult.FromPrototype(compiled);
            }
            catch (Exception ex)
            {
                return LuaModuleLoadResult.Error(ex.Message);
            }
        }

        LuaModuleLoadResult CompileSource(string moduleName, string source)
        {
            if (!_allowRuntimeCompile)
            {
                return LuaModuleLoadResult.Error($"Runtime Lua compilation is disabled for module '{moduleName}'.");
            }

            try
            {
                var compiled = LuaCompiler.Compile(source, moduleName, _compileOptions);
                _prototypes[moduleName] = compiled;
                return LuaModuleLoadResult.FromPrototype(compiled);
            }
            catch (Exception ex)
            {
                return LuaModuleLoadResult.Error(ex.Message);
            }
        }

        static bool IsNoviluneBinary(byte[] bytes)
            => bytes.Length >= 4
                && bytes[0] == 0x1B
                && bytes[1] == (byte)'N'
                && bytes[2] == (byte)'L'
                && bytes[3] == (byte)'C';
    }
}
