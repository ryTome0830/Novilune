using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class CompilerEndToEndTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, int maxCallDepth = 256, int budget = 1_000_000)
        {
            var proto = LuaCompiler.Compile(source, "test.lua");
            var vm = new NoviluneVM(
                instructionBudget: budget,
                maxCallDepth: maxCallDepth);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void ArithmeticAndLua55Precedence()
        {
            const string src = @"
                local a = 1 + 2 * 3        -- 7
                local b = -2 ^ 2           -- -(2^2) = -4.0 (Lua spec!)
                local c = 2 ^ 3 ^ 2        -- 2^(3^2) = 512.0 (right-assoc!)
                local d = -5 // 2          -- -3 (floor div)
                local e = -5 % 3           -- 1  (floor mod)
                local f = 5 / 2            -- 2.5
                local g = 0xFF             -- 255
                return a, b, c, d, e, f, g
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(7, res.ResultCount);
            Assert.Equal(7L, vm.GetResult(0).AsInteger);
            Assert.Equal(-4.0, vm.GetResult(1).AsNumber);
            Assert.Equal(512.0, vm.GetResult(2).AsNumber);
            Assert.Equal(-3L, vm.GetResult(3).AsInteger);
            Assert.Equal(1L, vm.GetResult(4).AsInteger);
            Assert.Equal(2.5, vm.GetResult(5).AsNumber);
            Assert.Equal(255L, vm.GetResult(6).AsInteger);
        }

        [Fact]
        public void ShortCircuitLogicalOperatorsAndTruthiness()
        {
            const string src = @"
                local a = 0 and 42        -- 0 is truthy -> 42
                local b = false and 42    -- false
                local c = nil or 99       -- 99
                local d = 0 or 99         -- 0 is truthy -> 0
                local e = not 0           -- false
                local f = not nil         -- true
                return a, b, c, d, e, f
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(42L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).IsBoolean && !vm.GetResult(1).AsBoolean);
            Assert.Equal(99L, vm.GetResult(2).AsInteger);
            Assert.Equal(0L, vm.GetResult(3).AsInteger);
            Assert.False(vm.GetResult(4).AsBoolean);
            Assert.True(vm.GetResult(5).AsBoolean);
        }

        [Fact]
        public void LocalsShadowingAndMultiAssignSwap()
        {
            const string src = @"
                local x = 10
                local y = 20
                x, y = y, x
                do
                    local x = x + 5 -- reads outer x (20), shadows inside do..end
                    y = y + x       -- y = 10 + 25 = 35
                end
                return x, y
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(20L, vm.GetResult(0).AsInteger);
            Assert.Equal(35L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void IfElseIfElseAndComparisons()
        {
            const string src = @"
                local function classify(n)
                    if n < 0 then
                        return -1
                    elseif n == 0 then
                        return 0
                    elseif n >= 100 then
                        return 2
                    else
                        return 1
                    end
                end
                return classify(-5), classify(0), classify(42), classify(100)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(-1L, vm.GetResult(0).AsInteger);
            Assert.Equal(0L, vm.GetResult(1).AsInteger);
            Assert.Equal(1L, vm.GetResult(2).AsInteger);
            Assert.Equal(2L, vm.GetResult(3).AsInteger);
        }

        [Fact]
        public void WhileRepeatUntilAndBreak()
        {
            const string src = @"
                local sum = 0
                local i = 0
                while i < 100 do
                    i = i + 1
                    sum = sum + i
                    if i == 10 then
                        break
                    end
                end

                local acc = 0
                repeat
                    local step = 5
                    acc = acc + step
                until acc >= 25 and step == 5 -- Lua spec: repeat-local visible in until!

                return sum, acc
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(55L, vm.GetResult(0).AsInteger);
            Assert.Equal(25L, vm.GetResult(1).AsInteger);
        }

        [Fact]
        public void NumericForLoopsAndLua55ReadOnlyLoopVariable()
        {
            const string src = @"
                local s1 = 0
                for i = 1, 100 do
                    s1 = s1 + i
                end

                local s2 = 0
                for i = 10, 2, -2 do
                    s2 = s2 + i
                end
                return s1, s2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(5050L, vm.GetResult(0).AsInteger);
            Assert.Equal(30L, vm.GetResult(1).AsInteger);

            // Lua 5.5: assigning to numeric `for` control variable is a compile-time error
            var ex = Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile("for i = 1, 5 do i = 99 end", "readonly.lua"));
            Assert.Contains("read-only", ex.Message);
        }

        [Fact]
        public void MultiReturnAndParenthesesTruncation()
        {
            const string src = @"
                local function pair()
                    return 10, 20
                end
                local function add(x, y)
                    return x + y
                end

                local a, b = pair()        -- 10, 20
                local c, d = (pair())      -- 10, nil (parentheses truncate to 1!)
                local e = add(pair())      -- multi-return expands into arguments -> 30
                return a, b, c, d, e
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(10L, vm.GetResult(0).AsInteger);
            Assert.Equal(20L, vm.GetResult(1).AsInteger);
            Assert.Equal(10L, vm.GetResult(2).AsInteger);
            Assert.True(vm.GetResult(3).IsNil);
            Assert.Equal(30L, vm.GetResult(4).AsInteger);
        }

        [Fact]
        public void RecursiveAndTailRecursiveLocalFunctions()
        {
            const string factSrc = @"
                local function fact(n)
                    if n <= 1 then
                        return 1
                    end
                    return n * fact(n - 1)
                end
                return fact(10)
            ";

            var (factRes, factVm) = RunLua(factSrc);
            Assert.True(factRes.IsSuccess, factRes.ErrorMessage);
            Assert.Equal(3_628_800L, factVm.GetResult(0).AsInteger);

            // Must compile `return sum_tail(...)` to OpCode.TailCall so depth=4 suffices for 10,000 calls!
            const string tailSrc = @"
                local function sum_tail(n, acc)
                    if n == 0 then
                        return acc
                    end
                    return sum_tail(n - 1, acc + n)
                end
                return sum_tail(10000, 0)
            ";

            var (tailRes, tailVm) = RunLua(tailSrc, maxCallDepth: 4);
            Assert.True(tailRes.IsSuccess, tailRes.ErrorMessage);
            Assert.Equal(50_005_000L, tailVm.GetResult(0).AsInteger);
        }

        [Fact]
        public void StringsCommentsAndDisassemblerWork()
        {
            const string src = @"
                --[=[
                    block comment with ]] inside
                ]=]
                local s1 = 'hello\n\x41\u{3042}'
                local s2 = [[
line1
line2]]
                return s1, s2
            ";

            var proto = LuaCompiler.Compile(src, "strings.lua");
            var disasm = BytecodeDisassembler.Disassemble(proto);
            Assert.Contains("LoadConstant", disasm);
            Assert.Contains("Return", disasm);

            var vm = new NoviluneVM();
            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("hello\nAあ", vm.GetResult(0).AsObject);
            Assert.Equal("line1\nline2", vm.GetResult(1).AsObject);
        }

        [Fact]
        public void BitwiseOperatorsFollowLua55Semantics()
        {
            const string src = @"
                local a = 0xF0 & 0x3C       -- 0x30 (48)
                local b = 0xF0 | 0x0F       -- 0xFF (255)
                local c = 0xFF ~ 0x0F       -- 0xF0 (240)
                local d = ~0                -- -1
                local e = 1 << 8            -- 256
                local f = 256 >> 4          -- 16
                local g = 16 << -2          -- 4 (負の左シフトは右シフト)
                local h = 1 << 64           -- 0 (64bit以上シフトは0)
                local i = 5.0 & 3           -- 1 (整数表現可能な float は許可)
                local prec = 1 | 2 ~ 3 & 6  -- 1 | (2 ~ (3 & 6)) = 1 | (2 ~ 2) = 1
                return a, b, c, d, e, f, g, h, i, prec
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(48L, vm.GetResult(0).AsInteger);
            Assert.Equal(255L, vm.GetResult(1).AsInteger);
            Assert.Equal(240L, vm.GetResult(2).AsInteger);
            Assert.Equal(-1L, vm.GetResult(3).AsInteger);
            Assert.Equal(256L, vm.GetResult(4).AsInteger);
            Assert.Equal(16L, vm.GetResult(5).AsInteger);
            Assert.Equal(4L, vm.GetResult(6).AsInteger);
            Assert.Equal(0L, vm.GetResult(7).AsInteger);
            Assert.Equal(1L, vm.GetResult(8).AsInteger);
            Assert.Equal(1L, vm.GetResult(9).AsInteger);

            // 小数部のある float のビット演算は Fault
            var (badRes, _) = RunLua("return 1.5 & 1");
            Assert.Equal(VmStatus.Faulted, badRes.Status);
        }

        [Fact]
        public void SyntaxErrorsReportLineAndColumn()
        {
            const string badSrc = "local a = 1\nlocal b = if then end";
            var ex = Assert.Throws<LuaCompileException>(() =>
                LuaCompiler.Compile(badSrc, "broken.lua"));
            Assert.Equal("broken.lua", ex.SourceName);
            Assert.Equal(2, ex.Line);
        }
    }
}
