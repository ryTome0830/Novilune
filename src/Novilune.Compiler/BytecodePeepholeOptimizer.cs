using System.Collections.Generic;

namespace Novilune.Compiler
{
    /// <summary>
    /// 最適化 Level 2 向けのバイトコード Peephole 最適化器（新規 OpCode 一切追加なし）。
    /// - ジャンプチェイン短絡（Jump / JumpIfFalse / JumpIfTrue -> Jump の直接飛び先化）
    /// - CFG 到達性解析による到達不能命令除去（if/else 両辺 return 後の死んだ Jump や重複末尾 Return 等）
    /// - NoOperation（未使用 goto Close スロット）・自己 Move（Move Ra, Ra）・空ジャンプ（Jump +0）除去
    /// - ExtraArg ペアの原子的保持と全ジャンプオフセット・LineInfo の厳密再計算
    /// </summary>
    static class BytecodePeepholeOptimizer
    {
        public static void Optimize(List<Instruction> code, List<int> lineInfo)
        {
            var count = code.Count;
            if (count <= 1)
            {
                return;
            }

            // 1. ExtraArg 付属スロットを識別（直前命令と不可分ペアとして扱う）
            var isExtraArg = new bool[count];
            for (var i = 1; i < count; i++)
            {
                if (code[i].Op == OpCode.ExtraArg
                    && (code[i - 1].Op == OpCode.LoadConstantExtra
                        || (code[i - 1].Op == OpCode.SetList && code[i - 1].C == 0)))
                {
                    isExtraArg[i] = true;
                }
            }

            // 2. ジャンプチェイン短絡（Jump / JumpIfFalse / JumpIfTrue が無条件 Jump を指していれば最終先へ直結）
            for (var i = 0; i < count; i++)
            {
                if (isExtraArg[i]) { continue; }
                var inst = code[i];
                var op = inst.Op;
                if (op != OpCode.Jump && op != OpCode.JumpIfFalse && op != OpCode.JumpIfTrue)
                {
                    continue;
                }

                var target = i + 1 + inst.SignedD;
                var finalTarget = target;
                for (var hops = 0; hops < 32; hops++)
                {
                    if ((uint)finalTarget >= (uint)count || isExtraArg[finalTarget])
                    {
                        break;
                    }
                    var tInst = code[finalTarget];
                    if (tInst.Op != OpCode.Jump)
                    {
                        break;
                    }
                    var nextTarget = finalTarget + 1 + tInst.SignedD;
                    if (nextTarget == finalTarget)
                    {
                        // 無限自己ループ（while true do end）は維持
                        break;
                    }
                    finalTarget = nextTarget;
                }

                if (finalTarget != target)
                {
                    var newOffset = finalTarget - (i + 1);
                    if (newOffset >= short.MinValue && newOffset <= short.MaxValue)
                    {
                        code[i] = Instruction.SignedAD(op, (byte)inst.A, (short)newOffset);
                    }
                }
            }

            // 3. CFG 到達性 BFS（pc = 0 から到達可能な命令のみマーク）
            var reachable = new bool[count];
            var queue = new int[count];
            var qHead = 0;
            var qTail = 0;

            reachable[0] = true;
            queue[qTail++] = 0;

            while (qHead < qTail)
            {
                var pc = queue[qHead++];
                var inst = code[pc];
                var op = inst.Op;

                // ExtraArg 付属命令は次命令とペアで到達扱い
                var nextPc = pc + 1;
                if (nextPc < count && isExtraArg[nextPc])
                {
                    reachable[nextPc] = true;
                    nextPc++;
                }

                switch (op)
                {
                    case OpCode.Return:
                    case OpCode.TailCall:
                        break;

                    case OpCode.Jump:
                        {
                            var dst = pc + 1 + inst.SignedD;
                            if ((uint)dst < (uint)count && !reachable[dst])
                            {
                                reachable[dst] = true;
                                queue[qTail++] = dst;
                            }
                            break;
                        }

                    case OpCode.JumpIfFalse:
                    case OpCode.JumpIfTrue:
                    case OpCode.NumericForPrepare:
                    case OpCode.NumericForLoop:
                    case OpCode.GenericForLoop:
                        {
                            if (nextPc < count && !reachable[nextPc])
                            {
                                reachable[nextPc] = true;
                                queue[qTail++] = nextPc;
                            }
                            var dst = pc + 1 + inst.SignedD;
                            if ((uint)dst < (uint)count && !reachable[dst])
                            {
                                reachable[dst] = true;
                                queue[qTail++] = dst;
                            }
                            break;
                        }

                    default:
                        if (nextPc < count && !reachable[nextPc])
                        {
                            reachable[nextPc] = true;
                            queue[qTail++] = nextPc;
                        }
                        break;
                }
            }

            // 4. 除去対象マーク（到達不能命令・NoOperation・自己 Move・空 Jump +0）
            var remove = new bool[count];
            var anyRemoved = false;
            var lastSurviving = -1;

            for (var i = 0; i < count; i++)
            {
                if (!reachable[i])
                {
                    remove[i] = true;
                    anyRemoved = true;
                    continue;
                }

                if (isExtraArg[i])
                {
                    lastSurviving = i;
                    continue;
                }

                var inst = code[i];
                if (inst.Op == OpCode.NoOperation
                    || (inst.Op == OpCode.Move && inst.A == inst.B)
                    || (inst.Op == OpCode.Jump && inst.SignedD == 0))
                {
                    remove[i] = true;
                    anyRemoved = true;
                    continue;
                }

                lastSurviving = i;
            }

            // 末尾に少なくとも 1 命令（Return / TailCall / Jump 等）が残らない場合は安全のため中止
            if (!anyRemoved || lastSurviving < 0)
            {
                return;
            }

            // 5. oldPc -> newPc マッピング構築（削除された PC は直後の生存 PC へ写像）
            var oldToNew = new int[count + 1];
            var newCount = 0;
            for (var i = 0; i < count; i++)
            {
                oldToNew[i] = newCount;
                if (!remove[i])
                {
                    newCount++;
                }
            }
            oldToNew[count] = newCount;

            if (newCount == 0 || newCount == count)
            {
                return;
            }

            // 6. 全ジャンプ先のオフセット再計算と安全確認（範囲外があれば無変更で終了）
            var newCode = new Instruction[newCount];
            var newLines = new int[newCount];
            var hasLines = lineInfo.Count == count;
            var writeIdx = 0;

            for (var i = 0; i < count; i++)
            {
                if (remove[i]) { continue; }

                var inst = code[i];
                if (!isExtraArg[i] && IsRelativeJump(inst.Op))
                {
                    var oldTarget = i + 1 + inst.SignedD;
                    if ((uint)oldTarget >= (uint)count)
                    {
                        return;
                    }

                    var newTarget = oldToNew[oldTarget];
                    if ((uint)newTarget >= (uint)newCount)
                    {
                        return;
                    }

                    var newOffset = newTarget - (writeIdx + 1);
                    if (newOffset < short.MinValue || newOffset > short.MaxValue)
                    {
                        return;
                    }

                    inst = Instruction.SignedAD(inst.Op, (byte)inst.A, (short)newOffset);
                }

                newCode[writeIdx] = inst;
                if (hasLines)
                {
                    newLines[writeIdx] = lineInfo[i];
                }
                writeIdx++;
            }

            code.Clear();
            code.AddRange(newCode);
            if (hasLines)
            {
                lineInfo.Clear();
                lineInfo.AddRange(newLines);
            }
        }

        static bool IsRelativeJump(OpCode op)
            => op == OpCode.Jump
            || op == OpCode.JumpIfFalse
            || op == OpCode.JumpIfTrue
            || op == OpCode.NumericForPrepare
            || op == OpCode.NumericForLoop
            || op == OpCode.GenericForLoop;
    }
}
