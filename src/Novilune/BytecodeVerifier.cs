using System;
using System.IO;

namespace Novilune
{
    /// <summary>
    /// ロード時バイトコード静的検証器（<see cref="BytecodeVerifier"/>）。
    /// 改ざん・細工された <c>.nlc</c> バイナリによるレジスタ範囲外アクセス・不正ジャンプ・
    /// 未定義オペコード・定数／Upvalue 範囲外参照を実行前に O(N) で完全遮断する（IL2CPP 安全性保証）。
    /// </summary>
    public static class BytecodeVerifier
    {
        const int MaxNestingDepth = 128;

        /// <summary>
        /// <see cref="LuaPrototype"/> および全子プロトタイプの命令列を検証する。
        /// 不正を検出した場合は <see cref="InvalidDataException"/> を送出する。
        /// </summary>
        public static void Verify(LuaPrototype prototype)
        {
            if (prototype is null)
            {
                throw new ArgumentNullException(nameof(prototype));
            }

            VerifyPrototype(prototype, depth: 0);
        }

        /// <summary>
        /// 検証成否を bool とエラーメッセージで返す例外なし版。
        /// </summary>
        public static bool TryVerify(LuaPrototype prototype, out string? errorMessage)
        {
            try
            {
                Verify(prototype);
                errorMessage = null;
                return true;
            }
            catch (InvalidDataException ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        static void VerifyPrototype(LuaPrototype proto, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                throw new InvalidDataException("Bytecode verification failed: prototype nesting depth exceeds limit.");
            }

            var code = proto.Code;
            var constCount = proto.Constants.Length;
            var upvalCount = proto.Upvalues.Length;
            var childCount = proto.ChildPrototypes.Length;
            var maxStack = (int)proto.MaxStackSize;

            if (code.Length == 0)
            {
                throw new InvalidDataException("Bytecode verification failed: empty instruction stream.");
            }

            if (proto.NumParams > maxStack)
            {
                throw new InvalidDataException($"Bytecode verification failed: NumParams ({proto.NumParams}) exceeds MaxStackSize ({maxStack}).");
            }

            for (var pc = 0; pc < code.Length; pc++)
            {
                var inst = code[pc];
                switch (inst.Op)
                {
                    case OpCode.NoOperation:
                    case OpCode.ExtraArg:
                        break;

                    case OpCode.Move:
                    case OpCode.Negate:
                    case OpCode.Not:
                    case OpCode.Length:
                    case OpCode.BitwiseNot:
                    case OpCode.AddImmediateInt:
                    case OpCode.SubtractImmediateInt:
                    case OpCode.MultiplyImmediateInt:
                    case OpCode.LessThanImmediateInt:
                    case OpCode.LessThanOrEqualImmediateInt:
                    case OpCode.EqualImmediateInt:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.B, maxStack, pc, inst.Op);
                        break;

                    case OpCode.AddImmediateNumber:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.B, maxStack, pc, inst.Op);
                        CheckConst(inst.C, constCount, pc, inst.Op);
                        break;

                    case OpCode.LoadNil:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.A + inst.B, maxStack, pc, inst.Op);
                        break;

                    case OpCode.LoadBoolean:
                    case OpCode.LoadInteger:
                    case OpCode.LoadVarargTable:
                    case OpCode.NewTable:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        break;

                    case OpCode.LoadConstant:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckConst(inst.D, constCount, pc, inst.Op);
                        break;

                    case OpCode.LoadConstantExtra:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (pc + 1 >= code.Length || code[pc + 1].Op != OpCode.ExtraArg)
                        {
                            throw new InvalidDataException($"Bytecode verification failed at pc={pc}: LoadConstantExtra missing trailing ExtraArg.");
                        }
                        CheckConst(code[pc + 1].Ax, constCount, pc, inst.Op);
                        pc++;
                        break;

                    case OpCode.LoadVariableArguments:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (inst.B > 1)
                        {
                            CheckReg(inst.A + inst.B - 2, maxStack, pc, inst.Op);
                        }
                        break;

                    case OpCode.GetUpvalue:
                    case OpCode.SetUpvalue:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckUpval(inst.B, upvalCount, pc, inst.Op);
                        break;

                    case OpCode.GetTableUpvalue:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckUpval(inst.B, upvalCount, pc, inst.Op);
                        CheckConst(inst.C, constCount, pc, inst.Op);
                        break;

                    case OpCode.SetTableUpvalue:
                        CheckUpval(inst.A, upvalCount, pc, inst.Op);
                        CheckConst(inst.B, constCount, pc, inst.Op);
                        CheckReg(inst.C, maxStack, pc, inst.Op);
                        break;

                    case OpCode.GetTable:
                    case OpCode.SetTable:
                    case OpCode.Add:
                    case OpCode.Subtract:
                    case OpCode.Multiply:
                    case OpCode.Divide:
                    case OpCode.FloorDivide:
                    case OpCode.Modulo:
                    case OpCode.Power:
                    case OpCode.Concatenate:
                    case OpCode.Equal:
                    case OpCode.NotEqual:
                    case OpCode.LessThan:
                    case OpCode.LessThanOrEqual:
                    case OpCode.BitwiseAnd:
                    case OpCode.BitwiseOr:
                    case OpCode.BitwiseXor:
                    case OpCode.ShiftLeft:
                    case OpCode.ShiftRight:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.B, maxStack, pc, inst.Op);
                        CheckReg(inst.C, maxStack, pc, inst.Op);
                        break;

                    case OpCode.GetField:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.B, maxStack, pc, inst.Op);
                        CheckConst(inst.C, constCount, pc, inst.Op);
                        break;

