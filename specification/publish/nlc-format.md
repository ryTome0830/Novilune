# Novilune Compiled Bytecode Format Specification (`.nlc` v1)

**Format Version**: `1` (`v1.0.0-alpha` 確定仕様)  
**Byte Order**: Little-Endian 固定（x64 / ARM64 / WebGL 共通）  
**String Encoding**: 長さ前置 `int32` バイト長 + PEP-383 互換生バイト列（`LuaUtf8Bytes` による無損失表現）

---

## 1. 全体構造

```text
+--------------------------------------------------+
| File Header (6 bytes + optional 4 or 8 bytes)    |
+--------------------------------------------------+
| Root Prototype (recursive tree)                  |
+--------------------------------------------------+
```

デシリアライズ完了後、`reader.Remaining != 0`（末尾余剰バイトあり）は不正バイナリとして拒否されます。

---

## 2. ファイルヘッダ

| Offset | Size | Type | Name | Description |
| ---: | ---: | :--- | :--- | :--- |
| `0x00` | 4 | `byte[4]` | `Magic` | `0x1B 0x4E 0x4C 0x43` (`\x1BNLC`) |
| `0x04` | 1 | `uint8` | `FormatVersion` | `1` 固定（不一致はエラー） |
| `0x05` | 1 | `uint8` | `Flags` | ビットフラグ（下表参照） |
| `0x06` | 0 / 4 / 8 | — | `ScramblePayload` | `Flags` に応じた可変フィールド |

### `Flags` ビット定義

| Bit | Mask | Name | 意味 |
| ---: | :--- | :--- | :--- |
| 0 | `0x01` | `FlagEmbeddedSeed` | 直後に `uint64 Seed`（8 bytes）を格納。単体でデコード可能。 |
| 1 | `0x02` | `FlagExternalKey` | 直後に `uint32 Fingerprint`（4 bytes）を格納。ロード時に外部 `OpCodeScrambler` が必須。 |
| 2 | `0x04` | `FlagStripped` | デバッグ情報（`SourceName`, `LineDefined`, `LineInfo`, `UpvalueNames`）が省略されている。 |
| 3..7 | `0xF8` | Reserved | 常に `0`。 |

- `FlagEmbeddedSeed` と `FlagExternalKey` がどちらも `0` の場合、プレーン（`OpCodeScrambler.Identity`）として読み込まれます。

---

## 3. OpCode スクランブル仕様（`OpCodeScrambler`）

1. 初期状態 `state = seed ^ 0x9E3779B97F4A7C15` に対し、SplitMix64 を用いて `encodeMap[0..255]` を Fisher-Yates シャッフル（`i = 255` から `1` へ降順）。
2. 逆写像 `decodeMap[encodeMap[i]] = i` を構築。
3. 32-bit 命令の **下位 8-bit（OpCode フィールド）のみ** を置換し、上位 24-bit（オペランド `A/B/C/D/Ax`）は変更しない。
4. `Fingerprint` は `encodeMap[0..255]` に対する 32-bit FNV-1a ハッシュ（初期値 `2166136261`, 乗数 `16777619`）。外部鍵モードでは不一致時に即座にロードを拒否する。

---

## 4. 32-bit 固定長命令フォーマット（`Instruction`）

ビット番号 `0` を最下位（LSB）、`31` を最上位（MSB）とする `uint32`：

```text
31       24 23       16 15        8 7         0
+----------+-----------+-----------+-----------+
|  B (8)   |   C (8)   |   A (8)   |  Op (8)   |  ABC 形式
+----------+-----------+-----------+-----------+
|        D (16)        |   A (8)   |  Op (8)   |  AD / SignedAD 形式
+----------------------+-----------+-----------+
|              Ax (24)             |  Op (8)   |  Ax 形式 (ExtraArg)
+----------------------------------+-----------+
```

---

## 5. プロトタイプ構造（`Prototype`・最大ネスト深度 `128`）

| Order | Type | Name | Description |
| ---: | :--- | :--- | :--- |
| 1 | `String` | `SourceName` | ソース名（`FlagStripped` 時は空文字 `""`、ロード時に `"<binary>"` 補完） |
| 2 | `uint8` | `NumParams` | 固定引数個数 |
| 3 | `uint8` | `MaxStackSize` | 最大レジスタ数（`>= NumParams`） |
| 4 | `uint8` | `IsVararg` | `0 = false`, 非 `0 = true` |
| 5 | `int32` + `uint32[N]` | `Code` | 命令数 + スクランブル済み 32-bit 命令列 |
| 6 | `int32` + `Constant[N]` | `Constants` | 定数数 + タグ付き定数エントリ列（下表） |
| 7 | `int32` + `UpvalueDesc[N]` | `Upvalues` | Upvalue 数 + `(uint8 InStack, uint8 Index)` ペア列 |
| 8 | `int32` + `Prototype[N]` | `ChildPrototypes` | 子プロトタイプ数 + 再帰的に直列化された子プロトタイプ列 |
| 9 | *Optional* (`!FlagStripped`) | `DebugInfo` | `int32 LineDefined` → `int32 + int32[N] LineInfo` → `int32 + String[N] UpvalueNames` |

