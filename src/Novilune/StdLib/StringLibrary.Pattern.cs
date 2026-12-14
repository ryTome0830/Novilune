using System;
using System.Collections.Generic;
using System.Text;

namespace Novilune
{
    // Lua 5.3/5.5 パターンマッチ実装担当（string.find / string.match / string.gmatch / string.gsub）
    static partial class StringLibrary
    {
        const int MaxCaptures = 32;
        const int MaxMatchDepth = 200; // 本家 Lua の MAXCCALLS=200 と同じ再帰上限（サンドボックス保護）
        const int CapUnfinished = -1;
        const int CapPosition = -2;

        sealed class LuaPatternException : Exception
        {
            public LuaPatternException(string message) : base(message) { }
        }

        // string.find(s, pattern [, init [, plain]])
        static NativeCallResult Find(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => FindAux(ref ctx, args, isFind: true);

        // string.match(s, pattern [, init])
        static NativeCallResult Match(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            => FindAux(ref ctx, args, isFind: false);

        static NativeCallResult FindAux(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args, bool isFind)
        {
            var fnName = isFind ? "string.find" : "string.match";
            if (!TryGetStringArg(args, 0, out var srcStr))
            {
                return ctx.Error($"bad argument #1 to '{fnName}' (string expected)");
            }

            if (!TryGetStringArg(args, 1, out var patStr))
            {
                return ctx.Error($"bad argument #2 to '{fnName}' (string expected)");
            }

            var src = LuaUtf8Bytes.GetBytes(srcStr);
            var pat = LuaUtf8Bytes.GetBytes(patStr);

            long initArg = 1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out initArg))
                {
                    return ctx.Error($"bad argument #3 to '{fnName}' (integer expected)");
                }
            }

            var init = NormalizeInitPos(initArg, src.Length);
            if (init > src.Length)
            {
                return ctx.Return(LuaValue.Nil);
            }

            var plain = isFind && args.Length >= 4 && args[3].IsTruthy;
            if (isFind && (plain || !HasSpecialPatternChars(pat)))
            {
                var found = IndexOfBytes(src, pat, init);
                if (found < 0)
                {
                    return ctx.Return(LuaValue.Nil);
                }

                return ctx.Return(new LuaValue((long)(found + 1)), new LuaValue((long)(found + pat.Length)));
            }

            var anchor = pat.Length > 0 && pat[0] == (byte)'^';
            var patStart = anchor ? 1 : 0;
            MatchState state = new(src, pat);

            try
            {
                for (var s = init; s <= src.Length; s++)
                {
                    state.Reset();
                    var end = state.Match(s, patStart);
                    if (end >= 0)
                    {
                        if (isFind)
                        {
                            ctx.PushResult(new LuaValue((long)(s + 1)));
                            ctx.PushResult(new LuaValue((long)end));
                            state.PushCaptures(ref ctx, s, end, pushWholeIfNone: false);
                        }
                        else
                        {
                            state.PushCaptures(ref ctx, s, end, pushWholeIfNone: true);
                        }
                        return ctx.Return();
                    }

                    if (anchor) { break; }
                }
            }
            catch (LuaPatternException ex)
            {
                return ctx.Error(ex.Message);
            }

            return ctx.Return(LuaValue.Nil);
        }

