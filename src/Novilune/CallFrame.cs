namespace Novilune
{
    /// <summary>
    /// フラットフレーム VM における継続処理種別（pcall / xpcall / メタメソッド越しの Yield 対応）。
    /// </summary>
    internal enum ContinuationKind : byte
    {
        None = 0,
        ProtectedCall = 1,
        XpcallHandler = 2,
        CompareBool = 3,
        ConcatStep = 4,
    }

    /// <summary>
    /// 関数呼び出しごとの実行状態を保持する値型フレーム.
    /// <see cref="NoviluneVM"/> のフレーム配列に格納し、容量内では
    /// 呼び出しごとの個別なヒープ割り当てを避ける.
    /// 実行中のフレームを更新するときは <c>ref</c> で参照し、構造体のコピーを避ける.
    /// </summary>
    internal struct CallFrame
    {
        public LuaPrototype Prototype;  // 現在実行中の関数プロトタイプ（ProtectedCall センチネル時は null）
        public LuaClosure? Closure;     // 実行中のクロージャ（Upvalue 参照用。生プロトタイプ直接実行時は null）
        public int BaseIndex;   // プロトタイプの先頭レジスタ（センチネル時は保護領域の開始レジスタ）
        public int Pc;  // プログラムカウンタ
        public int ReturnBase;  // 呼び出し元で戻り値を書き込む先頭レジスタ
        public int ExpectedResults; // 呼び出し元が期待する戻り値の個数。-1は全件受け取る
        public int VarargBase;  // 可変長引数の先頭インデックス（_registers 上の絶対位置）
        public int VarargCount; // 可変長引数の個数

        // フラット継続状態（通常フレームでは Continuation == None で未使用）
        public ContinuationKind Continuation;
        public bool ContFlag;       // ProtectedCall: isXpcall / CompareBool: invertBool
        public int ContReg;         // CompareBool / ConcatStep: 最終結果の格納先絶対レジスタ
        public int ContSlot;        // ProtectedCall: 内側戻り値格納基点 / ConcatStep: 右辺累積スロット
        public int ContStart;       // ConcatStep: 連結開始絶対レジスタ (baseIdx + B)
        public int ContIndex;       // ConcatStep: 次に連結する左辺絶対レジスタ
        public LuaValue ContHandler; // ProtectedCall (xpcall): メッセージハンドラ関数
    }
}
