using System;
using System.Collections.Generic;

namespace Novilune.Compiler
{
    /// <summary>
    /// Lua 5.5 グローバル変数アクセスの既定チェックモード。
    /// </summary>
    public enum LuaGlobalMode : byte
    {
        /// <summary>標準 Lua 互換（未宣言グローバルの読み書きを許可）。</summary>
        AllowAll = 0,

        /// <summary>Lua 5.5 厳格モード（global 宣言または事前登録済みシンボル以外をコンパイルエラー化）。</summary>
        Strict = 1,
    }

    /// <summary>
    /// コンパイル時オプション（将来的に最適化レベルやスクランブル設定もここへ集約する）。
    /// </summary>
    public sealed class LuaCompileOptions
    {
        public LuaGlobalMode DefaultGlobalMode { get; set; } = LuaGlobalMode.AllowAll;
        public IReadOnlyCollection<string>? PredeclaredGlobals { get; set; }

        /// <summary>コンパイル時にアクセスを禁止する追加のグローバル名。</summary>
        public IReadOnlyCollection<string>? ForbiddenGlobals { get; set; }

        /// <summary>標準ライブラリの io をコンパイル時に許可するか（既定 false）。</summary>
        public bool IsUseIOLibrary { get; set; }

        /// <summary>標準ライブラリの os をコンパイル時に許可するか（既定 false）。</summary>
        public bool IsUseOSLibrary { get; set; }

        /// <summary>標準ライブラリの debug をコンパイル時に許可するか（既定 false）。</summary>
        public bool IsUseDebugLibrary { get; set; }

        /// <summary>数値 for の制御変数を読み取り専用にするか（既定 true = Lua 5.5 準拠、false = Lua 5.3 互換）。</summary>
        public bool ReadOnlyForControlVariable { get; set; } = true;

        /// <summary>
        /// コンパイラ最適化レベル（既定 3）。
        /// 0: 最適化なし（デバッグ・比較用）
        /// 1: 定数畳み込み・&lt;const&gt;／非破壊ローカル変数トレース・即値命令化・DCE
        /// 2: 新規命令なしのコード生成最適化（直接 return/代入・not 分岐反転・Peephole 最適化）
        /// 3: 小さな非再帰ローカル関数のインライン展開・末尾自己再帰のループ化
        /// </summary>
        public int OptimizationLevel { get; set; } = 3;
    }

    /// <summary>
    /// AST を <see cref="NoviluneVM"/> 向けバイトコード（<see cref="LuaPrototype"/>）へ変換するコンパイラ。
    /// - LuaCompiler.cs             : エントリポイント、関数コンパイル状態（FuncContext・Upvalue・global スコープ）
    /// - LuaCompiler.Statements.cs  : 文のコンパイル（local・global・代入・分岐・ループ・return）
    /// - LuaCompiler.Expressions.cs : 式のコンパイル（リテラル・演算子・連結・テーブル構築）
    /// - LuaCompiler.Calls.cs       : 関数呼出・メソッド呼出・末尾呼出・フィールド／グローバル操作ヘルパ
    /// </summary>
    public sealed partial class LuaCompiler
    {
        const int MaxRegisters = 250;
        const string EnvUpvalueName = "_ENV";

        readonly string _sourceName;
        readonly LuaCompileOptions _options;
        readonly HashSet<string>? _forbiddenGlobals;
        // コンパイル単位内の文字列定数を同一参照へ統一（LuaTable の ReferenceEquals 高速一致を最大化し、グローバルインターンリークを防ぐ）
        readonly Dictionary<string, string> _stringPool = new(StringComparer.Ordinal);

        LuaCompiler(string sourceName, LuaCompileOptions? options)
        {
            _sourceName = sourceName ?? "<chunk>";
            _options = options ?? new LuaCompileOptions();
            _forbiddenGlobals = BuildForbiddenGlobals(_options);
        }

