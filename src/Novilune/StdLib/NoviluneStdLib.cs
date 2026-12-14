using System;
using System.Globalization;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// サンドボックス用の選択的標準ライブラリフラグ.
    /// 危険な io / os / debug はデフォルトで存在しない.
    /// </summary>
    [Flags]
    public enum NoviluneLibs : uint
    {
        None = 0,
        Base = 1u << 0,
        Table = 1u << 1,
        String = 1u << 2,
        Math = 1u << 3,
        Package = 1u << 4,
        Coroutine = 1u << 5,
        Utf8 = 1u << 6,
        SafeDefault = Base | Table | String | Math | Package | Coroutine | Utf8,
    }

    /// <summary>
    /// Novilune の標準ライブラリ登録エントリ（Base ライブラリ本体を含む）。
    /// すべてリフレクション不要の静的 <see cref="LuaNativeFunction"/> で登録する。
    /// </summary>
    public static class NoviluneStdLib
    {
        static readonly LuaNativeFunction NextDelegate = Next;
        static readonly LuaNativeFunction IPairsAuxDelegate = IPairsAux;
        internal static readonly LuaNativeFunction PCallDelegate = PCall;
        internal static readonly LuaNativeFunction XPCallDelegate = XPCall;

        public static void Register(NoviluneVM vm, NoviluneLibs libs = NoviluneLibs.SafeDefault)
        {
            if (vm is null) { throw new ArgumentNullException(nameof(vm)); }

            if ((libs & NoviluneLibs.Base) != 0)
            {
                RegisterBase(vm);
            }

            if ((libs & NoviluneLibs.Table) != 0)
            {
                TableLibrary.Register(vm);
            }

            if ((libs & NoviluneLibs.String) != 0)
            {
                StringLibrary.Register(vm);
            }

            if ((libs & NoviluneLibs.Math) != 0)
            {
                MathLibrary.Register(vm);
            }

            if ((libs & NoviluneLibs.Coroutine) != 0)
            {
                CoroutineLibrary.Register(vm);
            }

            if ((libs & NoviluneLibs.Utf8) != 0)
            {
                Utf8Library.Register(vm);
            }

            if ((libs & NoviluneLibs.Package) != 0)
            {
                PackageLibrary.Register(vm);
            }
        }

        static void RegisterBase(NoviluneVM vm)
        {
            vm.Globals.TryRawSet(new LuaValue("_G"), new LuaValue(vm.Globals));
            vm.Globals.TryRawSet(new LuaValue("_VERSION"), new LuaValue("Lua 5.5"));
            vm.RegisterFunction("print", Print);
            vm.RegisterFunction("next", NextDelegate);
            vm.RegisterFunction("pairs", Pairs);
            vm.RegisterFunction("ipairs", IPairs);
            vm.RegisterFunction("type", TypeOf);
            vm.RegisterFunction("tostring", ToLuaStringDelegate);
            vm.RegisterFunction("tonumber", ToLuaNumber);
            vm.RegisterFunction("assert", AssertFn);
            vm.RegisterFunction("error", ErrorFn);
            vm.RegisterFunction("pcall", PCallDelegate);
            vm.RegisterFunction("xpcall", XPCallDelegate);
            vm.RegisterFunction("load", LoadFn);
            vm.RegisterFunction("select", SelectFn);
            vm.RegisterFunction("rawget", RawGet);
            vm.RegisterFunction("rawset", RawSet);
            vm.RegisterFunction("rawlen", RawLen);
            vm.RegisterFunction("rawequal", RawEqual);
            vm.RegisterFunction("getmetatable", GetMetatable);
            vm.RegisterFunction("setmetatable", SetMetatable);
        }

        static readonly LuaNativeFunction ToLuaStringDelegate = ToLuaString;
        static readonly LuaValue ToStringGlobalKey = new("tostring");

        /// <summary>
        /// print(...) — 引数をタブ区切りで整形し、OutputHandler / SyscallId.Log / Console の優先順で出力する（_G.tostring / __tostring 対応）
        /// </summary>
        static NativeCallResult Print(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            string line;
            if (args.Length == 0)
            {
                line = string.Empty;
            }
            else
            {
                var tostringFn = ctx.Vm.Globals.RawGet(ToStringGlobalKey);
                var isDefaultToString = ReferenceEquals(tostringFn.AsObject, ToLuaStringDelegate);

                if (args.Length == 1)
                {
                    if (!TryConvertPrintArg(ctx.Vm, tostringFn, isDefaultToString, args[0], out line, out var err))
                    {
                        return ctx.Error(err);
                    }
                }
                else
                {
                    StringBuilder sb = new();
                    for (var i = 0; i < args.Length; i++)
                    {
                        if (i > 0) { sb.Append('\t'); }
                        if (!TryConvertPrintArg(ctx.Vm, tostringFn, isDefaultToString, args[i], out var part, out var err))
                        {
                            return ctx.Error(err);
                        }
                        sb.Append(part);
                    }
                    line = sb.ToString();
                }
            }

            if (ctx.Vm.OutputHandler != null)
            {
                ctx.Vm.OutputHandler(line);
                return ctx.Return();
            }

            if (ctx.Vm.SyscallHandler != null)
            {
                var logArgs = new[] { new LuaValue(line) };
                return ctx.Vm.SyscallHandler.Invoke(SyscallId.Log, ref ctx, logArgs);
            }

            Console.WriteLine(line);
            return ctx.Return();
        }

        static bool TryConvertPrintArg(
            NoviluneVM vm,
            LuaValue tostringFn,
            bool isDefaultToString,
            LuaValue arg,
            out string text,
            out LuaValue errorObj)
        {
            if (isDefaultToString)
            {
                if (vm.TryToLuaString(arg, out text, out var err))
                {
                    errorObj = LuaValue.Nil;
                    return true;
                }
                errorObj = new LuaValue(err ?? "tostring error");
                return false;
            }

            if (tostringFn.IsNil)
            {
                text = string.Empty;
                errorObj = new LuaValue("attempt to call a nil value (global 'tostring')");
                return false;
            }

            var callArgs = new[] { arg };
            if (!vm.TryCallFunctionSingle(tostringFn, callArgs, out var res, out _))
            {
                text = string.Empty;
                errorObj = vm.LastErrorObject;
                return false;
            }

            if (res.AsObject is string s)
            {
                text = s;
                errorObj = LuaValue.Nil;
                return true;
            }
            if (res.IsNumeric)
            {
                text = res.ToString();
                errorObj = LuaValue.Nil;
                return true;
            }

            text = string.Empty;
            errorObj = new LuaValue("'tostring' must return a string to 'print'");
            return false;
        }

        /// <summary>
        /// Lua の組み込み関数
        /// next(table: table&lt;K, V&gt;, index?: &lt;K&gt;) -> nextKey: &lt;K&gt;, nextValue: &lt;V&gt; | nil
        /// </summary>
        /// <param name="ctx">LuaCallContext</param>
        /// <param name="args">table&lt;K, V&gt;, index?: &lt;K&gt;</param>
        static NativeCallResult Next(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            // table
            if (args.Length < 1 || args[0].AsObject is not LuaTable table)
            {
                return ctx.Error("bad argument #1 to 'next' (table expected)");
            }

            // index?
            var prevKey = args.Length >= 2 ? args[1] : LuaValue.Nil;
            var status = table.TryGetNext(prevKey, out var nextKey, out var nextVal);

            if (status == TableNextResult.InvalidKey)
            {
                return ctx.Error("invalid key to 'next'");
            }

            if (status == TableNextResult.End)
            {
                return ctx.Return(LuaValue.Nil);
            }

            return ctx.Return(nextKey, nextVal);
        }

        /// <summary>
        /// pairs(table: table&lt;K, V&gt;) -> next: function, table: table&lt;K, V&gt;, nil（__pairs メタメソッド対応）
        /// </summary>
        static NativeCallResult Pairs(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'pairs' (value expected)");
            }

            var mm = ctx.Vm.GetMetamethod(args[0], NoviluneVM.MetaKeys.Pairs);
            if (!mm.IsNil)
            {
                var mmResults = new LuaValue[4];
                if (!ctx.Vm.TryCallFunctionMulti(mm, args.Slice(0, 1), mmResults, out var written, out var err))
                {
                    return ctx.Error(err!);
                }

                // Lua 仕様: __pairs の返り値は最低 3 値（iter, state, init）に揃える
                var outCount = written < 3 ? 3 : written;
                for (var i = 0; i < outCount; i++)
                {
                    ctx.PushResult(i < written ? mmResults[i] : LuaValue.Nil);
                }
                return ctx.Return();
            }

            if (args[0].AsObject is not LuaTable)
            {
                return ctx.Error("bad argument #1 to 'pairs' (table expected)");
            }

            ctx.PushResult(new LuaValue(NextDelegate));
            ctx.PushResult(args[0]);
            ctx.PushResult(LuaValue.Nil);
            return ctx.Return();
        }

        /// <summary>
        /// ipairs(table: table&lt;K, V&gt;) -> ipairs_aux: function, table: table&lt;K, V&gt;, 0
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="args"></param>
        /// <returns></returns>
        static NativeCallResult IPairs(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'ipairs' (value expected)");
            }

            ctx.PushResult(new LuaValue(IPairsAuxDelegate));
            ctx.PushResult(args[0]);
            ctx.PushResult(new LuaValue(0L));
            return ctx.Return();
        }

        static NativeCallResult IPairsAux(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2 || !args[1].IsInteger)
            {
                return ctx.Error("invalid arguments to ipairs iterator");
            }

            var nextIndex = unchecked(args[1].AsInteger + 1L);
            LuaValue val;
            if (args[0].AsObject is LuaTable table)
            {
                val = table.RawGetInt(nextIndex);
                if (val.IsNil && table.Metatable is not null)
                {
                    if (!ctx.Vm.TryIndexWithMetatable(args[0], new LuaValue(nextIndex), out val, out _))
                    {
                        return ctx.Error(ctx.Vm.LastErrorObject);
                    }
                }
            }
            else if (!ctx.Vm.TryIndexWithMetatable(args[0], new LuaValue(nextIndex), out val, out _))
            {
                return ctx.Error(ctx.Vm.LastErrorObject);
            }

            if (val.IsNil)
            {
                return ctx.Return(LuaValue.Nil);
            }

            return ctx.Return(new LuaValue(nextIndex), val);
        }

        /// <summary>
        /// type(value: any) -> typeName: string
        /// </summary>
        static NativeCallResult TypeOf(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'type' (value expected)");
            }

            var name = args[0].Type switch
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
            return ctx.Return(new LuaValue(name));
        }

        /// <summary>
        /// tostring(value: any) -> string（__tostring / __name メタメソッド対応）
        /// </summary>
        static NativeCallResult ToLuaString(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'tostring' (value expected)");
            }

            if (!ctx.Vm.TryToLuaString(args[0], out var str, out var err))
            {
                return ctx.Error(err!);
            }

            return ctx.Return(new LuaValue(str));
        }

        /// <summary>
        /// tonumber(value: any, base?: number) -> number | nil
        /// </summary>
        static NativeCallResult ToLuaNumber(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'tonumber' (value expected)");
            }

            var v = args[0];
            if (args.Length == 1)
            {
                if (v.IsNumeric) { return ctx.Return(v); }
                if (v.AsObject is string s && LuaNumberParser.TryParseLuaNumber(s, out var parsedNum))
                {
                    return ctx.Return(parsedNum);
                }

                return ctx.Return(LuaValue.Nil);
            }

            // 基数指定 tonumber(s, base)
            if (v.AsObject is not string baseStr || !args[1].IsInteger)
            {
                return ctx.Error("bad arguments to 'tonumber'");
            }

            var numBase = args[1].AsInteger;
            if (numBase < 2 || numBase > 36)
            {
                return ctx.Error("bad argument #2 to 'tonumber' (base out of range)");
            }

            if (TryParseBaseInteger(baseStr.Trim(), (int)numBase, out var parsed))
            {
                return ctx.Return(new LuaValue(parsed));
            }

            return ctx.Return(LuaValue.Nil);
        }

        static bool TryParseBaseInteger(string s, int numBase, out long result)
        {
            result = 0;
            if (s.Length == 0) { return false; }

            var idx = 0;
            var negative = false;
            if (s[0] == '-') { negative = true; idx++; }
            else if (s[0] == '+') { idx++; }
            if (idx >= s.Length) { return false; }

            ulong acc = 0;
            for (; idx < s.Length; idx++)
            {
                var ch = s[idx];
                int digit;
                if (ch >= '0' && ch <= '9') { digit = ch - '0'; }
                else if (ch >= 'a' && ch <= 'z') { digit = ch - 'a' + 10; }
                else if (ch >= 'A' && ch <= 'Z') { digit = ch - 'A' + 10; }
                else { return false; }

                if (digit >= numBase) { return false; }
                acc = unchecked(acc * (ulong)numBase + (ulong)digit);
            }

            result = negative ? unchecked(-(long)acc) : unchecked((long)acc);
            return true;
        }

        /// <summary>
        /// assert(condition: any, message?: string) -> value1, value2, ...
        /// </summary>
        static NativeCallResult AssertFn(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'assert' (value expected)");
            }

            if (!args[0].IsTruthy)
            {
                return args.Length >= 2
                    ? ctx.Error(args[1])
                    : ctx.Error(ctx.Vm.FormatWhere(1) + "assertion failed!");
            }

            for (var i = 0; i < args.Length; i++)
            {
                ctx.PushResult(args[i]);
            }
            return ctx.Return();
        }

        /// <summary>
        /// error(message: any [, level]) -> never returns（任意 LuaValue エラーオブジェクト・level 行番号付与対応）
        /// </summary>
        static NativeCallResult ErrorFn(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error(LuaValue.Nil);
            }

            var level = 1;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (args[1].IsInteger)
                {
                    level = (int)args[1].AsInteger;
                }
                else if (args[1].IsNumber && Math.Truncate(args[1].AsNumber) == args[1].AsNumber)
                {
                    level = (int)args[1].AsNumber;
                }
                else
                {
                    return ctx.Error("bad argument #2 to 'error' (number expected)");
                }
            }

            var msg = args[0];
            if (level > 0 && (msg.AsObject is string || msg.IsNumeric))
            {
                var where = ctx.Vm.FormatWhere(level);
                if (where.Length > 0)
                {
                    var text = msg.AsObject is string s ? s : msg.ToString();
                    return ctx.Error(new LuaValue(where + text));
                }
            }

            return ctx.Error(msg);
        }

        /// <summary>
        /// pcall(f, ...) -> ok: boolean, results... | errorMessage
        /// </summary>
        static NativeCallResult PCall(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'pcall' (value expected)");
            }

            var callArgs = args.Length > 1 ? args.Slice(1) : ReadOnlySpan<LuaValue>.Empty;
            return ctx.Vm.TryProtectedCall(args[0], callArgs, ref ctx);
        }

        /// <summary>
        /// xpcall(f, msgh, ...) -> ok: boolean, results... | handledError
        /// </summary>
        static NativeCallResult XPCall(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2)
            {
                return ctx.Error("bad argument #2 to 'xpcall' (function expected)");
            }

            var callArgs = args.Length > 2 ? args.Slice(2) : ReadOnlySpan<LuaValue>.Empty;
            return ctx.Vm.TryProtectedCall(args[0], callArgs, ref ctx, messageHandler: args[1]);
        }

        /// <summary>
        /// load(chunk [, chunkname [, mode [, env]]]) -> function | (nil, errorMessage)
        /// </summary>
        static NativeCallResult LoadFn(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            var maxChunkChars = ctx.Vm.MaxStringBytes;
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'load' (function or string expected)");
            }

            string chunkText;
            string defaultName;

            if (args[0].AsObject is string s)
            {
                chunkText = s;
                defaultName = s;
            }
            else if (args[0].IsNumeric)
            {
                chunkText = args[0].ToString();
                defaultName = chunkText;
            }
            else if (args[0].Type == LuaType.Function)
            {
                // リーダー関数から nil または空文字列が返るまでチャンク断片を連結
                StringBuilder sb = new();
                while (true)
                {
                    if (!ctx.Vm.TryCallFunctionSingle(args[0], ReadOnlySpan<LuaValue>.Empty, out var piece, out var readErr))
                    {
                        if (ctx.Vm.RemainingBudget <= 0)
                        {
                            return ctx.Error(readErr ?? "Instruction budget exceeded.");
                        }
                        return ctx.Return(LuaValue.Nil, new LuaValue(readErr ?? "reader error"));
                    }

                    if (piece.IsNil) { break; }

                    string part;
                    if (piece.AsObject is string ps) { part = ps; }
                    else if (piece.IsNumeric) { part = piece.ToString(); }
                    else
                    {
                        return ctx.Return(LuaValue.Nil, new LuaValue("reader function must return a string"));
                    }

                    if (part.Length == 0) { break; }
                    if (sb.Length + part.Length > maxChunkChars)
                    {
                        return ctx.Return(LuaValue.Nil, new LuaValue("chunk too large"));
                    }
                    sb.Append(part);
                }

                chunkText = sb.ToString();
                defaultName = "=(load)";
            }
            else
            {
                return ctx.Error("bad argument #1 to 'load' (function or string expected)");
            }

            var chunkName = defaultName;
            if (args.Length >= 2 && !args[1].IsNil)
            {
                if (args[1].AsObject is string cn) { chunkName = cn; }
                else if (args[1].IsNumeric) { chunkName = args[1].ToString(); }
                else { return ctx.Error("bad argument #2 to 'load' (string expected)"); }
            }

            var mode = "bt";
            if (args.Length >= 3 && !args[2].IsNil)
            {
                if (args[2].AsObject is string m) { mode = m; }
                else { return ctx.Error("bad argument #3 to 'load' (string expected)"); }
            }

            LuaValue? customEnv = args.Length >= 4 ? args[3] : (LuaValue?)null;

            var allowBinary = mode.IndexOf('b') >= 0;
            var allowText = mode.IndexOf('t') >= 0;
            var isBinary = NoviluneBinary.HasBinaryHeader(chunkText);

            LuaPrototype proto;
            if (isBinary)
            {
                if (!allowBinary)
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue($"attempt to load a binary chunk (mode is '{mode}')"));
                }

                if (!NoviluneBinary.TryExtractBinaryBytes(chunkText, out var rawBytes))
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue("invalid binary chunk encoding"));
                }

                try
                {
                    proto = NoviluneBinary.Load(rawBytes, ctx.Vm.BinaryLoadScrambler);
                }
                catch (System.IO.InvalidDataException ex)
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue(ex.Message));
                }
            }
            else
            {
                if (!allowText)
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue($"attempt to load a text chunk (mode is '{mode}')"));
                }

                var compiler = ctx.Vm.TextCompiler;
                if (compiler is null)
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue("text chunk loading is disabled (no compiler attached)"));
                }

                var compileRes = compiler.Compile(chunkText, chunkName);
                if (!compileRes.IsSuccess)
                {
                    return ctx.Return(LuaValue.Nil, new LuaValue(compileRes.ErrorMessage ?? "compile error"));
                }

                proto = compileRes.Prototype!;
            }

            var closure = ctx.Vm.CreateRootClosure(proto, customEnv);
            return ctx.Return(new LuaValue(closure));
        }

        /// <summary>
        /// select(index: number | '#', ...) -> value1, value2, ...
        /// </summary>
        static NativeCallResult SelectFn(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'select'");
            }

            var varCount = args.Length - 1;
            if (args[0].AsObject is string s && s.Length > 0 && s[0] == '#')
            {
                return ctx.Return(new LuaValue(varCount));
            }

            if (!args[0].IsInteger)
            {
                return ctx.Error("bad argument #1 to 'select' (number expected)");
            }

            var idx = args[0].AsInteger;
            if (idx < 0) { idx = varCount + idx + 1; }
            if (idx < 1)
            {
                return ctx.Error("bad argument #1 to 'select' (index out of range)");
            }

            for (var i = (int)idx; i <= varCount; i++)
            {
                ctx.PushResult(args[i]);
            }
            return ctx.Return();
        }

        /// <summary>
        /// rawget(table: table&lt;K, V&gt;, key: &lt;K&gt;) -> value: &lt;V&gt; | nil
        /// </summary>
        static NativeCallResult RawGet(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2 || args[0].AsObject is not LuaTable table)
            {
                return ctx.Error("bad argument #1 to 'rawget' (table expected)");
            }
            return ctx.Return(table.RawGet(args[1]));
        }

        /// <summary>
        /// rawset(table: table&lt;K, V&gt;, key: &lt;K&gt;, value: &lt;V&gt;) -> table: table&lt;K, V&gt;
        /// </summary>
        static NativeCallResult RawSet(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 3 || args[0].AsObject is not LuaTable table)
            {
                return ctx.Error("bad argument #1 to 'rawset' (table expected)");
            }

            if (!table.TryRawSet(args[1], args[2]))
            {
                return ctx.Error("table index is nil or NaN");
            }
            return ctx.Return(args[0]);
        }

        /// <summary>
        /// rawlen(value: table | string) -> length: number
        /// </summary>
        static NativeCallResult RawLen(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'rawlen'");
            }

            if (args[0].AsObject is LuaTable table)
            {
                return ctx.Return(new LuaValue(table.RawLength()));
            }

            if (args[0].AsObject is string s)
            {
                return ctx.Return(new LuaValue((long)LuaUtf8Bytes.GetByteCount(s)));
            }

            return ctx.Error("bad argument #1 to 'rawlen' (table or string expected)");
        }

        /// <summary>
        /// rawequal(value1: any, value2: any) -> boolean
        /// </summary>
        static NativeCallResult RawEqual(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2)
            {
                return ctx.Error("bad argument to 'rawequal'");
            }
            return ctx.Return(LuaValue.FromBoolean(args[0].LuaEquals(args[1])));
        }

        /// <summary>
        /// getmetatable(value: any) -> metatable: any | nil（__metatable 保護および文字列メタテーブル対応）
        /// </summary>
        static NativeCallResult GetMetatable(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 1)
            {
                return ctx.Error("bad argument #1 to 'getmetatable' (value expected)");
            }

            var mt = ctx.Vm.GetMetatable(args[0]);
            if (mt is null)
            {
                return ctx.Return(LuaValue.Nil);
            }

            var protectedVal = mt.RawGet(NoviluneVM.MetaKeys.Metatable);
            if (!protectedVal.IsNil)
            {
                return ctx.Return(protectedVal);
            }

            return ctx.Return(new LuaValue(mt));
        }

        /// <summary>
        /// setmetatable(table: table&lt;K, V&gt;, metatable: table | nil) -> table: table&lt;K, V&gt;（__metatable 保護対応）
        /// </summary>
        static NativeCallResult SetMetatable(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args)
        {
            if (args.Length < 2 || args[0].AsObject is not LuaTable table)
            {
                return ctx.Error("bad argument #1 to 'setmetatable' (table expected)");
            }

            if (table.Metatable is not null && !table.Metatable.RawGet(NoviluneVM.MetaKeys.Metatable).IsNil)
            {
                return ctx.Error("cannot change a protected metatable");
            }

            if (args[1].IsNil)
            {
                table.Metatable = null;
                return ctx.Return(args[0]);
            }

            if (args[1].AsObject is not LuaTable mt)
            {
                return ctx.Error("bad argument #2 to 'setmetatable' (nil or table expected)");
            }

            table.Metatable = mt;
            return ctx.Return(args[0]);
        }
    }
}
