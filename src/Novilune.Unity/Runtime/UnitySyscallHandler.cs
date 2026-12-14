#nullable enable
using System;
using UnityEngine;

namespace Novilune.Unity
{
    /// <summary>
    /// 独自 Syscall (0x80..0xFF) を Unity ホスト側へ拡張接続するためのデリゲート。
    /// </summary>
    public delegate NativeCallResult UnityCustomSyscallHandler(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args);

    /// <summary>
    /// Novilune の標準 Syscall (Log / Clock / Yield) および独自拡張 Syscall を Unity エンジン境界へ橋渡しする実装。
    /// 直接的な Unity オブジェクト参照は Lua へ露出せず、安全な関数・Syscall 呼び出し境界のみを提供する。
    /// </summary>
    public sealed class UnitySyscallHandler : ISyscallHandler
    {
        readonly Action<string> _logAction;
        readonly UnityCustomSyscallHandler? _customHandler;

        public UnitySyscallHandler(
            Action<string>? logAction = null,
            UnityCustomSyscallHandler? customHandler = null)
        {
            _logAction = logAction ?? DefaultLog;
            _customHandler = customHandler;
        }

        public NativeCallResult Invoke(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            switch (syscallId)
            {
                case SyscallId.Log:
                    {
                        var msg = args.Length > 0 ? args[0].ToString() : string.Empty;
                        _logAction(msg);
                        return ctx.Return();
                    }

                case SyscallId.Clock:
                    return ctx.Return(new LuaValue(Time.realtimeSinceStartupAsDouble));

                case SyscallId.Yield:
                    for (var i = 0; i < args.Length; i++)
                    {
                        ctx.PushResult(args[i]);
                    }
                    return ctx.Yield();

                default:
                    if (_customHandler != null)
                    {
                        return _customHandler(syscallId, ref ctx, args);
                    }
                    return ctx.Error($"Unsupported Unity syscall: 0x{syscallId:X2}");
            }
        }

        static void DefaultLog(string message) => Debug.Log($"[Novilune] {message}");
    }
}
