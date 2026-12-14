namespace Novilune
{
    /// <summary>
    /// 32bit ABC/AD/Ax 命令形式で使う Novilune の 8bit オペコード。
    /// C# (Roslyn/RyuJIT) および Unity IL2CPP (C++ コンパイラ) の双方が
    /// switch 文を単一の O(1) ジャンプテーブルへ落とせるよう、番号は欠番なしの連続値で配置する。
    /// バイナリ保護時は OpCodeScrambler が 0..255 の全空間で全単射シャッフルを行う。
    /// </summary>
    public enum OpCode : byte
    {
        // ============================================================
        // 制御・ロード・移動
        // ============================================================

        /// <summary>[ABC] 何もしない。A/B/Cは未使用。</summary>
        NoOperation = 0,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: コピー元レジスタ。C: 未使用。R[A] = R[B]。</summary>
        Move,

        /// <summary>[ABC] A: 開始レジスタ。B: Aからの範囲オフセット。C: 未使用。R[A..A+B]をnilにする（両端を含む）。</summary>
        LoadNil,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 真偽値の即値（0ならfalse、0以外ならtrue）。C: 未使用。R[A] = (B != 0)。</summary>
        LoadBoolean,

        /// <summary>[AD符号付き] A: 書き込み先レジスタ。SignedD: 符号付き16bit整数の即値。R[A] = SignedD。</summary>
        LoadInteger,

        /// <summary>[AD符号なし] A: 書き込み先レジスタ。D: 符号なし定数テーブル番号。R[A] = K[D]。</summary>
        LoadConstant,

        /// <summary>[ABC] A: 書き込み先先頭レジスタ。B: 展開個数（0なら全件展開してtop更新、それ以外はB-1個）。可変長引数(...)を展開する。</summary>
        LoadVariableArguments,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 未使用。可変長引数を [1..n] と n フィールド入りの LuaTable として R[A] に生成する（...args用）。</summary>
        LoadVarargTable,

        /// <summary>[Ax] 直前命令の 24-bit 拡張オペランド（Ax: 0..16777215）。単独実行時は何もしない。</summary>
        ExtraArg,

        /// <summary>[A + ExtraArg] A: 書き込み先レジスタ。直後の ExtraArg.Ax を定数番号として R[A] = K[Ax] をロードする。</summary>
        LoadConstantExtra,

        // ============================================================
        // Upvalue・グローバル(_ENV)アクセス
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B: Upvalue番号。C: 未使用。R[A] = UpValue[B]。</summary>
        GetUpvalue,

        /// <summary>[ABC] A: 値レジスタ。B: Upvalue番号。C: 未使用。UpValue[B] = R[A]。</summary>
        SetUpvalue,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: テーブル保持Upvalue番号。C: フィールド名定数番号。R[A] = UpValue[B][K[C]]。</summary>
        GetTableUpvalue,

        /// <summary>[ABC] A: テーブル保持Upvalue番号。B: フィールド名定数番号。C: 値レジスタ。UpValue[A][K[B]] = R[C]。</summary>
        SetTableUpvalue,

        // ============================================================
        // テーブル・メソッド操作
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 配列パート初期容量。C: ハッシュパート初期容量。R[A] = new LuaTable(B, C)。</summary>
        NewTable,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: テーブルレジスタ。C: キーレジスタ。R[A] = R[B][R[C]]。</summary>
        GetTable,

        /// <summary>[ABC] A: テーブルレジスタ。B: キーレジスタ。C: 値レジスタ。R[A][R[B]] = R[C]。</summary>
        SetTable,

        /// <summary>[ABC] A: メソッド格納先レジスタ。B: レシーバテーブルレジスタ。C: メソッド名定数番号。R[A+1] = R[B]; R[A] = R[B][K[C]]。</summary>
        GetSelf,

        /// <summary>[ABC] A: テーブルレジスタ。B: 要素数（0ならレジスタ上端まで）。C: バッチ番号（0始まり）。R[A][C*50 + i] = R[A + i]。</summary>
        SetList,

        // ============================================================
        // 算術・単項演算
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] + R[C]。</summary>
        Add,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] - R[C]。</summary>
        Subtract,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] * R[C]。</summary>
        Multiply,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] / R[C]（浮動小数点除算）。</summary>
        Divide,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] // R[C]（床除算）。</summary>
        FloorDivide,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] % R[C]（床剰余）。</summary>
        Modulo,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] ^ R[C]（べき乗）。</summary>
        Power,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 入力レジスタ。C: 未使用。R[A] = -R[B]。</summary>
        Negate,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 入力レジスタ。C: 未使用。R[A]にR[B]の真偽判定を反転した値を格納。</summary>
        Not,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 入力レジスタ（文字列またはテーブル）。C: 未使用。R[A] = #R[B]。</summary>
        Length,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 開始レジスタ。C: 終了レジスタ（両端を含む）。R[A] = concat(R[B..C])。</summary>
        Concatenate,

        // ============================================================
        // 比較・分岐
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 比較するレジスタ。R[A] = (R[B] == R[C])。</summary>
        Equal,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 比較するレジスタ。R[A] = (R[B] != R[C])。</summary>
        NotEqual,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 比較するレジスタ。R[A] = (R[B] &lt; R[C])。</summary>
        LessThan,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 比較するレジスタ。R[A] = (R[B] &lt;= R[C])。</summary>
        LessThanOrEqual,

        /// <summary>[AD符号付き] SignedD: 次の命令位置を基準とするPC相対オフセット。PC += SignedD。</summary>
        Jump,

        /// <summary>[AD符号付き] A: 条件レジスタ。SignedD: 次の命令位置を基準とするPC相対オフセット。R[A]が偽（nilまたはfalse）なら分岐。</summary>
        JumpIfFalse,

        /// <summary>[AD符号付き] A: 条件レジスタ。SignedD: 次の命令位置を基準とするPC相対オフセット。R[A]が真（nilまたはfalse以外）なら分岐。</summary>
        JumpIfTrue,

        // ============================================================
        // 関数呼び出し・復帰
        // ============================================================

        /// <summary>[ABC] A: 関数レジスタ。B: 引数の数（0ならレジスタ上端まで、それ以外はB-1個）。C: 戻り値の数（0なら可変、それ以外はC-1個）。R[A]をR[A+1]以降の引数で呼び出す。</summary>
        Call,

        /// <summary>[ABC] A: 関数レジスタ。B: 引数の数（0ならレジスタ上端まで、それ以外はB-1個）。C: 未使用。R[A]を末尾呼び出しする。</summary>
        TailCall,

        /// <summary>[ABC] A: 戻り値の先頭レジスタ。B: 戻り値の数（0ならレジスタ上端まで、それ以外はB-1個）。C: 未使用。指定範囲の値を返す。</summary>
        Return,

        /// <summary>[AD符号なし] A: 書き込み先レジスタ。D: 子プロトタイプ番号。R[A] = new LuaClosure(ChildPrototypes[D], upvalues)。</summary>
        Closure,

        /// <summary>[ABC] A: 閉じる先頭レジスタ番号。B/C: 未使用。スタック位置 &gt;= base + A の Open Upvalue をすべて Close する。</summary>
        CloseUpvalues,

        // ============================================================
        // ループ
        // ============================================================

        /// <summary>[AD符号付き] A: ループ状態の先頭レジスタ（R[A]:初期値、R[A+1]:上限、R[A+2]:増分、R[A+3]:現在値）。SignedD: 次の命令位置を基準とする終了オフセット。ループを初期化し、反復不要なら分岐。</summary>
        NumericForPrepare,

        /// <summary>[AD符号付き] A: ループ状態の先頭レジスタ。SignedD: 次の命令位置を基準とするループオフセット。現在値を進め、継続する場合は分岐。</summary>
        NumericForLoop,

        /// <summary>[ABC] A: 汎用for先頭レジスタ（R[A]=iter, R[A+1]=state, R[A+2]=ctrl）。C: ループ変数個数。R[A+3..A+2+C] = R[A](R[A+1], R[A+2])。</summary>
        GenericForCall,

        /// <summary>[AD符号付き] A: 汎用for先頭レジスタ。SignedD: ループ本体先頭へのオフセット。R[A+3] != nil なら R[A+2] = R[A+3] として分岐。</summary>
        GenericForLoop,

        // ============================================================
        // ビット演算（Lua 5.5 準拠・64bit 整数）
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] &amp; R[C]。</summary>
        BitwiseAnd,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] | R[C]。</summary>
        BitwiseOr,

        /// <summary>[ABC] A: 書き込み先レジスタ。B/C: 入力レジスタ。R[A] = R[B] ~ R[C]（排他的論理和）。</summary>
        BitwiseXor,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 入力レジスタ。C: 未使用。R[A] = ~R[B]（ビット反転）。</summary>
        BitwiseNot,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 対象レジスタ。C: シフト量レジスタ。R[A] = R[B] &lt;&lt; R[C]（論理左シフト）。</summary>
        ShiftLeft,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 対象レジスタ。C: シフト量レジスタ。R[A] = R[B] &gt;&gt; R[C]（論理右シフト）。</summary>
        ShiftRight,

        // ============================================================
        // 最適化命令（テーブルフィールド・即値演算）
        // ============================================================

        /// <summary>[ABC] A: 書き込み先レジスタ。B: テーブルレジスタ。C: フィールド名定数番号。R[A] = R[B][K[C]]。</summary>
        GetField,

        /// <summary>[ABC] A: テーブルレジスタ。B: フィールド名定数番号。C: 値レジスタ。R[A][K[B]] = R[C]。</summary>
        SetField,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = R[B] + (sbyte)C。</summary>
        AddImmediateInt,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 浮動小数点定数番号(0..255)。R[A] = R[B] + K[C]。</summary>
        AddImmediateNumber,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = R[B] - (sbyte)C。</summary>
        SubtractImmediateInt,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = R[B] * (sbyte)C。</summary>
        MultiplyImmediateInt,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = (R[B] &lt; (sbyte)C)。</summary>
        LessThanImmediateInt,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 左辺レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = (R[B] &lt;= (sbyte)C)。</summary>
        LessThanOrEqualImmediateInt,

        /// <summary>[ABC] A: 書き込み先レジスタ。B: 対象レジスタ。C: 符号付き8bit即値(-128..127)。R[A] = (R[B] == (sbyte)C)。</summary>
        EqualImmediateInt,

        // ============================================================
        // 拡張命令（エンジン OS 境界）
        // ============================================================

        /// <summary>[ABC] A: 引数先頭兼戻り値格納レジスタ。B: 引数個数。C: Syscall番号（0..255）。ISyscallHandler 経由でエンジン機能を実行（Yield可）。</summary>
        SystemCall,
    }
}
