using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Unity.IL2CPP.CompilerServices;

namespace Novilune
{
    /// <summary>
    /// Lua 5.5向けバイトコードを実行するレジスタ型VM.
    /// 値はレジスタ配列に、関数呼び出しの状態はフレーム配列に保持する.
    /// </summary>
    public sealed partial class NoviluneVM
    {
        public const int FieldsPerFlush = 50;

        const int DefaultRegisterCapacity = 256;
        const int DefaultFrameCapacity = 64;
        const int DefaultInstructionBudget = 1_000_000;
        const int DefaultMaxCallDepth = 1024;
        const int DefaultMaxRegisterCount = 65536;
        const int DefaultMaxStringBytes = 16 * 1024 * 1024; // 16 MB（文字列メモリ爆弾防御）
        const int DefaultMaxTableEntries = 1_048_576;       // 1M 要素（table.create / table.sort 巨大確保防御）

        internal sealed class VmSharedContext
        {
            public LuaTable Globals;
            public LuaUpvalue EnvUpvalue;
            public LuaTable? StringMetatable;
            public LuaTable? NumberMetatable;
            public LuaTable? BooleanMetatable;
            public LuaTable? NilMetatable;
            public LuaTable? FunctionMetatable;
            public LuaTable? ThreadMetatable;
            public ISyscallHandler? SyscallHandler;
            public Action<string>? OutputHandler;
            public ILuaModuleLoader? ModuleLoader;
            public ILuaTextCompiler? TextCompiler;
            public OpCodeScrambler? BinaryLoadScrambler;
            public int RemainingBudget;
            public int ResumeDepth;

            public VmSharedContext(
                LuaTable globals,
                ISyscallHandler? syscallHandler,
                Action<string>? outputHandler,
                ILuaModuleLoader? moduleLoader)
            {
                Globals = globals;
                EnvUpvalue = new LuaUpvalue(new LuaValue(globals));
                SyscallHandler = syscallHandler;
                OutputHandler = outputHandler;
                ModuleLoader = moduleLoader;
            }
        }

        readonly VmSharedContext _shared;
        LuaValue[] _registers;  // 各関数の値を格納するレジスタ領域（フレームの基点から参照）
        CallFrame[] _frames;    // 呼び出しごとのプロトタイプや命令位置を管理するフレーム配列
        readonly List<LuaUpvalue> _openUpvalues = new(); // 現在スタック上を参照中の Open Upvalue
        LuaValue[] _nativeResults = new LuaValue[16]; // C# ホスト関数戻り値・Yield ペイロード用バッファ
        int _frameCount;
        int _top;
        int _resultCount;
        int _yieldCount;
        int _pendingResumeBase;
        int _pendingResumeExpected;
        bool _pendingResumeCompletesRoot;
        int _nonYieldableDepth;
        bool _gcRequested;
        bool _sliceExpired;
        LuaValue _lastErrorObject;

        internal LuaValue[] Registers => _registers;
        internal LuaThread Thread { get; }
        internal bool IsYieldable => !Thread.IsMain && _nonYieldableDepth == 0;
        internal int RemainingBudget => _shared.RemainingBudget;
        internal LuaValue LastErrorObject => _lastErrorObject;
        internal int SharedResumeDepth
        {
            get => _shared.ResumeDepth;
            set => _shared.ResumeDepth = value;
        }

        public LuaTable Globals => _shared.Globals; // グローバル環境テーブル (_ENV)
        public LuaTable? StringMetatable
        {
            get => _shared.StringMetatable;
            set => _shared.StringMetatable = value;
        }
        public ISyscallHandler? SyscallHandler
        {
            get => _shared.SyscallHandler;
            set => _shared.SyscallHandler = value;
        }
        public Action<string>? OutputHandler
        {
            get => _shared.OutputHandler;
            set => _shared.OutputHandler = value;
        }
        public ILuaModuleLoader? ModuleLoader
        {
            get => _shared.ModuleLoader;
            set => _shared.ModuleLoader = value;
        }
        public ILuaTextCompiler? TextCompiler
        {
            get => _shared.TextCompiler;
            set => _shared.TextCompiler = value;
        }
        public OpCodeScrambler? BinaryLoadScrambler
        {
            get => _shared.BinaryLoadScrambler;
            set => _shared.BinaryLoadScrambler = value;
        }
        public VmStatus Status { get; private set; }    // VMの現在の状態
        public int InstructionBudget { get; }   // 命令の実行回数の上限
        public int MaxCallDepth { get; }    // 関数呼び出しの最大深さ
        public int MaxRegisterCount { get; }    // レジスタ配列の最大容量
        public int MaxStringBytes { get; }      // 1 文字列あたりの最大バイト数（メモリ爆弾防御）
        public int MaxTableEntries { get; }     // table.create / table.sort 等の最大要素数上限

        public NoviluneVM(
            int initialRegisterCapacity = DefaultRegisterCapacity,
            int initialFrameCapacity = DefaultFrameCapacity,
            int instructionBudget = DefaultInstructionBudget,
            int maxCallDepth = DefaultMaxCallDepth,
            int maxRegisterCount = DefaultMaxRegisterCount,
            LuaTable? globals = null,
            ISyscallHandler? syscallHandler = null,
            Action<string>? outputHandler = null,
            ILuaModuleLoader? moduleLoader = null,
            int maxStringBytes = DefaultMaxStringBytes,
            int maxTableEntries = DefaultMaxTableEntries)
        {
            // 初回実行フレームでの .cctor スパイクを防ぐため構築時に LuaValue の静的タグをウォームアップ
            _ = LuaValue.True;

            InstructionBudget = instructionBudget;
            MaxCallDepth = maxCallDepth;
            MaxRegisterCount = maxRegisterCount;
            MaxStringBytes = Math.Max(maxStringBytes, 256);
            MaxTableEntries = Math.Max(maxTableEntries, 64);

            _shared = new VmSharedContext(globals ?? new LuaTable(), syscallHandler, outputHandler, moduleLoader);
            Thread = new LuaThread(this);
            _registers = new LuaValue[Math.Max(initialRegisterCapacity, 16)];
            _frames = new CallFrame[Math.Max(initialFrameCapacity, 8)];
            Status = VmStatus.Ready;
        }

        // コルーチン（LuaThread）用の軽量子 VM コンストラクタ
        NoviluneVM(
            VmSharedContext shared,
            int instructionBudget,
            int maxCallDepth,
            int maxRegisterCount,
            int maxStringBytes,
            int maxTableEntries,
            LuaValue entryFunction)
        {
            _shared = shared;
            InstructionBudget = instructionBudget;
            MaxCallDepth = maxCallDepth;
            MaxRegisterCount = maxRegisterCount;
            MaxStringBytes = maxStringBytes;
            MaxTableEntries = maxTableEntries;
            Thread = new LuaThread(this, entryFunction);
            _registers = new LuaValue[32];
            _frames = new CallFrame[8];
            Status = VmStatus.Ready;
        }

        /// <summary>
        /// C# ホスト関数をグローバル環境 (_ENV) へ登録するヘルパ。
        /// </summary>
        public void RegisterFunction(string name, LuaNativeFunction function)
        {
            if (name is null) { throw new ArgumentNullException(nameof(name)); }
            if (function is null) { throw new ArgumentNullException(nameof(function)); }
            Globals.TryRawSet(new LuaValue(name), new LuaValue(function));
        }


        /// <summary>
        /// VM の実行状態（スタック・フレーム・Open Upvalue・中断状態・エラー・命令バジェット）を完全に初期化する。
        /// <paramref name="clearGlobals"/> に <c>true</c> を指定すると、グローバル環境（_ENV）と基本型メタテーブルも
        /// 新規インスタンスへ差し替えるドメインリロード相当の完全クリーンを行う（直後に標準ライブラリやホスト関数を再登録すること）。
        /// </summary>
        public void Reset(bool clearGlobals = false)
        {
            if (_openUpvalues.Count > 0)
            {
                CloseUpvaluesFrom(0, _registers);
            }

            if (_top > 0)
            {
                Array.Clear(_registers, 0, Math.Min(_top, _registers.Length));
            }
            if (_frameCount > 0)
            {
                Array.Clear(_frames, 0, Math.Min(_frameCount, _frames.Length));
            }
            Array.Clear(_nativeResults, 0, _nativeResults.Length);

            _frameCount = 0;
            _top = 0;
            _resultCount = 0;
            _yieldCount = 0;
            _pendingResumeBase = 0;
            _pendingResumeExpected = 0;
            _pendingResumeCompletesRoot = false;
            _nonYieldableDepth = 0;
            _gcRequested = false;
            _sliceExpired = false;
            _lastErrorObject = LuaValue.Nil;
            _shared.RemainingBudget = InstructionBudget;
            _shared.ResumeDepth = 0;
            Status = VmStatus.Ready;

            if (clearGlobals)
            {
                _shared.Globals = new LuaTable();
                _shared.EnvUpvalue = new LuaUpvalue(new LuaValue(_shared.Globals));
                _shared.StringMetatable = null;
                _shared.NumberMetatable = null;
                _shared.BooleanMetatable = null;
                _shared.NilMetatable = null;
                _shared.FunctionMetatable = null;
                _shared.ThreadMetatable = null;
            }
        }

        /// <summary>
        /// プロトタイプと引数を読み込み、実行開始時のレジスタ領域と呼び出しフレームを初期化する。
        /// </summary>
        public void Load(LuaPrototype prototype, ReadOnlySpan<LuaValue> args = default)
        {
            if (prototype is null)
            {
                throw new ArgumentNullException(nameof(prototype));
            }

            // Upvalue が必要なルートチャンクには Upvalue[0] = _ENV (Globals) を接続
            LuaClosure? rootClosure = prototype.Upvalues.Length > 0 ? CreateRootClosure(prototype) : null;
            LoadInternal(prototype, rootClosure, args);
        }

        /// <summary>
        /// クロージャと引数を読み込む（ゼロアロケーションで再利用可能）。
        /// </summary>
        public void Load(LuaClosure closure, ReadOnlySpan<LuaValue> args = default)
        {
            if (closure is null)
            {
                throw new ArgumentNullException(nameof(closure));
            }

            LoadInternal(closure.Prototype, closure, args);
        }

        void LoadInternal(LuaPrototype prototype, LuaClosure? closure, ReadOnlySpan<LuaValue> args)
        {
            if (_openUpvalues.Count > 0)
            {
                CloseUpvaluesFrom(0, _registers);
            }

            _frameCount = 0;
            _resultCount = 0;
            _yieldCount = 0;
            _pendingResumeCompletesRoot = false;
            _nonYieldableDepth = 0;
            _lastErrorObject = LuaValue.Nil;
            if (Thread.IsMain)
            {
                _shared.ResumeDepth = 0;
            }

            int newBase = 0;
            int varargBase = 0;
            int varargCount = 0;
            int fixedCount = args.Length;

            if (prototype.IsVararg && args.Length > prototype.NumParams)
            {
                // 可変長引数はフレーム基点の手前に配置し、関数内ローカルと衝突させない
                varargBase = prototype.NumParams;
                varargCount = args.Length - prototype.NumParams;
                newBase = args.Length;
                fixedCount = prototype.NumParams;
            }

            int frameSize = Math.Max((int)prototype.MaxStackSize, fixedCount);
            int requiredRegs = newBase + frameSize;
            EnsureRegisterCapacity(requiredRegs);

            if (varargCount > 0)
            {
                for (int i = 0; i < args.Length; i++) { _registers[i] = args[i]; }
                for (int i = 0; i < fixedCount; i++) { _registers[newBase + i] = args[i]; }
            }
            else
            {
                for (int i = 0; i < args.Length; i++) { _registers[i] = args[i]; }
            }

            for (int i = fixedCount; i < frameSize; i++) { _registers[newBase + i] = LuaValue.Nil; }

            _frames[0] = new CallFrame
            {
                Prototype = prototype,
                Closure = closure,
                BaseIndex = newBase,
                Pc = 0,
                ReturnBase = 0,
                ExpectedResults = -1,
                VarargBase = varargBase,
                VarargCount = varargCount,
            };
            _frameCount = 1;
            _top = requiredRegs;
            Status = VmStatus.Ready;
        }

