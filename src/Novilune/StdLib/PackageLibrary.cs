using System;
using System.Collections.Generic;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// サンドボックス安全な <c>require</c> と <c>package</c>（<c>package.loaded</c> / <c>package.preload</c> / <c>package.searchpath</c>）。
    /// OS ファイル I/O を持たず、<see cref="ILuaModuleLoader"/> 経由で安全にモジュールを解決する。
    /// </summary>
    static class PackageLibrary
    {
        public static void Register(NoviluneVM vm)
        {
            LuaTable loaded = new(arrayCapacity: 0, hashCapacity: 16);
            LuaTable preload = new(arrayCapacity: 0, hashCapacity: 8);
            LuaTable packageLib = new(arrayCapacity: 0, hashCapacity: 8);

            packageLib.TryRawSet(new LuaValue("loaded"), new LuaValue(loaded));
            packageLib.TryRawSet(new LuaValue("preload"), new LuaValue(preload));
            packageLib.TryRawSet(new LuaValue("path"), new LuaValue("?.lua;?/init.lua"));
            packageLib.TryRawSet(new LuaValue("cpath"), new LuaValue(string.Empty));
            packageLib.TryRawSet(new LuaValue("config"), new LuaValue("/\n;\n?\n!\n-\n"));
            packageLib.TryRawSet(new LuaValue("searchpath"), new LuaValue((LuaNativeFunction)SearchPath));

            // 登録済みの標準ライブラリを package.loaded へ反映
            loaded.TryRawSet(new LuaValue("_G"), new LuaValue(vm.Globals));
            loaded.TryRawSet(new LuaValue("package"), new LuaValue(packageLib));
            SyncStdLibLoaded(vm, loaded, "table");
            SyncStdLibLoaded(vm, loaded, "string");
            SyncStdLibLoaded(vm, loaded, "math");
            SyncStdLibLoaded(vm, loaded, "coroutine");
            SyncStdLibLoaded(vm, loaded, "utf8");

            vm.Globals.TryRawSet(new LuaValue("package"), new LuaValue(packageLib));

            PackageState state = new(packageLib, loaded, preload);
            vm.RegisterFunction("require", state.Require);
        }

        // package.searchpath(name, path [, sep [, rep]]) — サンドボックス準拠の純粋テンプレート展開
        static NativeCallResult SearchPath(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1 || args[0].AsObject is not string name)
            {
                return ctx.Error("bad argument #1 to 'package.searchpath' (string expected)");
            }
            if (args.Length < 2 || args[1].AsObject is not string path)
            {
                return ctx.Error("bad argument #2 to 'package.searchpath' (string expected)");
            }

            var sep = ".";
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (args[2].AsObject is not string s)
                {
                    return ctx.Error("bad argument #3 to 'package.searchpath' (string expected)");
                }
                sep = s;
            }

            var rep = "/";
            if (args.Length >= 4 && !args[3].IsNil)
            {
                if (args[3].AsObject is not string r)
                {
                    return ctx.Error("bad argument #4 to 'package.searchpath' (string expected)");
                }
                rep = r;
            }

            var mapped = sep.Length > 0 ? name.Replace(sep, rep) : name;
            var errSb = new StringBuilder();
            var start = 0;
            while (start <= path.Length)
            {
                var semi = path.IndexOf(';', start);
                var template = semi < 0 ? path.Substring(start) : path.Substring(start, semi - start);
                if (template.Length > 0)
                {
                    var candidate = template.Replace("?", mapped);
                    errSb.Append("\n\tno file '").Append(candidate).Append('\'');
                }
                if (semi < 0) { break; }
                start = semi + 1;
            }

            return ctx.Return(LuaValue.Nil, new LuaValue(errSb.ToString()));
        }

        static void SyncStdLibLoaded(NoviluneVM vm, LuaTable loaded, string libName)
        {
            var key = new LuaValue(libName);
            var existing = vm.Globals.RawGet(key);
            if (!existing.IsNil)
            {
                loaded.TryRawSet(key, existing);
            }
        }

        sealed class PackageState
        {
            static readonly LuaValue PathKey = new("path");
            readonly LuaTable _packageLib;
            readonly LuaTable _loaded;
            readonly LuaTable _preload;
            readonly HashSet<string> _loading = new(StringComparer.Ordinal);

            public PackageState(LuaTable packageLib, LuaTable loaded, LuaTable preload)
            {
                _packageLib = packageLib;
                _loaded = loaded;
                _preload = preload;
            }

            // require(modname) -> moduleValue
            public NativeCallResult Require(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                if (args.Length < 1 || args[0].AsObject is not string modName)
                {
                    return ctx.Error("bad argument #1 to 'require' (string expected)");
                }

                var nameKey = new LuaValue(modName);
                var cached = _loaded.RawGet(nameKey);
                if (cached.IsTruthy)
                {
                    return ctx.Return(cached);
                }

                if (!_loading.Add(modName))
                {
                    return ctx.Error($"loop or previous error loading module '{modName}'");
                }

                try
                {
                    LuaValue moduleResult;

                    // 1. package.preload[modname] を最優先で確認
                    var preloadLoader = _preload.RawGet(nameKey);
                    if (!preloadLoader.IsNil)
                    {
                        var loaderArgs = new[] { nameKey };
                        if (!ctx.Vm.TryCallFunctionSingle(preloadLoader, loaderArgs, out moduleResult, out var preloadErr))
                        {
                            return ctx.Error(preloadErr!);
                        }
                    }
                    else
                    {
                        if (_packageLib.RawGet(PathKey).AsObject is not string)
                        {
                            return ctx.Error("'package.path' must be a string");
                        }

                        // 2. ホスト差し込み ILuaModuleLoader で解決
                        var hostLoader = ctx.Vm.ModuleLoader;
                        if (hostLoader is null)
                        {
                            return ctx.Error($"module '{modName}' not found (no module loader configured)");
                        }

                        var loadRes = hostLoader.LoadModule(modName);
                        switch (loadRes.Kind)
                        {
                            case LuaModuleLoadKind.Prototype:
                                {
                                    var closure = ctx.Vm.CreateRootClosure(loadRes.Prototype!);
                                    var loaderArgs = new[] { nameKey };
                                    if (!ctx.Vm.TryCallFunctionSingle(new LuaValue(closure), loaderArgs, out moduleResult, out var runErr))
                                    {
                                        return ctx.Error(runErr!);
                                    }
                                    break;
                                }

                            case LuaModuleLoadKind.NativeLoader:
                                {
                                    var loaderArgs = new[] { nameKey };
                                    if (!ctx.Vm.TryCallFunctionSingle(new LuaValue(loadRes.NativeLoader!), loaderArgs, out moduleResult, out var nativeErr))
                                    {
                                        return ctx.Error(nativeErr!);
                                    }
                                    break;
                                }

                            case LuaModuleLoadKind.Value:
                                moduleResult = loadRes.Value;
                                break;

                            case LuaModuleLoadKind.Error:
                                return ctx.Error(loadRes.Message ?? $"error loading module '{modName}'");

                            default:
                                {
                                    var detail = string.IsNullOrEmpty(loadRes.Message) ? string.Empty : $": {loadRes.Message}";
                                    return ctx.Error($"module '{modName}' not found{detail}");
                                }
                        }
                    }

                    // Lua 仕様: 返り値が非 nil ならキャッシュ、nil かつ未登録なら true を格納
                    if (!moduleResult.IsNil)
                    {
                        _loaded.TryRawSet(nameKey, moduleResult);
                    }
                    else if (_loaded.RawGet(nameKey).IsNil)
                    {
                        _loaded.TryRawSet(nameKey, LuaValue.True);
                    }

                    return ctx.Return(_loaded.RawGet(nameKey));
                }
                finally
                {
                    _loading.Remove(modName);
                }
            }
        }
    }
}