                    case OpCode.SetField:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckConst(inst.B, constCount, pc, inst.Op);
                        CheckReg(inst.C, maxStack, pc, inst.Op);
                        break;

                    case OpCode.GetSelf:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckReg(inst.A + 1, maxStack, pc, inst.Op);
                        CheckReg(inst.B, maxStack, pc, inst.Op);
                        CheckConst(inst.C, constCount, pc, inst.Op);
                        break;

                    case OpCode.SetList:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (inst.B > 0)
                        {
                            CheckReg(inst.A + inst.B, maxStack, pc, inst.Op);
                        }
                        if (inst.C == byte.MaxValue)
                        {
                            if (pc + 1 >= code.Length || code[pc + 1].Op != OpCode.ExtraArg)
                            {
                                throw new InvalidDataException($"Bytecode verification failed at pc={pc}: SetList(C=255) missing trailing ExtraArg.");
                            }
                            pc++;
                        }
                        break;

                    case OpCode.Jump:
                        CheckJump(pc + 1 + inst.SignedD, code.Length, pc, inst.Op);
                        break;

                    case OpCode.JumpIfFalse:
                    case OpCode.JumpIfTrue:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        CheckJump(pc + 1 + inst.SignedD, code.Length, pc, inst.Op);
                        break;

                    case OpCode.Call:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (inst.B > 1)
                        {
                            CheckReg(inst.A + inst.B - 1, maxStack, pc, inst.Op);
                        }
                        if (inst.C > 1)
                        {
                            CheckReg(inst.A + inst.C - 2, maxStack, pc, inst.Op);
                        }
                        break;

                    case OpCode.TailCall:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (inst.B > 1)
                        {
                            CheckReg(inst.A + inst.B - 1, maxStack, pc, inst.Op);
                        }
                        break;

                    case OpCode.Return:
                        if (inst.B == 0)
                        {
                            CheckReg(inst.A, maxStack, pc, inst.Op);
                        }
                        else if (inst.B > 1)
                        {
                            CheckReg(inst.A, maxStack, pc, inst.Op);
                            CheckReg(inst.A + inst.B - 2, maxStack, pc, inst.Op);
                        }
                        break;

                    case OpCode.Closure:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if ((uint)inst.D >= (uint)childCount)
                        {
                            throw new InvalidDataException($"Bytecode verification failed at pc={pc}: Closure prototype index {inst.D} out of range (0..{childCount - 1}).");
                        }
                        break;

                    case OpCode.CloseUpvalues:
                        if (inst.A > maxStack)
                        {
                            throw new InvalidDataException($"Bytecode verification failed at pc={pc}: CloseUpvalues base register {inst.A} exceeds MaxStackSize ({maxStack}).");
                        }
                        break;

                    case OpCode.NumericForPrepare:
                    case OpCode.NumericForLoop:
                        CheckReg(inst.A + 3, maxStack, pc, inst.Op);
                        CheckJump(pc + 1 + inst.SignedD, code.Length, pc, inst.Op);
                        break;

                    case OpCode.GenericForCall:
                        CheckReg(inst.A + 2, maxStack, pc, inst.Op);
                        if (inst.C > 0)
                        {
                            CheckReg(inst.A + 2 + inst.C, maxStack, pc, inst.Op);
                        }
                        break;

                    case OpCode.GenericForLoop:
                        CheckReg(inst.A + 3, maxStack, pc, inst.Op);
                        CheckJump(pc + 1 + inst.SignedD, code.Length, pc, inst.Op);
                        break;

                    case OpCode.SystemCall:
                        CheckReg(inst.A, maxStack, pc, inst.Op);
                        if (inst.B > 0)
                        {
                            CheckReg(inst.A + inst.B - 1, maxStack, pc, inst.Op);
                        }
                        break;

                    default:
                        throw new InvalidDataException($"Bytecode verification failed at pc={pc}: unknown or disallowed opcode 0x{(byte)inst.Op:X2}.");
                }
            }

            // 末尾到達時の配列外フェッチを防ぐため最終命令は Return / TailCall / Jump のいずれかであることを保証
            var lastOp = code[code.Length - 1].Op;
            if (lastOp != OpCode.Return && lastOp != OpCode.TailCall && lastOp != OpCode.Jump)
            {
                throw new InvalidDataException($"Bytecode verification failed: code does not terminate safely (last opcode is {lastOp}).");
            }

            for (var i = 0; i < childCount; i++)
            {
                VerifyPrototype(proto.ChildPrototypes[i], depth + 1);
            }
        }

        static void CheckReg(int reg, int maxStack, int pc, OpCode op)
        {
            if ((uint)reg >= (uint)maxStack)
            {
                throw new InvalidDataException($"Bytecode verification failed at pc={pc} ({op}): register R[{reg}] exceeds MaxStackSize ({maxStack}).");
            }
        }

        static void CheckConst(int index, int count, int pc, OpCode op)
        {
            if ((uint)index >= (uint)count)
            {
                throw new InvalidDataException($"Bytecode verification failed at pc={pc} ({op}): constant index K[{index}] out of range (count={count}).");
            }
        }

        static void CheckUpval(int index, int count, int pc, OpCode op)
        {
            if ((uint)index >= (uint)count)
            {
                throw new InvalidDataException($"Bytecode verification failed at pc={pc} ({op}): upvalue index U[{index}] out of range (count={count}).");
            }
        }

        static void CheckJump(int targetPc, int codeLength, int pc, OpCode op)
        {
            if ((uint)targetPc >= (uint)codeLength)
            {
                throw new InvalidDataException($"Bytecode verification failed at pc={pc} ({op}): jump target {targetPc} out of range (0..{codeLength - 1}).");
            }
        }
    }
}
