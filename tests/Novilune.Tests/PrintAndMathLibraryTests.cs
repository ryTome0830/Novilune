using System;
using System.Collections.Generic;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class PrintAndMathLibraryTests
    {
        sealed class CaptureLogSyscallHandler : ISyscallHandler
        {
            public List<string> Logs { get; } = new();

            public NativeCallResult Invoke(byte syscallId, ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                if (syscallId == SyscallId.Log && args.Length > 0)
                {
                    Logs.Add(args[0].ToString());
                    return ctx.Return();
                }

                return ctx.Error($"Unsupported syscall: {syscallId}");
            }
        }

        static (VmResult Result, NoviluneVM Vm) RunLua(string source, Action<string>? outputHandler = null, ISyscallHandler? syscallHandler = null)
        {
            var proto = LuaCompiler.Compile(source, "print_math_test.lua");
            NoviluneVM vm = new(syscallHandler: syscallHandler, outputHandler: outputHandler);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void PrintRoutesToOutputHandlerAndSyscallFallbackAndVersionIsSet()
        {
            List<string> lines = new();
            var (res, vm) = RunLua(@"
                print('hello', 42, true, nil)
                print()
                print('done')
                return _VERSION
            ", outputHandler: line => lines.Add(line));

            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("Lua 5.5", vm.GetResult(0).AsObject);
            Assert.Equal(new[] { "hello\t42\ttrue\tnil", "", "done" }, lines);

            // OutputHandler 未設定時は ISyscallHandler (SyscallId.Log) へフォールバック
            CaptureLogSyscallHandler handler = new();
            var (sysRes, _) = RunLua("print('via', 'syscall')", syscallHandler: handler);
            Assert.True(sysRes.IsSuccess, sysRes.ErrorMessage);
            Assert.Equal(new[] { "via\tsyscall" }, handler.Logs);
        }

        [Fact]
        public void MathConstantsIntegerSemanticsAndRoundingMatchLua55()
        {
            const string src = @"
                local absInt = math.abs(-123)
                local absMin = math.abs(math.mininteger)
                local absFloat = math.abs(-3.5)
                local fl = math.floor(3.9)
                local cl = math.ceil(-3.9)
                local flHuge = math.floor(math.huge)
                local fm1 = math.fmod(7, 3)
                local fm2 = math.fmod(math.mininteger, -1)
                local fm3 = math.fmod(-7.5, 2.0)
                local mi1, mf1 = math.modf(3.5)
                local mi2, mf2 = math.modf(-3.5)
                local mi3, mf3 = math.modf(42)
                local mx = math.max(10, 25, 15.5)
                local mn = math.min(10, 2.5, 15)
                local ti1 = math.tointeger(5.0)
                local ti2 = math.tointeger(5.5)
                local ti3 = math.tointeger('99')
                local tp1, tp2, tp3 = math.type(1), math.type(1.0), math.type('x')
                local u1, u2 = math.ult(1, -1), math.ult(-1, 1)
                return absInt, absMin == math.mininteger, absFloat,
                       fl, math.type(fl), cl, math.type(cl), flHuge == math.huge,
                       fm1, fm2, fm3,
                       mi1, mf1, mi2, mf2, mi3, math.type(mf3),
                       mx, math.type(mx), mn, math.type(mn),
                       ti1, ti2, ti3, tp1, tp2, tp3, u1, u2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(123L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Equal(3.5, vm.GetResult(2).AsNumber, 6);
            Assert.Equal(3L, vm.GetResult(3).AsInteger);
            Assert.Equal("integer", vm.GetResult(4).AsObject);
            Assert.Equal(-3L, vm.GetResult(5).AsInteger);
            Assert.Equal("integer", vm.GetResult(6).AsObject);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.Equal(1L, vm.GetResult(8).AsInteger);
            Assert.Equal(0L, vm.GetResult(9).AsInteger);
            Assert.Equal(-1.5, vm.GetResult(10).AsNumber, 6);
            Assert.Equal(3L, vm.GetResult(11).AsInteger);
            Assert.Equal(0.5, vm.GetResult(12).AsNumber, 6);
            Assert.Equal(-3L, vm.GetResult(13).AsInteger);
            Assert.Equal(-0.5, vm.GetResult(14).AsNumber, 6);
            Assert.Equal(42L, vm.GetResult(15).AsInteger);
            Assert.Equal("float", vm.GetResult(16).AsObject);
            Assert.Equal(25L, vm.GetResult(17).AsInteger);
            Assert.Equal("integer", vm.GetResult(18).AsObject);
            Assert.Equal(2.5, vm.GetResult(19).AsNumber, 6);
            Assert.Equal("float", vm.GetResult(20).AsObject);
            Assert.Equal(5L, vm.GetResult(21).AsInteger);
            Assert.True(vm.GetResult(22).IsNil);
            Assert.Equal(99L, vm.GetResult(23).AsInteger);
            Assert.Equal("integer", vm.GetResult(24).AsObject);
            Assert.Equal("float", vm.GetResult(25).AsObject);
            Assert.True(vm.GetResult(26).IsNil);
            Assert.True(vm.GetResult(27).AsBoolean);
            Assert.False(vm.GetResult(28).AsBoolean);
        }

        [Fact]
        public void MathTrigLogExpAndAngleConversionsWork()
        {
            const string src = @"
                return math.sqrt(81),
                       math.exp(0),
                       math.log(8, 2),
                       math.log(1000, 10),
                       math.sin(math.pi / 2),
                       math.cos(0),
                       math.atan(1, -1),
                       math.deg(math.pi),
                       math.rad(180)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(9.0, vm.GetResult(0).AsNumber, 9);
            Assert.Equal(1.0, vm.GetResult(1).AsNumber, 9);
            Assert.Equal(3.0, vm.GetResult(2).AsNumber, 9);
            Assert.Equal(3.0, vm.GetResult(3).AsNumber, 9);
            Assert.Equal(1.0, vm.GetResult(4).AsNumber, 9);
            Assert.Equal(1.0, vm.GetResult(5).AsNumber, 9);
            Assert.Equal(3.0 * Math.PI / 4.0, vm.GetResult(6).AsNumber, 9);
            Assert.Equal(180.0, vm.GetResult(7).AsNumber, 9);
            Assert.Equal(Math.PI, vm.GetResult(8).AsNumber, 9);
        }

        [Fact]
        public void MathRandomIsDeterministicPerVmAndRespectsRanges()
        {
            const string src = @"
                local s1, s2 = math.randomseed(12345, 67890)
                local f = math.random()
                local r1 = math.random(100)
                local r2 = math.random(-50, 50)
                local r64 = math.random(0)
                local okRange = (f >= 0.0 and f < 1.0) and (r1 >= 1 and r1 <= 100) and (r2 >= -50 and r2 <= 50)
                return s1, s2, okRange, f, r1, r2, r64
            ";

            var (res1, vm1) = RunLua(src);
            var (res2, vm2) = RunLua(src);

            Assert.True(res1.IsSuccess, res1.ErrorMessage);
            Assert.True(res2.IsSuccess, res2.ErrorMessage);

            Assert.Equal(12345L, vm1.GetResult(0).AsInteger);
            Assert.Equal(67890L, vm1.GetResult(1).AsInteger);
            Assert.True(vm1.GetResult(2).AsBoolean);

            // 同一シードを与えた別 VM で完全一致すること（リプレイ性 & VM 独立性）
            Assert.Equal(vm1.GetResult(3).AsNumber, vm2.GetResult(3).AsNumber);
            Assert.Equal(vm1.GetResult(4).AsInteger, vm2.GetResult(4).AsInteger);
            Assert.Equal(vm1.GetResult(5).AsInteger, vm2.GetResult(5).AsInteger);
            Assert.Equal(vm1.GetResult(6).AsInteger, vm2.GetResult(6).AsInteger);

            // 空区間はクリーンにエラー
            var (badRes, _) = RunLua("return math.random(10, 5)");
            Assert.False(badRes.IsSuccess);
            Assert.Contains("interval is empty", badRes.ErrorMessage);
        }
    }
}