        static HashSet<string>? BuildForbiddenGlobals(LuaCompileOptions options)
        {
            HashSet<string>? set = null;
            if (!options.IsUseIOLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("io");
            }
            if (!options.IsUseOSLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("os");
            }
            if (!options.IsUseDebugLibrary)
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add("debug");
            }
            if (options.ForbiddenGlobals != null)
            {
                foreach (var name in options.ForbiddenGlobals)
                {
                    if (!string.IsNullOrEmpty(name))
                    {
                        set ??= new HashSet<string>(StringComparer.Ordinal);
                        set.Add(name);
                    }
                }
            }
            return set;
        }

        bool IsGlobalForbidden(string name)
            => _forbiddenGlobals != null && _forbiddenGlobals.Contains(name);

        // Lua ソース文字列を直接 LuaPrototype へコンパイル
        public static LuaPrototype Compile(string source, string sourceName = "<chunk>", LuaCompileOptions? options = null)
        {
            var chunk = LuaParser.Parse(source, sourceName);
            return Compile(chunk, sourceName, options);
        }

        // 生バイト列（UTF-8 / バイナリ文字列リテラルを含むソース）を直接 LuaPrototype へコンパイル
        public static LuaPrototype Compile(byte[] sourceBytes, string sourceName = "<chunk>", LuaCompileOptions? options = null)
        {
            var chunk = LuaParser.Parse(sourceBytes, sourceName);
            return Compile(chunk, sourceName, options);
        }

        // パース済み AST を LuaPrototype へコンパイル
        public static LuaPrototype Compile(BlockStmt chunk, string sourceName = "<chunk>", LuaCompileOptions? options = null)
        {
            if (chunk is null)
            {
                throw new ArgumentNullException(nameof(chunk));
            }

            var compiler = new LuaCompiler(sourceName, options);
            if (compiler._options.OptimizationLevel >= 1)
            {
                chunk = LuaOptimizer.Optimize(chunk, compiler._options);
            }

            // Lua 仕様: トップレベルチャンクは常に可変長引数関数（`...` 使用可）
            return compiler.CompileFunction(parent: null, Array.Empty<string>(), chunk, isVararg: true);
        }

        // 関数 1 個分（またはルートチャンク）をコンパイルして不変の LuaPrototype を生成
        LuaPrototype CompileFunction(
            FuncContext? parent,
            IReadOnlyList<string> parameters,
            BlockStmt body,
            bool isVararg = false,
            string? varargName = null,
            int lineDefined = 0)
        {
            var ctx = new FuncContext(_sourceName, parent, _options, _stringPool, isVararg, lineDefined);

            // 引数は先頭レジスタ R[0 .. parameters.Count - 1] に固定配置
            for (var i = 0; i < parameters.Count; i++)
            {
                ctx.DeclareLocal(parameters[i], isReadOnly: false, body.Line, body.Column);
            }

            // Lua 5.5 名前付き可変長引数テーブル: function f(a, ...args)
            // 固定引数の直後レジスタへ読み取り専用ローカルとしてテーブルを構築する
            if (varargName != null)
            {
                var varargReg = ctx.DeclareLocal(varargName, isReadOnly: true, body.Line, body.Column);
                ctx.Emit(Instruction.ABC(OpCode.LoadVarargTable, varargReg, 0, 0));
            }

            CompileBlockStatements(ctx, body, blockBaseLocals: ctx.Locals.Count, allowTrailingEndLabels: true);

            // 関数末尾で未解決の goto が残っていればコンパイルエラー
            if (ctx.PendingGotos.Count > 0)
            {
                var unresolved = ctx.PendingGotos[0];
                throw ctx.Error($"No visible label '{unresolved.Name}' for <goto>.", unresolved.Node);
            }

            // トップレベルの末尾が ReturnStmt でない限り必ず暗黙 return を付与する
            // （if 節内の return が命令列末尾に来ても、偽分岐の飛び先 PC が配列外へ落ちないようにするため）
            var endsWithReturn = body.Statements.Count > 0 && body.Statements[body.Statements.Count - 1] is ReturnStmt;
            if (!endsWithReturn)
            {
                ctx.Emit(Instruction.ABC(OpCode.Return, 0, 1, 0));
            }

            if (_options.OptimizationLevel >= 2)
            {
                BytecodePeepholeOptimizer.Optimize(ctx.Code, ctx.LineInfo);
            }

            return new LuaPrototype(
                code: ctx.Code.ToArray(),
                constants: ctx.Constants.ToArray(),
                childPrototypes: ctx.ChildPrototypes.ToArray(),
                numParams: (byte)parameters.Count,
                maxStackSize: (byte)Math.Max(ctx.MaxStackSize, Math.Max(parameters.Count, 1)),
                sourceName: _sourceName,
                upvalues: ctx.Upvalues.ToArray(),
                isVararg: isVararg,
                lineDefined: lineDefined,
                lineInfo: ctx.LineInfo.ToArray(),
                upvalueNames: ctx.UpvalueNames.ToArray());
        }