### `String` エンコーディング
- `int32 ByteLength`（`< 0` または残バイト超過はエラー）
- `byte[ByteLength]`（UTF-8 / 任意バイナリ生バイト列）
- ロード時はチャンク単位で文字列参照を重複排除する（グローバルインターンプールは使用しない）。

### `Constant` タグ定義

| Tag | Type | Payload |
| ---: | :--- | :--- |
| `0` | `Nil` | なし（0 bytes） |
| `1` | `Boolean` | `uint8`（`0 = false`, 非 `0 = true`） |
| `2` | `Integer` | `int64`（8 bytes, Little-Endian） |
| `3` | `Number` | `int64`（IEEE 754 `double` のビット表現, 8 bytes, Little-Endian） |
| `4` | `String` | `String`（`int32` 長さ + 生バイト列） |

---

## 6. ロード時静的検証（`BytecodeVerifier`）

`NoviluneBinary.Load` はデシリアライズ直後に全プロトタイプを再帰検証し、以下を破るバイナリを `InvalidDataException` で拒否します（IL2CPP 配列外アクセス防御）：

1. 命令列が空でないこと、および末尾が終端命令（`Return` / `TailCall` / `Jump`）であること
2. 全命令の `OpCode` が定義済み有効命令であること
3. 全レジスタオペランド（`A`, `B`, `C`, ループ用 4 スロット等）が `MaxStackSize` 未満であること
4. 全定数番号・Upvalue 番号・子プロトタイプ番号が各配列長未満であること
5. 全 PC 相対ジャンプ先（`Jump`, `JumpIfFalse`, `JumpIfTrue`, `NumericForPrepare`, `NumericForLoop`, `GenericForLoop`）が `[0 .. Code.Length - 1]` 範囲内かつ `ExtraArg` の途中へ飛ばないこと
6. `LoadConstantExtra` および `SetList (C == 0)` の直後に有効な `ExtraArg` が存在すること

---

## 7. v1.0.0-alpha 確定 OpCode 一覧（全 62 命令・連続値 `0..61`）

| Value | Name | Format | Semantics |
| ---: | :--- | :--- | :--- |
| 0 | `NoOperation` | ABC | 何もしない |
| 1 | `Move` | ABC | `R[A] = R[B]` |
| 2 | `LoadNil` | ABC | `R[A..A+B] = nil` |
| 3 | `LoadBoolean` | ABC | `R[A] = (B != 0)` |
| 4 | `LoadInteger` | SignedAD | `R[A] = SignedD` |
| 5 | `LoadConstant` | AD | `R[A] = K[D]` |
| 6 | `LoadVariableArguments` | ABC | 可変長引数 `...` 展開 |
| 7 | `LoadVarargTable` | ABC | 名前付き可変長引数テーブル `...args` 生成 |
| 8 | `ExtraArg` | Ax | 直前命令の 24-bit 拡張オペランド |
| 9 | `LoadConstantExtra` | A + ExtraArg | `R[A] = K[Ax]` |
| 10 | `GetUpvalue` | ABC | `R[A] = U[B]` |
| 11 | `SetUpvalue` | ABC | `U[B] = R[A]` |
| 12 | `GetTableUpvalue` | ABC | `R[A] = U[B][K[C]]` |
| 13 | `SetTableUpvalue` | ABC | `U[A][K[B]] = R[C]` |
| 14 | `NewTable` | ABC | `R[A] = new LuaTable(B, C)` |
| 15 | `GetTable` | ABC | `R[A] = R[B][R[C]]` |
| 16 | `SetTable` | ABC | `R[A][R[B]] = R[C]` |
| 17 | `GetSelf` | ABC | `R[A+1] = R[B]; R[A] = R[B][K[C]]` |
| 18 | `SetList` | ABC (+ExtraArg) | `R[A][batch*50 + i] = R[A+i]` |
| 19..25 | `Add`, `Subtract`, `Multiply`, `Divide`, `FloorDivide`, `Modulo`, `Power` | ABC | 二項算術演算 |
| 26..29 | `Negate`, `Not`, `Length`, `Concatenate` | ABC | 単項演算・連結 |
| 30..33 | `Equal`, `NotEqual`, `LessThan`, `LessThanOrEqual` | ABC | 比較演算 |
| 34..36 | `Jump`, `JumpIfFalse`, `JumpIfTrue` | SignedAD | 無条件・条件分岐 |
| 37..41 | `Call`, `TailCall`, `Return`, `Closure`, `CloseUpvalues` | ABC / AD | 関数呼出・クロージャ |
| 42..45 | `NumericForPrepare`, `NumericForLoop`, `GenericForCall`, `GenericForLoop` | SignedAD / ABC | 数値／汎用 `for` ループ |
| 46..51 | `BitwiseAnd`, `BitwiseOr`, `BitwiseXor`, `BitwiseNot`, `ShiftLeft`, `ShiftRight` | ABC | 64-bit ビット演算 |
| 52..53 | `GetField`, `SetField` | ABC | 文字列定数フィールド取得・設定 |
| 54..60 | `AddImmediateInt`, `AddImmediateNumber`, `SubtractImmediateInt`, `MultiplyImmediateInt`, `LessThanImmediateInt`, `LessThanOrEqualImmediateInt`, `EqualImmediateInt` | ABC | 即値演算・比較（`-O1`+） |
| 61 | `SystemCall` | ABC | `ISyscallHandler` 経由のエンジン境界呼出 |
