# Novilune 仕様書（Specification）

**Novilune**（ノヴィルン / 「新月」）は、Unity 6〜7・Godot (.NET)・標準 .NET 環境で動作する **Pure C#・Zero-Allocation・AOT (IL2CPP) 完全対応の Lua 5.5 コンパイラ＆レジスタベース VM** です。

`MoonNobels` の第 1 スクリプトランタイム基盤として設計しつつ、単独でも汎用 Lua 5.5 組み込みスクリプトエンジンとして成立するクリーンなモジュール構成を採用します。

---

## ターゲット・基本方針

| 項目 | 方針 |
| :--- | :--- |
| **主要ターゲット** | Unity 6 (Mono / IL2CPP) 〜 Unity 7 (CoreCLR)、および .NET 系エンジン（Godot .NET 等） |
| **対象言語仕様** | **Lua 5.3 完全互換ベース ＋ Lua 5.4 / 5.5 厳選機能採用**（Lua 5.3.4 公式コアテスト 20 スイート通過・xUnit 全 141 件通過済み） |
| **コア TFM** | `.NET Standard 2.1` / `C# 9.0`（外部ネイティブ依存ゼロ、リフレクションゼロ、AOT / IL2CPP 完全対応） |
| **メモリ設計** | 厳密 16 バイト値型 `LuaValue`・固定レジスタウィンドウ・`Span<T>` パース・PEP-383 UTF-8 文字列基盤による実行時 Zero-Allocation 志向 |
| **セキュリティ** | 独自ポータブルチャンク（`.nlc`）＋256 要素 OpCode シャッフル＋選択的標準ライブラリ＋命令数バジェット（`InstructionBudget`）＋メモリ爆弾防御（`MaxStringBytes` / `MaxTableEntries`）＋構文／メタ連鎖深度上限 |
| **ライセンス** | 未定（外部 GPL 系依存ゼロの完全自作 Pure C# 実装として、将来の商用ライセンス／デュアルライセンス等に柔軟に対応可能） |

---

## ドキュメント一覧

- **[complete/README.md](./complete/README.md)** — **実装・検証済みの仕様一覧（v0.1 到達点）**
- **[todo/README.md](./todo/README.md)** — **未実装の言語仕様・設計課題・今後の考慮事項**

### 初期設計ドキュメント

1. **[01_architecture_and_data_model.md](./01_architecture_and_data_model.md)**
   - ソリューション構成、Unity 6 (C# 9) vs Unity 7 (C# 14) のビルド戦略（ソース配布 vs DLL 事前ビルド）
   - 文字列エンコーディング設計（UTF-8 ベース採用の理由と C# 境界 Zero-Allocation 戦略）
   - `LuaValue` / `LuaString` / `LuaTable` / `LuaClosure` / `LuaThread` のメモリレイアウト
2. **[02_isa_and_bytecode.md](./02_isa_and_bytecode.md)**
   - 独自 32bit レジスタベース ISA の採用理由（PUC-Lua `luac` 非互換とするセキュリティ・保守上の根拠）
   - 命令エンコーディング（`iABC` / `iABx` / `iAsBx` / `isJ`）と v0.1 全オペコード仕様
   - ポータブルバイナリチャンク（`.nlc`）フォーマット、ロード時 Bytecode Verifier、将来の難読化・暗号化フック境界
3. **[03_vm_runtime_and_interop.md](./03_vm_runtime_and_interop.md)**
   - レジスタスタックと `CallFrame` 管理、ディスパッチループ設計
   - コルーチン `Resume` / `Yield`（C# ホスト関数からの Yield 含む）とエラー処理・デバッグ行番号復元
   - Lua 5.5 `global` 厳格モード、サンドボックス、`InstructionBudget`
   - C# ホストバインディング API および `MoonNobels.Core` (`IScriptRuntime` / `IScriptHostBridge`) との Zero-Allocation 接続
4. **[04_v01_scope_and_test_plan.md](./04_v01_scope_and_test_plan.md)**
   - v0.1（MoonNobels Profile）の対応文法・除外機能・マイルストーン完了条件（DoD）
   - テストピラミッド・基準シナリオ（`ch01_morning.lua`）・GC アロケーションベンチマーク基準
5. **[05_implementation_guide.md](./05_implementation_guide.md)**
   - 自作実装に向けた設計方針（AST 2 パス方式・Pull 型 Lexer・再帰下降＋Pratt Parser・単純スタック型レジスタ割当）
   - Lua 5.5 / C# 実装時の落とし穴集（`-2^2` 優先順位、括弧 `(f())` の多値切り詰め、Upvalue Close、`ref CallFrame`、フロア除算/剰余など）