        // ============================================================
        // 変数解決（Local -> Upvalue -> Global(_ENV)）
        // ============================================================

        enum ResolvedVarKind : byte
        {
            Local,
            Upvalue,
            Global,
            GlobalLocalEnv, // 同一関数内の local _ENV を経由するグローバルアクセス (_ENV[name])
        }

        readonly struct ResolvedVar
        {
            public readonly ResolvedVarKind Kind;
            public readonly byte Index; // Local: レジスタ番号 / Upvalue: Upvalue番号 / Global: _ENV の Upvalue番号
            public readonly bool IsReadOnly;

            public ResolvedVar(ResolvedVarKind kind, byte index, bool isReadOnly)
            {
                Kind = kind;
                Index = index;
                IsReadOnly = isReadOnly;
            }
        }

        ResolvedVar ResolveVariable(FuncContext ctx, string name, AstNode node)
        {
            if (ctx.TryResolveLocal(name, out var local))
            {
                return new ResolvedVar(ResolvedVarKind.Local, local.Register, local.IsReadOnly);
            }

            if (TryResolveUpvalue(ctx, name, out var upvalIdx, out var isReadOnly))
            {
                return new ResolvedVar(ResolvedVarKind.Upvalue, upvalIdx, isReadOnly);
            }

            // ローカルにも親のローカルにも無い -> グローバル (_ENV[name])
            if (IsGlobalForbidden(name))
            {
                throw ctx.Error($"Access to global '{name}' is forbidden by compile options.", node);
            }

            if (!ctx.IsGlobalAllowed(name))
            {
                throw ctx.Error($"Undeclared global variable '{name}' (Lua 5.5 global check).", node);
            }

            if (ctx.TryResolveLocal(EnvUpvalueName, out var localEnv))
            {
                return new ResolvedVar(ResolvedVarKind.GlobalLocalEnv, localEnv.Register, ctx.IsGlobalReadOnly(name));
            }

            var envIdx = ResolveEnvUpvalue(ctx);
            return new ResolvedVar(ResolvedVarKind.Global, envIdx, ctx.IsGlobalReadOnly(name));
        }

        // 親関数へ遡ってローカル変数を捕捉し、Upvalue チェーンを構築する
        static bool TryResolveUpvalue(FuncContext ctx, string name, out byte upvalIndex, out bool isReadOnly)
        {
            if (ctx.Parent is null)
            {
                // Lua 5.2+ 仕様: _ENV はルートチャンクの暗黙の Upvalue[0] として語彙解決される
                if (string.Equals(name, EnvUpvalueName, StringComparison.Ordinal))
                {
                    upvalIndex = ResolveEnvUpvalue(ctx);
                    isReadOnly = false;
                    return true;
                }
                upvalIndex = 0;
                isReadOnly = false;
                return false;
            }

            // すでにこの関数で捕捉済みなら再利用
            if (ctx.TryFindUpvalue(name, out upvalIndex, out isReadOnly))
            {
                return true;
            }

            // 親のローカル変数にあれば InStack=true で捕捉し、親側へ IsCaptured を立てる
            if (ctx.Parent.TryResolveLocalIndex(name, out var parentLocalIdx))
            {
                var parentLocal = ctx.Parent.Locals[parentLocalIdx];
                ctx.Parent.MarkLocalCaptured(parentLocalIdx);
                upvalIndex = ctx.AddUpvalue(name, new UpvalueDesc(inStack: true, parentLocal.Register), parentLocal.IsReadOnly);
                isReadOnly = parentLocal.IsReadOnly;
                return true;
            }

            // さらに外側の親の Upvalue に再帰解決できれば InStack=false で引き継ぐ
            if (TryResolveUpvalue(ctx.Parent, name, out var parentUpvalIdx, out var parentReadOnly))
            {
                upvalIndex = ctx.AddUpvalue(name, new UpvalueDesc(inStack: false, parentUpvalIdx), parentReadOnly);
                isReadOnly = parentReadOnly;
                return true;
            }

            upvalIndex = 0;
            isReadOnly = false;
            return false;
        }

