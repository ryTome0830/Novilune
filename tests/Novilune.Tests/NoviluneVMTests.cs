using System;
using Novilune;
using Xunit;

namespace Novilune.Tests
{
    public sealed class NoviluneVMTests
    {
        [Fact]
        public void ArithmeticFollowsLua55Semantics()
        {
            // Computes:
            //   R0 = 10 + 20 * 2  -> 50 (int)
            //   R1 = 5 / 2        -> 2.5 (float)
            //   R2 = -5 // 2      -> -3 (floor div)
            //   R3 = -5 % 3       -> 1  (floor mod)
            //   R4 = 2 ^ 10       -> 1024.0 (float)
            LuaPrototype proto = new(
                code:
                [
                    Instruction.SignedAD(OpCode.LoadInteger, 0, 10),
                    Instruction.SignedAD(OpCode.LoadInteger, 5, 20),
                    Instruction.SignedAD(OpCode.LoadInteger, 6, 2),
                    Instruction.ABC(OpCode.Multiply, 5, 5, 6),
                    Instruction.ABC(OpCode.Add, 0, 0, 5),

                    Instruction.SignedAD(OpCode.LoadInteger, 5, 5),
                    Instruction.ABC(OpCode.Divide, 1, 5, 6),

                    Instruction.SignedAD(OpCode.LoadInteger, 5, -5),
                    Instruction.ABC(OpCode.FloorDivide, 2, 5, 6),

                    Instruction.SignedAD(OpCode.LoadInteger, 6, 3),
                    Instruction.ABC(OpCode.Modulo, 3, 5, 6),

                    Instruction.SignedAD(OpCode.LoadInteger, 5, 2),
                    Instruction.SignedAD(OpCode.LoadInteger, 6, 10),
                    Instruction.ABC(OpCode.Power, 4, 5, 6),

                    Instruction.ABC(OpCode.Return, 0, 6, 0), // return R0..R4 (5 values)
                ],
                maxStackSize: 7);

            NoviluneVM vm = new();
            var res = vm.Execute(proto);

            Assert.True(res.IsSuccess);
            Assert.Equal(5, res.ResultCount);
            Assert.Equal(50L, vm.GetResult(0).AsInteger);
            Assert.Equal(2.5, vm.GetResult(1).AsNumber);
            Assert.Equal(-3L, vm.GetResult(2).AsInteger);
            Assert.Equal(1L, vm.GetResult(3).AsInteger);
            Assert.Equal(1024.0, vm.GetResult(4).AsNumber);
        }

