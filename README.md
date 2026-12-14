# Novilune (`v1.0.0-alpha`)

**Novilune** is a **Pure C# (`.NET Standard 2.1` / `C# 9.0`), Zero-Allocation, AOT (Unity IL2CPP / NativeAOT)-ready** register-based Lua 5.3/5.4/5.5 virtual machine and compiler designed for Unity 6/7 games and coding games.

---

## Highlights

- **Zero External Dependencies & Zero Reflection**: `Novilune.dll` (~175 KB) and `Novilune.Compiler.dll` (~85 KB) target `netstandard2.1` and build cleanly under Unity 6 IL2CPP and .NET NativeAOT with **0 AOT/trimming warnings**.
- **Strict 16-Byte `LuaValue` & Zero-Allocation Hot Paths**: Unboxed `nil` / `boolean` / `int64` / `double` values via sentinel tags (`0 bytes` GC allocation / `0` Gen0 GC verified on Unity 6.3 IL2CPP).
- **Lua 5.3 Core + 5.4/5.5 Features**:
  - Passes all **20 pure-Lua official Lua 5.3.4 core test suites** (`utf8`, `tpack`, `pm`, `strings`, `bitwise`, `vararg`, `goto`, `coroutine`, `math`, `sort`, `closure`, `nextvar`, `events`, `literals`, `constructs`, `locals`, `calls`, `attrib`, `big`, `verybig`).
  - Selected Lua 5.4/5.5 features: `<const>` attributes (including leading batch `local <const> a, b`), Lua 5.5 `global` declarations (`global *`, `global none`, `Strict` mode), named vararg tables (`function f(a, ...args)`), `table.create`, xoshiro256\*\* `math.random`, and string arithmetic metamethods.
- **Multi-Level Compiler Optimizer (`-O0` .. `-O3`, default `-O3`)**:
  - `-O1`: Constant folding, `<const>` & non-mutated local tracing, 7 immediate opcodes, dead code elimination (DCE).
  - `-O2`: Zero-new-opcode direct `return` / table assignment, `not`-condition branch inversion, CFG peephole optimization.
  - `-O3`: Hygienic small local function inlining & tail-self-recursion loopification.
- **Flat Open-Addressing `LuaTable`**: Pre-computed constant hashes, per-chunk string deduplication, single-probe `SetField`, and up to 16-hop inline OOP `__index` inheritance resolution.
- **Sandbox & Security First**:
  - Physically excludes `io` / `os` / `debug` from core `Novilune.dll`.
  - Compile-time global access restrictions (`LuaCompileOptions`), `InstructionBudget` (cannot be caught by `pcall`), `MaxStringBytes` (16 MB default), `MaxTableEntries` (1M default), and load-time static `BytecodeVerifier`.
  - `.nlc` binary format ([specification/publish/nlc-format.md](specification/publish/nlc-format.md)) with deterministic 256-entry Fisher-Yates `OpCodeScrambler` and debug stripping.
- **Cooperative Frame Suspension & Domain Reload**: Zero-recursion `Yield` / `Resume` across host calls, `pcall`, metamethods, and iterators, plus `NoviluneVM.Reset(clearGlobals)` for clean domain reloads.

---

## Performance Benchmarks

Measured on **12th Gen Intel Core i7-1260P (Linux x64)** with default `-O3`:

| Workload | Unity 6.3 IL2CPP `-O3` | .NET NativeAOT `-O3` | `lua5.3` | `lua5.4` |
| :--- | ---: | ---: | ---: | ---: |
| `numeric_loop_2M` (`i * 3 - 1`) | 224.37 ms | 104.09 ms | 40.43 ms | 23.17 ms |
| `inline_helper_2M` (2M helper calls) | 216.08 ms | 97.10 ms | 81.78 ms | 70.34 ms |
| `tailrec_sum_2M` (2M tail recursion) | 178.33 ms | 104.89 ms | 68.25 ms | 46.64 ms |
| `table_arr_hash` (200k arr + 50k hash) | 105.16 ms | 73.20 ms | 47.85 ms | 50.28 ms |
| `oop_method_500k` (500k OOP calls) | 163.26 ms | 133.12 ms | 43.85 ms | 37.23 ms |
| `oop_nested_500k` (3-level OOP + nested) | 181.79 ms | 137.93 ms | 57.26 ms | 50.56 ms |
| `host_call_500k` (Lua → C# 500k calls) | **112.45 ms** (~4,446/ms) | — | — | — |
| Hot Loop GC Allocation | **0 bytes / Gen0 GC: 0** | **0 bytes** | — | — |

---

## Project Structure

| Path | Target | Role |
| :--- | :--- | :--- |
| `src/Novilune` | `netstandard2.1` | Core VM, `LuaValue`, `LuaTable`, StdLib, `.nlc` loader & `BytecodeVerifier` |
| `src/Novilune.Compiler` | `netstandard2.1` | Lexer, Parser, AST, `-O1..O3` Optimizer, Compiler, Disassembler |
| `src/Novilune.Cli` (`nlc`) | `net10.0` (NativeAOT-ready) | CLI runner / compiler / disassembler |
| `src/Novilune.Unity` | Unity 6.x UPM | Unity host boundary (`NoviluneUnityHost`, `NoviluneRunner`, `.lua`/`.nlc` `ScriptedImporter`) |
| `tests/Novilune.Tests` | `net10.0` | xUnit regression & Lua 5.3.4 official suite tests (174 tests) |

---

## Quick Start

### 1. C# Host
```csharp
using Novilune;
using Novilune.Compiler;

var proto = LuaCompiler.Compile(@"
    local function damage(base, mult) return base * mult end
    return damage(12, 3)
");

var vm = new NoviluneVM(instructionBudget: 1_000_000);
NoviluneStdLib.Register(vm);
var result = vm.Execute(proto);
if (result.IsSuccess)
{
    Console.WriteLine(vm.GetResult(0).AsInteger); // 36
}
```

### 2. Unity 6 (UPM Local Package)
Add to `Packages/manifest.json`:
```json
{
  "dependencies": {
    "com.novilune.unity": "file:/path/to/Novilune/src/Novilune.Unity"
  }
}
```
- `.lua` and `.nlc` files are imported directly as `TextAsset` via `NoviluneScriptImporter`.
- Use `NoviluneUnityHost` (function-call boundary, `RegisterFunction`, `Reset`) or attach `NoviluneRunner` (`wait(seconds)` / `wait_frame()`).

### 3. CLI (`nlc`)
```bash
dotnet run --project src/Novilune.Cli -- run script.lua
dotnet run --project src/Novilune.Cli -- compile script.lua -O3 --seed 0x12345678 --strip
dotnet run --project src/Novilune.Cli -- disasm script.lua -O3
```

---

## Build & Test
```bash
dotnet build Novilune.sln
dotnet test Novilune.sln
./scripts/package_release.sh
```
