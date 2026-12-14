using System;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class VmResetAndDomainReloadTests
    {
        [Fact]
        public void SoftResetRecoversFromSuspendedAndFaultedWhileKeepingGlobals()
        {
            var vm = new NoviluneVM(instructionBudget: 1_000_000);
            NoviluneStdLib.Register(vm);
            vm.RegisterFunction("suspend_here", (ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args) =>
            {
                ctx.PushResult(new LuaValue(99L));
                return ctx.Yield();
            });

            // 1. Open Upvalue を保持したまま Suspended 状態にする
            var suspendProto = LuaCompiler.Compile(@"
                g_counter = 10
                local captured = 42
                g_reader = function() return captured end
                suspend_here()
                g_counter = 999
            ");
            var r1 = vm.Execute(suspendProto);
            Assert.Equal(VmStatus.Suspended, r1.Status);
            Assert.Equal(99L, vm.GetResult(0).AsInteger);

            // 2. Soft Reset（clearGlobals = false）: スタック・中断状態を破棄しつつ Open Upvalue は正しく Close、Globals は維持
            vm.Reset(clearGlobals: false);
            Assert.Equal(VmStatus.Ready, vm.Status);

            var checkProto = LuaCompiler.Compile("return g_counter, g_reader()");
            var r2 = vm.Execute(checkProto);
            Assert.True(r2.IsSuccess, r2.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(42L, vm.GetResult(1).AsInteger);

            // 3. Faulted 状態からの Reset 復帰（命令バジェット超過含む）
            var budgetVm = new NoviluneVM(instructionBudget: 500);
            NoviluneStdLib.Register(budgetVm);
            var loopProto = LuaCompiler.Compile("while true do end");
            var faultRes = budgetVm.Execute(loopProto);
            Assert.Equal(VmStatus.Faulted, faultRes.Status);

            budgetVm.Reset(clearGlobals: false);
            Assert.Equal(VmStatus.Ready, budgetVm.Status);
            var okRes = budgetVm.Execute(LuaCompiler.Compile("return 123"));
            Assert.True(okRes.IsSuccess, okRes.ErrorMessage);
            Assert.Equal(123L, budgetVm.GetResult(0).AsInteger);
        }

        [Fact]
        public void FullDomainReloadResetClearsGlobalsAndTypeMetatablesCleanly()
        {
            var vm = new NoviluneVM();
            NoviluneStdLib.Register(vm);

            var initProto = LuaCompiler.Compile(@"
                session_secret = 'old_world'
                return session_secret
            ");
            var r1 = vm.Execute(initProto);
            Assert.True(r1.IsSuccess, r1.ErrorMessage);
            Assert.Equal("old_world", vm.GetResult(0).AsObject);

            // 基本型メタテーブルも設定した上でドメインリロード
            vm.SetTypeMetatable(new LuaValue(1L), new LuaTable());
            Assert.NotNull(vm.GetRawMetatable(new LuaValue(1L)));

            vm.Reset(clearGlobals: true);
            Assert.Equal(VmStatus.Ready, vm.Status);
            Assert.Null(vm.GetRawMetatable(new LuaValue(1L)));
            Assert.True(vm.Globals.RawGet(new LuaValue("session_secret")).IsNil);

            // 標準ライブラリを再登録して新セッションとして正常実行できること
            NoviluneStdLib.Register(vm);
            var afterProto = LuaCompiler.Compile("return session_secret, type(123), ('abc'):upper()");
            var r2 = vm.Execute(afterProto);
            Assert.True(r2.IsSuccess, r2.ErrorMessage);
            Assert.True(vm.GetResult(0).IsNil);
            Assert.Equal("number", vm.GetResult(1).AsObject);
            Assert.Equal("ABC", vm.GetResult(2).AsObject);
        }
    }
}
