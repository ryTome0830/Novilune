using System;
using Novilune;
using Novilune.Compiler;

namespace Novilune.Cli.Platform
{
    /// <summary>
    /// CLI 実行環境向けの OS 境界インターフェース。
    /// コア VM（Novilune.dll）を OS 依存から完全に切り離し、Linux / Windows / macOS ごとの実装をここへ閉じ込める。
    /// ゲームエンジン向け（Unity / Godot）は別プロジェクト（Novilune.Unity 等）として独立した境界を持つ。
    /// </summary>
    internal interface IOsHost
    {
        string PlatformName { get; }

        void WriteLine(string message);
        void WriteError(string message);

        string ResolvePath(string path);
        bool FileExists(string path);
        string ReadAllTextUtf8(string path);
        byte[] ReadAllBytes(string path);
        void WriteAllBytes(string path, byte[] data);

        double GetMonotonicSeconds();

        ISyscallHandler CreateSyscallHandler();
        ILuaModuleLoader CreateModuleLoader(string[] searchDirectories, LuaCompileOptions compileOptions, OpCodeScrambler? scrambler);
    }
}
