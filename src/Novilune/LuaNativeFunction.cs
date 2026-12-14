using System;
using System.Runtime.CompilerServices;

namespace Novilune
{
    public enum NativeCallResultKind : byte
    {
        Return = 0,
        Yield = 1,
        Error = 2,
    }

    /// <summary>
    /// C# ホスト関数および SystemCall の実行結果（通常返却 / Yield 中断 / エラー）。
    /// </summary>
    public readonly struct NativeCallResult
    {
        public NativeCallResultKind Kind { get; }
        public int Count { get; }
        public string? ErrorMessage { get; }
        public LuaValue ErrorObject { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        NativeCallResult(NativeCallResultKind kind, int count, string? errorMessage, LuaValue errorObject)
        {
            Kind = kind;
            Count = count;
            ErrorMessage = errorMessage;
            ErrorObject = errorObject;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NativeCallResult Return(int count = 0)
            => new(NativeCallResultKind.Return, count, null, LuaValue.Nil);

        public static NativeCallResult Yield(int count = 0)
            => new(NativeCallResultKind.Yield, count, null, LuaValue.Nil);

        public static NativeCallResult Error(string message)
        {
            var msg = message ?? "Native error.";
            return new(NativeCallResultKind.Error, 0, msg, new LuaValue(msg));
        }

        public static NativeCallResult Error(LuaValue errorObject)
            => new(NativeCallResultKind.Error, 0, errorObject.AsObject is string s ? s : errorObject.ToString(), errorObject);
    }

    /// <summary>
    /// C# ホスト関数から戻り値・Yield ペイロードをゼロアロケーションで書き込むコンテキスト。
    /// </summary>
    public ref struct LuaCallContext
    {
        readonly NoviluneVM _vm;
        int _written;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal LuaCallContext(NoviluneVM vm)
        {
            _vm = vm;
            _written = 0;
        }

        public readonly NoviluneVM Vm => _vm;
        public readonly int WrittenCount => _written;

        public void PushResult(LuaValue value)
        {
            _vm.WriteNativeResult(_written, value);
            _written++;
        }

        public readonly NativeCallResult Return() => NativeCallResult.Return(_written);

        public NativeCallResult Return(LuaValue v1)
        {
            PushResult(v1);
            return NativeCallResult.Return(_written);
        }

        public NativeCallResult Return(LuaValue v1, LuaValue v2)
        {
            PushResult(v1);
            PushResult(v2);
            return NativeCallResult.Return(_written);
        }

        public readonly NativeCallResult Yield() => NativeCallResult.Yield(_written);

        public NativeCallResult Yield(LuaValue v1)
        {
            PushResult(v1);
            return NativeCallResult.Yield(_written);
        }

        public NativeCallResult Yield(LuaValue v1, LuaValue v2)
        {
            PushResult(v1);
            PushResult(v2);
            return NativeCallResult.Yield(_written);
        }

        public readonly NativeCallResult Error(string message) => NativeCallResult.Error(message);

        public readonly NativeCallResult Error(LuaValue errorObject) => NativeCallResult.Error(errorObject);
    }

    /// <summary>
    /// リフレクション不要・Zero-Allocation で Lua から呼び出せる C# ホスト関数デリゲート。
    /// </summary>
    public delegate NativeCallResult LuaNativeFunction(ref LuaCallContext ctx, ReadOnlySpan<LuaValue> args);
}