        [Fact]
        public void BranchingAndComparisonsWork()
        {
            // function(x): if x < 10 then return 100 else return 200 end
            LuaPrototype proto = new(
                code:
                [
                    Instruction.SignedAD(OpCode.LoadInteger, 1, 10),   // 0: R1 = 10
                    Instruction.ABC(OpCode.LessThan, 2, 0, 1),         // 1: R2 = (R0 < 10)
                    Instruction.SignedAD(OpCode.JumpIfFalse, 2, 2),    // 2: if !R2 -> PC=5
                    Instruction.SignedAD(OpCode.LoadInteger, 3, 100),  // 3: R3 = 100
                    Instruction.ABC(OpCode.Return, 3, 2, 0),           // 4: return R3
                    Instruction.SignedAD(OpCode.LoadInteger, 3, 200),  // 5: R3 = 200
                    Instruction.ABC(OpCode.Return, 3, 2, 0),           // 6: return R3
                ],
                numParams: 1,
                maxStackSize: 4);

            NoviluneVM vm = new();

            Assert.True(vm.Execute(proto, [new LuaValue(5L)]).IsSuccess);
            Assert.Equal(100L, vm.GetResult(0).AsInteger);

            Assert.True(vm.Execute(proto, [new LuaValue(10L)]).IsSuccess);
            Assert.Equal(200L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void NumericForLoopComputesSumAndZeroAllocation()
        {
            LuaPrototype proto = new(
                code:
                [
                    Instruction.SignedAD(OpCode.LoadInteger, 0, 0),
                    Instruction.SignedAD(OpCode.LoadInteger, 1, 1),
                    Instruction.SignedAD(OpCode.LoadInteger, 2, 100),
                    Instruction.SignedAD(OpCode.LoadInteger, 3, 1),
                    Instruction.SignedAD(OpCode.NumericForPrepare, 1, 2),
                    Instruction.ABC(OpCode.Add, 0, 0, 4),
                    Instruction.SignedAD(OpCode.NumericForLoop, 1, -2),
                    Instruction.ABC(OpCode.Return, 0, 2, 0),
                ],
                maxStackSize: 5);

            NoviluneVM vm = new();
            // Warmup JIT
            Assert.True(vm.Execute(proto).IsSuccess);
            Assert.Equal(5050L, vm.GetResult(0).AsInteger);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var res = vm.Execute(proto);
            var after = GC.GetAllocatedBytesForCurrentThread();

            Assert.True(res.IsSuccess);
            Assert.Equal(5050L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, after - before);
        }

        [Fact]
        public void RecursiveCallComputesFactorial()
        {
            // fact(n): if n <= 1 then return 1 else return n * fact(n - 1) end
            LuaPrototype? factProto = null;
            var constants = new LuaValue[1];

            factProto = new(
                code:
                [
                    Instruction.SignedAD(OpCode.LoadInteger, 1, 1),    // 0: R1 = 1
                    Instruction.ABC(OpCode.LessThanOrEqual, 2, 0, 1),  // 1: R2 = (n <= 1)
                    Instruction.SignedAD(OpCode.JumpIfFalse, 2, 1),    // 2: if !R2 -> PC=4
                    Instruction.ABC(OpCode.Return, 1, 2, 0),           // 3: return 1
                    Instruction.AD(OpCode.LoadConstant, 2, 0),         // 4: R2 = fact
                    Instruction.ABC(OpCode.Subtract, 3, 0, 1),         // 5: R3 = n - 1
                    Instruction.ABC(OpCode.Call, 2, 2, 2),             // 6: R2 = R2(R3)
                    Instruction.ABC(OpCode.Multiply, 2, 0, 2),         // 7: R2 = n * R2
                    Instruction.ABC(OpCode.Return, 2, 2, 0),           // 8: return R2
                ],
                constants: constants,
                numParams: 1,
                maxStackSize: 4);

            constants[0] = new(factProto);

            NoviluneVM vm = new();
            var res = vm.Execute(factProto, [new LuaValue(10L)]);

            Assert.True(res.IsSuccess);
            Assert.Equal(3_628_800L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void TailCallDoesNotGrowCallStack()
        {
            // sumTail(n, acc): if n == 0 then return acc else return sumTail(n - 1, acc + n) end
            var constants = new LuaValue[1];
            LuaPrototype sumTail = new(
                code:
                [
                    Instruction.SignedAD(OpCode.LoadInteger, 2, 0),   // 0: R2 = 0
                    Instruction.ABC(OpCode.Equal, 3, 0, 2),           // 1: R3 = (n == 0)
                    Instruction.SignedAD(OpCode.JumpIfFalse, 3, 1),   // 2: if !R3 -> PC=4
                    Instruction.ABC(OpCode.Return, 1, 2, 0),          // 3: return acc
                    Instruction.AD(OpCode.LoadConstant, 2, 0),        // 4: R2 = sumTail
                    Instruction.SignedAD(OpCode.LoadInteger, 5, 1),   // 5: R5 = 1
                    Instruction.ABC(OpCode.Subtract, 3, 0, 5),        // 6: R3 = n - 1
                    Instruction.ABC(OpCode.Add, 4, 1, 0),             // 7: R4 = acc + n
                    Instruction.ABC(OpCode.TailCall, 2, 3, 0),        // 8: return sumTail(R3, R4)
                ],
                constants: constants,
                numParams: 2,
                maxStackSize: 6);

            constants[0] = new(sumTail);

            NoviluneVM vm = new(maxCallDepth: 4);
            var res = vm.Execute(sumTail, [new LuaValue(10_000L), new LuaValue(0L)]);

            Assert.True(res.IsSuccess);
            Assert.Equal(50_005_000L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void InfiniteLoopFaultsCleanlyWhenBudgetExceeded()
        {
            LuaPrototype loop = new(
                code:
                [
                    Instruction.SignedAD(OpCode.Jump, 0, -1), // jump to self
                ],
                maxStackSize: 1);

            NoviluneVM vm = new(instructionBudget: 100);
            var res = vm.Execute(loop);

            Assert.Equal(VmStatus.Faulted, res.Status);
            Assert.False(res.IsSuccess);
            Assert.Contains("budget", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
    }
}
