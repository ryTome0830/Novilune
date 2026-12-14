using System;
using System.Collections.Generic;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class HostInteropAndYieldTests
    {
        sealed class MockEngineSyscallHandler : ISyscallHandler
        {
            public readonly List<string> Logs = new();
            public double FakeClock = 12.5;

            public NativeCallResult Invoke(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                switch (syscallId)
                {
                    case SyscallId.Log:
                        Logs.Add(args.Length > 0 ? args[0].ToString() : string.Empty);
                        return ctx.Return();

                    case SyscallId.Clock:
                        return ctx.Return(new LuaValue(FakeClock));

                    case SyscallId.Yield:
                        for (var i = 0; i < args.Length; i++)
                        {
                            ctx.PushResult(args[i]);
                        }
                        return ctx.Yield();

                    case 0x80: // Custom engine math syscall: returns (a + b, a - b)
                        return ctx.Return(
                            new LuaValue(args[0].AsInteger + args[1].AsInteger),
                            new LuaValue(args[0].AsInteger - args[1].AsInteger));

                    default:
                        return ctx.Error($"Unknown syscall 0x{syscallId:X2}");
                }
            }
        }

        [Fact]
        public void NativeFunctionsSupportArgsMultiReturnTailCallAndFault()
        {
            NoviluneVM vm = new();
            vm.RegisterFunction("divmod", (ref ctx, args) =>
            {
                var a = args[0].AsInteger;
                var b = args[1].AsInteger;
                if (b == 0) { return ctx.Error("divmod by zero"); }
                return ctx.Return(new LuaValue(a / b), new LuaValue(a % b));
            });

            const string src = @"
                local function tail_divmod(x, y)
                    return divmod(x, y)
                end
                local q1, r1 = divmod(17, 5)
                local q2, r2 = tail_divmod(23, 4)
                return q1, r1, q2, r2
            ";

            var proto = LuaCompiler.Compile(src, "native.lua");
            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(3L, vm.GetResult(0).AsInteger);
            Assert.Equal(2L, vm.GetResult(1).AsInteger);
            Assert.Equal(5L, vm.GetResult(2).AsInteger);
            Assert.Equal(3L, vm.GetResult(3).AsInteger);

            // Native error faults cleanly without throwing C# exception
            var errProto = LuaCompiler.Compile("return divmod(10, 0)", "native_err.lua");
            var errRes = vm.Execute(errProto);
            Assert.Equal(VmStatus.Faulted, errRes.Status);
            Assert.Contains("divmod by zero", errRes.ErrorMessage);
        }

        [Fact]
        public void YieldAndResumePreserveNestedFramesLocalsAndUpvalues()
        {
            NoviluneVM vm = new();
            vm.RegisterFunction("say", (ref ctx, args) =>
                ctx.Yield(new LuaValue("say"), args[0]));
            vm.RegisterFunction("menu", (ref ctx, args) =>
                ctx.Yield(new LuaValue("menu"), args[0]));

            // Simulates a MoonNobels dialogue + choice branching flow with captured upvalues
            const string src = @"
                local affection = 10
                local function run_scene(speaker)
                    local function add_affection(n)
                        affection = affection + n
                    end

                    say(speaker .. ':morning')
                    local choice = menu('wake_or_sleep')
                    if choice == 'wake' then
                        add_affection(5)
                        say(speaker .. ':good')
                    else
                        add_affection(-2)
                        say(speaker .. ':angry')
                    end
                    return affection
                end

                return run_scene('alice')
            ";

            var proto = LuaCompiler.Compile(src, "novel_flow.lua");

            // Step 1: yields ("say", "alice:morning")
            var r1 = vm.Execute(proto);
            Assert.Equal(VmStatus.Suspended, r1.Status);
            Assert.Equal(2, r1.ResultCount);
            Assert.Equal("say", vm.GetResult(0).AsObject);
            Assert.Equal("alice:morning", vm.GetResult(1).AsObject);

            // Step 2: resume click -> yields ("menu", "wake_or_sleep")
            var r2 = vm.Resume();
            Assert.Equal(VmStatus.Suspended, r2.Status);
            Assert.Equal("menu", vm.GetYieldValues()[0].AsObject);
            Assert.Equal("wake_or_sleep", vm.GetYieldValues()[1].AsObject);

            // Step 3: resume with user choice "wake" -> yields ("say", "alice:good")
            var r3 = vm.Resume([new LuaValue("wake")]);
            Assert.Equal(VmStatus.Suspended, r3.Status);
            Assert.Equal("say", vm.GetResult(0).AsObject);
            Assert.Equal("alice:good", vm.GetResult(1).AsObject);

            // Step 4: resume final click -> completes with affection = 15
            var r4 = vm.Resume();
            Assert.True(r4.IsSuccess, r4.ErrorMessage);
            Assert.Equal(15L, vm.GetResult(0).AsInteger);
        }

        [Fact]
        public void YieldThroughTailCallWorksInBothNestedAndRootFrames()
        {
            NoviluneVM vm = new();
            vm.RegisterFunction("ask", (ref ctx, args) =>
                ctx.Yield(args[0]));

            // Nested tail-call yielding
            const string nestedSrc = @"
                local function ask_wrapper(q)
                    return ask(q)
                end
                local ans = ask_wrapper('q1')
                return ans .. '!'
            ";
            var nr1 = vm.Execute(LuaCompiler.Compile(nestedSrc, "tail_nested.lua"));
            Assert.Equal(VmStatus.Suspended, nr1.Status);
            Assert.Equal("q1", vm.GetResult(0).AsObject);

            var nr2 = vm.Resume([new LuaValue("yes")]);
            Assert.True(nr2.IsSuccess, nr2.ErrorMessage);
            Assert.Equal("yes!", vm.GetResult(0).AsObject);

            // Root tail-call yielding (`return ask('q_root')`)
            const string rootSrc = "return ask('q_root')";
            var rr1 = vm.Execute(LuaCompiler.Compile(rootSrc, "tail_root.lua"));
            Assert.Equal(VmStatus.Suspended, rr1.Status);
            Assert.Equal("q_root", vm.GetResult(0).AsObject);

            var rr2 = vm.Resume([new LuaValue(999L), new LuaValue(888L)]);
            Assert.True(rr2.IsSuccess, rr2.ErrorMessage);
            Assert.Equal(2, rr2.ResultCount);
            Assert.Equal(999L, vm.GetResult(0).AsInteger);
            Assert.Equal(888L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void SystemCallSupportsSyncReturnYieldAndErrors()
        {
            MockEngineSyscallHandler handler = new();
            NoviluneVM vm = new(syscallHandler: handler);

            // Hand-assembled prototype exercising Log, Clock, Yield, and custom 0x80 syscalls
            LuaPrototype proto = new(
                code:
                [
                    Instruction.AD(OpCode.LoadConstant, 0, 0),                   // R0 = "hello_engine"
                    Instruction.ABC(OpCode.SystemCall, 0, 1, SyscallId.Log),     // Log(R0)
                    Instruction.ABC(OpCode.SystemCall, 1, 0, SyscallId.Clock),   // R1 = Clock()
                    Instruction.SignedAD(OpCode.LoadInteger, 2, 77),             // R2 = 77
                    Instruction.ABC(OpCode.SystemCall, 2, 1, SyscallId.Yield),   // R2 = Yield(77)
                    Instruction.SignedAD(OpCode.LoadInteger, 3, 10),             // R3 = 10
                    Instruction.ABC(OpCode.SystemCall, 2, 2, 0x80),              // R2, R3 = (R2+10, R2-10)
                    Instruction.ABC(OpCode.Return, 1, 4, 0),                     // return R1, R2, R3
                ],
                constants: [new LuaValue("hello_engine")],
                maxStackSize: 5);

            var s1 = vm.Execute(proto);
            Assert.Equal(VmStatus.Suspended, s1.Status);
            Assert.Single(handler.Logs);
            Assert.Equal("hello_engine", handler.Logs[0]);
            Assert.Equal(77L, vm.GetYieldValues()[0].AsInteger);

            // Resume Yield with 30 -> custom 0x80 returns (40, 20)
            var s2 = vm.Resume([new LuaValue(30L)]);
            Assert.True(s2.IsSuccess, s2.ErrorMessage);
            Assert.Equal(12.5, vm.GetResult(0).AsNumber);
            Assert.Equal(40L, vm.GetResult(1).AsInteger);
            Assert.Equal(20L, vm.GetResult(2).AsInteger);

            // Without a SyscallHandler, SystemCall faults cleanly
            NoviluneVM noHandlerVm = new();
            var faultRes = noHandlerVm.Execute(proto);
            Assert.Equal(VmStatus.Faulted, faultRes.Status);
            Assert.Contains("No syscall handler", faultRes.ErrorMessage);
        }

        [Fact]
        public void YieldAndResumeRoundTripIsZeroAllocation()
        {
            NoviluneVM vm = new();
            LuaNativeFunction yieldAdd = (ref ctx, args) =>
                ctx.Yield(args[0]);

            // Hand-assembled closure so Load(closure) performs zero allocations
            LuaPrototype proto = new(
                code:
                [
                    Instruction.AD(OpCode.LoadConstant, 0, 0),       // R0 = yieldAdd
                    Instruction.SignedAD(OpCode.LoadInteger, 1, 10), // R1 = 10
                    Instruction.ABC(OpCode.Call, 0, 2, 2),           // R0 = yieldAdd(10)
                    Instruction.SignedAD(OpCode.LoadInteger, 1, 5),  // R1 = 5
                    Instruction.ABC(OpCode.Add, 0, 0, 1),            // R0 = R0 + 5
                    Instruction.ABC(OpCode.Return, 0, 2, 0),         // return R0
                ],
                constants: [new LuaValue(yieldAdd)],
                maxStackSize: 3);

            LuaClosure closure = new(proto);
            LuaValue[] resumeBuf = [new(20L)];

            // Warmup JIT
            Assert.Equal(VmStatus.Suspended, vm.Execute(closure).Status);
            Assert.True(vm.Resume(resumeBuf).IsSuccess);
            Assert.Equal(25L, vm.GetResult(0).AsInteger);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var r1 = vm.Execute(closure);
            var r2 = vm.Resume(resumeBuf);
            var after = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(VmStatus.Suspended, r1.Status);
            Assert.True(r2.IsSuccess);
            Assert.Equal(25L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, after - before);
        }
    }
}
