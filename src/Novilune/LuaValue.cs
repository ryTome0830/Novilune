using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.IL2CPP.CompilerServices;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3の型定義
    /// C#のSystem.DoubleとLuaのfloatは同一
    /// Luaのかつての数値型numberは5.3からinteger, floatに分離したが紛らわしいため
    /// このNoviluneではLuaのfloatは<c>number</c>と表記する
    /// </summary>
    public enum LuaType : byte
    {
        Nil = 0x00,
        Boolean = 0x01,
        Integer = 0x02,
        Number = 0x03,
        String = 0x04,
        Table = 0x05,
        Function = 0x06,
        Thread = 0x07,
    }

    /// <summary>
    /// 16-byte
    /// 値型はセンチネルタグを使って方を保持.
    /// 参照型は <see cref="_reference"/> に格納する.
    /// OPTIM: イミュータブルオブジェクトのGCライトバリア  -> il2cpp_gc_wbarrier_set_field抑制
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    [Il2CppSetOption(Option.NullChecks, false)]
    public readonly struct LuaValue : IEquatable<LuaValue>
    {
        // センチネルタグ.
        // OPTIM: .cctor生成の抑制 -> il2cpp_codegen_runtime_class_init_inlineの抑制
        static readonly object TagInt = new();
        static readonly object TagNumber = new();
        static readonly object TagBool = new();

        // integer / boolean: 64bit
        // 64-bit signed integer (or boolean as 0/1)
        [FieldOffset(0)] readonly long _integer;

        // number: 64bit
        [FieldOffset(0)] readonly double _number;

        // 参照型: 64bitポインタ
        [FieldOffset(8)] readonly object? _reference;


        // リテラル.
        public static readonly LuaValue Nil = default;
        public static readonly LuaValue True = new(true);
        public static readonly LuaValue False = new(false);


        // コンストラクタ
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public LuaValue(bool value) : this() { _integer = value ? 1L : 0L; _reference = TagBool; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public LuaValue(long integer) : this() { _integer = integer; _reference = TagInt; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public LuaValue(double number) : this() { _number = number; _reference = TagNumber; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public LuaValue(object? reference) : this() { _reference = reference; }

        // ファクトリ
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static LuaValue FromBoolean(bool value) => value ? True : False;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static LuaValue FromInteger(long value) => new(value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static LuaValue FromNumber(double value) => new(value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static LuaValue FromObject(object? value) => new(value);

        // プロパティ
        public bool IsNil { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reference is null; }
        public bool IsBoolean { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ReferenceEquals(_reference, TagBool); }
        public bool IsInteger { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ReferenceEquals(_reference, TagInt); }
        public bool IsNumber { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ReferenceEquals(_reference, TagNumber); }
        public bool IsNumeric { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ReferenceEquals(_reference, TagInt) || ReferenceEquals(_reference, TagNumber); }

        /// <summary>
        /// Luaにおいて論理演算、条件分岐における真偽値判定。
        /// 真値: <c>0</c> and <c>""</c>
        /// 偽値: <c>nil</c> and <c>false</c>
        /// </summary>
        public bool IsTruthy
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get =>
            // 参照型が null -> False
            // boolean型 かつ _integer == 0 -> False
            _reference is not null && (!ReferenceEquals(_reference, TagBool) || _integer != 0);
        }

        public LuaType Type
        {
            get
            {
                if (_reference is null) { return LuaType.Nil; }
                if (ReferenceEquals(_reference, TagInt)) { return LuaType.Integer; }
                if (ReferenceEquals(_reference, TagNumber)) { return LuaType.Number; }
                if (ReferenceEquals(_reference, TagBool)) { return LuaType.Boolean; }
                if (_reference is LuaClosure || _reference is LuaNativeFunction || _reference is LuaPrototype) { return LuaType.Function; }
                if (_reference is string) { return LuaType.String; }
                if (_reference is LuaThread) { return LuaType.Thread; }

                return LuaType.Table;
            }
        }

        // キャスト
        public bool AsBoolean { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _integer != 0; }
        public long AsInteger { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _integer; }
        public double AsNumber { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _number; }
        public object? AsObject { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reference; }


        /// <summary>
        /// integer, numberどちらもdoubleで取得
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDouble(out double value)
        {
            if (ReferenceEquals(_reference, TagNumber)) { value = _number; return true; }
            if (ReferenceEquals(_reference, TagInt)) { value = _integer; return true; }

            value = 0;
            return false;
        }

        public bool LuaEquals(LuaValue other)
        {
            // if r1 == r2 then
            var r1 = _reference;
            var r2 = other._reference;

            // r1, r2 が同じ型か
            if (ReferenceEquals(r1, r2))
            {
                if (r1 is null) { return true; }

                // intger == integer, boolean == boolean
                if (ReferenceEquals(r1, TagInt) || ReferenceEquals(r1, TagBool))
                {
                    return _integer == other._integer;
                }

                // number == number
                if (ReferenceEquals(r1, TagNumber))
                {
                    return _number == other._number;
                }

                return true;
            }

            // integer == number
            if (ReferenceEquals(r1, TagInt) && ReferenceEquals(r2, TagNumber))
            {
                return IntegerEqualsDouble(_integer, other._number);
            }

            // number == integer
            if (ReferenceEquals(r1, TagNumber) && ReferenceEquals(r2, TagInt))
            {
                return IntegerEqualsDouble(other._integer, _number);
            }

            // string == string
            if (r1 is string s1 && r2 is string s2)
            {
                return string.Equals(s1, s2, StringComparison.Ordinal);
            }

            return false;
        }

        /// <summary>
        /// Lua 5.5における、64ビット符号付き整数とIEEE 754倍精度浮動小数点数との厳密な比較。
        /// 2^53付近および `long.MaxValue` 付近で生じ得る精度の損失を回避
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IntegerEqualsDouble(long i, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) { return false; }

            // (double)long.MaxValue は 2^63 (9223372036854775808.0) に丸められるため、Int64の範囲外となる.
            if (d < -9223372036854775808.0 || d >= 9223372036854775808.0) { return false; }

            // 整数部分が i といっちするか確認するために dの少数部分が0かどうか
            if (Math.Truncate(d) != d) { return false; }

            return (long)d == i;
        }

        /// <summary>
        /// integer &lt; numberの比較
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IntegerLessThanDouble(long i, double d)
        {
            if (double.IsNaN(d)) { return false; }

            // 9223372036854775808.0 は long.MaxValue + 1.0 であり、long.MaxValue は 2^63 - 1
            if (d >= 9223372036854775808.0) { return true; }
            if (d < -9223372036854775808.0) { return false; }

            var floored = Math.Floor(d);
            return floored == d ? i < (long)d : i <= (long)floored;
        }

        /// <summary>
        /// number &lt; integerの比較
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DoubleLessThanInteger(double d, long i)
        {
            if (double.IsNaN(d)) { return false; }

            // 9223372036854775808.0 は long.MaxValue + 1.0 であり、long.MaxValue は 2^63 - 1
            if (d < -9223372036854775808.0) { return true; }
            if (d >= 9223372036854775808.0) { return false; }

            var ceiled = Math.Ceiling(d);
            return ceiled == d ? (long)d < i : (long)ceiled <= i;
        }

        /// <summary>
        /// LuaValueのハッシュコードは、Luaのテーブルキーとしての等価性に基づいて計算される。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            var r = _reference;
            if (r is null) { return 0; }

            if (ReferenceEquals(r, TagInt))
            {
                return HashInt64(_integer);
            }

            if (ReferenceEquals(r, TagBool))
            {
                return _integer != 0 ? 0x517CC1B7 : 0x2F6E2B1;
            }

            // 浮動小数点数は、整数に変換可能な場合は整数と同一ハッシュにする（t[1.0] == t[1] 保証）
            if (ReferenceEquals(r, TagNumber))
            {
                var d = _number;
                if (!double.IsNaN(d)
                    && !double.IsInfinity(d)
                    && d >= -9223372036854775808.0
                    && d < 9223372036854775808.0
                    && Math.Truncate(d) == d)
                {
                    return HashInt64((long)d);
                }

                var bits = d == 0.0 ? 0L : BitConverter.DoubleToInt64Bits(d);
                return unchecked(HashInt64(bits) ^ 0x6B8B4567);
            }

            return r.GetHashCode();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int HashInt64(long value)
        {
            unchecked
            {
                var x = (int)value ^ (int)(value >> 32);
                return (x * 16777619) ^ 0x1B873593;
            }
        }

        #region IEquatable
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(LuaValue other) => LuaEquals(other);
        #endregion

        #region Object
        public override bool Equals(object? obj) => obj is LuaValue other && LuaEquals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(LuaValue left, LuaValue right) => left.LuaEquals(right);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(LuaValue left, LuaValue right) => !left.LuaEquals(right);


        public override string ToString()
        {
            if (_reference is null) { return "nil"; }
            if (ReferenceEquals(_reference, TagInt)) { return _integer.ToString(CultureInfo.InvariantCulture); }
            if (ReferenceEquals(_reference, TagNumber)) { return _number.ToString("G17", CultureInfo.InvariantCulture); }
            if (ReferenceEquals(_reference, TagBool)) { return _integer != 0 ? "true" : "false"; }
            if (_reference is string str) { return str; }
            if (_reference is LuaTable) { return $"table: 0x{RuntimeHelpers.GetHashCode(_reference):X8}"; }
            if (_reference is LuaClosure || _reference is LuaPrototype || _reference is LuaNativeFunction)
            {
                return $"function: 0x{RuntimeHelpers.GetHashCode(_reference):X8}";
            }

            return _reference.ToString() ?? string.Empty;
        }
    }
        #endregion
}
