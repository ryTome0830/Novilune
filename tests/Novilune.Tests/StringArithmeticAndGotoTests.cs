using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class StringArithmeticAndGotoTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source)
        {
            var proto = LuaCompiler.Compile(source, "str_arith_goto_test.lua");
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        // ============================================================
        // StringMetatable 算術メタメソッド（Lua 5.4 方式）
        // ============================================================

        [Fact]
        public void StringMetatableSupportsLua54ArithmeticAndRightHandDelegation()
        {
            const string src = @"
                local a = '10' + 5
                local b = '10' + '20'
                local c = '3.5' * 2
                local d = '10' / 4
                local e = '17' // '5'
                local f = '-7' % '3'
                local g = '2' ^ '10'
                local h = -'42'
                local i = -'3.5'
                local j = '0x10' + 1
                local k = '  12  ' - 2

                -- 右辺テーブルが独自 __add を持つ場合は委譲されること
                local rhsObj = setmetatable({ tag = 'OBJ' }, {
                    __add = function(lhs, rhs) return tostring(lhs) .. '+' .. rhs.tag end
                })
                local delegated = '10' + rhsObj

                -- 非数値文字列や 'NaN' はエラーになること
                local okBad1 = pcall(function() return 'abc' + 1 end)
                local okBad2 = pcall(function() return 'NaN' + 1 end)

                return a, math.type(a), b, c, d, e, f, g, h, math.type(h), i, j, k, delegated, okBad1, okBad2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(15L, vm.GetResult(0).AsInteger);
            Assert.Equal("integer", vm.GetResult(1).AsObject);
            Assert.Equal(30L, vm.GetResult(2).AsInteger);
            Assert.Equal(7.0, vm.GetResult(3).AsNumber, 6);
            Assert.Equal(2.5, vm.GetResult(4).AsNumber, 6);
            Assert.Equal(3L, vm.GetResult(5).AsInteger);
            Assert.Equal(2L, vm.GetResult(6).AsInteger);
            Assert.Equal(1024.0, vm.GetResult(7).AsNumber, 6);
            Assert.Equal(-42L, vm.GetResult(8).AsInteger);
            Assert.Equal("integer", vm.GetResult(9).AsObject);
            Assert.Equal(-3.5, vm.GetResult(10).AsNumber, 6);
            Assert.Equal(17L, vm.GetResult(11).AsInteger);
            Assert.Equal(10L, vm.GetResult(12).AsInteger);
            Assert.Equal("10+OBJ", vm.GetResult(13).AsObject);
            Assert.False(vm.GetResult(14).AsBoolean);
            Assert.False(vm.GetResult(15).AsBoolean);
        }

        // ============================================================
        // goto / ::label:: 正常系（continue・ブロック末尾ラベル・後方ジャンプ・Upvalue Close）
        // ============================================================

        [Fact]
        public void GotoSupportsContinueBlockEndLabelsAndSiblingReuse()
        {
            const string src = @"
                -- Lua 定番の continue パターン（ブロック末尾 ::continue:: はローカル変数 doubled を跨げる）
                local sum = 0
                for i = 1, 10 do
                    if i % 2 == 0 then
                        goto continue
                    end
                    local doubled = i * 2
                    sum = sum + doubled
                    ::continue::
                end

                -- 兄弟ブロックで同名ラベルを再利用可能（ブロック末尾 ::done:: はローカル変数を跨げる）
                local acc = 0
                do
                    goto done
                    local skipped1 = 999
                    ::done::
                end
                acc = acc + 10
                do
                    goto done
                    local skipped2 = 999
                    ::done::
                end
                acc = acc + 20

                return sum, acc
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            // (1 + 3 + 5 + 7 + 9) * 2 = 50
            Assert.Equal(50L, vm.GetResult(0).AsInteger);
            Assert.Equal(30L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void GotoClosesCapturedUpvaluesOnBackwardAndForwardEscapes()
        {
            const string src = @"
                -- 後方 goto ループでの Upvalue Close 検証
                local funcs = {}
                local i = 0
                ::loop::
                i = i + 1
                if i <= 3 then
                    local val = i * 10
                    funcs[i] = function() return val end
                    goto loop
                end

                -- ネストブロックから前方 goto で脱出する際の Upvalue Close 検証
                local escapedFn
                do
                    local secret = 777
                    escapedFn = function() return secret end
                    if true then
                        goto after_do
                    end
                    secret = 0
                end
                ::after_do::

                return funcs[1](), funcs[2](), funcs[3](), escapedFn()
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(20L, vm.GetResult(1).AsInteger);
            Assert.Equal(30L, vm.GetResult(2).AsInteger);
            Assert.Equal(777L, vm.GetResult(3).AsInteger);
        }

        // ============================================================
        // goto / ::label:: 異常系（Lua 5.3+ スコープ違反コンパイルエラー）
        // ============================================================

        [Fact]
        public void GotoRejectsScopeViolationsDuplicatesAndMissingLabels()
        {
            // ローカル変数のスコープ内へ飛び込む goto は禁止
            var exLocal = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(@"
                goto bad
                local x = 10
                ::bad::
                return x
            "));
            Assert.Contains("scope of local 'x'", exLocal.Message);

            // repeat ... until では until 式が本体内ローカルを見るため、末尾ラベル扱いにならない
            var exRepeat = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(@"
                repeat
                    goto check
                    local done = true
                    ::check::
                until done
            "));
            Assert.Contains("scope of local 'done'", exRepeat.Message);

            // 内側ブロックのラベルへ外側から飛び込むのは禁止
            var exInner = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(@"
                goto inner
                do
                    ::inner::
                end
            "));
            Assert.Contains("No visible label 'inner'", exInner.Message);

            // 同一ブロックでの同名ラベル重複定義は禁止
            var exDup1 = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile(@"
                ::dup::
                ::dup::
            "));
            Assert.Contains("already defined", exDup1.Message);

            // 内側ブロックでのラベルシャドーイングは Lua 5.3 仕様通り許可（外側へ無限ループせず内側へ飛ぶ）
            var (shadowRes, shadowVm) = RunLua(@"
                local hits = 0
                ::l3::
                hits = hits + 1
                do goto l3; ::l3:: end
                return hits
            ");
            Assert.True(shadowRes.IsSuccess, shadowRes.ErrorMessage);
            Assert.Equal(1L, shadowVm.GetResult(0).AsInteger);

            // 存在しないラベル
            var exMissing = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("goto nowhere"));
            Assert.Contains("No visible label 'nowhere'", exMissing.Message);
        }
    }
}
