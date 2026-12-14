using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class StringLibraryAndCompileOptionsTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, LuaCompileOptions? options = null)
        {
            var proto = LuaCompiler.Compile(source, "string_test.lua", options);
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        // ============================================================
        // LuaCompileOptions: io / os / debug & ForbiddenGlobals
        // ============================================================

        [Fact]
        public void CompileOptionsForbidsIoOsDebugByDefaultAndAllowsOptIn()
        {
            var exIo = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("return io.open('a')"));
            Assert.Contains("io", exIo.Message);

            var exOs = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("return os.clock()"));
            Assert.Contains("os", exOs.Message);

            var exDebug = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("return debug.traceback()"));
            Assert.Contains("debug", exDebug.Message);

            var exDecl = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("global io = 1"));
            Assert.Contains("io", exDecl.Message);

            // ローカル変数として同名を使う場合はシャドーイング可能
            var (localRes, localVm) = RunLua("local io = 10; local os = 20; local debug = 30; return io + os + debug");
            Assert.True(localRes.IsSuccess, localRes.ErrorMessage);
            Assert.Equal(60L, localVm.GetResult(0).AsInteger);

            // 明示許可オプションならコンパイルが通る
            var allowedOpts = new LuaCompileOptions
            {
                IsUseIOLibrary = true,
                IsUseOSLibrary = true,
                IsUseDebugLibrary = true,
            };
            var proto = LuaCompiler.Compile("return io, os, debug", options: allowedOpts);
            Assert.NotNull(proto);
        }

        [Fact]
        public void CompileOptionsForbiddenGlobalsBlocksCustomNames()
        {
            var opts = new LuaCompileOptions
            {
                ForbiddenGlobals = new[] { "loadfile", "dofile" },
            };

            var ex = Assert.Throws<LuaCompileException>(() => LuaCompiler.Compile("return loadfile('x.lua')", options: opts));
            Assert.Contains("loadfile", ex.Message);
        }

        // ============================================================
        // string 基本操作: len / byte / char / sub / rep / reverse / lower / upper
        // ============================================================

        [Fact]
        public void StringBasicOperationsWorkForAsciiAndUtf8()
        {
            const string src = @"
                local lenAscii = string.len('hello')
                local lenJp = string.len('あいう')
                local b1, b2, b3 = string.byte('ABC', 1, -1)
                local ch = string.char(65, 66, 67)
                local sub1 = string.sub('abcdef', 2, 4)
                local subNeg = string.sub('abcdef', -3)
                local subEmpty = string.sub('abcdef', 5, 2)
                local subJp = string.sub('あいう', 1, 6)
                local rep = string.rep('ab', 3, '-')
                local repZero = string.rep('ab', 0)
                local rev = string.reverse('hello')
                local revJpRoundTrip = string.reverse(string.reverse('あいう'))
                local low = string.lower('AbC123あ')
                local up = string.upper('AbC123あ')
                return lenAscii, lenJp, b1, b2, b3, ch, sub1, subNeg, subEmpty, subJp, rep, repZero, rev, revJpRoundTrip, low, up
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(5L, vm.GetResult(0).AsInteger);
            Assert.Equal(9L, vm.GetResult(1).AsInteger);
            Assert.Equal(65L, vm.GetResult(2).AsInteger);
            Assert.Equal(66L, vm.GetResult(3).AsInteger);
            Assert.Equal(67L, vm.GetResult(4).AsInteger);
            Assert.Equal("ABC", vm.GetResult(5).AsObject);
            Assert.Equal("bcd", vm.GetResult(6).AsObject);
            Assert.Equal("def", vm.GetResult(7).AsObject);
            Assert.Equal("", vm.GetResult(8).AsObject);
            Assert.Equal("あい", vm.GetResult(9).AsObject);
            Assert.Equal("ab-ab-ab", vm.GetResult(10).AsObject);
            Assert.Equal("", vm.GetResult(11).AsObject);
            Assert.Equal("olleh", vm.GetResult(12).AsObject);
            Assert.Equal("あいう", vm.GetResult(13).AsObject);
            Assert.Equal("abc123あ", vm.GetResult(14).AsObject);
            Assert.Equal("ABC123あ", vm.GetResult(15).AsObject);
        }

        [Fact]
        public void StringRepProtectsAgainstMemoryBomb()
        {
            var (res, _) = RunLua("return string.rep('abcdefgh', 10000000)");
            Assert.False(res.IsSuccess);
            Assert.Contains("too large", res.ErrorMessage);
        }

        // ============================================================
        // string.format
        // ============================================================

        [Fact]
        public void StringFormatSupportsAllCommonLuaSpecifiers()
        {
            const string src = @"
                local s1 = string.format('HP:%04d/%-4d %+d %%', 42, 100, 7)
                local s2 = string.format('%x %#X %o %u', 255, 255, 8, 12)
                local s3 = string.format('%.2f %e %.3g', 3.14159, 12.5, 123.456)
                local s4 = string.format('[%5.3s][%c]', 'abcdef', 65)
                local s5 = string.format('%q %q %q', 'a""b\nc', true, nil)
                return s1, s2, s3, s4, s5
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("HP:0042/100  +7 %", vm.GetResult(0).AsObject);
            Assert.Equal("ff 0XFF 10 12", vm.GetResult(1).AsObject);
            Assert.Equal("3.14 1.250000e+01 123", vm.GetResult(2).AsObject);
            Assert.Equal("[  abc][A]", vm.GetResult(3).AsObject);
            Assert.Equal("\"a\\\"b\\\nc\" true nil", vm.GetResult(4).AsObject);
        }

        // ============================================================
        // Lua パターンマッチ: find / match / gmatch / gsub
        // ============================================================

        [Fact]
        public void StringFindAndMatchSupportPlainPatternsCapturesBalanceAndFrontier()
        {
            const string src = @"
                local p1, p2 = string.find('a.b.c', '.', 1, true)
                local f1, f2, key, val = string.find('  hp = 120; ', '(%a+)%s*=%s*(%d+)')
                local m1, m2 = string.match('2026-12-11', '^(%d+)%-(%d+)%-%d+$')
                local lazy = string.match('<a><b>', '<.->')
                local bal = string.match('f(a, (b, c)) + 1', '%b()')
                local pos = string.match('hello world', '()world')
                local backref = string.match('foo=bar foo', '(%w+)=%w+ %1')
                local frontier = string.match('the cat sat', '%f[%a]cat%f[%A]')
                local jpStart, jpEnd = string.find('あいうabcえお', 'abc')
                local jpSlice = string.sub('あいうabcえお', jpStart, jpEnd)
                return p1, p2, f1, f2, key, val, m1, m2, lazy, bal, pos, backref, frontier, jpSlice
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(2L, vm.GetResult(0).AsInteger);
            Assert.Equal(2L, vm.GetResult(1).AsInteger);
            Assert.Equal(3L, vm.GetResult(2).AsInteger);
            Assert.Equal(10L, vm.GetResult(3).AsInteger);
            Assert.Equal("hp", vm.GetResult(4).AsObject);
            Assert.Equal("120", vm.GetResult(5).AsObject);
            Assert.Equal("2026", vm.GetResult(6).AsObject);
            Assert.Equal("12", vm.GetResult(7).AsObject);
            Assert.Equal("<a>", vm.GetResult(8).AsObject);
            Assert.Equal("(a, (b, c))", vm.GetResult(9).AsObject);
            Assert.Equal(7L, vm.GetResult(10).AsInteger);
            Assert.Equal("foo", vm.GetResult(11).AsObject);
            Assert.Equal("cat", vm.GetResult(12).AsObject);
            Assert.Equal("abc", vm.GetResult(13).AsObject);
        }

        [Fact]
        public void StringGMatchIteratesPairsInGenericFor()
        {
            const string src = @"
                local out = {}
                local n = 0
                for k, v in string.gmatch('hp=100, mp=50, lv=7', '(%a+)=(%d+)') do
                    n = n + 1
                    out[k] = tonumber(v)
                end
                return n, out.hp, out.mp, out.lv
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(3L, vm.GetResult(0).AsInteger);
            Assert.Equal(100L, vm.GetResult(1).AsInteger);
            Assert.Equal(50L, vm.GetResult(2).AsInteger);
            Assert.Equal(7L, vm.GetResult(3).AsInteger);
        }

        [Fact]
        public void StringGSubSupportsStringAndTableReplacementAndLimit()
        {
            const string src = @"
                local r1, c1 = string.gsub('hello world', '(%w+)', '%1-%1')
                local r2, c2 = string.gsub('a=1, b=2, c=3', '(%a)=(%d)', '%2:%1', 2)
                local tbl = { name = 'Asahi', lv = 99 }
                local r3, c3 = string.gsub('Hello $name! Lv=$lv ($missing)', '%$(%w+)', tbl)
                local r4, c4 = string.gsub('abc', '', '-')
                local r5, c5 = string.gsub('100%', '%%', '%%pct')
                return r1, c1, r2, c2, r3, c3, r4, c4, r5, c5
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("hello-hello world-world", vm.GetResult(0).AsObject);
            Assert.Equal(2L, vm.GetResult(1).AsInteger);
            Assert.Equal("1:a, 2:b, c=3", vm.GetResult(2).AsObject);
            Assert.Equal(2L, vm.GetResult(3).AsInteger);
            Assert.Equal("Hello Asahi! Lv=99 ($missing)", vm.GetResult(4).AsObject);
            Assert.Equal(3L, vm.GetResult(5).AsInteger);
            Assert.Equal("-a-b-c-", vm.GetResult(6).AsObject);
            Assert.Equal(4L, vm.GetResult(7).AsInteger);
            Assert.Equal("100%pct", vm.GetResult(8).AsObject);
            Assert.Equal(1L, vm.GetResult(9).AsInteger);
        }

        [Fact]
        public void MalformedPatternsFaultCleanly()
        {
            var (r1, _) = RunLua("return string.find('abc', '(abc')");
            Assert.False(r1.IsSuccess);
            Assert.Contains("unfinished capture", r1.ErrorMessage);

            var (r2, _) = RunLua("return string.find('abc', '[a-z')");
            Assert.False(r2.IsSuccess);
            Assert.Contains("missing ']'", r2.ErrorMessage);

            var (r3, _) = RunLua("return string.gsub('abc', '(abc', 'x')");
            Assert.False(r3.IsSuccess);
            Assert.Contains("unfinished capture", r3.ErrorMessage);
        }
    }
}
