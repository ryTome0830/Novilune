using System;

namespace Novilune
{
    /// <summary>
    /// <see cref="OpCode.SystemCall"/> で使う標準 Syscall 番号の規約。
    /// 0x00 - 0x7F: Novilune 標準予約 / 0x80 - 0xFF: ゲームエンジン・アプリ独自拡張枠。
    /// </summary>
    public static class SyscallId
    {
        public const byte Log = 0x00;
        public const byte Yield = 0x01;
        public const byte Clock = 0x02;
    }

    /// <summary>
    /// <see cref="OpCode.SystemCall"/> 命令をゲームエンジン（Unity / Godot / CLI 等）へ橋渡しするポート。
    /// Return / Yield / Error のいずれも返却できる。
    /// </summary>
    public interface ISyscallHandler
    {
        NativeCallResult Invoke(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args);
    }
}