        // 最も内側の _ENV（親関数の local _ENV またはルートチャンクの Upvalue[0]）への Upvalue チェーンを構築して返す
        static byte ResolveEnvUpvalue(FuncContext ctx)
        {
            if (ctx.TryFindUpvalue(EnvUpvalueName, out var existingIdx, out _))
            {
                return existingIdx;
            }

            if (ctx.Parent is null)
            {
                // ルートチャンクは常に Upvalue[0] に _ENV (Globals) を受け取る
                return ctx.AddUpvalue(EnvUpvalueName, new UpvalueDesc(inStack: false, 0), isReadOnly: false);
            }

            // 親関数に local _ENV が宣言されていれば通常の Upvalue として捕捉し IsCaptured を立てる
            if (ctx.Parent.TryResolveLocalIndex(EnvUpvalueName, out var parentEnvLocalIdx))
            {
                var parentLocal = ctx.Parent.Locals[parentEnvLocalIdx];
                ctx.Parent.MarkLocalCaptured(parentEnvLocalIdx);
                return ctx.AddUpvalue(EnvUpvalueName, new UpvalueDesc(inStack: true, parentLocal.Register), parentLocal.IsReadOnly);
            }

            var parentEnvIdx = ResolveEnvUpvalue(ctx.Parent);
            return ctx.AddUpvalue(EnvUpvalueName, new UpvalueDesc(inStack: false, parentEnvIdx), isReadOnly: false);
        }

        // ============================================================
        // 関数単位のコンパイル状態（レジスタ割当・Upvalue・global スコープ・ジャンプ）
        // ============================================================

        struct LocalVar
        {
            public readonly string Name;
            public readonly byte Register;
            public readonly bool IsReadOnly; // Lua 5.5 数値 for ループ変数用
            public bool IsCaptured;          // 子クロージャに捕捉されたか（true ならスコープ脱出時に CloseUpvalues 発行）

            public LocalVar(string name, byte register, bool isReadOnly)
            {
                Name = name;
                Register = register;
                IsReadOnly = isReadOnly;
                IsCaptured = false;
            }
        }

        sealed class GlobalScope
        {
            public bool? AllowAllOverride;         // true = global *, false = global none, null = 外側を継承
            public HashSet<string>? DeclaredNames; // このブロックで global 宣言された識別子
            public HashSet<string>? ReadOnlyNames; // このブロックで <const> 付きで global 宣言された識別子
        }

        sealed class LoopContext
        {
            public readonly int BaseLocalCount;
            public readonly List<int> BreakJumps = new();

            public LoopContext(int baseLocalCount)
            {
                BaseLocalCount = baseLocalCount;
            }
        }

        // ::label:: の解決情報（ブロック脱出時に破棄される）
        readonly struct LabelInfo
        {
            public readonly string Name;
            public readonly int Pc;
            public readonly int LocalCount;
            public readonly int BlockId;

            public LabelInfo(string name, int pc, int localCount, int blockId)
            {
                Name = name;
                Pc = pc;
                LocalCount = localCount;
                BlockId = blockId;
            }
        }

        // 前方ジャンプ goto の未解決エントリ（ブロック脱出時に親ブロックへ昇格する）
        sealed class PendingGoto
        {
            public readonly string Name;
            public readonly GotoStmt Node;
            public readonly int CloseSlotPc; // 必要に応じて CloseUpvalues へ差し替えるスロット
            public readonly int JumpPc;
            public int BlockId;
            public int LocalCount;
            public bool NeedsClose;
            public byte MinCapturedReg = byte.MaxValue;

