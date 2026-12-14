namespace Novilune
{
    /// <summary>
    /// 親フレームのローカル変数または親クロージャの Upvalue を捕捉するための静的記述子。
    /// </summary>
    public readonly struct UpvalueDesc
    {
        /// <summary>true: 親フレームのレジスタを直接参照 / false: 親クロージャの Upvalue を引き継ぐ</summary>
        public readonly bool InStack;

        /// <summary>親レジスタ番号、または親 Upvalue インデックス</summary>
        public readonly byte Index;

        public UpvalueDesc(bool inStack, byte index)
        {
            InStack = inStack;
            Index = index;
        }
    }

    /// <summary>
    /// クロージャが捕捉する外部ローカル変数の実体（Open / Closed の 2 状態を持つ）。
    /// レジスタ配列リサイズに安全なよう、配列参照ではなく絶対インデックスのみを保持する。
    /// </summary>
    public sealed class LuaUpvalue
    {
        // >= 0 なら Open（_ownerVm._registers[_stackIndex] を直接読み書き）、-1 なら Closed
        NoviluneVM? _ownerVm;
        int _stackIndex;
        LuaValue _closedValue;

        public bool IsOpen => _stackIndex >= 0;
        internal int StackIndex => _stackIndex;
        internal NoviluneVM? OwnerVm => _ownerVm;

        // Open Upvalue（所有 VM スレッド上のスタック変数を捕捉 — コルーチン跨ぎでも安全）
        internal LuaUpvalue(NoviluneVM ownerVm, int stackIndex)
        {
            _ownerVm = ownerVm;
            _stackIndex = stackIndex;
            _closedValue = LuaValue.Nil;
        }

        // Open Upvalue（単体テスト等向け）
        public LuaUpvalue(int stackIndex)
        {
            _ownerVm = null;
            _stackIndex = stackIndex;
            _closedValue = LuaValue.Nil;
        }

        // Closed Upvalue（_ENV 等の最初から確定した値）
        public LuaUpvalue(LuaValue closedValue)
        {
            _ownerVm = null;
            _stackIndex = -1;
            _closedValue = closedValue;
        }

        public LuaValue Get(LuaValue[] registers)
            => _stackIndex >= 0
                ? (_ownerVm is not null ? _ownerVm.Registers[_stackIndex] : registers[_stackIndex])
                : _closedValue;

        public void Set(LuaValue[] registers, LuaValue value)
        {
            if (_stackIndex >= 0)
            {
                if (_ownerVm is not null) { _ownerVm.Registers[_stackIndex] = value; }
                else { registers[_stackIndex] = value; }
            }
            else
            {
                _closedValue = value;
            }
        }

        // スコープ脱出時にスタック上の値を退避して Closed 状態へ移行
        public void Close(LuaValue[] registers)
        {
            if (_stackIndex >= 0)
            {
                _closedValue = _ownerVm is not null ? _ownerVm.Registers[_stackIndex] : registers[_stackIndex];
                _stackIndex = -1;
                _ownerVm = null;
            }
        }
    }

    /// <summary>
    /// 実行時の Lua 関数オブジェクト（不変の設計図 <see cref="LuaPrototype"/> ＋ 捕捉済み Upvalue 配列）。
    /// </summary>
    public sealed class LuaClosure
    {
        public LuaPrototype Prototype { get; }
        public LuaUpvalue[] Upvalues { get; }

        public LuaClosure(LuaPrototype prototype, LuaUpvalue[]? upvalues = null)
        {
            Prototype = prototype;
            Upvalues = upvalues ?? System.Array.Empty<LuaUpvalue>();
        }
    }
}
