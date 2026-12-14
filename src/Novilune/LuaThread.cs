using System.Runtime.CompilerServices;

namespace Novilune
{
    public enum CoroutineStatus : byte
    {
        Suspended = 0,
        Running = 1,
        Normal = 2,
        Dead = 3,
    }

    /// <summary>
    /// Lua コルーチン実行スレッド（<c>thread</c> 型）。
    /// 独立したレジスタスタック・コールフレームを持ちつつ、Globals / メタテーブル / ホスト境界 / 命令予算を親 VM と共有する。
    /// </summary>
    public sealed class LuaThread
    {
        public CoroutineStatus Status { get; internal set; }
        public bool IsMain { get; }

        internal NoviluneVM Vm { get; }
        internal LuaValue EntryFunction { get; }
        internal bool HasStarted { get; set; }
        internal LuaValue? LastError { get; set; }

        // メインスレッド用コンストラクタ
        internal LuaThread(NoviluneVM mainVm)
        {
            Vm = mainVm;
            IsMain = true;
            EntryFunction = LuaValue.Nil;
            HasStarted = true;
            Status = CoroutineStatus.Running;
        }

        // coroutine.create 用コンストラクタ
        internal LuaThread(NoviluneVM coroutineVm, LuaValue entryFunction)
        {
            Vm = coroutineVm;
            IsMain = false;
            EntryFunction = entryFunction;
            HasStarted = false;
            Status = CoroutineStatus.Suspended;
        }

        public string StatusName => Status switch
        {
            CoroutineStatus.Suspended => "suspended",
            CoroutineStatus.Running => "running",
            CoroutineStatus.Normal => "normal",
            _ => "dead",
        };

        public bool TryGetStackFrameInfo(int level, out LuaPrototype? prototype, out int currentPc, out int currentLine)
            => Vm.TryGetStackFrameInfo(level, out prototype, out currentPc, out currentLine);

        public bool TryGetStackFrameCallName(int level, out string? name)
            => Vm.TryGetStackFrameCallName(level, out name);

        public string FormatTraceback(string? message = null, int level = 1)
            => Vm.FormatTraceback(message, level);

        public override string ToString()
            => $"thread: 0x{RuntimeHelpers.GetHashCode(this):X8}";
    }
}