            public PendingGoto(string name, GotoStmt node, int closeSlotPc, int jumpPc, int blockId, int localCount)
            {
                Name = name;
                Node = node;
                CloseSlotPc = closeSlotPc;
                JumpPc = jumpPc;
                BlockId = blockId;
                LocalCount = localCount;
            }
        }

        sealed class FuncContext
        {
            public readonly string SourceName;
            public readonly FuncContext? Parent;
            public readonly bool IsVararg;
            public readonly int LineDefined;
            public readonly List<Instruction> Code = new(); // 関数内命令列
            public readonly List<int> LineInfo = new();     // 各命令に対応する 1-based ソース行番号
            public int CurrentLine;                         // 現在コンパイル中の行番号
            public readonly List<LuaValue> Constants = new();   // 定数プール（K[0..N]）
            readonly Dictionary<ConstantKey, int> _constantIndexMap = new();
            readonly Dictionary<string, string> _stringPool;

            readonly struct ConstantKey : IEquatable<ConstantKey>
            {
                readonly LuaType _type;
                readonly long _bits;
                readonly object? _obj;

                public ConstantKey(LuaValue value)
                {
                    _type = value.Type;
                    if (_type == LuaType.Integer)
                    {
                        _bits = value.AsInteger;
                        _obj = null;
                    }
                    else if (_type == LuaType.Number)
                    {
                        _bits = BitConverter.DoubleToInt64Bits(value.AsNumber);
                        _obj = null;
                    }
                    else if (_type == LuaType.Boolean)
                    {
                        _bits = value.AsBoolean ? 1 : 0;
                        _obj = null;
                    }
                    else
                    {
                        _bits = 0;
                        _obj = value.AsObject;
                    }
                }

                public bool Equals(ConstantKey other)
                    => _type == other._type && _bits == other._bits && Equals(_obj, other._obj);

                public override bool Equals(object? obj)
                    => obj is ConstantKey other && Equals(other);

                public override int GetHashCode()
                {
                    unchecked
                    {
                        var h = (int)_type * 397 ^ _bits.GetHashCode();
                        if (_obj is not null) { h = h * 397 ^ _obj.GetHashCode(); }
                        return h;
                    }
                }
            }
            public readonly List<LuaPrototype> ChildPrototypes = new(); // 子関数プロトタイプ
            public readonly List<UpvalueDesc> Upvalues = new(); // この関数が捕捉する Upvalue チェーン（Upvalue[0..N]）
            public readonly List<string> UpvalueNames = new();  // この関数が捕捉する Upvalue の名前（Upvalue[0..N]）
            public readonly List<bool> UpvalueReadOnly = new(); // この関数が捕捉する Upvalue の読み取り専用フラグ（Upvalue[0..N]）
            public readonly List<LocalVar> Locals = new();  // この関数内のローカル変数（Local[0..N]）
            public readonly List<GlobalScope> GlobalScopes = new(); // この関数内の global スコープチェーン（GlobalScopes[0..N]）
            public readonly Stack<LoopContext> Loops = new();   // この関数内のループコンテキスト（BreakJumps のためにスタック管理）
            public readonly List<LabelInfo> Labels = new();     // 現在可視な ::label:: 一覧
            public readonly List<PendingGoto> PendingGotos = new(); // 未解決の前方 goto 一覧
            readonly Stack<int> _blockStack = new();
            int _nextBlockId = 1;

            public int CurrentBlockId => _blockStack.Peek();
            public int FreeReg;      // 次に使える一時レジスタ番号（常に >= Locals.Count）
            public int MaxStackSize; // この関数が必要とする最大レジスタ数

            public FuncContext(string sourceName, FuncContext? parent, LuaCompileOptions options, Dictionary<string, string> stringPool, bool isVararg, int lineDefined)
            {
                SourceName = sourceName;
                Parent = parent;
                _stringPool = stringPool;
                IsVararg = isVararg;
                LineDefined = lineDefined;
                CurrentLine = lineDefined;
                _blockStack.Push(0);

                var rootScope = new GlobalScope();
                if (parent is null)
                {
                    rootScope.AllowAllOverride = options.DefaultGlobalMode == LuaGlobalMode.AllowAll;
                    if (options.PredeclaredGlobals != null)
                    {
                        rootScope.DeclaredNames = new HashSet<string>(options.PredeclaredGlobals, StringComparer.Ordinal);
                    }
                }
                GlobalScopes.Add(rootScope);
            }

