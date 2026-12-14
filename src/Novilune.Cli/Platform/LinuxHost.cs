using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Novilune;
using Novilune.Compiler;

namespace Novilune.Cli.Platform
{
    /// <summary>
    /// Linux 向け OS 境界実装。
    /// UTF-8 ファイル I/O・POSIX パス正規化・単調増加クロック・require 用ファイルローダを提供する。
    /// </summary>
    internal sealed class LinuxHost : IOsHost
    {
        readonly long _startTimestamp = Stopwatch.GetTimestamp();

        public string PlatformName => "Linux";

        public void WriteLine(string message) => Console.WriteLine(message);

        public void WriteError(string message) => Console.Error.WriteLine(message);

        public string ResolvePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path cannot be empty.", nameof(path));
            }

            // Linux シェル慣習のホームディレクトリ展開（~/...）
            if (path.StartsWith("~/", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    path = Path.Combine(home, path.Substring(2));
                }
            }

            return Path.GetFullPath(path);
        }

        public bool FileExists(string path) => File.Exists(ResolvePath(path));

        public string ReadAllTextUtf8(string path) => File.ReadAllText(ResolvePath(path), Encoding.UTF8);

        public byte[] ReadAllBytes(string path) => File.ReadAllBytes(ResolvePath(path));

        public void WriteAllBytes(string path, byte[] data)
        {
            var fullPath = ResolvePath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(fullPath, data);
        }

        public double GetMonotonicSeconds()
            => (Stopwatch.GetTimestamp() - _startTimestamp) / (double)Stopwatch.Frequency;

        public ISyscallHandler CreateSyscallHandler() => new LinuxSyscallHandler(this);

        public ILuaModuleLoader CreateModuleLoader(string[] searchDirectories, LuaCompileOptions compileOptions, OpCodeScrambler? scrambler)
            => new LinuxFileModuleLoader(this, searchDirectories, compileOptions, scrambler);

        sealed class LinuxSyscallHandler : ISyscallHandler
        {
            readonly LinuxHost _host;

            public LinuxSyscallHandler(LinuxHost host) => _host = host;

            public NativeCallResult Invoke(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                switch (syscallId)
                {
                    case SyscallId.Log:
                        {
                            var msg = args.Length > 0 ? args[0].ToString() : string.Empty;
                            _host.WriteLine(msg);
                            return ctx.Return();
                        }

                    case SyscallId.Clock:
                        return ctx.Return(new LuaValue(_host.GetMonotonicSeconds()));

                    case SyscallId.Yield:
                        for (var i = 0; i < args.Length; i++)
                        {
                            ctx.PushResult(args[i]);
                        }
                        return ctx.Yield();

                    default:
                        return ctx.Error($"Unsupported Linux CLI syscall: 0x{syscallId:X2}");
                }
            }
        }

        /// <summary>
        /// Linux ファイルシステムから .nlc / .lua モジュールを解決する require 用ローダ。
        /// 基準ディレクトリ配下のみを探索し、パストラバーサル（..）を禁止する。
        /// </summary>
        sealed class LinuxFileModuleLoader : ILuaModuleLoader
        {
            readonly LinuxHost _host;
            readonly (string Dir, string Prefix)[] _searchDirs;
            readonly LuaCompileOptions _compileOptions;
            readonly OpCodeScrambler? _scrambler;

            public LinuxFileModuleLoader(LinuxHost host, string[] searchDirectories, LuaCompileOptions compileOptions, OpCodeScrambler? scrambler)
            {
                _host = host;
                var dirs = (searchDirectories is null || searchDirectories.Length == 0)
                    ? new[] { "." }
                    : searchDirectories;
                _searchDirs = new (string, string)[dirs.Length];
                for (var i = 0; i < dirs.Length; i++)
                {
                    var resolved = host.ResolvePath(string.IsNullOrEmpty(dirs[i]) ? "." : dirs[i]);
                    var prefix = resolved.EndsWith(Path.DirectorySeparatorChar)
                        ? resolved
                        : resolved + Path.DirectorySeparatorChar;
                    _searchDirs[i] = (resolved, prefix);
                }
                _compileOptions = compileOptions;
                _scrambler = scrambler;
            }

            public LuaModuleLoadResult LoadModule(string moduleName)
            {
                if (string.IsNullOrWhiteSpace(moduleName) || moduleName.Contains("..", StringComparison.Ordinal))
                {
                    return LuaModuleLoadResult.Error($"invalid module name '{moduleName}'");
                }

                var relPath = moduleName.Replace('.', Path.DirectorySeparatorChar);
                for (var d = 0; d < _searchDirs.Length; d++)
                {
                    var (baseDir, baseDirPrefix) = _searchDirs[d];
                    var candidates = new[]
                    {
                        Path.Combine(baseDir, relPath + ".nlc"),
                        Path.Combine(baseDir, relPath + ".lua"),
                        Path.Combine(baseDir, relPath, "init.nlc"),
                        Path.Combine(baseDir, relPath, "init.lua"),
                    };

                    for (var i = 0; i < candidates.Length; i++)
                    {
                        var fullPath = Path.GetFullPath(candidates[i]);
                        // 基準ディレクトリ外への脱出を防止
                        if (!fullPath.StartsWith(baseDirPrefix, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (!File.Exists(fullPath))
                        {
                            continue;
                        }

                        try
                        {
                            if (fullPath.EndsWith(".nlc", StringComparison.OrdinalIgnoreCase))
                            {
                                var bytes = _host.ReadAllBytes(fullPath);
                                var proto = NoviluneBinary.Load(bytes, _scrambler);
                                return LuaModuleLoadResult.FromPrototype(proto);
                            }
                            else
                            {
                                var source = _host.ReadAllTextUtf8(fullPath);
                                var proto = LuaCompiler.Compile(source, Path.GetFileName(fullPath), _compileOptions);
                                return LuaModuleLoadResult.FromPrototype(proto);
                            }
                        }
                        catch (Exception ex)
                        {
                            return LuaModuleLoadResult.Error($"failed to load '{fullPath}': {ex.Message}");
                        }
                    }
                }

                return LuaModuleLoadResult.NotFound($"searched {_searchDirs.Length} directory(ies)");
            }
        }
    }
}
