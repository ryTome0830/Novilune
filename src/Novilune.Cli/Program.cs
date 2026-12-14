using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Novilune;
using Novilune.Cli.Platform;
using Novilune.Compiler;

namespace Novilune.Cli
{
    internal static class Program
    {
        static int Main(string[] args)
        {
            var host = HostFactory.CreateCurrent();

            if (args.Length == 0 || args[0] == "-h" || args[0] == "--help" || args[0] == "help")
            {
                PrintUsage(host);
                return 0;
            }

            try
            {
                var cmd = args[0];
                return cmd switch
                {
                    "run" => RunCommand(host, args.AsSpan(1)),
                    "compile" => CompileCommand(host, args.AsSpan(1)),
                    "disasm" => DisasmCommand(host, args.AsSpan(1)),
                    _ => RunCommand(host, args), // 短縮形: `nlc script.lua`
                };
            }
            catch (LuaCompileException ex)
            {
                host.WriteError($"[CompileError] {ex.Message}");
                return 2;
            }
            catch (InvalidDataException ex)
            {
                host.WriteError($"[BinaryError] {ex.Message}");
                return 3;
            }
            catch (FileNotFoundException ex)
            {
                host.WriteError($"[FileNotFound] {ex.Message}");
                return 4;
            }
            catch (Exception ex)
            {
                host.WriteError($"[Error] {ex.Message}");
                return 1;
            }
        }

        // nlc run <file.lua|file.nlc> [--key <u64>] [--module-dir <dir[:dir2]>] [--strict] [--budget <int>] [-- <args...>]
        static int RunCommand(IOsHost host, ReadOnlySpan<string> args)
        {
            string? filePath = null;
            List<string> moduleDirs = new();
            OpCodeScrambler? scrambler = null;
            var strict = false;
            var optLevel = 3;
            var portableTestMode = false;
            var luaTestCompat = false;
            var budget = 10_000_000;
            List<LuaValue> scriptArgs = new();

            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a == "--")
                {
                    for (var j = i + 1; j < args.Length; j++)
                    {
                        scriptArgs.Add(new LuaValue(args[j]));
                    }
                    break;
                }

                if (a == "--key" && i + 1 < args.Length)
                {
                    scrambler = OpCodeScrambler.FromSeed(ParseUInt64(args[++i]));
                }
                else if (a == "--module-dir" && i + 1 < args.Length)
                {
                    var split = args[++i].Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
                    moduleDirs.AddRange(split);
                }
                else if (a == "--budget" && i + 1 < args.Length)
                {
                    budget = int.Parse(args[++i], CultureInfo.InvariantCulture);
                }
                else if (a == "--strict")
                {
                    strict = true;
                }
                else if (TryParseOptFlag(args, ref i, ref optLevel))
                {
                }
                else if (a == "--port")
                {
                    portableTestMode = true;
                }
                else if (a == "--lua-test")
                {
                    portableTestMode = true;
                    luaTestCompat = true;
                }
                else if (filePath is null)
                {
                    filePath = a;
                }
                else
                {
                    host.WriteError($"Unknown option: {a}");
                    return 1;
                }
            }

            if (string.IsNullOrEmpty(filePath))
            {
                host.WriteError("Missing input file path.");
                PrintUsage(host);
                return 1;
            }

            var resolvedPath = host.ResolvePath(filePath);
            if (!host.FileExists(resolvedPath))
            {
                throw new FileNotFoundException($"Script file not found: {resolvedPath}", resolvedPath);
            }

            var compileOptions = CreateCompileOptions(strict, optLevel);
            if (portableTestMode)
            {
                // Lua 公式テストのポータブルモード（_port = true の条件分岐内の os 参照のみコンパイル許可、ランタイムには os 未登録）
                compileOptions.IsUseOSLibrary = true;
            }
            if (luaTestCompat)
            {
                compileOptions.IsUseDebugLibrary = true;
                compileOptions.IsUseIOLibrary = true;
                compileOptions.ReadOnlyForControlVariable = false;
            }
            var proto = LoadOrCompile(host, resolvedPath, compileOptions, scrambler);
            if (moduleDirs.Count == 0)
            {
                moduleDirs.Add(Path.GetDirectoryName(resolvedPath) ?? ".");
            }