            public int Emit(Instruction instruction)
            {
                var pc = Code.Count;
                Code.Add(instruction);
                LineInfo.Add(CurrentLine);
                return pc;
            }

            public byte AllocTemp(int line, int column)
            {
                if (FreeReg >= MaxRegisters)
                {
                    throw new LuaCompileException("function or expression needs too many registers (250).", SourceName, line, column);
                }

                var reg = (byte)FreeReg++;
                TrackMaxStack();
                return reg;
            }

            public void TrackMaxStack()
            {
                if (FreeReg > MaxRegisters)
                {
                    throw new LuaCompileException("function or expression needs too many registers (250).", SourceName, 0, 0);
                }

                if (FreeReg > MaxStackSize)
                {
                    MaxStackSize = FreeReg;
                }
            }

            public byte DeclareLocal(string name, bool isReadOnly, int line, int column)
            {
                if (Locals.Count >= 200)
                {
                    throw new LuaCompileException($"too many local variables (limit is 200) in function at line {LineDefined}.", SourceName, line, column);
                }
                var reg = AllocTemp(line, column);
                Locals.Add(new LocalVar(name, reg, isReadOnly));
                return reg;
            }

            public void RegisterExistingLocal(string name, byte reg, bool isReadOnly)
            {
                Locals.Add(new LocalVar(name, reg, isReadOnly));
            }

            public void MarkLocalCaptured(int localIndex)
            {
                var v = Locals[localIndex];
                v.IsCaptured = true;
                Locals[localIndex] = v;
            }

            // ブロックスコープ脱出: 捕捉されていたローカルがあれば CloseUpvalues を 1 回だけ発行
            public void PopLocals(int savedCount, int savedFreeReg)
            {
                EmitCloseIfCaptured(savedCount);
                if (Locals.Count > savedCount)
                {
                    Locals.RemoveRange(savedCount, Locals.Count - savedCount);
                }

                FreeReg = savedFreeReg;
            }

            public int PushBlock()
            {
                var id = _nextBlockId++;
                _blockStack.Push(id);
                return id;
            }

            // ブロック脱出時: このブロック内のラベルを破棄し、未解決 goto を親ブロックへ昇格・既出ラベルへ解決する
            public void ExitBlock(int blockId, int savedLabelCount, int savedLocalCount)
            {
                _blockStack.Pop();
                var parentBlockId = _blockStack.Peek();

                if (Labels.Count > savedLabelCount)
                {
                    Labels.RemoveRange(savedLabelCount, Labels.Count - savedLabelCount);
                }

                for (var i = PendingGotos.Count - 1; i >= 0; i--)
                {
                    var g = PendingGotos[i];
                    if (g.BlockId != blockId) { continue; }

                    // このブロックで捕捉されていたローカルを跨いで脱出する場合は Close 記録を残す
                    for (var l = savedLocalCount; l < g.LocalCount && l < Locals.Count; l++)
                    {
                        if (Locals[l].IsCaptured)
                        {
                            g.NeedsClose = true;
                            if (Locals[l].Register < g.MinCapturedReg) { g.MinCapturedReg = Locals[l].Register; }
                        }
                    }

                    if (g.LocalCount > savedLocalCount)
                    {
                        g.LocalCount = savedLocalCount;
                    }
                    g.BlockId = parentBlockId;

                    // 親ブロックに既出の同名ラベルがあればここで後方ジャンプとして解決する
                    // （内側ブロック内に同名ラベルが無かったことが確定したため）
                    if (TryFindLabelInBlock(g.Name, parentBlockId, out var parentLabel))
                    {
                        for (var l = parentLabel.LocalCount; l < g.LocalCount && l < Locals.Count; l++)
                        {
                            if (Locals[l].IsCaptured)
                            {
                                g.NeedsClose = true;
                                if (Locals[l].Register < g.MinCapturedReg) { g.MinCapturedReg = Locals[l].Register; }
                            }
                        }

                        if (g.NeedsClose)
                        {
                            Code[g.CloseSlotPc] = Instruction.ABC(OpCode.CloseUpvalues, g.MinCapturedReg, 0, 0);
                        }

                        PatchJump(g.JumpPc, parentLabel.Pc, g.Node);
                        PendingGotos.RemoveAt(i);
                    }
                }
            }

