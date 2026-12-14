using System;
using System.Collections.Generic;
using System.IO;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class Utf8AndPackTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, LuaCompileOptions? options = null)
        {
            var opts = options ?? new LuaCompileOptions();
            var proto = LuaCompiler.Compile(source, "utf8_pack_test.lua", opts);
            NoviluneVM vm = new();
            NoviluneStdLib.Register(vm);
            vm.EnableTextLoad(opts);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        // ============================================================
        // LuaUtf8Bytes (PEP-383) 無損失バイト⇔string ラウンドトリップ
        // ============================================================

        [Fact]
        public void LuaUtf8BytesPreservesAllRawBytesAndValidUtf8()
        {
            var allBytes = new byte[256];
            for (var i = 0; i < 256; i++) { allBytes[i] = (byte)i; }

            var encoded = LuaUtf8Bytes.FromBytes(allBytes);
            Assert.Equal(256, LuaUtf8Bytes.GetByteCount(encoded));
            Assert.Equal(allBytes, LuaUtf8Bytes.GetBytes(encoded));

            // 通常の UTF-8 テキスト（日本語・絵文字）は通常の C# string として一致する
            const string text = "月と太陽🌙ABC";
            var utf8Bytes = System.Text.Encoding.UTF8.GetBytes(text);
            Assert.Equal(text, LuaUtf8Bytes.FromBytes(utf8Bytes));
            Assert.Equal(utf8Bytes, LuaUtf8Bytes.GetBytes(text));

            // 境界跨ぎの連結（"\xE3\x81" .. "\x82" == "あ"）が正規化されること
            var head = LuaUtf8Bytes.FromBytes(new byte[] { 0xE3, 0x81 });
            var tail = LuaUtf8Bytes.FromBytes(new byte[] { 0x82 });
            Assert.Equal("あ", LuaUtf8Bytes.Concat(head, tail));

            // バイト順比較が UTF-8 / 生バイト列の辞書順と一致すること
            var raw80 = LuaUtf8Bytes.FromBytes(new byte[] { 0x80 });
            var rawC3 = LuaUtf8Bytes.FromBytes(new byte[] { 0xC3, 0xA4 }); // "ä"
            Assert.True(LuaUtf8Bytes.CompareOrdinalBytes(raw80, rawC3) < 0);
        }

        // ============================================================
        // utf8 標準ライブラリ
        // ============================================================

        [Fact]
        public void Utf8LibrarySupportsLenCharCodepointCodesOffsetAndValidation()
        {
            const string src = @"
                local s = 'あいうA🌙'
                local len = utf8.len(s)
                local c1, c2, c3, c4, c5 = utf8.codepoint(s, 1, #s)
                local rebuilt = utf8.char(c1, c2, c3, c4, c5)

                local pts = {}
                for p, c in utf8.codes(s) do
                    pts[#pts + 1] = p .. ':' .. c
                end

                local off3 = utf8.offset(s, 3)
                local offNeg1 = utf8.offset(s, -1)
                local offZero = utf8.offset(s, 0, 5) -- 'い' (バイト 4..6) の途中から先頭へ巻き戻し

                -- 不正 UTF-8 検出（nil, エラー位置）
                local badLen, badPos = utf8.len('ab\xFFcd')

                -- charpattern による 1 文字走査
                local matchCount = 0
                for _ in string.gmatch(s, utf8.charpattern) do
                    matchCount = matchCount + 1
                end

                return len, rebuilt == s, #pts, pts[1], pts[5], off3, offNeg1, offZero, badLen, badPos, matchCount
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(5L, vm.GetResult(0).AsInteger);
            Assert.True(vm.GetResult(1).AsBoolean);
            Assert.Equal(5L, vm.GetResult(2).AsInteger);
            Assert.Equal("1:12354", vm.GetResult(3).AsObject);
            Assert.Equal("11:127769", vm.GetResult(4).AsObject);
            Assert.Equal(7L, vm.GetResult(5).AsInteger);
            Assert.Equal(11L, vm.GetResult(6).AsInteger);
            Assert.Equal(4L, vm.GetResult(7).AsInteger);
            Assert.True(vm.GetResult(8).IsNil);
            Assert.Equal(3L, vm.GetResult(9).AsInteger);
            Assert.Equal(5L, vm.GetResult(10).AsInteger);
        }

        // ============================================================
        // string.pack / string.unpack / string.packsize
        // ============================================================

        [Fact]
        public void StringPackUnpackAndPacksizeHandleEndiannessAlignmentAndStrings()
        {
            const string src = @"
                -- エンディアン・可変バイト整数・浮動小数点・文字列
                local packed = string.pack('<i4>I2f d z s1 c3', -123456, 0xABCD, 1.5, math.pi, 'hi', 'lua', 'XYZ')
                local a, b, c, d, e, f, g, nextPos = string.unpack('<i4>I2f d z s1 c3', packed)

                -- アライメントと packsize
                local sz = string.packsize('!4 b i4 Xl')
                local aligned = string.pack('!4 b i4', 0x7F, 0x11223344)
                local ab1, ab2 = string.unpack('!4 b i4', aligned)

                -- 16 バイト整数符号拡張
                local p16 = string.pack('>i16', -1)
                local u16 = string.unpack('>i16', p16)

                -- 可変長フォーマットに対する packsize エラー
                local okVar = pcall(string.packsize, 's')
                -- 整数オーバーフローエラー
                local okOvf = pcall(string.pack, 'i1', 128)

                return a, b, c, d == math.pi, e, f, g, nextPos == #packed + 1,
                       sz, #aligned, ab1, ab2, #p16, u16, okVar, okOvf
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(-123456L, vm.GetResult(0).AsInteger);
            Assert.Equal(0xABCDL, vm.GetResult(1).AsInteger);
            Assert.Equal(1.5, vm.GetResult(2).AsNumber, 6);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.Equal("hi", vm.GetResult(4).AsObject);
            Assert.Equal("lua", vm.GetResult(5).AsObject);
            Assert.Equal("XYZ", vm.GetResult(6).AsObject);
            Assert.True(vm.GetResult(7).AsBoolean);
            Assert.Equal(8L, vm.GetResult(8).AsInteger);
            Assert.Equal(8L, vm.GetResult(9).AsInteger);
            Assert.Equal(0x7FL, vm.GetResult(10).AsInteger);
            Assert.Equal(0x11223344L, vm.GetResult(11).AsInteger);
            Assert.Equal(16L, vm.GetResult(12).AsInteger);
            Assert.Equal(-1L, vm.GetResult(13).AsInteger);
            Assert.False(vm.GetResult(14).AsBoolean);
            Assert.False(vm.GetResult(15).AsBoolean);
        }

        // ============================================================
        // string.format (%a/%A, %q, %s + __tostring/__name, 修飾子検証) & gsub __index & concat maxi
        // ============================================================

        [Fact]
        public void StringFormatHexFloatQuotedMetamethodsAndGsubIndexWork()
        {
            const string src = @"
                -- %a / %A の完全ラウンドトリップと丸め
                local hexPi = string.format('%a', math.pi)
                local hexNegZero = string.format('%a', -0.0)
                local hexRounded = string.format('%+.2A', 12)

                -- %q の全型リテラル往復
                local orig = '\0\1\255""line\nbreak'
                local qStr = load('return ' .. string.format('%q', orig))()
                local qPi = load('return ' .. string.format('%q', math.pi))()
                local qMin = load('return ' .. string.format('%q', math.mininteger))()

                -- %s と __tostring / __name および NUL 検証
                local obj = setmetatable({}, { __tostring = function() return 'META' end })
                local objName = setmetatable({}, { __name = 'Hero' })
                local sMeta = string.format('%s %.6s', obj, objName)
                local okZeroMod = pcall(string.format, '%5s', 'a\0b')
                local okTooLong = pcall(string.format, '%100d', 1)
                local okRepFlag = pcall(string.format, '%00d', 1)

                -- string.gsub の __index 付きテーブル置換
                local repl = setmetatable({}, { __index = function(_, k) return string.upper(k) end })
                local gsubRes = string.gsub('a alo b hi', '%w%w+', repl)

                -- table.concat の math.maxinteger 境界
                local maxi = math.maxinteger
                local catMax = table.concat({ [maxi - 1] = 'y', [maxi] = 'alo' }, '-', maxi - 1, maxi)

                return tonumber(hexPi) == math.pi, hexNegZero, hexRounded,
                       qStr == orig, qPi == math.pi, qMin == math.mininteger,
                       sMeta, okZeroMod, okTooLong, okRepFlag, gsubRes, catMax
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.True(vm.GetResult(0).AsBoolean);
            Assert.Equal("-0x0p+0", vm.GetResult(1).AsObject);
            Assert.Equal("+0X1.80P+3", vm.GetResult(2).AsObject);
            Assert.True(vm.GetResult(3).AsBoolean);
            Assert.True(vm.GetResult(4).AsBoolean);
            Assert.True(vm.GetResult(5).AsBoolean);
            Assert.Equal("META Hero: ", vm.GetResult(6).AsObject);
            Assert.False(vm.GetResult(7).AsBoolean);
            Assert.False(vm.GetResult(8).AsBoolean);
            Assert.False(vm.GetResult(9).AsBoolean);
            Assert.Equal("a ALO b HI", vm.GetResult(10).AsObject);
            Assert.Equal("y-alo", vm.GetResult(11).AsObject);
        }

        // ============================================================
        // Lua 5.3.4 公式テストスイート回帰テスト（utf8 / tpack / pm / strings / bitwise / vararg）
        // ============================================================

        [Theory]
        [InlineData("utf8.lua", false)]
        [InlineData("tpack.lua", false)]
        [InlineData("pm.lua", false)]
        [InlineData("strings.lua", true)]
        [InlineData("bitwise.lua", false)]
        [InlineData("vararg.lua", false)]
        public void OfficialLua534SuitePasses(string scriptFileName, bool portableMode)
        {
            var suiteDir = FindLua534TestSuiteDir();
            if (suiteDir is null)
            {
                return; // 公式テスト一式が配置されていない環境ではスキップ
            }

            var path = Path.Combine(suiteDir, scriptFileName);
            if (!File.Exists(path))
            {
                return;
            }

            var rawBytes = File.ReadAllBytes(path);
            var compileOptions = new LuaCompileOptions
            {
                IsUseOSLibrary = portableMode,
            };
            var proto = LuaCompiler.Compile(rawBytes, scriptFileName, compileOptions);

            List<string> lines = new();
            NoviluneVM vm = new(
                instructionBudget: 50_000_000,
                outputHandler: lines.Add);
            NoviluneStdLib.Register(vm);
            if (portableMode)
            {
                vm.Globals.TryRawSet(new LuaValue("_port"), LuaValue.True);
            }
            vm.EnableTextLoad(compileOptions);

            var res = vm.Execute(proto);
            Assert.True(res.IsSuccess, $"{scriptFileName} failed: {res.ErrorMessage} (pc={res.FaultPc})");
            Assert.NotEmpty(lines);
            Assert.True(
                string.Equals(lines[lines.Count - 1], "OK", StringComparison.OrdinalIgnoreCase),
                $"{scriptFileName} last line was '{lines[lines.Count - 1]}'");
        }

        static string? FindLua534TestSuiteDir()
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                var candidate = Path.Combine(dir, "tests", "lua-5.3.4-tests");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }
    }
}