            var vm = new NoviluneVM(
                instructionBudget: budget,
                syscallHandler: host.CreateSyscallHandler(),
                outputHandler: host.WriteLine,
                moduleLoader: host.CreateModuleLoader(moduleDirs.ToArray(), compileOptions, scrambler));

            NoviluneStdLib.Register(vm);
            if (portableTestMode)
            {
                vm.Globals.TryRawSet(new LuaValue("_port"), LuaValue.True);
            }
            if (luaTestCompat)
            {
                RegisterLuaTestHarness(vm);
            }
            vm.EnableTextLoad(compileOptions);
            vm.BinaryLoadScrambler = scrambler;

            var result = vm.Execute(proto, scriptArgs.ToArray());
            if (!result.IsSuccess)
            {
                host.WriteError($"[RuntimeError] {result.ErrorMessage} (pc={result.FaultPc})");
                return 1;
            }

            // チャンクが明示的な戻り値を返した場合は最後に出力
            if (result.ResultCount > 0)
            {
                var parts = new string[result.ResultCount];
                for (var i = 0; i < result.ResultCount; i++)
                {
                    parts[i] = vm.GetResult(i).ToString();
                }
                host.WriteLine($"=> {string.Join("\t", parts)}");
            }

            return 0;
        }

        // nlc compile <input.lua> [-o <output.nlc>] [--seed <u64>] [--external-key] [--strip] [--strict]
        static int CompileCommand(IOsHost host, ReadOnlySpan<string> args)
        {
            string? inputPath = null;
            string? outputPath = null;
            OpCodeScrambler? scrambler = null;
            var embedSeed = true;
            var strip = false;
            var strict = false;
            var optLevel = 3;

            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if ((a == "-o" || a == "--output") && i + 1 < args.Length)
                {
                    outputPath = args[++i];
                }
                else if (a == "--seed" && i + 1 < args.Length)
                {
                    scrambler = OpCodeScrambler.FromSeed(ParseUInt64(args[++i]));
                }
                else if (a == "--external-key")
                {
                    embedSeed = false;
                }
                else if (a == "--strip")
                {
                    strip = true;
                }
                else if (a == "--strict")
                {
                    strict = true;
                }
                else if (TryParseOptFlag(args, ref i, ref optLevel))
                {
                }
                else if (inputPath is null)
                {
                    inputPath = a;
                }
                else
                {
                    host.WriteError($"Unknown option: {a}");
                    return 1;
                }
            }

            if (string.IsNullOrEmpty(inputPath))
            {
                host.WriteError("Missing input .lua file path.");
                return 1;
            }

            var resolvedIn = host.ResolvePath(inputPath);
            if (!host.FileExists(resolvedIn))
            {
                throw new FileNotFoundException($"Source file not found: {resolvedIn}", resolvedIn);
            }

            outputPath ??= Path.ChangeExtension(resolvedIn, ".nlc");
            var resolvedOut = host.ResolvePath(outputPath);

            var rawBytes = host.ReadAllBytes(resolvedIn);
            var proto = LuaCompiler.Compile(rawBytes, Path.GetFileName(resolvedIn), CreateCompileOptions(strict, optLevel));
            var binary = NoviluneBinary.Save(proto, scrambler, embedSeed: embedSeed, stripDebugInfo: strip);
            host.WriteAllBytes(resolvedOut, binary);

            var mode = scrambler is null ? "plain" : (embedSeed ? "embedded-seed" : "external-key");
            host.WriteLine($"Compiled '{Path.GetFileName(resolvedIn)}' -> '{resolvedOut}' ({binary.Length} bytes, scramble={mode}, strip={strip})");
            return 0;
        }

        // nlc disasm <file.lua|file.nlc> [--key <u64>] [--strict]
        static int DisasmCommand(IOsHost host, ReadOnlySpan<string> args)
        {
            string? filePath = null;
            OpCodeScrambler? scrambler = null;
            var strict = false;
            var optLevel = 3;

            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a == "--key" && i + 1 < args.Length)
                {
                    scrambler = OpCodeScrambler.FromSeed(ParseUInt64(args[++i]));
                }
                else if (a == "--strict")
                {
                    strict = true;
                }
                else if (TryParseOptFlag(args, ref i, ref optLevel))
                {
                }
                else if (filePath is null)
                {
                    filePath = a;
                }
                else
                {
                    host.WriteError($"Unknown option: {a}");
                    return 1;
                }
            }

            if (string.IsNullOrEmpty(filePath))
            {
                host.WriteError("Missing input file path.");
                return 1;
            }

            var resolvedPath = host.ResolvePath(filePath);
            var proto = LoadOrCompile(host, resolvedPath, CreateCompileOptions(strict, optLevel), scrambler);
            host.WriteLine(BytecodeDisassembler.Disassemble(proto));
            return 0;
        }

        static LuaPrototype LoadOrCompile(IOsHost host, string resolvedPath, LuaCompileOptions options, OpCodeScrambler? scrambler)
        {
            var rawBytes = host.ReadAllBytes(resolvedPath);
            var isBinary = rawBytes.Length >= 4
                && rawBytes[0] == 0x1B
                && rawBytes[1] == (byte)'N'
                && rawBytes[2] == (byte)'L'
                && rawBytes[3] == (byte)'C';

            if (isBinary)
            {
                return NoviluneBinary.Load(rawBytes, scrambler);
            }

            return LuaCompiler.Compile(rawBytes, Path.GetFileName(resolvedPath), options);
        }

        static LuaCompileOptions CreateCompileOptions(bool strict, int optLevel = 3)
        {
            var opts = new LuaCompileOptions
            {
                DefaultGlobalMode = strict ? LuaGlobalMode.Strict : LuaGlobalMode.AllowAll,
                OptimizationLevel = optLevel,
            };

            if (strict)
            {
                opts.PredeclaredGlobals = new[]
                {
                    "_VERSION", "print", "assert", "error", "pcall", "xpcall", "load",
                    "next", "pairs", "ipairs", "type", "tostring", "tonumber",
                    "select", "rawget", "rawset", "rawlen", "rawequal",
                    "getmetatable", "setmetatable", "require",
                    "table", "string", "math", "package", "coroutine", "utf8",
                };
            }

            return opts;
        }

        static bool TryParseOptFlag(ReadOnlySpan<string> args, ref int index, ref int optLevel)
        {
            var a = args[index];
            if (a.Length == 3 && a[0] == '-' && a[1] == 'O' && a[2] >= '0' && a[2] <= '5')
            {
                optLevel = a[2] - '0';
                return true;
            }
            if (a == "--opt" && index + 1 < args.Length)
            {
                optLevel = int.Parse(args[++index], CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }

        static ulong ParseUInt64(string text)
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }

            return ulong.Parse(text, CultureInfo.InvariantCulture);
        }

        static void PrintUsage(IOsHost host)
        {
            host.WriteLine($"Novilune CLI (nlc) — Platform: {host.PlatformName}");
            host.WriteLine("Usage:");
            host.WriteLine("  nlc run <file.lua|file.nlc> [-O0|-O1|-O2|-O3] [--key <u64>] [--module-dir <dir>] [--strict] [--port] [--lua-test] [-- <args...>]");
            host.WriteLine("  nlc compile <input.lua> [-O0|-O1|-O2|-O3] [-o <output.nlc>] [--seed <u64>] [--external-key] [--strip] [--strict]");
            host.WriteLine("  nlc disasm <file.lua|file.nlc> [-O0|-O1|-O2|-O3] [--key <u64>] [--strict]");
            host.WriteLine("  nlc <file.lua|file.nlc> [-- <args...>]");
        }

        // Lua 公式テストスイート実行専用のホスト側ハーネス（Novilune.dll コアには一切含めない）
        static void RegisterLuaTestHarness(NoviluneVM vm)
        {
            vm.RegisterFunction("collectgarbage", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                ctx.Vm.RequestHostGarbageCollection();
                return ctx.Return(new LuaValue(0L));
            });

            // sort.lua / constructs.lua / literals.lua 等の計測・ロケール確認用 os サブセットのみ提供
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LuaTable osTestLib = new(arrayCapacity: 0, hashCapacity: 4);
            osTestLib.TryRawSet(new LuaValue("clock"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
                ctx.Return(new LuaValue(sw.Elapsed.TotalSeconds)))));
            osTestLib.TryRawSet(new LuaValue("time"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> _) =>
                ctx.Return(new LuaValue(DateTimeOffset.UtcNow.ToUnixTimeSeconds())))));
            osTestLib.TryRawSet(new LuaValue("setlocale"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length >= 1 && args[0].AsObject is string loc && (loc == "C" || loc == "POSIX" || loc.Length == 0))
                {
                    return ctx.Return(new LuaValue("C"));
                }
                return ctx.Return(LuaValue.Nil);
            })));
            vm.Globals.TryRawSet(new LuaValue("os"), new LuaValue(osTestLib));

            // events.lua の rawlen(io.stdin) / attrib.lua の require"io" チェック用ダミーテーブル（ファイル I/O 自体は一切公開しない）
            var ioStub = new LuaTable();
            vm.Globals.TryRawSet(new LuaValue("io"), new LuaValue(ioStub));

            LuaTable debugLib = new(arrayCapacity: 0, hashCapacity: 10);
            debugLib.TryRawSet(new LuaValue("getmetatable"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 1) { return ctx.Error("bad argument #1 to 'debug.getmetatable' (value expected)"); }
                var mt = ctx.Vm.GetRawMetatable(args[0]);
                return ctx.Return(mt is null ? LuaValue.Nil : new LuaValue(mt));
            })));
            debugLib.TryRawSet(new LuaValue("setmetatable"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 2) { return ctx.Error("bad argument #2 to 'debug.setmetatable' (nil or table expected)"); }
                LuaTable? mt = null;
                if (!args[1].IsNil)
                {
                    if (args[1].AsObject is not LuaTable t)
                    {
                        return ctx.Error("bad argument #2 to 'debug.setmetatable' (nil or table expected)");
                    }
                    mt = t;
                }
                ctx.Vm.SetTypeMetatable(args[0], mt);
                return ctx.Return(args[0]);
            })));
            debugLib.TryRawSet(new LuaValue("upvalueid"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 2 || !args[1].IsInteger)
                {
                    return ctx.Error("bad arguments to 'debug.upvalueid'");
                }

                var n = (int)args[1].AsInteger;
                if (args[0].AsObject is LuaClosure closure)
                {
                    var idx = n - 1;
                    if ((uint)idx >= (uint)closure.Upvalues.Length)
                    {
                        return ctx.Error("invalid upvalue index");
                    }
                    // 同一の LuaUpvalue インスタンスには同一の一意 ID を返す
                    return ctx.Return(new LuaValue(closure.Upvalues[idx]));
                }

                if (args[0].AsObject is LuaNativeFunction nativeFn)
                {
                    if (n == 1 && nativeFn.Target is not null)
                    {
                        return ctx.Return(new LuaValue(nativeFn.Target));
                    }
                    return ctx.Error("invalid upvalue index");
                }

                return ctx.Error("bad argument #1 to 'debug.upvalueid' (function expected)");
            })));
            debugLib.TryRawSet(new LuaValue("upvaluejoin"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 4
                    || args[0].AsObject is not LuaClosure c1 || !args[1].IsInteger
                    || args[2].AsObject is not LuaClosure c2 || !args[3].IsInteger)
                {
                    return ctx.Error("bad arguments to 'debug.upvaluejoin' (Lua functions expected)");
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
            debugLib.TryRawSet(new LuaValue("getupvalue"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 2 || args[0].AsObject is not LuaClosure closure || !args[1].IsInteger)
                {
                    return ctx.Return(LuaValue.Nil);
                }

                var idx = (int)args[1].AsInteger - 1;
                if ((uint)idx >= (uint)closure.Upvalues.Length)
                {
                    return ctx.Return(LuaValue.Nil);
                }

                var upvalName = (uint)idx < (uint)closure.Prototype.UpvalueNames.Length
                    ? closure.Prototype.UpvalueNames[idx]
                    : $"upval_{idx + 1}";
                var upvalVal = ctx.Vm.ReadUpvalue(closure.Upvalues[idx]);
                return ctx.Return(new LuaValue(upvalName), upvalVal);
            })));
            debugLib.TryRawSet(new LuaValue("setupvalue"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                if (args.Length < 3 || args[0].AsObject is not LuaClosure closure || !args[1].IsInteger)
                {
                    return ctx.Return(LuaValue.Nil);
                }

                var idx = (int)args[1].AsInteger - 1;
                if ((uint)idx >= (uint)closure.Upvalues.Length)
                {
                    return ctx.Return(LuaValue.Nil);
                }

                ctx.Vm.WriteUpvalue(closure.Upvalues[idx], args[2]);
                var upvalName = (uint)idx < (uint)closure.Prototype.UpvalueNames.Length
                    ? closure.Prototype.UpvalueNames[idx]
                    : $"upval_{idx + 1}";
                return ctx.Return(new LuaValue(upvalName));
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
                    if (!ok || proto is null)
                    {
                        return ctx.Return(LuaValue.Nil);
                    }
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue((long)curLine));
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)proto.LineDefined));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(proto.SourceName));
                    var nameOk = targetThread is not null
                        ? targetThread.TryGetStackFrameCallName(level, out var callName)
                        : ctx.Vm.TryGetStackFrameCallName(level, out callName);
                    if (nameOk && callName is not null)
                    {
                        info.TryRawSet(new LuaValue("name"), new LuaValue(callName));
                    }
                    return ctx.Return(new LuaValue(info));
                }

                if (target.AsObject is LuaClosure fnClosure)
                {
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue((long)fnClosure.Prototype.LineDefined));
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue(-1L));
                    info.TryRawSet(new LuaValue("source"), new LuaValue(fnClosure.Prototype.SourceName));
                    return ctx.Return(new LuaValue(info));
                }

                if (target.AsObject is LuaNativeFunction)
                {
                    info.TryRawSet(new LuaValue("linedefined"), new LuaValue(-1L));
                    info.TryRawSet(new LuaValue("currentline"), new LuaValue(-1L));
                    info.TryRawSet(new LuaValue("what"), new LuaValue("C"));
                    return ctx.Return(new LuaValue(info));
                }

                return ctx.Return(LuaValue.Nil);
            })));

            debugLib.TryRawSet(new LuaValue("traceback"), new LuaValue((LuaNativeFunction)((ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                string? msg = null;
                var level = 1;
                var idx = 0;
                if (args.Length > idx && args[idx].AsObject is LuaThread thr)
                {
                    idx++;
                    if (args.Length > idx && !args[idx].IsNil)
                    {
                        if (args[idx].AsObject is string s) { msg = s; }
                        else if (args[idx].IsNumeric) { msg = args[idx].ToString(); }
                        else { return ctx.Return(args[idx]); }
                    }
                    if (args.Length > idx + 1 && args[idx + 1].IsInteger) { level = (int)args[idx + 1].AsInteger; }
                    return ctx.Return(new LuaValue(thr.FormatTraceback(msg, level)));
                }

                if (args.Length > idx && !args[idx].IsNil)
                {
                    if (args[idx].AsObject is string s) { msg = s; }
                    else if (args[idx].IsNumeric) { msg = args[idx].ToString(); }
                    else { return ctx.Return(args[idx]); }
                }
                if (args.Length > idx + 1 && args[idx + 1].IsInteger) { level = (int)args[idx + 1].AsInteger; }
                return ctx.Return(new LuaValue(ctx.Vm.FormatTraceback(msg, level)));
            })));
            vm.Globals.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
            if (vm.Globals.RawGet(new LuaValue("package")).AsObject is LuaTable pkg
                && pkg.RawGet(new LuaValue("loaded")).AsObject is LuaTable loaded)
            {
                loaded.TryRawSet(new LuaValue("debug"), new LuaValue(debugLib));
                loaded.TryRawSet(new LuaValue("os"), new LuaValue(osTestLib));
                loaded.TryRawSet(new LuaValue("io"), new LuaValue(ioStub));
            }
        }
    }
}
