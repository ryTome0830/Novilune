#nullable enable
using System;
using Novilune.Compiler;
using UnityEngine;

namespace Novilune.Unity
{
    /// <summary>
    /// Unity 向け Novilune ホスト設定。
    /// </summary>
    public sealed class NoviluneUnityHostOptions
    {
        public int InstructionBudget { get; set; } = 1_000_000;
        public int MaxCallDepth { get; set; } = 1024;
        public int MaxRegisterCount { get; set; } = 65536;
        public int MaxStringBytes { get; set; } = 16 * 1024 * 1024;
        public int MaxTableEntries { get; set; } = 1_048_576;
        public NoviluneLibs StandardLibraries { get; set; } = NoviluneLibs.SafeDefault;
        public LuaCompileOptions? CompileOptions { get; set; }
        public OpCodeScrambler? BinaryScrambler { get; set; }
        public bool EnableRuntimeCompiler { get; set; } = true;
        public bool RegisterUnityBridgeFunctions { get; set; } = true;
        public string? ResourcesModuleRoot { get; set; }
        public Action<string>? OutputHandler { get; set; }
        public UnityCustomSyscallHandler? CustomSyscallHandler { get; set; }
    }

    /// <summary>
    /// Unity 6/7 向けの安全な Novilune ホスト境界ファサード。
    /// Unity エンティティの直接露出は行わず、関数呼び出し（LuaNativeFunction）と
    /// 協調的 Yield/Resume・InstructionBudget・サンドボックス標準ライブラリのみを提供する。
    /// </summary>
    public sealed class NoviluneUnityHost
    {
        // Yield ペイロードの種別タグ（NoviluneRunner がゼロアロケで識別するための定数文字列）
        public const string YieldTagWaitSeconds = "__unity_wait_seconds";
        public const string YieldTagWaitFrame = "__unity_wait_frame";

        static readonly LuaValue YieldTagWaitSecondsValue = new LuaValue(YieldTagWaitSeconds);
        static readonly LuaValue YieldTagWaitFrameValue = new LuaValue(YieldTagWaitFrame);

        public NoviluneVM Vm { get; }
        public UnityModuleLoader ModuleLoader { get; }
        public LuaCompileOptions CompileOptions { get; }
        public OpCodeScrambler? BinaryScrambler { get; }

        readonly Action<string> _outputHandler;
        readonly NoviluneLibs _standardLibraries;
        readonly bool _registerUnityBridgeFunctions;

        public NoviluneUnityHost(NoviluneUnityHostOptions? options = null)
        {
            var opts = options ?? new NoviluneUnityHostOptions();
            CompileOptions = opts.CompileOptions ?? new LuaCompileOptions();
            BinaryScrambler = opts.BinaryScrambler;
            _outputHandler = opts.OutputHandler ?? DefaultOutput;
            _standardLibraries = opts.StandardLibraries;
            _registerUnityBridgeFunctions = opts.RegisterUnityBridgeFunctions;

            var syscallHandler = new UnitySyscallHandler(_outputHandler, opts.CustomSyscallHandler);
            ModuleLoader = new UnityModuleLoader(
                resourcesRoot: opts.ResourcesModuleRoot,
                compileOptions: CompileOptions,
                scrambler: BinaryScrambler,
                allowRuntimeCompile: opts.EnableRuntimeCompiler);

            Vm = new NoviluneVM(
                instructionBudget: opts.InstructionBudget,
                maxCallDepth: opts.MaxCallDepth,
                maxRegisterCount: opts.MaxRegisterCount,
                syscallHandler: syscallHandler,
                outputHandler: _outputHandler,
                moduleLoader: ModuleLoader,
                maxStringBytes: opts.MaxStringBytes,
                maxTableEntries: opts.MaxTableEntries);

            Vm.BinaryLoadScrambler = BinaryScrambler;

            if (opts.StandardLibraries != NoviluneLibs.None)
            {
                NoviluneStdLib.Register(Vm, opts.StandardLibraries);
            }

            if (opts.EnableRuntimeCompiler)
            {
                Vm.EnableTextLoad(CompileOptions);
            }

            if (opts.RegisterUnityBridgeFunctions)
            {
                RegisterDefaultBridgeFunctions();
            }
        }