        /// <summary>
        /// プロトタイプと引数を読み込んで実行し、実行結果を返す。
        /// </summary>
        public VmResult Execute(LuaPrototype prototype, ReadOnlySpan<LuaValue> args = default)
        {
            Load(prototype, args);
            return Run();
        }

        public VmResult Execute(LuaClosure closure, ReadOnlySpan<LuaValue> args = default)
        {
            Load(closure, args);
            return Run();
        }

        /// <summary>
        /// 直近の実行結果（または Suspended 時の Yield ペイロード）を配列複製せず読み取り専用で返す。
        /// </summary>
        public ReadOnlySpan<LuaValue> GetResults()
            => Status == VmStatus.Suspended
                ? new ReadOnlySpan<LuaValue>(_nativeResults, 0, _yieldCount)
                : new ReadOnlySpan<LuaValue>(_registers, 0, _resultCount);

        /// <summary>
        /// Suspended 状態で Yield された値の一覧をゼロアロケーションで返す。
        /// </summary>
        public ReadOnlySpan<LuaValue> GetYieldValues()
            => new(_nativeResults, 0, _yieldCount);

        public LuaValue GetResult(int index)
        {
            if (Status == VmStatus.Suspended)
            {
                return (uint)index < (uint)_yieldCount ? _nativeResults[index] : LuaValue.Nil;
            }

            return (uint)index < (uint)_resultCount ? _registers[index] : LuaValue.Nil;
        }

        /// <summary>
        /// Yield によって <see cref="VmStatus.Suspended"/> 状態になった VM を、ホストからの返り値付きで再開する。
        /// </summary>
        public VmResult Resume(ReadOnlySpan<LuaValue> resumeArgs = default)
        {
            if (Status != VmStatus.Suspended)
            {
                return Fault("Cannot resume VM because it is not suspended.", -1);
            }

            _yieldCount = 0;

            // ルートフレームの TailCall 先で Yield していた場合は resumeArgs がそのまま最終戻り値になる
            if (_pendingResumeCompletesRoot)
            {
                _pendingResumeCompletesRoot = false;
                EnsureRegisterCapacity(resumeArgs.Length);
                for (var i = 0; i < resumeArgs.Length; i++)
                {
                    _registers[i] = resumeArgs[i];
                }

                _resultCount = resumeArgs.Length;
                _top = resumeArgs.Length;
                Status = VmStatus.Completed;
                return VmResult.Completed(resumeArgs.Length);
            }

            WriteValuesToRegisters(_pendingResumeBase, _pendingResumeExpected, resumeArgs);
            return Run();
        }

        internal void WriteNativeResult(int index, LuaValue value)
        {
            if (index >= _nativeResults.Length)
            {
                var newSize = _nativeResults.Length * 2;
                while (newSize <= index) { newSize *= 2; }
                Array.Resize(ref _nativeResults, newSize);
            }

            _nativeResults[index] = value;
        }

        void WriteValuesToRegisters(int destBase, int expected, ReadOnlySpan<LuaValue> values)
        {
            if (expected < 0)
            {
                EnsureRegisterCapacity(destBase + values.Length);
                for (var i = 0; i < values.Length; i++)
                {
                    _registers[destBase + i] = values[i];
                }

                _top = destBase + values.Length;
            }
            else
            {
                EnsureRegisterCapacity(destBase + expected);
                var copyCount = Math.Min(values.Length, expected);
                for (var i = 0; i < copyCount; i++)
                {
                    _registers[destBase + i] = values[i];
                }

                for (var i = copyCount; i < expected; i++)
                {
                    _registers[destBase + i] = LuaValue.Nil;
                }
            }
        }

        /// <summary>
        /// バイトコード命令を順に実行。
        /// </summary>
        public VmResult Run()
        {
            if (_frameCount == 0) { return Fault("No prototype loaded.", -1); }

            Status = VmStatus.Running;
            Thread.Status = CoroutineStatus.Running;
            _shared.RemainingBudget = InstructionBudget;
            return RunUntilFrame(stopFrameCount: 0);
        }

        /// <summary>
        /// ホスト側ネイティブ関数（テスト用 collectgarbage 等）から呼び出すことで、
        /// RunLoopCore のスタックフレームを一旦抜けてからフル GC を実行し直後に命令ループへ自動復帰させる。
        /// </summary>
        public void RequestHostGarbageCollection() => _gcRequested = true;

        const int RunLoopSliceInstructions = 65536;