            public bool TryFindLabelInBlock(string name, int blockId, out LabelInfo label)
            {
                for (var i = Labels.Count - 1; i >= 0; i--)
                {
                    if (Labels[i].BlockId == blockId && string.Equals(Labels[i].Name, name, StringComparison.Ordinal))
                    {
                        label = Labels[i];
                        return true;
                    }
                }
                label = default;
                return false;
            }

            public void EmitCloseIfCaptured(int fromLocalIndex)
            {
                var minReg = byte.MaxValue;
                var hasCaptured = false;
                for (var i = fromLocalIndex; i < Locals.Count; i++)
                {
                    if (Locals[i].IsCaptured)
                    {
                        hasCaptured = true;
                        if (Locals[i].Register < minReg) { minReg = Locals[i].Register; }
                    }
                }

                if (hasCaptured)
                {
                    Emit(Instruction.ABC(OpCode.CloseUpvalues, minReg, 0, 0));
                }
            }

            public void PushGlobalScope() => GlobalScopes.Add(new GlobalScope());
            public void PopGlobalScope() => GlobalScopes.RemoveAt(GlobalScopes.Count - 1);

            public void SetCurrentGlobalWildcard(bool allowAll)
                => GlobalScopes[^1].AllowAllOverride = allowAll;

            public void DeclareGlobalName(string name, bool isReadOnly = false)
            {
                var scope = GlobalScopes[GlobalScopes.Count - 1];
                scope.DeclaredNames ??= new HashSet<string>(StringComparer.Ordinal);
                scope.DeclaredNames.Add(name);
                if (isReadOnly)
                {
                    scope.ReadOnlyNames ??= new HashSet<string>(StringComparer.Ordinal);
                    scope.ReadOnlyNames.Add(name);
                }
                else
                {
                    scope.ReadOnlyNames?.Remove(name);
                }
            }

            // 内側ブロック → 外側ブロック → 親関数 へと遡って <const> グローバル指定を判定
            public bool IsGlobalReadOnly(string name)
            {
                for (var c = this; c != null; c = c.Parent)
                {
                    for (var i = c.GlobalScopes.Count - 1; i >= 0; i--)
                    {
                        var s = c.GlobalScopes[i];
                        if (s.DeclaredNames != null && s.DeclaredNames.Contains(name))
                        {
                            return s.ReadOnlyNames != null && s.ReadOnlyNames.Contains(name);
                        }
                    }
                }

                return false;
            }

            // 内側ブロック → 外側ブロック → 親関数 へと遡って global 許可を判定
            public bool IsGlobalAllowed(string name)
            {
                for (var c = this; c != null; c = c.Parent)
                {
                    for (var i = c.GlobalScopes.Count - 1; i >= 0; i--)
                    {
                        var s = c.GlobalScopes[i];
                        if (s.DeclaredNames != null && s.DeclaredNames.Contains(name))
                        {
                            return true;
                        }

                        if (s.AllowAllOverride.HasValue)
                        {
                            return s.AllowAllOverride.Value;
                        }
                    }
                }

                return true;
            }

            public bool TryResolveLocalIndex(string name, out int index)
            {
                for (var i = Locals.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(Locals[i].Name, name, StringComparison.Ordinal))
                    {
                        index = i;
                        return true;
                    }
                }

                index = -1;
                return false;
            }

            public bool TryResolveLocal(string name, out LocalVar local)
            {
                if (TryResolveLocalIndex(name, out var idx))
                {
                    local = Locals[idx];
                    return true;
                }

                local = default;
                return false;
            }

