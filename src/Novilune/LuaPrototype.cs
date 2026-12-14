using System;

namespace Novilune
{
    /// <summary>
    /// イミュータブルなコンパイル済み関数プロトタイプ
    /// </summary>
    public sealed class LuaPrototype
    {
        public Instruction[] Code { get; }  // 命令列
        public LuaValue[] Constants { get; }    // 定数テーブル
        internal readonly int[] ConstantHashes; // 各定数の非ゼロ事前計算ハッシュ（GetField / SetField / GetSelf 用）
        public LuaPrototype[] ChildPrototypes { get; }  // 関数内関数
        public UpvalueDesc[] Upvalues { get; }  // Upvalue 捕捉記述子
        public byte NumParams { get; }  // 関数の引数の数
        public bool IsVararg { get; }   // 可変長引数（... / ...args）を受け取る関数か
        public byte MaxStackSize { get; }   // 関数のローカル変数の最大数（レジスタ数）
        public string SourceName { get; }   // ソースコードの名前（デバッグ用）
        public int LineDefined { get; }     // 関数定義の開始行番号（メインチャンクは 0）
        public int[] LineInfo { get; }      // 各命令に対応する 1-based 行番号テーブル（strip 時は空配列）
        public string[] UpvalueNames { get; } // Upvalue 変数名（strip 時は空配列）

        // Lua 5.3 準拠の 1 スロット弱参照クロージャキャッシュ（同一 Upvalue 時の再生成回避・関数等価性保証）
        internal WeakReference<LuaClosure>? CachedClosure { get; set; }

        public LuaPrototype(
            Instruction[] code,
            LuaValue[]? constants = null,
            LuaPrototype[]? childPrototypes = null,
            byte numParams = 0,
            byte maxStackSize = 16,
            string sourceName = "<chunk>",
            UpvalueDesc[]? upvalues = null,
            bool isVararg = false,
            int lineDefined = 0,
            int[]? lineInfo = null,
            string[]? upvalueNames = null)
        {
            Code = code ?? throw new ArgumentNullException(nameof(code));
            Constants = constants ?? Array.Empty<LuaValue>();
            if (Constants.Length == 0)
            {
                ConstantHashes = Array.Empty<int>();
            }
            else
            {
                var hashes = new int[Constants.Length];
                for (var i = 0; i < Constants.Length; i++)
                {
                    hashes[i] = LuaTable.NonZeroHash(Constants[i].GetHashCode());
                }
                ConstantHashes = hashes;
            }
            ChildPrototypes = childPrototypes ?? Array.Empty<LuaPrototype>();
            Upvalues = upvalues ?? Array.Empty<UpvalueDesc>();
            NumParams = numParams;
            IsVararg = isVararg;
            MaxStackSize = maxStackSize < numParams ? numParams : maxStackSize;
            SourceName = sourceName ?? "<chunk>";
            LineDefined = lineDefined;
            LineInfo = lineInfo ?? Array.Empty<int>();
            UpvalueNames = upvalueNames ?? Array.Empty<string>();
        }

        /// <summary>
        /// 指定命令インデックスに対応する 1-based 行番号を返す（デバッグ情報除去時は -1）。
        /// </summary>
        public int GetLine(int pc)
            => (uint)pc < (uint)LineInfo.Length ? LineInfo[pc] : -1;
    }
}