        VmResult RunUntilFrame(int stopFrameCount)
        {
            while (true)
            {
                var res = RunLoopCore(stopFrameCount);
                if (res.Status == VmStatus.Ready)
                {
                    if (_sliceExpired)
                    {
                        _sliceExpired = false;
                        continue;
                    }

                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Status = VmStatus.Running;
                    continue;
                }

                if (res.Status != VmStatus.Faulted)
                {
                    return res;
                }

                // 命令予算超過はサンドボックス保護のため pcall / xpcall でも捕捉不可
                if (_shared.RemainingBudget <= 0)
                {
                    return res;
                }

                if (!TryUnwindProtectedCall(res.ErrorObject, stopFrameCount, out var immediateResult))
                {
                    return res;
                }

                if (immediateResult.HasValue)
                {
                    return immediateResult.Value;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        [Il2CppSetOption(Option.DivideByZeroChecks, false)]
        VmResult RunLoopCore(int stopFrameCount)
        {
            // pcall(coroutine.yield, ...) 等の直後再開でトップがセンチネルフレームのときは即完了させる
            if (_frameCount > stopFrameCount && _frames[_frameCount - 1].Prototype is null)
            {
                var resumedCount = _top - _frames[_frameCount - 1].ContSlot;
                if (resumedCount < 0) { resumedCount = 0; }
                if (!TryCompleteSentinelFrames(stopFrameCount, resumedCount, out _, out var sentRes))
                {
                    return sentRes!.Value;
                }
                if (_frameCount == stopFrameCount)
                {
                    return VmResult.Completed(_resultCount);
                }
            }

            var regs = _registers;
            ref var frame = ref _frames[_frameCount - 1];
            var code = frame.Prototype.Code;
            var constants = frame.Prototype.Constants;
            var baseIdx = frame.BaseIndex;
            var sliceRemaining = RunLoopSliceInstructions;

            while (true)
            {
                if (_shared.RemainingBudget <= 0)
                {
                    return Fault("Instruction budget exceeded (possible infinite loop).", frame.Pc);
                }

                // 定期的に RunLoopCore フレームを一旦抜けて RyuJIT 未追跡ローカルによる弱参照ピン留めを解放
                if (sliceRemaining <= 0)
                {
                    _sliceExpired = true;
                    return default;
                }

                sliceRemaining--;
                _shared.RemainingBudget--;

                if ((uint)frame.Pc >= (uint)code.Length)
                {
                    return Fault("Program counter out of bounds.", frame.Pc);
                }

                var currentPc = frame.Pc;
                var instruction = code[frame.Pc++];

                switch (instruction.Op)
                {
                    #region データ移動命令
                    case OpCode.NoOperation:    // 何もしない
                        break;

                    case OpCode.Move:   // R[A] = R[B]
                        regs[baseIdx + instruction.A] = regs[baseIdx + instruction.B];
                        break;

                    case OpCode.LoadNil:    // R[A], ..., R[A+B] = nil, ..., nil
                        {
                            var start = baseIdx + instruction.A;
                            var count = instruction.B;
                            if (count >= 4)
                            {
                                Array.Clear(regs, start, count + 1);
                            }
                            else
                            {
                                for (var i = 0; i <= count; i++) { regs[start + i] = LuaValue.Nil; }
                            }
                            break;
                        }

                    case OpCode.LoadBoolean:    // R[A] = (B != 0)
                        regs[baseIdx + instruction.A] = LuaValue.FromBoolean(instruction.B != 0);
                        break;

                    case OpCode.LoadInteger:    // R[A] = SignedD
                        regs[baseIdx + instruction.A] = new LuaValue(instruction.SignedD);
                        break;

                    case OpCode.LoadConstant:   // R[A] = K[D]
                        {
                            var kIdx = instruction.D;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            regs[baseIdx + instruction.A] = constants[kIdx];
                            break;
                        }

                    case OpCode.ExtraArg:       // 直前命令の 24-bit 拡張引数（単独到達時は NOP）
                        break;

                    case OpCode.LoadConstantExtra:  // R[A] = K[code[PC++].Ax]
                        {
                            if ((uint)frame.Pc >= (uint)code.Length)
                            {
                                return Fault("Missing ExtraArg for LoadConstantExtra.", currentPc);
                            }
                            var kIdx = code[frame.Pc++].Ax;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            regs[baseIdx + instruction.A] = constants[kIdx];
                            break;
                        }

                    case OpCode.LoadVariableArguments: // R[A..A+B-2] = varargs (B==0: 全展開して top 更新)
                        {
                            int dest = baseIdx + instruction.A;
                            int wanted = instruction.B == 0 ? frame.VarargCount : instruction.B - 1;
                            if (dest + wanted > MaxRegisterCount)
                            {
                                return Fault("Register stack overflow (vararg).", currentPc);
                            }

                            EnsureRegisterCapacity(dest + wanted);
                            regs = _registers;

                            int copyCount = Math.Min(frame.VarargCount, wanted);
                            for (int i = 0; i < copyCount; i++)
                            {
                                regs[dest + i] = regs[frame.VarargBase + i];
                            }

                            for (int i = copyCount; i < wanted; i++)
                            {
                                regs[dest + i] = LuaValue.Nil;
                            }

                            if (instruction.B == 0)
                            {
                                _top = dest + wanted;
                            }
                            break;
                        }

                    case OpCode.LoadVarargTable: // R[A] = { [1..n] = varargs, n = VarargCount } (...args 用)
                        {
                            int count = frame.VarargCount;
                            var argTable = new LuaTable(arrayCapacity: count, hashCapacity: 1);
                            for (int i = 0; i < count; i++)
                            {
                                argTable.RawSetInt(i + 1, regs[frame.VarargBase + i]);
                            }
                            argTable.TryRawSet(new LuaValue("n"), new LuaValue((long)count));
                            regs[baseIdx + instruction.A] = new LuaValue(argTable);
                            break;
                        }
                    #endregion

                    #region 算術命令
                    case OpCode.Add:    // R[A] = R[B] + R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.IsInteger && rhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger + rhs.AsInteger));
                            }
                            else if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(dl + dr);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Add, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (add) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.AddImmediateInt:    // R[A] = R[B] + (sbyte)C
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            if (lhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger + imm));
                            }
                            else if (lhs.IsNumber)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs.AsNumber + imm);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, new LuaValue(imm), MetaKeys.Add, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (add) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.AddImmediateNumber: // R[A] = R[B] + K[C]
                        {
                            var kIdx = instruction.C;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = constants[kIdx];
                            if (lhs.TryGetDouble(out var dl))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(dl + rhs.AsNumber);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Add, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (add) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.SubtractImmediateInt:   // R[A] = R[B] - (sbyte)C
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            if (lhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger - imm));
                            }
                            else if (lhs.IsNumber)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs.AsNumber - imm);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, new LuaValue(imm), MetaKeys.Sub, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (sub) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.MultiplyImmediateInt:   // R[A] = R[B] * (sbyte)C
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            if (lhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger * imm));
                            }
                            else if (lhs.IsNumber)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs.AsNumber * imm);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, new LuaValue(imm), MetaKeys.Mul, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (mul) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.LessThanImmediateInt:   // R[A] = (R[B] < (sbyte)C)
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            if (lhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(lhs.AsInteger < imm);
                            }
                            else if (lhs.IsNumber)
                            {
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(LuaValue.DoubleLessThanInteger(lhs.AsNumber, imm));
                            }
                            else
                            {
                                if (!TryStartLessThanMetamethodFlat(lhs, new LuaValue(imm), baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.LessThanOrEqualImmediateInt:    // R[A] = (R[B] <= (sbyte)C)
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            if (lhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(lhs.AsInteger <= imm);
                            }
                            else if (lhs.IsNumber)
                            {
                                var d = lhs.AsNumber;
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(!double.IsNaN(d) && !LuaValue.IntegerLessThanDouble(imm, d));
                            }
                            else
                            {
                                if (!TryStartLessOrEqualMetamethodFlat(lhs, new LuaValue(imm), baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.EqualImmediateInt:  // R[A] = (R[B] == (sbyte)C)
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            long imm = (sbyte)instruction.C;
                            bool eq;
                            if (lhs.IsInteger)
                            {
                                eq = lhs.AsInteger == imm;
                            }
                            else if (lhs.IsNumber)
                            {
                                eq = LuaValue.IntegerEqualsDouble(imm, lhs.AsNumber);
                            }
                            else
                            {
                                eq = false;
                            }
                            regs[baseIdx + instruction.A] = LuaValue.FromBoolean(eq);
                            break;
                        }

                    case OpCode.Subtract:   // R[A] = R[B] - R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.IsInteger && rhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger - rhs.AsInteger));
                            }
                            else if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(dl - dr);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Sub, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (sub) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Multiply:   // R[A] = R[B] * R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.IsInteger && rhs.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(lhs.AsInteger * rhs.AsInteger));
                            }
                            else if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(dl * dr);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Mul, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (mul) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Divide:  // R[A] = R[B] / R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(dl / dr);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Div, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (div) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.FloorDivide:    // R[A] = R[B] // R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.IsInteger && rhs.IsInteger)
                            {
                                var a = lhs.AsInteger;
                                var b = rhs.AsInteger;
                                if (b == 0)
                                {
                                    return Fault("Attempt to divide by zero.", currentPc);
                                }

                                regs[baseIdx + instruction.A] = new LuaValue(LuaFloorDivInt(a, b));
                            }
                            else if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(Math.Floor(dl / dr));
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Idiv, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (idiv) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Modulo:   // R[A] = R[B] % R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.IsInteger && rhs.IsInteger)
                            {
                                var a = lhs.AsInteger;
                                var b = rhs.AsInteger;
                                if (b == 0)
                                {
                                    return Fault("Attempt to perform 'n%0'.", currentPc);
                                }

                                regs[baseIdx + instruction.A] = new LuaValue(LuaModuloInt(a, b));
                            }
                            else if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(LuaModuloDouble(dl, dr));
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Mod, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (mod) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Power:  // R[A] = R[B] ^ R[C]
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.TryGetDouble(out var dl) && rhs.TryGetDouble(out var dr))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(Math.Pow(dl, dr));
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhs, rhs, MetaKeys.Pow, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (pow) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Negate: // R[A] = -R[B]
                        {
                            var val = regs[baseIdx + instruction.B];
                            if (val.IsInteger)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(unchecked(-val.AsInteger));
                            }
                            else if (val.IsNumber)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(-val.AsNumber);
                            }
                            else
                            {
                                if (!TryStartUnaryMetamethodFlat(val, MetaKeys.Unm, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault("Attempt to perform arithmetic (unm) on non-numeric value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }
                    #endregion
                    #region 比較命令
                    case OpCode.Equal:  // R[A] = (R[B] == R[C])
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.LuaEquals(rhs))
                            {
                                regs[baseIdx + instruction.A] = LuaValue.True;
                            }
                            else if (lhs.Type == LuaType.Table && rhs.Type == LuaType.Table)
                            {
                                if (!TryStartEqualMetamethodFlat(lhs, rhs, invert: false, baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            else
                            {
                                regs[baseIdx + instruction.A] = LuaValue.False;
                            }
                            break;
                        }

                    case OpCode.NotEqual:   // R[A] = (R[B] != R[C])
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (lhs.LuaEquals(rhs))
                            {
                                regs[baseIdx + instruction.A] = LuaValue.False;
                            }
                            else if (lhs.Type == LuaType.Table && rhs.Type == LuaType.Table)
                            {
                                if (!TryStartEqualMetamethodFlat(lhs, rhs, invert: true, baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            else
                            {
                                regs[baseIdx + instruction.A] = LuaValue.True;
                            }
                            break;
                        }

                    case OpCode.LessThan:   // R[A] = (R[B] < R[C])
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (TryLuaLessThan(lhs, rhs, out var result))
                            {
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(result);
                            }
                            else
                            {
                                if (!TryStartLessThanMetamethodFlat(lhs, rhs, baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.LessThanOrEqual:    // R[A] = (R[B] <= R[C])
                        {
                            var lhs = regs[baseIdx + instruction.B];
                            var rhs = regs[baseIdx + instruction.C];
                            if (TryLuaLessThanOrEqual(lhs, rhs, out var result))
                            {
                                regs[baseIdx + instruction.A] = LuaValue.FromBoolean(result);
                            }
                            else
                            {
                                if (!TryStartLessOrEqualMetamethodFlat(lhs, rhs, baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }
                    #endregion

                    #region 論理演算命令
                    case OpCode.Not:    // R[A] = not R[B]
                        regs[baseIdx + instruction.A] = LuaValue.FromBoolean(!regs[baseIdx + instruction.B].IsTruthy);
                        break;
                    #endregion

                    #region 制御フロー命令
                    case OpCode.Jump:   // PC += SignedD
                        frame.Pc += instruction.SignedD;
                        break;

                    case OpCode.JumpIfFalse:    // if (!R[A]) PC += SignedD
                        if (!regs[baseIdx + instruction.A].IsTruthy)
                        {
                            frame.Pc += instruction.SignedD;
                        }
                        break;

                    case OpCode.JumpIfTrue: // if (R[A]) PC += SignedD
                        if (regs[baseIdx + instruction.A].IsTruthy)
                        {
                            frame.Pc += instruction.SignedD;
                        }
                        break;

                    case OpCode.Call:   // R[A] = R[A](R[A+1], ..., R[A+B-1]) -> R[A], ..., R[A+C-1]
                        {
                            var funcAbs = baseIdx + instruction.A;
                            var argCount = instruction.B == 0 ? _top - (funcAbs + 1) : instruction.B - 1;
                            if (argCount < 0) { argCount = 0; }
                            var expectedResults = instruction.C == 0 ? -1 : instruction.C - 1;

                            var fnObj = regs[funcAbs].AsObject;
                            if (fnObj is not LuaNativeFunction && fnObj is not LuaClosure && fnObj is not LuaPrototype)
                            {
                                if (!TryResolveCallMetamethod(funcAbs, ref argCount, out var callErr))
                                {
                                    return Fault(callErr!, currentPc);
                                }
                                regs = _registers;
                                fnObj = regs[funcAbs].AsObject;
                            }

                            // C# ホスト関数の直接呼び出し（リフレクション無し・Yield / pcall・xpcall フラット対応）
                            if (fnObj is LuaNativeFunction nativeFn)
                            {
                                if (ReferenceEquals(nativeFn, NoviluneStdLib.PCallDelegate)
                                    || ReferenceEquals(nativeFn, NoviluneStdLib.XPCallDelegate))
                                {
                                    if (!TryDispatchCallFlat(funcAbs, argCount, funcAbs, expectedResults, stopFrameCount, currentPc, out var pushed, out var termRes))
                                    {
                                        return termRes!.Value;
                                    }
                                    regs = _registers;
                                    frame = ref _frames[_frameCount - 1];
                                    if (pushed)
                                    {
                                        code = frame.Prototype.Code;
                                        constants = frame.Prototype.Constants;
                                        baseIdx = frame.BaseIndex;
                                    }
                                    break;
                                }

                                var ctx = new LuaCallContext(this);
                                var callArgs = new ReadOnlySpan<LuaValue>(regs, funcAbs + 1, argCount);
                                var nativeRes = nativeFn(ref ctx, callArgs);
                                frame = ref _frames[_frameCount - 1];

                                if (nativeRes.Kind == NativeCallResultKind.Error)
                                {
                                    return Fault(nativeRes.ErrorObject, currentPc);
                                }

                                if (nativeRes.Kind == NativeCallResultKind.Yield)
                                {
                                    if (stopFrameCount > 0)
                                    {
                                        return Fault("Attempt to yield across a metamethod/C-call boundary.", currentPc);
                                    }
                                    _yieldCount = nativeRes.Count;
                                    _pendingResumeBase = funcAbs;
                                    _pendingResumeExpected = expectedResults;
                                    _pendingResumeCompletesRoot = false;
                                    Status = VmStatus.Suspended;
                                    return VmResult.Suspended(nativeRes.Count);
                                }

                                WriteValuesToRegisters(funcAbs, expectedResults, new ReadOnlySpan<LuaValue>(_nativeResults, 0, nativeRes.Count));
                                Array.Clear(_nativeResults, 0, nativeRes.Count);
                                regs = _registers;
                                fnObj = null;
                                nativeFn = null!;
                                if (_gcRequested)
                                {
                                    _gcRequested = false;
                                    return default;
                                }
                                break;
                            }

                            LuaClosure? calleeClosure = null;
                            LuaPrototype callee;

                            if (fnObj is LuaClosure c)
                            {
                                calleeClosure = c;
                                callee = c.Prototype;
                            }
                            else if (fnObj is LuaPrototype p)
                            {
                                callee = p;
                            }
                            else
                            {
                                return Fault("Attempt to call a non-function value.", currentPc);
                            }

                            if (_frameCount >= MaxCallDepth)
                            {
                                return Fault("Call stack overflow.", currentPc);
                            }

                            // 関数レジスタの次を呼び出し先の領域先頭とし,可変長引数がある場合は衝突を避けて基点をずらす.
                            int newBase = funcAbs + 1;
                            int varargBase = 0;
                            int varargCount = 0;
                            int fixedCount = argCount;

                            if (callee.IsVararg && argCount > callee.NumParams)
                            {
                                varargBase = funcAbs + 1 + callee.NumParams;
                                varargCount = argCount - callee.NumParams;
                                newBase = funcAbs + 1 + argCount;
                                fixedCount = callee.NumParams;
                            }

                            int frameSize = Math.Max((int)callee.MaxStackSize, fixedCount);

                            if (newBase + frameSize > MaxRegisterCount)
                            {
                                return Fault("Register stack overflow.", currentPc);
                            }

                            EnsureRegisterCapacity(newBase + frameSize);
                            EnsureFrameCapacity(_frameCount + 1);
                            regs = _registers;

                            if (varargCount > 0)
                            {
                                for (int i = 0; i < fixedCount; i++)
                                {
                                    regs[newBase + i] = regs[funcAbs + 1 + i];
                                }
                            }

                            var clearLen = frameSize - fixedCount;
                            if (clearLen > 4)
                            {
                                Array.Clear(regs, newBase + fixedCount, clearLen);
                            }
                            else
                            {
                                for (var i = fixedCount; i < frameSize; i++)
                                {
                                    regs[newBase + i] = LuaValue.Nil;
                                }
                            }

                            _frames[_frameCount] = new CallFrame
                            {
                                Prototype = callee,
                                Closure = calleeClosure,
                                BaseIndex = newBase,
                                Pc = 0,
                                ReturnBase = funcAbs,
                                ExpectedResults = expectedResults,
                                VarargBase = varargBase,
                                VarargCount = varargCount,
                            };
                            _frameCount++;

                            frame = ref _frames[_frameCount - 1];
                            code = callee.Code;
                            constants = callee.Constants;
                            baseIdx = newBase;
                            _top = newBase + frameSize;
                            break;
                        }

                    case OpCode.TailCall:   // R[A] = R[A](R[A+1], ..., R[A+B-1]) -> R[A], ..., R[A+C-1]（末尾呼び出し）
                        {
                            var funcAbs = baseIdx + instruction.A;
                            var argCount = instruction.B == 0 ? _top - (funcAbs + 1) : instruction.B - 1;
                            if (argCount < 0) { argCount = 0; }

                            var fnObj = regs[funcAbs].AsObject;
                            if (fnObj is not LuaNativeFunction && fnObj is not LuaClosure && fnObj is not LuaPrototype)
                            {
                                if (!TryResolveCallMetamethod(funcAbs, ref argCount, out var callErr))
                                {
                                    return Fault(callErr!, currentPc);
                                }
                                regs = _registers;
                                fnObj = regs[funcAbs].AsObject;
                            }

                            // C# ホスト関数の末尾呼び出し（Return / Yield / pcall・xpcall フラット対応）
                            if (fnObj is LuaNativeFunction nativeFn)
                            {
                                if (ReferenceEquals(nativeFn, NoviluneStdLib.PCallDelegate)
                                    || ReferenceEquals(nativeFn, NoviluneStdLib.XPCallDelegate))
                                {
                                    if (_openUpvalues.Count > 0)
                                    {
                                        CloseUpvaluesFrom(baseIdx, regs);
                                    }

                                    var tailRetBase = frame.ReturnBase;
                                    var tailExpected = frame.ExpectedResults;
                                    _frameCount--;

                                    if (!TryDispatchCallFlat(funcAbs, argCount, tailRetBase, tailExpected, stopFrameCount, currentPc, out _, out var termRes))
                                    {
                                        return termRes!.Value;
                                    }
                                    if (_frameCount == stopFrameCount)
                                    {
                                        return VmResult.Completed(_resultCount);
                                    }
                                    regs = _registers;
                                    frame = ref _frames[_frameCount - 1];
                                    code = frame.Prototype.Code;
                                    constants = frame.Prototype.Constants;
                                    baseIdx = frame.BaseIndex;
                                    break;
                                }

                                var ctx = new LuaCallContext(this);
                                var callArgs = new ReadOnlySpan<LuaValue>(regs, funcAbs + 1, argCount);
                                var nativeRes = nativeFn(ref ctx, callArgs);
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];

                                if (nativeRes.Kind == NativeCallResultKind.Error)
                                {
                                    return Fault(nativeRes.ErrorObject, currentPc);
                                }

                                if (_openUpvalues.Count > 0)
                                {
                                    CloseUpvaluesFrom(baseIdx, regs);
                                }

                                var retBase = frame.ReturnBase;
                                var expected = frame.ExpectedResults;
                                _frameCount--;

                                if (nativeRes.Kind == NativeCallResultKind.Yield)
                                {
                                    if (stopFrameCount > 0)
                                    {
                                        return Fault("Attempt to yield across a metamethod/C-call boundary.", currentPc);
                                    }
                                    _yieldCount = nativeRes.Count;
                                    _pendingResumeBase = _frameCount == 0 ? 0 : retBase;
                                    _pendingResumeExpected = _frameCount == 0 ? -1 : expected;
                                    _pendingResumeCompletesRoot = (_frameCount == 0);
                                    Status = VmStatus.Suspended;
                                    return VmResult.Suspended(nativeRes.Count);
                                }

                                var nativeOut = new ReadOnlySpan<LuaValue>(_nativeResults, 0, nativeRes.Count);
                                if (_frameCount == stopFrameCount)
                                {
                                    if (stopFrameCount == 0)
                                    {
                                        EnsureRegisterCapacity(nativeOut.Length);
                                        regs = _registers;
                                        for (var i = 0; i < nativeOut.Length; i++) { regs[i] = nativeOut[i]; }
                                        _resultCount = nativeOut.Length;
                                        _top = nativeOut.Length;
                                        Status = VmStatus.Completed;
                                    }
                                    else
                                    {
                                        WriteValuesToRegisters(retBase, expected, nativeOut);
                                    }
                                    return VmResult.Completed(nativeOut.Length);
                                }

                                WriteValuesToRegisters(retBase, expected, nativeOut);
                                if (!TryCompleteSentinelFrames(stopFrameCount, nativeOut.Length, out _, out var tailSentRes))
                                {
                                    return tailSentRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                code = frame.Prototype.Code;
                                constants = frame.Prototype.Constants;
                                baseIdx = frame.BaseIndex;
                                break;
                            }

                            LuaClosure? calleeClosure = null;
                            LuaPrototype callee;

                            if (fnObj is LuaClosure c)
                            {
                                calleeClosure = c;
                                callee = c.Prototype;
                            }
                            else if (fnObj is LuaPrototype p)
                            {
                                callee = p;
                            }
                            else
                            {
                                return Fault("Attempt to tail-call a non-function value.", currentPc);
                            }

                            // 末尾呼び出しで現フレームのレジスタを上書きする前に Open Upvalue を閉じる
                            if (_openUpvalues.Count > 0)
                            {
                                CloseUpvaluesFrom(baseIdx, regs);
                            }

                            int slotStart = _frameCount == 1 ? 0 : frame.ReturnBase + 1;
                            int newTailBase = slotStart;
                            int tailVarargBase = 0;
                            int tailVarargCount = 0;
                            int tailFixedCount = argCount;

                            if (callee.IsVararg && argCount > callee.NumParams)
                            {
                                tailVarargBase = slotStart + callee.NumParams;
                                tailVarargCount = argCount - callee.NumParams;
                                newTailBase = slotStart + argCount;
                                tailFixedCount = callee.NumParams;
                            }

                            int frameSize = Math.Max((int)callee.MaxStackSize, tailFixedCount);
                            if (newTailBase + frameSize > MaxRegisterCount)
                            {
                                return Fault("Register stack overflow.", currentPc);
                            }

                            EnsureRegisterCapacity(newTailBase + frameSize);
                            regs = _registers;

                            int argSrc = funcAbs + 1;
                            if (argCount > 4)
                            {
                                Array.Copy(regs, argSrc, regs, slotStart, argCount);
                            }
                            else
                            {
                                for (int i = 0; i < argCount; i++)
                                {
                                    regs[slotStart + i] = regs[argSrc + i];
                                }
                            }

                            if (tailVarargCount > 0)
                            {
                                if (tailFixedCount > 4)
                                {
                                    Array.Copy(regs, slotStart, regs, newTailBase, tailFixedCount);
                                }
                                else
                                {
                                    for (int i = 0; i < tailFixedCount; i++)
                                    {
                                        regs[newTailBase + i] = regs[slotStart + i];
                                    }
                                }
                            }

                            var tailClearLen = frameSize - tailFixedCount;
                            if (tailClearLen > 4)
                            {
                                Array.Clear(regs, newTailBase + tailFixedCount, tailClearLen);
                            }
                            else
                            {
                                for (int i = tailFixedCount; i < frameSize; i++)
                                {
                                    regs[newTailBase + i] = LuaValue.Nil;
                                }
                            }

                            frame.Prototype = callee;
                            frame.Closure = calleeClosure;
                            frame.BaseIndex = newTailBase;
                            frame.VarargBase = tailVarargBase;
                            frame.VarargCount = tailVarargCount;
                            frame.Pc = 0;
                            code = callee.Code;
                            constants = callee.Constants;
                            baseIdx = newTailBase;
                            _top = newTailBase + frameSize;
                            break;
                        }

                    case OpCode.Return: // R[A], ..., R[A+B-1] -> 呼び出し元のR[ReturnBase], ..., R[ReturnBase+C-1]
                        {
                            // 関数脱出前に現フレームに紐づく Open Upvalue をすべて退避
                            if (_openUpvalues.Count > 0)
                            {
                                CloseUpvaluesFrom(baseIdx, regs);
                            }

                            var retSrc = baseIdx + instruction.A;
                            var retCount = instruction.B == 0 ? _top - retSrc : instruction.B - 1;
                            if (retCount < 0)
                            {
                                retCount = 0;
                            }

                            var retBase = frame.ReturnBase;
                            var expected = frame.ExpectedResults;

                            _frameCount--;
                            if (_frameCount == stopFrameCount)
                            {
                                if (stopFrameCount == 0)
                                {
                                    if (retSrc != 0 && retCount > 0)
                                    {
                                        if (retCount == 1)
                                        {
                                            regs[0] = regs[retSrc];
                                        }
                                        else
                                        {
                                            Array.Copy(regs, retSrc, regs, 0, retCount);
                                        }
                                    }

                                    _resultCount = retCount;
                                    _top = retCount;
                                    Status = VmStatus.Completed;
                                    return VmResult.Completed(retCount);
                                }

                                if (expected == 1)
                                {
                                    regs[retBase] = retCount > 0 ? regs[retSrc] : LuaValue.Nil;
                                }
                                else if (expected < 0)
                                {
                                    if (retCount > 0) { Array.Copy(regs, retSrc, regs, retBase, retCount); }
                                    _top = retBase + retCount;
                                }
                                else if (expected > 0)
                                {
                                    var copyCount = Math.Min(retCount, expected);
                                    for (var i = 0; i < copyCount; i++) { regs[retBase + i] = regs[retSrc + i]; }
                                    for (var i = copyCount; i < expected; i++) { regs[retBase + i] = LuaValue.Nil; }
                                }

                                return VmResult.Completed(retCount);
                            }

                            // 最頻出ケース（0 個／1 個返却）をループ・Array.Copy 無しで即処理
                            if (expected == 0)
                            {
                                // 戻り値破棄: コピー不要
                            }
                            else if (expected == 1)
                            {
                                regs[retBase] = retCount > 0 ? regs[retSrc] : LuaValue.Nil;
                            }
                            else if (expected < 0)
                            {
                                if (retCount == 1)
                                {
                                    regs[retBase] = regs[retSrc];
                                }
                                else if (retCount > 1)
                                {
                                    Array.Copy(regs, retSrc, regs, retBase, retCount);
                                }

                                _top = retBase + retCount;
                            }
                            else
                            {
                                var copyCount = Math.Min(retCount, expected);
                                for (var i = 0; i < copyCount; i++)
                                {
                                    regs[retBase + i] = regs[retSrc + i];
                                }

                                for (var i = copyCount; i < expected; i++)
                                {
                                    regs[retBase + i] = LuaValue.Nil;
                                }
                            }

                            frame = ref _frames[_frameCount - 1];
                            if (frame.Continuation != ContinuationKind.None)
                            {
                                if (!TryCompleteSentinelFrames(stopFrameCount, retCount, out _, out var retSentRes))
                                {
                                    return retSentRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                            }

                            code = frame.Prototype.Code;
                            constants = frame.Prototype.Constants;
                            baseIdx = frame.BaseIndex;
                            break;
                        }

                    case OpCode.NumericForPrepare:  // R[A+3] = R[A]; if (R[A] > R[A+1]) PC += SignedD
                        {
                            var r = baseIdx + instruction.A;
                            if (!TryCoerceForNumber(regs[r], out var initVal))
                            {
                                return Fault("'for' initial value must be a number", currentPc);
                            }
                            if (!TryCoerceForNumber(regs[r + 1], out var limitVal))
                            {
                                return Fault("'for' limit must be a number", currentPc);
                            }
                            if (!TryCoerceForNumber(regs[r + 2], out var stepVal))
                            {
                                return Fault("'for' step must be a number", currentPc);
                            }

                            if (initVal.IsInteger && stepVal.IsInteger)
                            {
                                var init = initVal.AsInteger;
                                var step = stepVal.AsInteger;
                                if (step == 0)
                                {
                                    return Fault("'for' step is zero.", currentPc);
                                }

                                long limit;
                                var stopNow = false;
                                if (limitVal.IsInteger)
                                {
                                    limit = limitVal.AsInteger;
                                }
                                else
                                {
                                    // Lua 5.3 forlimit: init・step が整数なら limit の小数／無限大を整数境界へ丸める
                                    var dLim = limitVal.AsNumber;
                                    if (double.IsNaN(dLim))
                                    {
                                        limit = 0;
                                        stopNow = true;
                                    }
                                    else if (dLim < -9223372036854775808.0)
                                    {
                                        limit = long.MinValue;
                                        if (step > 0) { stopNow = true; }
                                    }
                                    else if (dLim >= 9223372036854775808.0)
                                    {
                                        limit = long.MaxValue;
                                        if (step < 0) { stopNow = true; }
                                    }
                                    else
                                    {
                                        var rounded = step < 0 ? Math.Ceiling(dLim) : Math.Floor(dLim);
                                        if (rounded >= 9223372036854775808.0)
                                        {
                                            limit = long.MaxValue;
                                            if (step < 0) { stopNow = true; }
                                        }
                                        else if (rounded < -9223372036854775808.0)
                                        {
                                            limit = long.MinValue;
                                            if (step > 0) { stopNow = true; }
                                        }
                                        else
                                        {
                                            limit = (long)rounded;
                                        }
                                    }
                                }

                                regs[r] = initVal;
                                regs[r + 1] = new LuaValue(limit);
                                regs[r + 2] = stepVal;

                                if (stopNow || (step > 0 && init > limit) || (step < 0 && init < limit))
                                {
                                    frame.Pc += instruction.SignedD;
                                }
                                else
                                {
                                    regs[r + 3] = initVal;
                                }
                            }
                            else
                            {
                                var dInit = initVal.IsInteger ? (double)initVal.AsInteger : initVal.AsNumber;
                                var dLimit = limitVal.IsInteger ? (double)limitVal.AsInteger : limitVal.AsNumber;
                                var dStep = stepVal.IsInteger ? (double)stepVal.AsInteger : stepVal.AsNumber;

                                if (dStep == 0.0 || double.IsNaN(dStep))
                                {
                                    return Fault("'for' step is zero or NaN.", currentPc);
                                }

                                regs[r] = new LuaValue(dInit);
                                regs[r + 1] = new LuaValue(dLimit);
                                regs[r + 2] = new LuaValue(dStep);

                                if ((dStep > 0 && !(dInit <= dLimit)) || (dStep < 0 && !(dInit >= dLimit)))
                                {
                                    frame.Pc += instruction.SignedD;
                                }
                                else
                                {
                                    regs[r + 3] = regs[r];
                                }
                            }
                            break;
                        }

                    case OpCode.NumericForLoop: // R[A+3] = R[A+3] + R[A+2]; if (R[A+2] >= 0 ? R[A+3] <= R[A+1] : R[A+3] >= R[A+1]) PC += SignedD
                        {
                            var r = baseIdx + instruction.A;
                            if (regs[r].IsInteger)
                            {
                                var idx = regs[r].AsInteger;
                                var limit = regs[r + 1].AsInteger;
                                var step = regs[r + 2].AsInteger;

                                var cont = step > 0
                                    ? unchecked((ulong)limit - (ulong)idx) >= (ulong)step
                                    : unchecked((ulong)idx - (ulong)limit) >= unchecked(0UL - (ulong)step);

                                if (cont)
                                {
                                    var next = unchecked(idx + step);
                                    var nextVal = new LuaValue(next);
                                    regs[r] = nextVal;
                                    regs[r + 3] = nextVal;
                                    frame.Pc += instruction.SignedD;
                                }
                            }
                            else
                            {
                                var idx = regs[r].AsNumber;
                                var limit = regs[r + 1].AsNumber;
                                var step = regs[r + 2].AsNumber;
                                var next = idx + step;

                                if ((step > 0 && next <= limit) || (step < 0 && next >= limit))
                                {
                                    var nextVal = new LuaValue(next);
                                    regs[r] = nextVal;
                                    regs[r + 3] = nextVal;
                                    frame.Pc += instruction.SignedD;
                                }
                            }
                            break;
                        }

                    case OpCode.GenericForCall: // R[A+3..A+2+C] = R[A](R[A+1], R[A+2])
                        {
                            var r = baseIdx + instruction.A;
                            var expectedResults = instruction.C;
                            var iterObj = regs[r].AsObject;

                            // 高速パス: pairs / ipairs 等の C# ネイティブイテレータ
                            if (iterObj is LuaNativeFunction nativeIter)
                            {
                                var ctx = new LuaCallContext(this);
                                var iterArgs = new ReadOnlySpan<LuaValue>(regs, r + 1, 2);
                                var iterRes = nativeIter(ref ctx, iterArgs);

                                if (iterRes.Kind == NativeCallResultKind.Error)
                                {
                                    return Fault(iterRes.ErrorObject, currentPc);
                                }

                                if (iterRes.Kind == NativeCallResultKind.Yield)
                                {
                                    _yieldCount = iterRes.Count;
                                    _pendingResumeBase = r + 3;
                                    _pendingResumeExpected = expectedResults;
                                    _pendingResumeCompletesRoot = false;
                                    Status = VmStatus.Suspended;
                                    return VmResult.Suspended(iterRes.Count);
                                }

                                WriteValuesToRegisters(r + 3, expectedResults, new ReadOnlySpan<LuaValue>(_nativeResults, 0, iterRes.Count));
                                regs = _registers;
                                break;
                            }

                            // Lua クロージャによる自作イテレータ
                            LuaClosure? iterClosure = null;
                            LuaPrototype iterProto;
                            if (iterObj is LuaClosure c)
                            {
                                iterClosure = c;
                                iterProto = c.Prototype;
                            }
                            else if (iterObj is LuaPrototype p)
                            {
                                iterProto = p;
                            }
                            else
                            {
                                return Fault("Attempt to call a non-function iterator.", currentPc);
                            }

                            if (_frameCount >= MaxCallDepth)
                            {
                                return Fault("Call stack overflow.", currentPc);
                            }

                            var callBase = r + 3;
                            var newBase = callBase + 1;
                            var frameSize = Math.Max((int)iterProto.MaxStackSize, 2);
                            if (newBase + frameSize > MaxRegisterCount)
                            {
                                return Fault("Register stack overflow.", currentPc);
                            }

                            EnsureRegisterCapacity(newBase + frameSize);
                            EnsureFrameCapacity(_frameCount + 1);
                            regs = _registers;

                            regs[callBase] = regs[r];
                            regs[newBase] = regs[r + 1];
                            regs[newBase + 1] = regs[r + 2];
                            for (var i = 2; i < frameSize; i++)
                            {
                                regs[newBase + i] = LuaValue.Nil;
                            }

                            _frames[_frameCount] = new CallFrame
                            {
                                Prototype = iterProto,
                                Closure = iterClosure,
                                BaseIndex = newBase,
                                Pc = 0,
                                ReturnBase = callBase,
                                ExpectedResults = expectedResults,
                            };
                            _frameCount++;

                            frame = ref _frames[_frameCount - 1];
                            code = iterProto.Code;
                            constants = iterProto.Constants;
                            baseIdx = newBase;
                            _top = newBase + frameSize;
                            break;
                        }

                    case OpCode.GenericForLoop: // if (R[A+3] != nil) { R[A+2] = R[A+3]; PC += SignedD; }
                        {
                            var r = baseIdx + instruction.A;
                            if (!regs[r + 3].IsNil)
                            {
                                regs[r + 2] = regs[r + 3];
                                frame.Pc += instruction.SignedD;
                            }
                            break;
                        }
                    #endregion

                    #region テーブル・文字列命令
                    case OpCode.NewTable:   // R[A] = new LuaTable(B, C)
                        regs[baseIdx + instruction.A] = new LuaValue(new LuaTable(instruction.B, instruction.C));
                        break;

                    case OpCode.GetTable:   // R[A] = R[B][R[C]]
                        {
                            var aIdx = baseIdx + instruction.A;
                            var bIdx = baseIdx + instruction.B;
                            var cIdx = baseIdx + instruction.C;
                            if (regs[bIdx].AsObject is LuaTable table)
                            {
                                if (table.TryRawGetInto(in regs[cIdx], ref regs[aIdx]))
                                {
                                    table = null!;
                                    break;
                                }
                                table = null!;
                            }

                            if (!TryStartIndexMetamethodFlat(regs[bIdx], regs[cIdx], aIdx, stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.SetTable:   // R[A][R[B]] = R[C]
                        {
                            var aIdx = baseIdx + instruction.A;
                            var bIdx = baseIdx + instruction.B;
                            var cIdx = baseIdx + instruction.C;
                            if (regs[aIdx].AsObject is LuaTable table)
                            {
                                if (table.TrySetWithMetaCheck(in regs[bIdx], in regs[cIdx], out var invalidKey))
                                {
                                    table = null!;
                                    if (invalidKey)
                                    {
                                        return Fault("Table index is nil or NaN.", currentPc);
                                    }
                                    break;
                                }
                                table = null!;
                            }

                            if (!TryStartNewIndexMetamethodFlat(in regs[aIdx], in regs[bIdx], in regs[cIdx], stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.GetField:   // R[A] = R[B][K[C]]
                        {
                            var kIdx = instruction.C;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            var aIdx = baseIdx + instruction.A;
                            var bIdx = baseIdx + instruction.B;
                            if (regs[bIdx].AsObject is LuaTable table)
                            {
                                var hit = constants[kIdx].AsObject is string fieldKey
                                    ? table.TryGetStringFieldInto(fieldKey, frame.Prototype.ConstantHashes[kIdx], ref regs[aIdx])
                                    : table.TryRawGetInto(in constants[kIdx], ref regs[aIdx]);
                                table = null!;
                                if (hit)
                                {
                                    break;
                                }
                            }

                            if (!TryStartIndexMetamethodFlat(regs[bIdx], constants[kIdx], aIdx, stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.SetField:   // R[A][K[B]] = R[C]
                        {
                            var kIdx = instruction.B;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            var aIdx = baseIdx + instruction.A;
                            var cIdx = baseIdx + instruction.C;
                            if (regs[aIdx].AsObject is LuaTable table)
                            {
                                if (constants[kIdx].AsObject is string fieldKey)
                                {
                                    var handled = table.TrySetStringField(fieldKey, frame.Prototype.ConstantHashes[kIdx], in regs[cIdx]);
                                    table = null!;
                                    if (handled)
                                    {
                                        break;
                                    }
                                }
                                else if (table.TrySetWithMetaCheck(in constants[kIdx], in regs[cIdx], out var invalidKey))
                                {
                                    table = null!;
                                    if (invalidKey)
                                    {
                                        return Fault("Table index is nil or NaN.", currentPc);
                                    }
                                    break;
                                }
                                else
                                {
                                    table = null!;
                                }
                            }

                            if (!TryStartNewIndexMetamethodFlat(in regs[aIdx], in constants[kIdx], in regs[cIdx], stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.GetSelf:    // R[A+1] = R[B]; R[A] = R[B][K[C]]
                        {
                            var kIdx = instruction.C;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            var aIdx = baseIdx + instruction.A;
                            var bIdx = baseIdx + instruction.B;
                            regs[aIdx + 1] = regs[bIdx];

                            if (regs[bIdx].AsObject is LuaTable table)
                            {
                                var hit = constants[kIdx].AsObject is string fieldKey
                                    ? table.TryGetStringFieldInto(fieldKey, frame.Prototype.ConstantHashes[kIdx], ref regs[aIdx])
                                    : table.TryRawGetInto(in constants[kIdx], ref regs[aIdx]);
                                table = null!;
                                if (hit)
                                {
                                    break;
                                }
                            }

                            if (!TryStartIndexMetamethodFlat(regs[aIdx + 1], constants[kIdx], aIdx, stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.SetList:    // R[A][batch * FieldsPerFlush + i] = R[A + i]
                        {
                            var tableAbs = baseIdx + instruction.A;
                            if (regs[tableAbs].AsObject is not LuaTable table)
                            {
                                return Fault("SetList target is not a table.", currentPc);
                            }

                            var count = instruction.B == 0 ? _top - (tableAbs + 1) : instruction.B;
                            long batch = instruction.C;
                            if (batch == byte.MaxValue)
                            {
                                if ((uint)frame.Pc >= (uint)code.Length)
                                {
                                    return Fault("Missing ExtraArg for SetList.", currentPc);
                                }
                                batch = code[frame.Pc++].Ax;
                            }
                            var offset = batch * FieldsPerFlush;
                            for (var i = 1; i <= count; i++)
                            {
                                table.RawSetInt(offset + i, regs[tableAbs + i]);
                            }
                            break;
                        }

                    // TODO: 配列の長さ演算子と文字列の長さ演算子を別に取る専用命令を検討
                    case OpCode.Length:     // R[A] = #R[B]
                        {
                            var target = regs[baseIdx + instruction.B];
                            // string（Lua 仕様: 文字列は常にバイト長で __len を呼ばない）
                            if (target.AsObject is string s)
                            {
                                regs[baseIdx + instruction.A] = new LuaValue((long)LuaUtf8Bytes.GetByteCount(s));
                            }
                            // table（メタテーブル無しなら即 RawLength）
                            else if (target.AsObject is LuaTable table)
                            {
                                if (table.Metatable is null)
                                {
                                    regs[baseIdx + instruction.A] = new LuaValue(table.RawLength());
                                }
                                else
                                {
                                    if (!TryStartUnaryMetamethodFlat(target, MetaKeys.Len, baseIdx + instruction.A, stopFrameCount, currentPc, out var lenHandled, out var pushed, out var termRes))
                                    {
                                        return termRes!.Value;
                                    }
                                    if (!lenHandled)
                                    {
                                        regs[baseIdx + instruction.A] = new LuaValue(table.RawLength());
                                    }
                                    else
                                    {
                                        regs = _registers;
                                        frame = ref _frames[_frameCount - 1];
                                        if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                                    }
                                }
                            }
                            else
                            {
                                if (!TryStartUnaryMetamethodFlat(target, MetaKeys.Len, baseIdx + instruction.A, stopFrameCount, currentPc, out var otherHandled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!otherHandled)
                                {
                                    return Fault("Attempt to get length of unsupported value.", currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.Concatenate: // R[A] = concat(R[B..C])
                        {
                            var dstIdx = baseIdx + instruction.A;
                            var start = baseIdx + instruction.B;
                            var end = baseIdx + instruction.C;
                            if (end < start)
                            {
                                regs[dstIdx] = new LuaValue(string.Empty);
                                break;
                            }

                            // 出力先が入力範囲外ならアロケーション前に旧一時値を解放（弱参照の GC 妨害を防ぐ）
                            if (dstIdx < start || dstIdx > end)
                            {
                                regs[dstIdx] = LuaValue.Nil;
                            }

                            if (end == start + 1
                                && TryToConcatString(regs[start], out var s1)
                                && TryToConcatString(regs[end], out var s2))
                            {
                                if (ExceedsStringLimit(s1, s2))
                                {
                                    return Fault("resulting string too large (memory protection)", currentPc);
                                }
                                regs[dstIdx] = new LuaValue(LuaUtf8Bytes.Concat(s1, s2));
                                break;
                            }

                            // 高速パス: 全要素が文字列・数値なら一括連結（事前サイズ検証でメモリ爆弾を 0 アロケーション遮断）
                            var allSimple = true;
                            for (var i = start; i <= end; i++)
                            {
                                var v = regs[i];
                                if (v.AsObject is not string && !v.IsNumeric)
                                {
                                    allSimple = false;
                                    break;
                                }
                            }

                            if (allSimple)
                            {
                                long totalBytes = 0;
                                var sb = new StringBuilder();
                                var hasRaw = false;
                                for (var i = start; i <= end; i++)
                                {
                                    TryToConcatString(regs[i], out var part);
                                    totalBytes += LuaUtf8Bytes.GetByteCount(part);
                                    if (totalBytes > MaxStringBytes)
                                    {
                                        return Fault("resulting string too large (memory protection)", currentPc);
                                    }
                                    if (!hasRaw && LuaUtf8Bytes.ContainsRawSurrogateEscape(part)) { hasRaw = true; }
                                    sb.Append(part);
                                }
                                var combined = sb.ToString();
                                if (hasRaw) { combined = LuaUtf8Bytes.FromBytes(LuaUtf8Bytes.GetBytes(combined)); }
                                regs[dstIdx] = new LuaValue(combined);
                            }
                            else
                            {
                                var accSlot = GetSafeCallBase();
                                if (accSlot + 2 > MaxRegisterCount)
                                {
                                    return Fault("Register stack overflow.", currentPc);
                                }
                                EnsureRegisterCapacity(accSlot + 2);
                                _registers[accSlot] = _registers[end];
                                _top = accSlot + 1;

                                if (!TryRunConcatStep(baseIdx + instruction.A, accSlot, start, end - 1, stopFrameCount, currentPc, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }
                    #endregion
                    #region ビット演算命令
                    case OpCode.BitwiseAnd: // R[A] = R[B] & R[C]
                        {
                            var lhsVal = regs[baseIdx + instruction.B];
                            var rhsVal = regs[baseIdx + instruction.C];
                            if (TryToBitwiseInt(lhsVal, out var lhs) && TryToBitwiseInt(rhsVal, out var rhs))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs & rhs);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhsVal, rhsVal, MetaKeys.Band, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    var badReg = !TryToBitwiseInt(lhsVal, out _) ? instruction.B : instruction.C;
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, badReg, "band"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.BitwiseOr:  // R[A] = R[B] | R[C]
                        {
                            var lhsVal = regs[baseIdx + instruction.B];
                            var rhsVal = regs[baseIdx + instruction.C];
                            if (TryToBitwiseInt(lhsVal, out var lhs) && TryToBitwiseInt(rhsVal, out var rhs))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs | rhs);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhsVal, rhsVal, MetaKeys.Bor, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    var badReg = !TryToBitwiseInt(lhsVal, out _) ? instruction.B : instruction.C;
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, badReg, "bor"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.BitwiseXor: // R[A] = R[B] ~ R[C]
                        {
                            var lhsVal = regs[baseIdx + instruction.B];
                            var rhsVal = regs[baseIdx + instruction.C];
                            if (TryToBitwiseInt(lhsVal, out var lhs) && TryToBitwiseInt(rhsVal, out var rhs))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(lhs ^ rhs);
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhsVal, rhsVal, MetaKeys.Bxor, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    var badReg = !TryToBitwiseInt(lhsVal, out _) ? instruction.B : instruction.C;
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, badReg, "bxor"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.BitwiseNot: // R[A] = ~R[B]
                        {
                            var opVal = regs[baseIdx + instruction.B];
                            if (TryToBitwiseInt(opVal, out var val))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(~val);
                            }
                            else
                            {
                                if (!TryStartUnaryMetamethodFlat(opVal, MetaKeys.Bnot, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, instruction.B, "bnot"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.ShiftLeft:  // R[A] = R[B] << R[C]
                        {
                            var lhsVal = regs[baseIdx + instruction.B];
                            var rhsVal = regs[baseIdx + instruction.C];
                            if (TryToBitwiseInt(lhsVal, out var lhs) && TryToBitwiseInt(rhsVal, out var rhs))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(LuaShiftLeft(lhs, rhs));
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhsVal, rhsVal, MetaKeys.Shl, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    var badReg = !TryToBitwiseInt(lhsVal, out _) ? instruction.B : instruction.C;
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, badReg, "shl"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }

                    case OpCode.ShiftRight: // R[A] = R[B] >> R[C]
                        {
                            var lhsVal = regs[baseIdx + instruction.B];
                            var rhsVal = regs[baseIdx + instruction.C];
                            if (TryToBitwiseInt(lhsVal, out var lhs) && TryToBitwiseInt(rhsVal, out var rhs))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(LuaShiftRight(lhs, rhs));
                            }
                            else
                            {
                                if (!TryStartBinaryMetamethodFlat(lhsVal, rhsVal, MetaKeys.Shr, baseIdx + instruction.A, stopFrameCount, currentPc, out var handled, out var pushed, out var termRes))
                                {
                                    return termRes!.Value;
                                }
                                if (!handled)
                                {
                                    var badReg = !TryToBitwiseInt(lhsVal, out _) ? instruction.B : instruction.C;
                                    return Fault(FormatNoIntRepError(code, constants, currentPc, badReg, "shr"), currentPc);
                                }
                                regs = _registers;
                                frame = ref _frames[_frameCount - 1];
                                if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            }
                            break;
                        }
                    #endregion
                    #region クロージャ・Upvalue 命令
                    case OpCode.GetUpvalue: // R[A] = U[B]
                        {
                            var currentClosure = frame.Closure;
                            if (currentClosure is null || (uint)instruction.B >= (uint)currentClosure.Upvalues.Length)
                            {
                                return Fault("Upvalue index out of range (GetUpvalue).", currentPc);
                            }

                            regs[baseIdx + instruction.A] = currentClosure.Upvalues[instruction.B].Get(regs);
                            break;
                        }

                    case OpCode.SetUpvalue: // U[B] = R[A]
                        {
                            var currentClosure = frame.Closure;
                            if (currentClosure is null || (uint)instruction.B >= (uint)currentClosure.Upvalues.Length)
                            {
                                return Fault("Upvalue index out of range (SetUpvalue).", currentPc);
                            }

                            currentClosure.Upvalues[instruction.B].Set(regs, regs[baseIdx + instruction.A]);
                            break;
                        }

                    case OpCode.GetTableUpvalue: // R[A] = U[B][K[C]]
                        {
                            var currentClosure = frame.Closure;
                            if (currentClosure is null || (uint)instruction.B >= (uint)currentClosure.Upvalues.Length)
                            {
                                return Fault("Upvalue index out of range (GetTableUpvalue).", currentPc);
                            }

                            var kIdx = instruction.C;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            var tableVal = currentClosure.Upvalues[instruction.B].Get(regs);
                            var key = constants[kIdx];
                            if (tableVal.AsObject is LuaTable table)
                            {
                                var aIdx = baseIdx + instruction.A;
                                var hit = key.AsObject is string fieldKey
                                    ? table.TryGetStringFieldInto(fieldKey, frame.Prototype.ConstantHashes[kIdx], ref regs[aIdx])
                                    : table.TryRawGetInto(in key, ref regs[aIdx]);
                                if (hit)
                                {
                                    break;
                                }
                            }

                            if (!TryStartIndexMetamethodFlat(tableVal, key, baseIdx + instruction.A, stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.SetTableUpvalue: // U[A][K[B]] = R[C]
                        {
                            var currentClosure = frame.Closure;
                            if (currentClosure is null || (uint)instruction.A >= (uint)currentClosure.Upvalues.Length)
                            {
                                return Fault("Upvalue index out of range (SetTableUpvalue).", currentPc);
                            }

                            var kIdx = instruction.B;
                            if ((uint)kIdx >= (uint)constants.Length)
                            {
                                return Fault("Constant index out of range.", currentPc);
                            }

                            var tableVal = currentClosure.Upvalues[instruction.A].Get(regs);
                            var key = constants[kIdx];
                            var val = regs[baseIdx + instruction.C];
                            if (tableVal.AsObject is LuaTable table)
                            {
                                if (key.AsObject is string fieldKey)
                                {
                                    if (table.TrySetStringField(fieldKey, frame.Prototype.ConstantHashes[kIdx], in val))
                                    {
                                        break;
                                    }
                                }
                                else if (table.TrySetWithMetaCheck(in key, in val, out var invalidKey))
                                {
                                    if (invalidKey)
                                    {
                                        return Fault("Table index is nil or NaN.", currentPc);
                                    }
                                    break;
                                }
                            }

                            if (!TryStartNewIndexMetamethodFlat(in tableVal, in key, in val, stopFrameCount, currentPc, out var pushed, out var termRes))
                            {
                                return termRes!.Value;
                            }
                            regs = _registers;
                            frame = ref _frames[_frameCount - 1];
                            if (pushed) { code = frame.Prototype.Code; constants = frame.Prototype.Constants; baseIdx = frame.BaseIndex; }
                            break;
                        }

                    case OpCode.Closure: // R[A] = new LuaClosure(ChildPrototypes[D], capturedUpvalues)
                        {
                            var protoIdx = instruction.D;
                            var children = frame.Prototype.ChildPrototypes;
                            if ((uint)protoIdx >= (uint)children.Length)
                            {
                                return Fault("Child prototype index out of range.", currentPc);
                            }

                            var childProto = children[protoIdx];
                            var descs = childProto.Upvalues;
                            var parentClosure = frame.Closure;

                            // Lua 5.3 準拠: 全 Upvalue が同一なら直前のキャッシュ済みクロージャをゼロアロケーションで再利用
                            if (childProto.CachedClosure is not null
                                && childProto.CachedClosure.TryGetTarget(out var cached)
                                && cached is not null
                                && MatchesCachedUpvalues(cached, descs, parentClosure, baseIdx))
                            {
                                regs[baseIdx + instruction.A] = new LuaValue(cached);
                                break;
                            }

                            var upvalues = descs.Length == 0
                                ? Array.Empty<LuaUpvalue>()
                                : new LuaUpvalue[descs.Length];

                            for (var i = 0; i < descs.Length; i++)
                            {
                                var desc = descs[i];
                                if (desc.InStack)
                                {
                                    upvalues[i] = CaptureUpvalue(baseIdx + desc.Index);
                                }
                                else if (parentClosure != null && desc.Index < parentClosure.Upvalues.Length)
                                {
                                    upvalues[i] = parentClosure.Upvalues[desc.Index];
                                }
                                else
                                {
                                    return Fault("Invalid parent upvalue reference in Closure.", currentPc);
                                }
                            }

                            var newClosure = new LuaClosure(childProto, upvalues);
                            childProto.CachedClosure = new WeakReference<LuaClosure>(newClosure);
                            regs[baseIdx + instruction.A] = new LuaValue(newClosure);
                            break;
                        }

                    case OpCode.CloseUpvalues: // スタック位置 >= base + A の Open Upvalue をすべて Close
                        if (_openUpvalues.Count > 0)
                        {
                            CloseUpvaluesFrom(baseIdx + instruction.A, regs);
                        }
                        break;
                    #endregion
                    #region エンジン・OS 命令 (SystemCall)
                    case OpCode.SystemCall: // A: 引数/戻り値先頭, B: 引数数, C: SyscallId
                        {
                            var syscallId = (byte)instruction.C;
                            var handler = SyscallHandler;
                            if (handler is null)
                            {
                                return Fault($"No syscall handler registered for syscall 0x{syscallId:X2}.", currentPc);
                            }

                            var argBase = baseIdx + instruction.A;
                            var argCount = instruction.B;
                            var ctx = new LuaCallContext(this);
                            var sysArgs = new ReadOnlySpan<LuaValue>(regs, argBase, argCount);
                            var sysRes = handler.Invoke(syscallId, ref ctx, sysArgs);

                            if (sysRes.Kind == NativeCallResultKind.Error)
                            {
                                return Fault(sysRes.ErrorObject, currentPc);
                            }

                            if (sysRes.Kind == NativeCallResultKind.Yield)
                            {
                                if (stopFrameCount > 0)
                                {
                                    return Fault("Attempt to yield across a metamethod/C-call boundary.", currentPc);
                                }
                                _yieldCount = sysRes.Count;
                                _pendingResumeBase = argBase;
                                _pendingResumeExpected = -1;
                                _pendingResumeCompletesRoot = false;
                                Status = VmStatus.Suspended;
                                return VmResult.Suspended(sysRes.Count);
                            }

                            if (sysRes.Count == 0)
                            {
                                regs[argBase] = LuaValue.Nil;
                            }
                            else
                            {
                                WriteValuesToRegisters(argBase, expected: -1, new ReadOnlySpan<LuaValue>(_nativeResults, 0, sysRes.Count));
                                regs = _registers;
                            }
                            break;
                        }
                    #endregion
                    default:
                        return Fault($"Unsupported or unknown opcode: 0x{(byte)instruction.Op:X2}.", currentPc);
                }
            }
        }

        /// <summary>
        /// 指定コールスタック深さ（1 = 現在の Lua 関数、2 = 呼び出し元 ...）の実行情報を返す診断用ホスト API。
        /// </summary>
        public bool TryGetStackFrameInfo(int level, out LuaPrototype? prototype, out int currentPc, out int currentLine)
        {
            if (level <= 0)
            {
                prototype = null;
                currentPc = -1;
                currentLine = -1;
                return false;
            }

            var seen = 0;
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                ref var frame = ref _frames[i];
                if (frame.Prototype is null) { continue; }
                seen++;
                if (seen == level)
                {
                    prototype = frame.Prototype;
                    var pc = frame.Pc > 0 ? frame.Pc - 1 : 0;
                    currentPc = pc;
                    currentLine = frame.Prototype.GetLine(pc);
                    return true;
                }
            }

            prototype = null;
            currentPc = -1;
            currentLine = -1;
            return false;
        }

        /// <summary>
        /// ホスト側から Upvalue の現在値を読み取る（Open Upvalue は VM レジスタから解決）。
        /// </summary>
        public LuaValue ReadUpvalue(LuaUpvalue upvalue)
            => upvalue.Get(_registers);

        /// <summary>
        /// ホスト側から Upvalue へ値を書き込む（Open Upvalue は VM レジスタへ反映）。
        /// </summary>
        public void WriteUpvalue(LuaUpvalue upvalue, LuaValue value)
            => upvalue.Set(_registers, value);

        /// <summary>
        /// 指定コールスタック深さ（1 = 現在の Lua 関数）の呼び出し元命令から関数名を推定する診断用ホスト API。
        /// </summary>
        public bool TryGetStackFrameCallName(int level, out string? name)
        {
            name = null;
            if (level <= 0) { return false; }

            var seen = 0;
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                ref var frame = ref _frames[i];
                if (frame.Prototype is null) { continue; }
                seen++;
                if (seen == level + 1)
                {
                    var callerCode = frame.Prototype.Code;
                    var callerConsts = frame.Prototype.Constants;
                    var callPc = frame.Pc > 0 ? frame.Pc - 1 : 0;
                    if ((uint)callPc >= (uint)callerCode.Length) { return false; }

                    var callInst = callerCode[callPc];
                    if (callInst.Op == OpCode.SetTable || callInst.Op == OpCode.SetField || callInst.Op == OpCode.SetTableUpvalue)
                    {
                        name = "__newindex";
                        return true;
                    }
                    if (callInst.Op == OpCode.GetTable || callInst.Op == OpCode.GetField || callInst.Op == OpCode.GetTableUpvalue || callInst.Op == OpCode.GetSelf)
                    {
                        name = "__index";
                        return true;
                    }
                    if (callInst.Op != OpCode.Call && callInst.Op != OpCode.TailCall) { return false; }

                    var funcReg = callInst.A;
                    var limit = Math.Max(0, callPc - 16);
                    for (var pc = callPc - 1; pc >= limit; pc--)
                    {
                        var inst = callerCode[pc];
                        if (inst.A != funcReg) { continue; }
                        if ((inst.Op == OpCode.GetTableUpvalue || inst.Op == OpCode.GetField || inst.Op == OpCode.GetSelf)
                            && (uint)inst.C < (uint)callerConsts.Length
                            && callerConsts[inst.C].AsObject is string fnName)
                        {
                            name = fnName;
                            return true;
                        }
                        break;
                    }
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// 指定コールスタック深さ（1 = 現在の Lua 関数）の "source:line: " 接頭辞を生成する。
        /// </summary>
        internal string FormatWhere(int level)
        {
            if (level <= 0) { return string.Empty; }
            if (!TryGetStackFrameInfo(level, out var proto, out _, out var line) || proto is null)
            {
                return string.Empty;
            }

            if (line < 0) { return "?: -1: ".Replace(" ", ""); }
            return $"{FormatShortSource(proto.SourceName)}:{line}: ";
        }

        /// <summary>
        /// Lua 5.3 準拠のコールスタックトレース文字列を生成する（ホスト診断・debug.traceback 用）。
        /// </summary>
        public string FormatTraceback(string? message = null, int level = 1)
        {
            var sb = new StringBuilder();
            if (message is not null)
            {
                sb.Append(message).Append('\n');
            }
            sb.Append("stack traceback:");

            var totalFrames = 0;
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                if (_frames[i].Prototype is not null) { totalFrames++; }
            }

            var seen = 0;
            var printed = 0;
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                ref var frame = ref _frames[i];
                if (frame.Prototype is null) { continue; }
                seen++;
                if (seen < level) { continue; }

                // スタックが深すぎる場合は本家 Lua 同様（先頭 10 ＋ 末尾 11）へ省略
                var remaining = totalFrames - seen;
                if (printed == 10 && remaining > 11)
                {
                    sb.Append("\n\t...");
                    continue;
                }
                if (printed >= 10 && remaining >= 11)
                {
                    continue;
                }

                var pc = frame.Pc > 0 ? frame.Pc - 1 : 0;
                var line = frame.Prototype.GetLine(pc);
                var src = FormatShortSource(frame.Prototype.SourceName);
                sb.Append("\n\t").Append(src).Append(':');
                if (line > 0) { sb.Append(line).Append(':'); }
                sb.Append(" in ");
                if (frame.Prototype.LineDefined == 0)
                {
                    sb.Append("main chunk");
                }
                else if (TryGetStackFrameCallName(seen, out var callName) && callName is not null)
                {
                    sb.Append("function '").Append(callName).Append('\'');
                }
                else
                {
                    sb.Append("function <").Append(src).Append(':').Append(frame.Prototype.LineDefined).Append('>');
                }
                printed++;
            }

            return sb.ToString();
        }

        internal static string FormatShortSource(string? source)
        {
            if (string.IsNullOrEmpty(source)) { return "[string \"\"]"; }
            if (source[0] == '=')
            {
                return source.Length > 60 ? source.Substring(1, 59) : source.Substring(1);
            }
            if (source[0] == '@')
            {
                var path = source.Substring(1);
                return path.Length > 59 ? "..." + path.Substring(path.Length - 56) : path;
            }
            if (source.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) && source.Length <= 59)
            {
                return source;
            }

            var nl = source.IndexOfAny(new[] { '\r', '\n' });
            const int maxLen = 45;
            if (nl >= 0)
            {
                var take = Math.Min(nl, maxLen);
                return $"[string \"{source.Substring(0, take)}...\"]";
            }
            if (source.Length > maxLen)
            {
                return $"[string \"{source.Substring(0, maxLen)}...\"]";
            }
            return $"[string \"{source}\"]";
        }

        internal string FormatIndexError(LuaValue target, int currentPc)
        {
            var typeName = target.Type switch
            {
                LuaType.Nil => "nil",
                LuaType.Boolean => "boolean",
                LuaType.Integer or LuaType.Number => "number",
                LuaType.String => "string",
                LuaType.Function => "function",
                LuaType.Thread => "thread",
                _ => "non-table",
            };

            if (currentPc >= 0 && _frameCount > 0)
            {
                ref var frame = ref _frames[_frameCount - 1];
                if (frame.Prototype is not null && (uint)currentPc < (uint)frame.Prototype.Code.Length)
                {
                    var code = frame.Prototype.Code;
                    var consts = frame.Prototype.Constants;
                    var curInst = code[currentPc];
                    int targetReg = curInst.Op switch
                    {
                        OpCode.GetTable or OpCode.GetField or OpCode.GetSelf => curInst.B,
                        OpCode.SetTable or OpCode.SetField => curInst.A,
                        _ => -1,
                    };

                    if (targetReg >= 0)
                    {
                        var limit = Math.Max(0, currentPc - 8);
                        for (var pc = currentPc - 1; pc >= limit; pc--)
                        {
                            var inst = code[pc];
                            if (inst.Op == OpCode.GetTableUpvalue && inst.A == targetReg
                                && (uint)inst.C < (uint)consts.Length && consts[inst.C].AsObject is string gName)
                            {
                                return $"attempt to index a {typeName} value (global '{gName}')";
                            }
                            if (inst.Op == OpCode.GetField && inst.A == targetReg
                                && (uint)inst.C < (uint)consts.Length && consts[inst.C].AsObject is string fName)
                            {
                                return $"attempt to index a {typeName} value (field '{fName}')";
                            }
                            if (inst.Op == OpCode.GetTable && inst.A == targetReg && pc >= 2)
                            {
                                var keyReg = inst.C;
                                for (var kpc = pc - 1; kpc >= Math.Max(0, pc - 3); kpc--)
                                {
                                    if (code[kpc].Op == OpCode.LoadConstant && code[kpc].A == keyReg
                                        && (uint)code[kpc].D < (uint)consts.Length && consts[code[kpc].D].AsObject is string bigGlobal)
                                    {
                                        return $"attempt to index a {typeName} value (global '{bigGlobal}')";
                                    }
                                    if (code[kpc].Op == OpCode.LoadConstantExtra && code[kpc].A == keyReg && kpc + 1 < code.Length)
                                    {
                                        var kIdx = code[kpc + 1].Ax;
                                        if ((uint)kIdx < (uint)consts.Length && consts[kIdx].AsObject is string bigGlobal2)
                                        {
                                            return $"attempt to index a {typeName} value (global '{bigGlobal2}')";
                                        }
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
            }

            return $"attempt to index a {typeName} value";
        }

        /// <summary>
        /// VMの実行中にエラーが発生した場合に呼び出される.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        VmResult Fault(string message, int pc)
        {
            var finalMsg = pc >= 0 && !HasWherePrefix(message)
                ? FormatWhere(1) + message
                : message;
            _lastErrorObject = new LuaValue(finalMsg);
            Status = VmStatus.Faulted;
            return VmResult.Faulted(finalMsg, pc);
        }

        static bool HasWherePrefix(string msg)
        {
            if (string.IsNullOrEmpty(msg)) { return false; }
            var colon1 = msg.IndexOf(':');
            if (colon1 <= 0 || colon1 + 2 >= msg.Length) { return false; }
            var colon2 = msg.IndexOf(':', colon1 + 1);
            if (colon2 <= colon1 + 1) { return false; }
            var p = colon1 + 1;
            if (msg[p] == '-') { p++; }
            if (p >= colon2) { return false; }
            for (; p < colon2; p++)
            {
                if (msg[p] < '0' || msg[p] > '9') { return false; }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        VmResult Fault(LuaValue errorObject, int pc)
        {
            _lastErrorObject = errorObject;
            Status = VmStatus.Faulted;
            return VmResult.Faulted(errorObject, pc);
        }

        // キャッシュ済みクロージャの Upvalue 群が現在の捕捉対象と完全に一致するか判定（Lua 5.3 getcached 相当）
        bool MatchesCachedUpvalues(LuaClosure cached, UpvalueDesc[] descs, LuaClosure? parentClosure, int baseIdx)
        {
            var cachedUpvals = cached.Upvalues;
            if (cachedUpvals.Length != descs.Length) { return false; }

            for (var i = 0; i < descs.Length; i++)
            {
                var desc = descs[i];
                var cur = cachedUpvals[i];
                if (desc.InStack)
                {
                    if (!cur.IsOpen || cur.StackIndex != baseIdx + desc.Index || !ReferenceEquals(cur.OwnerVm, this))
                    {
                        return false;
                    }
                }
                else
                {
                    if (parentClosure is null || desc.Index >= parentClosure.Upvalues.Length
                        || !ReferenceEquals(cur, parentClosure.Upvalues[desc.Index]))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // 同一スタック位置を指す Open Upvalue が既にあれば共有し、StackIndex 昇順を維持して登録する
        LuaUpvalue CaptureUpvalue(int absStackIndex)
        {
            var i = _openUpvalues.Count - 1;
            for (; i >= 0; i--)
            {
                var uv = _openUpvalues[i];
                if (uv.StackIndex == absStackIndex)
                {
                    return uv;
                }
                if (uv.StackIndex < absStackIndex)
                {
                    break;
                }
            }

            var created = new LuaUpvalue(this, absStackIndex);
            var insertIdx = i + 1;
            if (insertIdx == _openUpvalues.Count)
            {
                _openUpvalues.Add(created);
            }
            else
            {
                _openUpvalues.Insert(insertIdx, created);
            }
            return created;
        }

        // StackIndex 昇順を活用し、末尾から O(1)/件で対象 Open Upvalue をすべて Close・削除する
        void CloseUpvaluesFrom(int minAbsStackIndex, LuaValue[] regs)
        {
            var i = _openUpvalues.Count - 1;
            while (i >= 0)
            {
                var uv = _openUpvalues[i];
                if (uv.StackIndex < minAbsStackIndex)
                {
                    break;
                }
                uv.Close(regs);
                _openUpvalues.RemoveAt(i);
                i--;
            }
        }

        // ビット演算の整数化失敗時エラー整形（直前の GetField 等から変数・フィールド名を復元）
        static string FormatNoIntRepError(Instruction[] code, LuaValue[] constants, int currentPc, int targetReg, string opName)
        {
            for (var pc = currentPc - 1; pc >= 0 && pc >= currentPc - 4; pc--)
            {
                var prev = code[pc];
                if (prev.A != targetReg) { continue; }
                if (prev.Op == OpCode.GetField && (uint)prev.C < (uint)constants.Length && constants[prev.C].AsObject is string fieldName)
                {
                    return $"number (field '{fieldName}') has no integer representation ({opName}).";
                }
                if (prev.Op == OpCode.GetTableUpvalue && (uint)prev.C < (uint)constants.Length && constants[prev.C].AsObject is string globalName)
                {
                    return $"number (global '{globalName}') has no integer representation ({opName}).";
                }
                break;
            }

            return $"number has no integer representation ({opName}).";
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryToBitwiseInt(LuaValue val, out long result)
        {
            if (val.IsInteger)
            {
                result = val.AsInteger;
                return true;
            }

            // Lua 5.5: 小数部のない Number（例: 5.0）のみ整数へ変換してビット演算を許可
            if (val.IsNumber)
            {
                var d = val.AsNumber;
                if (!double.IsNaN(d) && !double.IsInfinity(d)
                    && d >= -9223372036854775808.0 && d < 9223372036854775808.0
                    && Math.Truncate(d) == d)
                {
                    result = (long)d;
                    return true;
                }
            }

            result = 0;
            return false;
        }

        // Lua 5.5 準拠: 論理シフト・負数シフトは逆方向・64bit以上は0
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long LuaShiftLeft(long x, long y)
        {
            if (y < 0)
            {
                return y <= -64 ? 0L : (long)((ulong)x >> (int)(-y));
            }
            return y >= 64 ? 0L : (long)((ulong)x << (int)y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long LuaShiftRight(long x, long y)
        {
            if (y < 0)
            {
                return y <= -64 ? 0L : (long)((ulong)x << (int)(-y));
            }
            return y >= 64 ? 0L : (long)((ulong)x >> (int)y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryToConcatString(LuaValue val, out string text)
        {
            if (val.AsObject is string s)
            {
                text = s;
                return true;
            }

            if (val.IsInteger || val.IsNumber)
            {
                text = val.ToString();
                return true;
            }

            text = string.Empty;
            return false;
        }

        /// <summary>
        /// 現在のレジスタ配列の容量が、指定された必要容量を満たすように拡張する（高速パスインライン＋伸長はコールドパス分離）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void EnsureRegisterCapacity(int required)
        {
            if (required > _registers.Length)
            {
                GrowRegisters(required);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void GrowRegisters(int required)
        {
            long newSize = _registers.Length;
            while (newSize < required) { newSize *= 2L; }
            if (newSize > MaxRegisterCount) { newSize = Math.Max(MaxRegisterCount, required); }
            Array.Resize(ref _registers, (int)newSize);
        }

        /// <summary>
        /// 現在のフレーム配列の容量が、指定された必要容量を満たすように拡張する（高速パスインライン＋伸長はコールドパス分離）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void EnsureFrameCapacity(int required)
        {
            if (required > _frames.Length)
            {
                GrowFrames(required);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void GrowFrames(int required)
        {
            long newSize = _frames.Length;
            while (newSize < required) { newSize *= 2L; }
            Array.Resize(ref _frames, (int)newSize);
        }

        /// <summary>
        /// integer / integer
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long LuaFloorDivInt(long a, long b)
        {
            if (a == long.MinValue && b == -1) { return long.MinValue; }

            var q = a / b;
            var r = a % b;
            if (r != 0 && ((a ^ b) < 0)) { q--; }

            return q;
        }

        /// <summary>
        /// integer % integer
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long LuaModuloInt(long a, long b)
        {
            if (a == long.MinValue && b == -1) { return 0; }

            var r = a % b;
            if (r != 0 && ((a ^ b) < 0)) { r += b; }

            return r;
        }

        /// <summary>
        /// double % double
        /// Luaのmod演算は、C#の%演算とは異なり、結果の符号が除数と同じになるように調整される.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static double LuaModuloDouble(double a, double b)
        {
            var r = a % b;
            if (r != 0.0 && ((r < 0.0) != (b < 0.0))) { r += b; }

            return r;
        }

        /// <summary>
        /// &lt; 
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryLuaLessThan(LuaValue lhs, LuaValue rhs, out bool result)
        {
            // integer, integer
            if (lhs.IsInteger && rhs.IsInteger)
            {
                result = lhs.AsInteger < rhs.AsInteger;
                return true;
            }

            // number, number
            if (lhs.IsNumber && rhs.IsNumber)
            {
                result = lhs.AsNumber < rhs.AsNumber;
                return true;
            }

            // integer, number
            if (lhs.IsInteger && rhs.IsNumber)
            {
                result = LuaValue.IntegerLessThanDouble(lhs.AsInteger, rhs.AsNumber);
                return true;
            }

            // number, integer
            if (lhs.IsNumber && rhs.IsInteger)
            {
                result = LuaValue.DoubleLessThanInteger(lhs.AsNumber, rhs.AsInteger);
                return true;
            }

            // string, string
            if (lhs.AsObject is string s1 && rhs.AsObject is string s2)
            {
                result = LuaUtf8Bytes.CompareOrdinalBytes(s1, s2) < 0;
                return true;
            }

            result = false;
            return false;
        }

        /// <summary>
        /// 
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryLuaLessThanOrEqual(LuaValue lhs, LuaValue rhs, out bool result)
        {
            if (lhs.IsInteger && rhs.IsInteger)
            {
                result = lhs.AsInteger <= rhs.AsInteger;
                return true;
            }

            if (lhs.IsNumber && rhs.IsNumber)
            {
                result = lhs.AsNumber <= rhs.AsNumber;
                return true;
            }

            if (lhs.IsInteger && rhs.IsNumber)
            {
                result = !double.IsNaN(rhs.AsNumber) && !LuaValue.DoubleLessThanInteger(rhs.AsNumber, lhs.AsInteger);
                return true;
            }

            if (lhs.IsNumber && rhs.IsInteger)
            {
                result = !double.IsNaN(lhs.AsNumber) && !LuaValue.IntegerLessThanDouble(rhs.AsInteger, lhs.AsNumber);
                return true;
            }

            if (lhs.AsObject is string s1 && rhs.AsObject is string s2)
            {
                result = LuaUtf8Bytes.CompareOrdinalBytes(s1, s2) <= 0;
                return true;
            }

            result = false;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ExceedsStringLimit(string a, string b)
        {
            var quickChars = (long)a.Length + b.Length;
            if (quickChars > MaxStringBytes) { return true; }
            if (quickChars * 3 <= MaxStringBytes) { return false; }
            return (long)LuaUtf8Bytes.GetByteCount(a) + LuaUtf8Bytes.GetByteCount(b) > MaxStringBytes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryCoerceForNumber(LuaValue value, out LuaValue result)
        {
            if (value.IsNumeric)
            {
                result = value;
                return true;
            }

            if (value.AsObject is string s && LuaNumberParser.TryParseLuaNumber(s, out var parsed))
            {
                result = parsed;
                return true;
            }

            result = default;
            return false;
        }
    }
}
