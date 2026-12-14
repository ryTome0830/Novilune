# Changelog

All notable changes to **Novilune** are documented in this file.  
Versioning follows `vX.Y.Z-<alpha|rc|r>` (`X`: new features, `Y`: performance/refactoring, `Z`: bug fixes; SemVer `X.Y.Z-alpha` / `X.Y.Z-rc` / `X.Y.Z` for NuGet/UPM metadata).

## [v1.0.0-alpha] - 2026-12-15

### Added
- **Core VM (`Novilune`, `netstandard2.1` / `C# 9.0`)**:
  - 16-byte unboxed `LuaValue`, 32-bit fixed-width ISA (62 contiguous opcodes `0..61` for single O(1) jump table dispatch).
  - Hybrid `LuaTable` with flat open-addressing hash, pre-computed `LuaPrototype.ConstantHashes`, per-chunk string deduplication, single-probe `SetField`, up to 16-hop inline OOP `__index` chain resolution, weak tables (`__mode = "k"/"v"/"kv"`), and zero-allocation `next`/`pairs`.
  - Full metatables, closures & upvalues, tail calls, zero-recursion `Yield`/`Resume` continuations across `pcall`/`xpcall`/metamethods/iterators, and `NoviluneVM.Reset(clearGlobals)` for clean domain reload.
  - Sandbox & hardening: `InstructionBudget`, `MaxStringBytes`, `MaxTableEntries`, and automatic load-time `BytecodeVerifier`.
  - Safe standard library (`Base`, `Table`, `String` including `pack`/`unpack`/`dump`, `UTF-8`, `Math` xoshiro256\*\*, `Coroutine`, `Package`).
  - `.nlc` v1 binary format ([specification/publish/nlc-format.md](specification/publish/nlc-format.md)) with SplitMix64 Fisher-Yates `OpCodeScrambler` and debug stripping.
  - Zero-dependency internal `[Il2CppSetOption]` and `[AggressiveInlining]` on hot paths verified on Unity 6.3 IL2CPP.
- **Compiler & Optimizer (`Novilune.Compiler`, `netstandard2.1`)**:
  - Lua 5.3 core grammar + Lua 5.4/5.5 `<const>`, `global` declarations (`Strict` mode), and named vararg tables (`...args`).
  - Optimization levels `-O0`..`-O3` (default `-O3`): constant folding, `<const>` & non-mutated local tracing, 7 immediate opcodes, DCE, direct `return`/assign codegen, `not`-branch inversion, CFG peephole optimizer, hygienic small-function inlining, and tail-self-recursion loopification.
- **Unity Host Boundary (`Novilune.Unity`, UPM `1.0.0-alpha`)**:
  - `NoviluneUnityHost` (with `Reset` domain reload), `UnitySyscallHandler`, `UnityModuleLoader`, `NoviluneRunner`, and `.lua`/`.nlc` `NoviluneScriptImporter` (`TextAsset`).
- **CLI (`Novilune.Cli` / `nlc`)**:
  - `run`, `compile`, `disasm` commands with `-O0`..`-O3`, scramble seed/key, and `.NET NativeAOT` support (`-p:AotCli=true`, ~2.2 MB single native binary).

### Verified
- 174 / 174 xUnit tests passing (including all 20 official Lua 5.3.4 core test suites).
- Unity 6.3 (`6000.3.30f1`) Linux x64 IL2CPP Release build verified: 0 bytes hot-loop GC allocation, ~4,446 host calls/ms, OOP 3.3x speedup.
