using System.Runtime.CompilerServices;
using Unity.IL2CPP.CompilerServices;

namespace Novilune
{
    // 31       24 23       16 15        8 7         0
    // +----------+-----------+-----------+-----------+
    // |  B (8)   |   C (8)   |   A (8)   |  Op (8)   |  ABC形式
    // +----------+-----------+-----------+-----------+
    // |        D (16)        |   A (8)   |  Op (8)   |  AD形式
    // +----------------------+-----------+-----------+

    /// <summary>
    /// 固定長 32-bit 命令（LuaJIT 風の ABC / AD 2 形式）。
    /// ビット番号は 0-31 の順（0 が最下位ビット）。
    /// </summary>
    [Il2CppSetOption(Option.NullChecks, false)]
    public readonly struct Instruction
    {
        public readonly uint Raw;

        /// <summary> オペコード (0-7 bit) </summary>
        public OpCode Op
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (OpCode)(Raw & 0xFFu);
        }

        /// <summary> ABC / AD 共通 (8-15 bit) </summary>
        public int A
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)((Raw >> 8) & 0xFFu);
        }

        /// <summary> ABC レイアウト (24-31 bit) </summary>
        public int B
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)(Raw >> 24);
        }

        /// <summary> ABC レイアウト (16-23 bit) </summary>
        public int C
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)((Raw >> 16) & 0xFFu);
        }

        /// <summary> AD レイアウト 符号なし (16-31 bit: 0..65535) </summary>
        public int D
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)(Raw >> 16);
        }

        /// <summary> AD レイアウト 符号あり (16-31 bit: -32768..32767) </summary>
        public int SignedD
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (short)(Raw >> 16);
        }

        /// <summary> Ax レイアウト 符号なし 24-bit (8-31 bit: 0..16777215) </summary>
        public int Ax
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)(Raw >> 8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Instruction(uint raw)
            => Raw = raw;

        /// <summary>
        /// ABC 形式ファクトリ
        /// </summary>
        public static Instruction ABC(OpCode op, byte a, byte b, byte c)
            => new(((uint)b << 24) | ((uint)c << 16) | ((uint)a << 8) | (byte)op);

        /// <summary>
        /// AD 形式ファクトリ（符号なし 16-bit）
        /// </summary>
        public static Instruction AD(OpCode op, byte a, ushort d)
            => new(((uint)d << 16) | ((uint)a << 8) | (byte)op);

        /// <summary>
        /// AD 形式ファクトリ（符号あり 16-bit）
        /// </summary>
        public static Instruction SignedAD(OpCode op, byte a, short signedD)
            => new(((uint)(ushort)signedD << 16) | ((uint)a << 8) | (byte)op);

        /// <summary>
        /// Ax 形式ファクトリ（符号なし 24-bit: ExtraArg 等）
        /// </summary>
        public static Instruction CreateAx(OpCode op, int ax)
            => new(((uint)ax << 8) | (byte)op);

        public override string ToString() => $"{Op} (Raw=0x{Raw:X8})";
    }
}
