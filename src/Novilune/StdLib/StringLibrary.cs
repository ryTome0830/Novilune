using System;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// Lua 5.3/5.5 準拠の標準 <c>string</c> ライブラリ。
    /// - StringLibrary.cs         : 登録・基本文字列操作（len, byte, char, sub, rep, reverse, lower, upper）
    /// - StringLibrary.Format.cs  : string.format
    /// - StringLibrary.Pattern.cs : Lua パターンマッチ（find, match, gmatch, gsub）
    /// </summary>
    static partial class StringLibrary
    {
        public static void Register(NoviluneVM vm)
        {
            LuaTable strLib = new(arrayCapacity: 0, hashCapacity: 16);
            strLib.TryRawSet(new LuaValue("len"), new LuaValue((LuaNativeFunction)Len));
            strLib.TryRawSet(new LuaValue("byte"), new LuaValue((LuaNativeFunction)Byte));
            strLib.TryRawSet(new LuaValue("char"), new LuaValue((LuaNativeFunction)Char));
            strLib.TryRawSet(new LuaValue("sub"), new LuaValue((LuaNativeFunction)Sub));
            strLib.TryRawSet(new LuaValue("rep"), new LuaValue((LuaNativeFunction)Rep));
            strLib.TryRawSet(new LuaValue("reverse"), new LuaValue((LuaNativeFunction)Reverse));
            strLib.TryRawSet(new LuaValue("lower"), new LuaValue((LuaNativeFunction)Lower));
            strLib.TryRawSet(new LuaValue("upper"), new LuaValue((LuaNativeFunction)Upper));
            strLib.TryRawSet(new LuaValue("format"), new LuaValue((LuaNativeFunction)Format));
            strLib.TryRawSet(new LuaValue("find"), new LuaValue((LuaNativeFunction)Find));
            strLib.TryRawSet(new LuaValue("match"), new LuaValue((LuaNativeFunction)Match));
            strLib.TryRawSet(new LuaValue("gmatch"), new LuaValue((LuaNativeFunction)GMatch));
            strLib.TryRawSet(new LuaValue("gsub"), new LuaValue((LuaNativeFunction)GSub));
            strLib.TryRawSet(new LuaValue("pack"), new LuaValue((LuaNativeFunction)Pack));
            strLib.TryRawSet(new LuaValue("unpack"), new LuaValue((LuaNativeFunction)Unpack));
            strLib.TryRawSet(new LuaValue("packsize"), new LuaValue((LuaNativeFunction)PackSize));
            strLib.TryRawSet(new LuaValue("dump"), new LuaValue((LuaNativeFunction)Dump));

            vm.Globals.TryRawSet(new LuaValue("string"), new LuaValue(strLib));

            // 文字列型共通メタテーブルを設定（("abc"):upper() / s:sub(1, 2) ＋ Lua 5.4 方式の文字列算術メタメソッド）
            LuaTable strMt = new(arrayCapacity: 0, hashCapacity: 10);
            strMt.TryRawSet(NoviluneVM.MetaKeys.Index, new LuaValue(strLib));
            RegisterArithMetamethods(strMt);
            vm.StringMetatable = strMt;
        }

        // string.dump(function [, strip]) — Lua 関数を .nlc バイナリ文字列へ直列化
        static NativeCallResult Dump(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'string.dump' (function expected)");
            }

            LuaPrototype? proto = args[0].AsObject switch
            {
                LuaClosure c => c.Prototype,
                LuaPrototype p => p,
                _ => null,
            };

            if (proto is null)
            {
                return ctx.Error("unable to dump given function");
            }

            var strip = args.Length >= 2 && args[1].IsTruthy;
            var bytes = NoviluneBinary.Save(proto, ctx.Vm.BinaryLoadScrambler, embedSeed: true, stripDebugInfo: strip);
            return ctx.Return(new LuaValue(NoviluneBinary.ToBinaryLuaString(bytes)));
        }

        // string.len(s) — バイト長を返す（#s / rawlen(s) と統一）
        static NativeCallResult Len(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.len' (string expected)");
            }

            return ctx.Return(new LuaValue((long)LuaUtf8Bytes.GetByteCount(s)));
        }

        // string.byte(s [, i [, j]]) — 1-based バイト列の指定範囲を整数列で返す
        static NativeCallResult Byte(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.byte' (string expected)");
            }

            long iArg = 1;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (!TryGetInt(args[1], out iArg))
                {
                    return ctx.Error("bad argument #2 to 'string.byte' (integer expected)");
                }
            }

            long jArg = iArg;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out jArg))
                {
                    return ctx.Error("bad argument #3 to 'string.byte' (integer expected)");
                }
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var start = ResolveStartPos(iArg, bytes.Length);
            var end = ResolveEndPos(jArg, bytes.Length);
            if (start > end)
            {
                return ctx.Return();
            }

            for (var k = start; k <= end; k++)
            {
                ctx.PushResult(new LuaValue((long)bytes[k - 1]));
            }
            return ctx.Return();
        }

        // string.char(...) — 0..255 の整数列を無損失バイト文字列化
        static NativeCallResult Char(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length == 0)
            {
                return ctx.Return(new LuaValue(string.Empty));
            }

            var bytes = new byte[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                if (!TryGetInt(args[i], out var code))
                {
                    return ctx.Error($"bad argument #{i + 1} to 'string.char' (integer expected)");
                }

                if (code < 0 || code > 255)
                {
                    return ctx.Error($"bad argument #{i + 1} to 'string.char' (value out of range)");
                }

                bytes[i] = (byte)code;
            }

            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(bytes)));
        }

        // string.sub(s, i [, j]) — 1-based バイト範囲スライス（負インデックス対応）
        static NativeCallResult Sub(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.sub' (string expected)");
            }

            if (args.Length < 2 || !TryGetInt(args[1], out var iArg))
            {
                return ctx.Error("bad argument #2 to 'string.sub' (integer expected)");
            }

            long jArg = -1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out jArg))
                {
                    return ctx.Error("bad argument #3 to 'string.sub' (integer expected)");
                }
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            var start = ResolveStartPos(iArg, bytes.Length);
            var end = ResolveEndPos(jArg, bytes.Length);
            if (start > end)
            {
                return ctx.Return(new LuaValue(string.Empty));
            }

            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(bytes, start - 1, end - start + 1)));
        }

        // string.rep(s, n [, sep])
        static NativeCallResult Rep(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.rep' (string expected)");
            }

            if (args.Length < 2 || !TryGetInt(args[1], out var n))
            {
                return ctx.Error("bad argument #2 to 'string.rep' (integer expected)");
            }

            var sep = string.Empty;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetStringArg(args, 2, out sep))
                {
                    return ctx.Error("bad argument #3 to 'string.rep' (string expected)");
                }
            }

            if (n <= 0)
            {
                return ctx.Return(new LuaValue(string.Empty));
            }

            if (n == 1)
            {
                return ctx.Return(new LuaValue(s));
            }

            // メモリ爆弾対策: UTF-8 バイト長ベースで生成結果サイズの上限チェック（VM 設定上限を尊重）
            var maxBytes = ctx.Vm.MaxStringBytes;
            var sBytes = (long)LuaUtf8Bytes.GetByteCount(s);
            var sepBytes = (long)LuaUtf8Bytes.GetByteCount(sep);
            if (sBytes + sepBytes > 0)
            {
                var maxCount = (maxBytes + sepBytes) / (sBytes + sepBytes);
                if (n > maxCount)
                {
                    return ctx.Error("resulting string too large (memory protection)");
                }
            }

            var sLen = (long)s.Length;
            var sepLen = (long)sep.Length;
            var totalChars = (int)Math.Min(n * sLen + (n - 1) * sepLen, int.MaxValue);
            StringBuilder sb = new(totalChars);
            for (long i = 0; i < n; i++)
            {
                if (i > 0 && sep.Length > 0) { sb.Append(sep); }
                sb.Append(s);
            }

            var result = sb.ToString();
            if (LuaUtf8Bytes.ContainsRawSurrogateEscape(result))
            {
                result = LuaUtf8Bytes.FromBytes(LuaUtf8Bytes.GetBytes(result));
            }
            return ctx.Return(new LuaValue(result));
        }

        // string.reverse(s) — Lua 5.3 準拠のバイト単位反転（バイナリパック文字列のエンディアン反転にも完全対応）
        static NativeCallResult Reverse(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.reverse' (string expected)");
            }

            if (s.Length <= 1 && LuaUtf8Bytes.GetByteCount(s) <= 1)
            {
                return ctx.Return(new LuaValue(s));
            }

            var bytes = LuaUtf8Bytes.GetBytes(s);
            Array.Reverse(bytes);
            return ctx.Return(new LuaValue(LuaUtf8Bytes.FromBytes(bytes)));
        }

        // string.lower(s) — Lua C ロケール準拠（ASCII A-Z のみ変換）
        static NativeCallResult Lower(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.lower' (string expected)");
            }

            var changed = false;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] >= 'A' && s[i] <= 'Z') { changed = true; break; }
            }

            if (!changed) { return ctx.Return(new LuaValue(s)); }

            var chars = s.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= 'A' && chars[i] <= 'Z')
                {
                    chars[i] = (char)(chars[i] + ('a' - 'A'));
                }
            }

            return ctx.Return(new LuaValue(new string(chars)));
        }

        // string.upper(s) — Lua C ロケール準拠（ASCII a-z のみ変換）
        static NativeCallResult Upper(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var s))
            {
                return ctx.Error("bad argument #1 to 'string.upper' (string expected)");
            }

            var changed = false;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] >= 'a' && s[i] <= 'z') { changed = true; break; }
            }

            if (!changed) { return ctx.Return(new LuaValue(s)); }

            var chars = s.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= 'a' && chars[i] <= 'z')
                {
                    chars[i] = (char)(chars[i] - ('a' - 'A'));
                }
            }

            return ctx.Return(new LuaValue(new string(chars)));
        }

        // ============================================================
        // 共通ヘルパ（Lua 文字列強制・1-based インデックス正規化）
        // ============================================================

        static bool TryGetStringArg(ReadOnlySpan<LuaValue> args, int index, out string result)
        {
            if ((uint)index >= (uint)args.Length)
            {
                result = string.Empty;
                return false;
            }

            var v = args[index];
            if (v.AsObject is string s)
            {
                result = s;
                return true;
            }

            // Lua 仕様: string.* の文字列引数は数値も暗黙に文字列へ変換される
            if (v.IsNumeric)
            {
                result = v.ToString();
                return true;
            }

            result = string.Empty;
            return false;
        }

        static bool TryGetInt(LuaValue v, out long value)
        {
            if (v.IsInteger) { value = v.AsInteger; return true; }
            if (v.IsNumber)
            {
                var d = v.AsNumber;
                if (!double.IsNaN(d) && !double.IsInfinity(d)
                    && d >= -9223372036854775808.0 && d < 9223372036854775808.0
                    && Math.Truncate(d) == d)
                {
                    value = (long)d;
                    return true;
                }
            }

            value = 0;
            return false;
        }

        // 開始位置の正規化（負数は末尾から折り返し、最小 1 にクランプ）
        static int ResolveStartPos(long pos, int len)
        {
            if (pos < 0) { pos = len + pos + 1; }
            if (pos < 1) { return 1; }
            if (pos > len + 1) { return len + 1; }
            return (int)pos;
        }

        // 終了位置の正規化（負数は末尾から折り返し、最大 len にクランプ）
        static int ResolveEndPos(long pos, int len)
        {
            if (pos < 0) { pos = len + pos + 1; }
            if (pos < 0) { return 0; }
            if (pos > len) { return len; }
            return (int)pos;
        }
    }
}