        // string.gmatch(s, pattern [, init])
        static NativeCallResult GMatch(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var srcStr))
            {
                return ctx.Error("bad argument #1 to 'string.gmatch' (string expected)");
            }

            if (!TryGetStringArg(args, 1, out var patStr))
            {
                return ctx.Error("bad argument #2 to 'string.gmatch' (string expected)");
            }

            var src = LuaUtf8Bytes.GetBytes(srcStr);
            var pat = LuaUtf8Bytes.GetBytes(patStr);

            long initArg = 1;
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (!TryGetInt(args[2], out initArg))
                {
                    return ctx.Error("bad argument #3 to 'string.gmatch' (integer expected)");
                }
            }

            var startPos = NormalizeInitPos(initArg, src.Length);
            GMatchIterator iterator = new(src, pat, startPos);
            LuaNativeFunction nextFn = iterator.Next;
            return ctx.Return(new LuaValue(nextFn));
        }

        sealed class GMatchIterator
        {
            readonly byte[] _src;
            readonly byte[] _pat;
            readonly MatchState _state;
            int _pos;
            int _lastEnd = -1;

            public GMatchIterator(byte[] src, byte[] pat, int startPos)
            {
                _src = src;
                _pat = pat;
                _state = new MatchState(src, pat);
                _pos = startPos;
            }

            public NativeCallResult Next(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
            {
                try
                {
                    while (_pos <= _src.Length)
                    {
                        _state.Reset();
                        var end = _state.Match(_pos, 0);
                        if (end >= 0 && end != _lastEnd)
                        {
                            var matchStart = _pos;
                            _lastEnd = end;
                            _pos = end;
                            _state.PushCaptures(ref ctx, matchStart, end, pushWholeIfNone: true);
                            return ctx.Return();
                        }

                        _pos++;
                    }
                }
                catch (LuaPatternException ex)
                {
                    return ctx.Error(ex.Message);
                }

                return ctx.Return(LuaValue.Nil);
            }
        }

        // string.gsub(s, pattern, repl [, n])
        static NativeCallResult GSub(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (!TryGetStringArg(args, 0, out var srcStr))
            {
                return ctx.Error("bad argument #1 to 'string.gsub' (string expected)");
            }

            if (!TryGetStringArg(args, 1, out var patStr))
            {
                return ctx.Error("bad argument #2 to 'string.gsub' (string expected)");
            }

            if (args.Length < 3)
            {
                return ctx.Error("bad argument #3 to 'string.gsub' (string/function/table expected)");
            }

            var replVal = args[2];
            byte[]? replBytes = null;
            LuaTable? replTable = null;
            var isFuncRepl = false;
            if (replVal.AsObject is string rs)
            {
                replBytes = LuaUtf8Bytes.GetBytes(rs);
            }
            else if (replVal.IsNumeric)
            {
                replBytes = LuaUtf8Bytes.GetBytes(replVal.ToString());
            }
            else if (replVal.AsObject is LuaTable rt)
            {
                replTable = rt;
            }
            else if (replVal.Type == LuaType.Function)
            {
                isFuncRepl = true;
            }
            else
            {
                return ctx.Error("bad argument #3 to 'string.gsub' (string/function/table expected)");
            }

            var src = LuaUtf8Bytes.GetBytes(srcStr);
            var pat = LuaUtf8Bytes.GetBytes(patStr);

            long maxReplace = src.Length + 1;
            if (args.Length >= 4 && !args[3].IsNil)
            {
                if (!TryGetInt(args[3], out maxReplace))
                {
                    return ctx.Error("bad argument #4 to 'string.gsub' (integer expected)");
                }
            }

            var anchor = pat.Length > 0 && pat[0] == (byte)'^';
            var patStart = anchor ? 1 : 0;
            MatchState state = new(src, pat);
            List<byte> output = new(src.Length);

            var count = 0L;
            var pos = 0;
            var lastEnd = -1;

            try
            {
                while (count < maxReplace)
                {
                    state.Reset();
                    var end = state.Match(pos, patStart);
                    if (end >= 0 && end != lastEnd)
                    {
                        state.EnsureAllCapturesClosed();
                        count++;
                        lastEnd = end;
                        if (replBytes != null)
                        {
                            AppendReplacementString(output, state, replBytes, pos, end);
                        }
                        else if (replTable != null)
                        {
                            if (!TryAppendReplacementTable(ctx.Vm, output, state, replVal, pos, end, out var tblErr))
                            {
                                return ctx.Error(tblErr!);
                            }
                        }
                        else if (isFuncRepl)
                        {
                            if (!TryAppendReplacementFunction(ctx.Vm, output, state, replVal, pos, end, out var fnErr))
                            {
                                return ctx.Error(fnErr!);
                            }
                        }

                        if (output.Count > ctx.Vm.MaxStringBytes)
                        {
                            return ctx.Error("resulting string too large (memory protection)");
                        }

                        pos = end;
                    }
                    else if (pos < src.Length)
                    {
                        output.Add(src[pos++]);
                    }
                    else
                    {
                        break;
                    }

                    if (anchor) { break; }
                }
            }
            catch (LuaPatternException ex)
            {
                return ctx.Error(ex.Message);
            }

            while (pos < src.Length)
            {
                output.Add(src[pos++]);
            }

            var resultStr = LuaUtf8Bytes.FromBytes(output.ToArray());
            return ctx.Return(new LuaValue(resultStr), new LuaValue(count));
        }

        static void AppendReplacementString(List<byte> output, MatchState state, byte[] repl, int matchStart, int matchEnd)
        {
            for (var i = 0; i < repl.Length; i++)
            {
                if (repl[i] != (byte)'%')
                {
                    output.Add(repl[i]);
                    continue;
                }

                i++;
                if (i >= repl.Length)
                {
                    throw new LuaPatternException("invalid use of '%' in replacement string");
                }

                var next = repl[i];
                if (next == (byte)'%')
                {
                    output.Add((byte)'%');
                }
                else if (next == (byte)'0')
                {
                    for (var k = matchStart; k < matchEnd; k++) { output.Add(state.Source[k]); }
                }
                else if (next >= (byte)'1' && next <= (byte)'9')
                {
                    var capVal = state.GetCaptureValue(next - (byte)'1', matchStart, matchEnd);
                    var capBytes = LuaUtf8Bytes.GetBytes(capVal.AsObject is string cs ? cs : capVal.ToString());
                    output.AddRange(capBytes);
                }
                else
                {
                    throw new LuaPatternException("invalid use of '%' in replacement string");
                }
            }
        }

        static bool TryAppendReplacementTable(
            NoviluneVM vm,
            List<byte> output,
            MatchState state,
            LuaValue tableVal,
            int matchStart,
            int matchEnd,
            out string? error)
        {
            var key = state.CaptureCount > 0
                ? state.GetCaptureValue(0, matchStart, matchEnd)
                : new LuaValue(LuaUtf8Bytes.FromBytes(state.Source, matchStart, matchEnd - matchStart));

            if (!vm.TryIndexWithMetatable(tableVal, key, out var val, out error))
            {
                return false;
            }

            if (!val.IsTruthy)
            {
                // nil または false なら元のマッチ部分をそのまま残す（Lua 仕様）
                for (var k = matchStart; k < matchEnd; k++) { output.Add(state.Source[k]); }
                error = null;
                return true;
            }

            if (val.AsObject is string s)
            {
                output.AddRange(LuaUtf8Bytes.GetBytes(s));
                error = null;
                return true;
            }

            if (val.IsNumeric)
            {
                output.AddRange(LuaUtf8Bytes.GetBytes(val.ToString()));
                error = null;
                return true;
            }

            error = $"invalid replacement value (a {GetLuaTypeName(val.Type)})";
            return false;
        }

        static bool TryAppendReplacementFunction(
            NoviluneVM vm,
            List<byte> output,
            MatchState state,
            LuaValue replFn,
            int matchStart,
            int matchEnd,
            out string? error)
        {
            var argCount = state.CaptureCount > 0 ? state.CaptureCount : 1;
            var fnArgs = new LuaValue[argCount];
            if (state.CaptureCount > 0)
            {
                for (var i = 0; i < state.CaptureCount; i++)
                {
                    fnArgs[i] = state.GetCaptureValue(i, matchStart, matchEnd);
                }
            }
            else
            {
                fnArgs[0] = new LuaValue(LuaUtf8Bytes.FromBytes(state.Source, matchStart, matchEnd - matchStart));
            }

            if (!vm.TryCallFunctionSingle(replFn, fnArgs, out var val, out error))
            {
                return false;
            }

            if (!val.IsTruthy)
            {
                for (var k = matchStart; k < matchEnd; k++) { output.Add(state.Source[k]); }
                error = null;
                return true;
            }

            if (val.AsObject is string s)
            {
                output.AddRange(LuaUtf8Bytes.GetBytes(s));
                error = null;
                return true;
            }

            if (val.IsNumeric)
            {
                output.AddRange(LuaUtf8Bytes.GetBytes(val.ToString()));
                error = null;
                return true;
            }

            error = $"invalid replacement value (a {GetLuaTypeName(val.Type)})";
            return false;
        }

        static string GetLuaTypeName(LuaType type) => type switch
        {
            LuaType.Nil => "nil",
            LuaType.Boolean => "boolean",
            LuaType.Integer => "number",
            LuaType.Number => "number",
            LuaType.String => "string",
            LuaType.Table => "table",
            LuaType.Function => "function",
            LuaType.Thread => "thread",
            _ => "userdata",
        };

        // 0-based の開始位置へ正規化（init > len + 1 のときは len + 1 を返して未マッチ扱いにする）
        static int NormalizeInitPos(long initArg, int len)
        {
            if (initArg < 0) { initArg = len + initArg + 1; }
            if (initArg < 1) { return 0; }
            if (initArg > len + 1) { return len + 1; }
            return (int)(initArg - 1);
        }

        static bool HasSpecialPatternChars(byte[] pat)
        {
            for (var i = 0; i < pat.Length; i++)
            {
                switch (pat[i])
                {
                    case (byte)'^':
                    case (byte)'$':
                    case (byte)'*':
                    case (byte)'+':
                    case (byte)'?':
                    case (byte)'.':
                    case (byte)'(':
                    case (byte)'[':
                    case (byte)'%':
                    case (byte)'-':
                        return true;
                }
            }
            return false;
        }

        static int IndexOfBytes(byte[] src, byte[] needle, int startIndex)
        {
            if (needle.Length == 0) { return startIndex <= src.Length ? startIndex : -1; }
            var limit = src.Length - needle.Length;
            var first = needle[0];
            for (var i = startIndex; i <= limit; i++)
            {
                if (src[i] != first) { continue; }
                var matched = true;
                for (var j = 1; j < needle.Length; j++)
                {
                    if (src[i + j] != needle[j]) { matched = false; break; }
                }
                if (matched) { return i; }
            }
            return -1;
        }

        // ============================================================
        // Lua パターンマッチングエンジン本体（lstrlib.c 準拠）
        // ============================================================

        sealed class MatchState
        {
            public readonly byte[] Source;
            readonly byte[] _pat;
            readonly int[] _capInit = new int[MaxCaptures];
            readonly int[] _capLen = new int[MaxCaptures];
            int _level;
            int _depth;

            public int CaptureCount => _level;

            public MatchState(byte[] source, byte[] pattern)
            {
                Source = source;
                _pat = pattern;
            }

            public void Reset()
            {
                _level = 0;
                _depth = 0;
            }

            public void EnsureAllCapturesClosed()
            {
                for (var i = 0; i < _level; i++)
                {
                    if (_capLen[i] == CapUnfinished)
                    {
                        throw new LuaPatternException("unfinished capture");
                    }
                }
            }

            public void PushCaptures(ref LuaCallContext ctx, int matchStart, int matchEnd, bool pushWholeIfNone)
            {
                if (_level == 0)
                {
                    if (pushWholeIfNone)
                    {
                        ctx.PushResult(new LuaValue(LuaUtf8Bytes.FromBytes(Source, matchStart, matchEnd - matchStart)));
                    }
                    return;
                }

                for (var i = 0; i < _level; i++)
                {
                    ctx.PushResult(GetCaptureValue(i, matchStart, matchEnd));
                }
            }

            public LuaValue GetCaptureValue(int index, int matchStart, int matchEnd)
            {
                if ((uint)index >= (uint)_level)
                {
                    if (index == 0 && _level == 0)
                    {
                        return new LuaValue(LuaUtf8Bytes.FromBytes(Source, matchStart, matchEnd - matchStart));
                    }
                    throw new LuaPatternException($"invalid capture index %{index + 1}");
                }

                var len = _capLen[index];
                if (len == CapUnfinished)
                {
                    throw new LuaPatternException("unfinished capture");
                }

                if (len == CapPosition)
                {
                    return new LuaValue((long)(_capInit[index] + 1));
                }

                return new LuaValue(LuaUtf8Bytes.FromBytes(Source, _capInit[index], len));
            }

            public int Match(int s, int p)
            {
                if (++_depth > MaxMatchDepth)
                {
                    throw new LuaPatternException("pattern too complex");
                }

                try
                {
                    while (true)
                    {
                        if (p == _pat.Length) { return s; }

                        switch (_pat[p])
                        {
                            case (byte)'(':
                                if (p + 1 < _pat.Length && _pat[p + 1] == (byte)')')
                                {
                                    return StartCapture(s, p + 2, CapPosition);
                                }
                                return StartCapture(s, p + 1, CapUnfinished);

                            case (byte)')':
                                return EndCapture(s, p + 1);

                            case (byte)'$':
                                if (p + 1 == _pat.Length)
                                {
                                    return s == Source.Length ? s : -1;
                                }
                                break;

                            case (byte)'%':
                                if (p + 1 < _pat.Length)
                                {
                                    var next = _pat[p + 1];
                                    if (next == (byte)'b')
                                    {
                                        s = MatchBalance(s, p + 2);
                                        if (s < 0) { return -1; }
                                        p += 4;
                                        continue;
                                    }

                                    if (next == (byte)'f')
                                    {
                                        p += 2;
                                        if (p >= _pat.Length || _pat[p] != (byte)'[')
                                        {
                                            throw new LuaPatternException("missing '[' after '%f' in pattern");
                                        }
                                        var ep = ClassEnd(p);
                                        var prevByte = s == 0 ? (byte)0 : Source[s - 1];
                                        var curByte = s == Source.Length ? (byte)0 : Source[s];
                                        if (MatchBracketClass(prevByte, p, ep - 1) || !MatchBracketClass(curByte, p, ep - 1))
                                        {
                                            return -1;
                                        }
                                        p = ep;
                                        continue;
                                    }

                                    if (next >= (byte)'0' && next <= (byte)'9')
                                    {
                                        s = MatchCapture(s, next);
                                        if (s < 0) { return -1; }
                                        p += 2;
                                        continue;
                                    }
                                }
                                break;
                        }

                        // 単一パターン項目 + 任意の量指定子 (*, +, -, ?)
                        var itemEnd = ClassEnd(p);
                        var hasNext = itemEnd < _pat.Length;
                        var quant = hasNext ? _pat[itemEnd] : (byte)0;
                        var singleMatch = s < Source.Length && SingleMatch(Source[s], p, itemEnd);

                        switch (quant)
                        {
                            case (byte)'?':
                                {
                                    if (singleMatch)
                                    {
                                        var res = Match(s + 1, itemEnd + 1);
                                        if (res >= 0) { return res; }
                                    }
                                    p = itemEnd + 1;
                                    continue;
                                }

                            case (byte)'+':
                                return singleMatch ? MaxExpand(s + 1, p, itemEnd) : -1;

                            case (byte)'*':
                                return MaxExpand(s, p, itemEnd);

                            case (byte)'-':
                                return MinExpand(s, p, itemEnd);

                            default:
                                if (!singleMatch) { return -1; }
                                s++;
                                p = itemEnd;
                                continue;
                        }
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            int StartCapture(int s, int p, int what)
            {
                if (_level >= MaxCaptures)
                {
                    throw new LuaPatternException("too many captures");
                }

                var level = _level;
                _capInit[level] = s;
                _capLen[level] = what;
                _level = level + 1;

                var res = Match(s, p);
                if (res < 0)
                {
                    _level--;
                }
                return res;
            }

            int EndCapture(int s, int p)
            {
                var l = CaptureToClose();
                _capLen[l] = s - _capInit[l];
                var res = Match(s, p);
                if (res < 0)
                {
                    _capLen[l] = CapUnfinished;
                }
                return res;
            }

            int CaptureToClose()
            {
                for (var l = _level - 1; l >= 0; l--)
                {
                    if (_capLen[l] == CapUnfinished) { return l; }
                }
                throw new LuaPatternException("invalid pattern capture");
            }

            int MatchCapture(int s, byte digit)
            {
                var l = digit - (byte)'1';
                if (l < 0 || l >= _level || _capLen[l] == CapUnfinished)
                {
                    throw new LuaPatternException($"invalid capture index %{l + 1}");
                }

                var len = _capLen[l];
                if (len == CapPosition || Source.Length - s < len) { return -1; }

                var start = _capInit[l];
                for (var i = 0; i < len; i++)
                {
                    if (Source[start + i] != Source[s + i]) { return -1; }
                }
                return s + len;
            }

            int MatchBalance(int s, int p)
            {
                if (p + 1 >= _pat.Length)
                {
                    throw new LuaPatternException("malformed pattern (missing arguments to '%b')");
                }

                var open = _pat[p];
                var close = _pat[p + 1];
                if (s >= Source.Length || Source[s] != open) { return -1; }

                var count = 1;
                while (++s < Source.Length)
                {
                    if (Source[s] == close)
                    {
                        if (--count == 0) { return s + 1; }
                    }
                    else if (Source[s] == open)
                    {
                        count++;
                    }
                }
                return -1;
            }

            // 貪欲マッチ (*, +)
            int MaxExpand(int s, int p, int ep)
            {
                var i = 0;
                while (s + i < Source.Length && SingleMatch(Source[s + i], p, ep))
                {
                    i++;
                }

                while (i >= 0)
                {
                    var res = Match(s + i, ep + 1);
                    if (res >= 0) { return res; }
                    i--;
                }
                return -1;
            }

            // 非貪欲マッチ (-)
            int MinExpand(int s, int p, int ep)
            {
                while (true)
                {
                    var res = Match(s, ep + 1);
                    if (res >= 0) { return res; }
                    if (s < Source.Length && SingleMatch(Source[s], p, ep))
                    {
                        s++;
                    }
                    else
                    {
                        return -1;
                    }
                }
            }

            int ClassEnd(int p)
            {
                switch (_pat[p++])
                {
                    case (byte)'%':
                        if (p >= _pat.Length)
                        {
                            throw new LuaPatternException("malformed pattern (ends with '%')");
                        }
                        return p + 1;

                    case (byte)'[':
                        if (p < _pat.Length && _pat[p] == (byte)'^') { p++; }
                        do
                        {
                            if (p >= _pat.Length)
                            {
                                throw new LuaPatternException("malformed pattern (missing ']')");
                            }
                            if (_pat[p++] == (byte)'%' && p < _pat.Length)
                            {
                                p++;
                            }
                        } while (p < _pat.Length && _pat[p] != (byte)']');

                        if (p >= _pat.Length)
                        {
                            throw new LuaPatternException("malformed pattern (missing ']')");
                        }
                        return p + 1;

                    default:
                        return p;
                }
            }

            bool SingleMatch(byte c, int p, int ep)
            {
                switch (_pat[p])
                {
                    case (byte)'.': return true;
                    case (byte)'%': return MatchClass(c, _pat[p + 1]);
                    case (byte)'[': return MatchBracketClass(c, p, ep - 1);
                    default: return _pat[p] == c;
                }
            }

            bool MatchBracketClass(byte c, int p, int ec)
            {
                var sig = true;
                if (_pat[p + 1] == (byte)'^')
                {
                    sig = false;
                    p++;
                }

                while (++p < ec)
                {
                    if (_pat[p] == (byte)'%')
                    {
                        p++;
                        if (MatchClass(c, _pat[p])) { return sig; }
                    }
                    else if (_pat[p + 1] == (byte)'-' && p + 2 < ec)
                    {
                        p += 2;
                        if (_pat[p - 2] <= c && c <= _pat[p]) { return sig; }
                    }
                    else if (_pat[p] == c)
                    {
                        return sig;
                    }
                }

                return !sig;
            }

            static bool MatchClass(byte c, byte cl)
            {
                var lower = cl >= (byte)'A' && cl <= (byte)'Z' ? (byte)(cl + 32) : cl;
                bool res;
                switch (lower)
                {
                    case (byte)'a': res = IsAlpha(c); break;
                    case (byte)'c': res = c < 0x20 || c == 0x7F; break;
                    case (byte)'d': res = c >= (byte)'0' && c <= (byte)'9'; break;
                    case (byte)'g': res = c >= 0x21 && c <= 0x7E; break;
                    case (byte)'l': res = c >= (byte)'a' && c <= (byte)'z'; break;
                    case (byte)'p': res = IsPunct(c); break;
                    case (byte)'s': res = c == (byte)' ' || (c >= 0x09 && c <= 0x0D); break;
                    case (byte)'u': res = c >= (byte)'A' && c <= (byte)'Z'; break;
                    case (byte)'w': res = IsAlpha(c) || (c >= (byte)'0' && c <= (byte)'9'); break;
                    case (byte)'x': res = (c >= (byte)'0' && c <= (byte)'9') || (c >= (byte)'a' && c <= (byte)'f') || (c >= (byte)'A' && c <= (byte)'F'); break;
                    case (byte)'z': res = c == 0; break;
                    default: return cl == c;
                }

                return cl == lower ? res : !res;
            }

            static bool IsAlpha(byte c)
                => (c >= (byte)'a' && c <= (byte)'z') || (c >= (byte)'A' && c <= (byte)'Z');

            static bool IsPunct(byte c)
                => (c >= 0x21 && c <= 0x2F)
                || (c >= 0x3A && c <= 0x40)
                || (c >= 0x5B && c <= 0x60)
                || (c >= 0x7B && c <= 0x7E);
        }
    }
}