            public bool TryFindUpvalue(string name, out byte index, out bool isReadOnly)
            {
                for (var i = 0; i < UpvalueNames.Count; i++)
                {
                    if (string.Equals(UpvalueNames[i], name, StringComparison.Ordinal))
                    {
                        index = (byte)i;
                        isReadOnly = UpvalueReadOnly[i];
                        return true;
                    }
                }

                index = 0;
                isReadOnly = false;
                return false;
            }

            public byte AddUpvalue(string name, UpvalueDesc desc, bool isReadOnly)
            {
                if (Upvalues.Count >= byte.MaxValue)
                {
                    throw new LuaCompileException($"too many upvalues (limit is 255) in function at line {LineDefined}.", SourceName, LineDefined, 0);
                }

                var idx = (byte)Upvalues.Count;
                Upvalues.Add(desc);
                UpvalueNames.Add(name);
                UpvalueReadOnly.Add(isReadOnly);
                return idx;
            }

            const int MaxConstants = 0xFFFFFF; // 24-bit Ax 上限（16,777,215 定数）

            // 定数プールへ O(1) 重複排除で追加（Integer と Number・-0.0 と +0.0 を厳密区別）
            public int AddConstant(LuaValue value, int line, int column)
            {
                if (value.AsObject is string s)
                {
                    if (_stringPool.TryGetValue(s, out var shared))
                    {
                        value = new LuaValue(shared);
                    }
                    else
                    {
                        _stringPool[s] = s;
                    }
                }

                var key = new ConstantKey(value);
                if (_constantIndexMap.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                if (Constants.Count >= MaxConstants)
                {
                    throw new LuaCompileException("Function exceeds maximum constant pool size (16777215).", SourceName, line, column);
                }

                var index = Constants.Count;
                Constants.Add(value);
                _constantIndexMap[key] = index;
                return index;
            }

            // 定数番号 <= 65535 は LoadConstant 1 命令、超過時は LoadConstantExtra + ExtraArg 2 命令を発行
            public void EmitLoadConstant(byte reg, int constIdx)
            {
                if (constIdx <= ushort.MaxValue)
                {
                    Emit(Instruction.AD(OpCode.LoadConstant, reg, (ushort)constIdx));
                }
                else
                {
                    Emit(Instruction.AD(OpCode.LoadConstantExtra, reg, 0));
                    Emit(Instruction.CreateAx(OpCode.ExtraArg, constIdx));
                }
            }

            // SetList バッチ番号 < 255 は 1 命令、>= 255 は C=255 + ExtraArg 2 命令を発行
            public void EmitSetList(byte tableReg, byte count, int batchIndex)
            {
                if (batchIndex < byte.MaxValue)
                {
                    Emit(Instruction.ABC(OpCode.SetList, tableReg, count, (byte)batchIndex));
                }
                else
                {
                    Emit(Instruction.ABC(OpCode.SetList, tableReg, count, byte.MaxValue));
                    Emit(Instruction.CreateAx(OpCode.ExtraArg, batchIndex));
                }
            }

            public LoopContext PushLoop()
            {
                var loop = new LoopContext(Locals.Count);
                Loops.Push(loop);
                return loop;
            }

            public void PopLoopAndPatchBreaks(LoopContext loop, int exitPc, AstNode node)
            {
                Loops.Pop();
                for (var i = 0; i < loop.BreakJumps.Count; i++)
                {
                    PatchJump(loop.BreakJumps[i], exitPc, node);
                }
            }

            // 仮オフセット 0 で吐いたジャンプ命令を確定飛び先 targetPc へ書き戻す（PC+1 基準）
            public void PatchJump(int jumpPc, int targetPc, AstNode node)
            {
                var original = Code[jumpPc];
                var offset = targetPc - (jumpPc + 1);
                var sOffset = CheckedShortOffset(offset, node);
                Code[jumpPc] = Instruction.SignedAD(original.Op, (byte)original.A, sOffset);
            }

            public short CheckedShortOffset(int offset, AstNode node)
            {
                if (offset < short.MinValue || offset > short.MaxValue)
                {
                    throw Error($"control structure too long (jump offset {offset} exceeds 16-bit signed range).", node);
                }

                return (short)offset;
            }

            public LuaCompileException Error(string message, AstNode node)
                => new(message, SourceName, node.Line, node.Column);
        }
    }
}