        /// <summary>
        /// Lua 側から呼べるホスト関数を登録する（リフレクション不要・配列アロケゼロ）。
        /// ゲーム固有のエンティティ操作は「整数 ID + 関数呼び出し」でここへ登録する想定。
        /// </summary>
        public void RegisterFunction(string name, LuaNativeFunction function)
            => Vm.RegisterFunction(name, function);

        /// <summary>
        /// Lua ソース文字列をコンパイルして <see cref="LuaPrototype"/> を生成する。
        /// </summary>
        public LuaPrototype Compile(string source, string sourceName = "<unity>", LuaCompileOptions? overrideOptions = null)
            => LuaCompiler.Compile(source, sourceName, overrideOptions ?? CompileOptions);

        /// <summary>
        /// 事前コンパイル済み `.nlc` バイナリをロード＆静的検証する。
        /// </summary>
        public LuaPrototype LoadBinary(ReadOnlySpan<byte> nlcBytes)
            => NoviluneBinary.Load(nlcBytes, BinaryScrambler);

        /// <summary>
        /// TextAsset（`.nlc` バイナリまたは `.lua` テキスト）を自動判別してロードする。
        /// </summary>
        public LuaPrototype LoadTextAsset(TextAsset asset)
        {
            if (asset == null) { throw new ArgumentNullException(nameof(asset)); }
            var bytes = asset.bytes;
            if (bytes.Length >= 4
                && bytes[0] == 0x1B
                && bytes[1] == (byte)'N'
                && bytes[2] == (byte)'L'
                && bytes[3] == (byte)'C')
            {
                return NoviluneBinary.Load(bytes, BinaryScrambler);
            }

            return LuaCompiler.Compile(bytes, asset.name, CompileOptions);
        }

        public VmResult Execute(LuaPrototype prototype, ReadOnlySpan<LuaValue> args = default)
            => Vm.Execute(prototype, args);

        public VmResult Resume(ReadOnlySpan<LuaValue> resumeArgs = default)
            => Vm.Resume(resumeArgs);

        /// <summary>
        /// VM の実行状態・グローバル環境（_ENV）・標準ライブラリ・標準ブリッジ関数を
        /// 初期状態へ戻すドメインリロード相当のリセットを行う。
        /// 独自のホスト関数はリセット後に再登録すること。
        /// </summary>
        public void Reset(bool clearCachedModules = false)
        {
            Vm.Reset(clearGlobals: true);
            if (clearCachedModules)
            {
                ModuleLoader.ClearCache();
            }
            if (_standardLibraries != NoviluneLibs.None)
            {
                NoviluneStdLib.Register(Vm, _standardLibraries);
            }
            if (_registerUnityBridgeFunctions)
            {
                RegisterDefaultBridgeFunctions();
            }
        }

        void RegisterDefaultBridgeFunctions()
        {
            // unity_clock() -> 単調増加秒（Time.realtimeSinceStartupAsDouble）
            Vm.RegisterFunction("unity_clock", UnityClock);

            // wait_frame() -> 1 フレーム中断して次フレームの Update で再開（deltaTime を返却）
            Vm.RegisterFunction("wait_frame", WaitFrame);

            // wait(seconds) -> 指定秒数だけ中断して経過後に再開（実経過秒を返却）
            Vm.RegisterFunction("wait", WaitSeconds);
        }

        static NativeCallResult UnityClock(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => ctx.Return(new LuaValue(Time.realtimeSinceStartupAsDouble));

        static NativeCallResult WaitFrame(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            ctx.PushResult(YieldTagWaitFrameValue);
            return ctx.Yield();
        }

        static NativeCallResult WaitSeconds(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            var sec = 0.0;
            if (args.Length > 0 && args[0].TryGetDouble(out var d) && d > 0.0)
            {
                sec = d;
            }
            ctx.PushResult(YieldTagWaitSecondsValue);
            ctx.PushResult(new LuaValue(sec));
            return ctx.Yield();
        }

        static void DefaultOutput(string message) => Debug.Log($"[Novilune] {message}");
    }
}
