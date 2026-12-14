using System;

namespace Unity.IL2CPP.CompilerServices
{
    /// <summary>
    /// Unity IL2CPP コンパイラが完全修飾型名で認識するコード生成オプション。
    /// 外部 DLL 依存を持たず、ユーザープロジェクト側の定義とも衝突しないよう internal として定義する。
    /// </summary>
    internal enum Option
    {
        NullChecks = 1,
        ArrayBoundsChecks = 2,
        DivideByZeroChecks = 3,
    }

    [AttributeUsage(
        AttributeTargets.Assembly
        | AttributeTargets.Struct
        | AttributeTargets.Class
        | AttributeTargets.Method
        | AttributeTargets.Property
        | AttributeTargets.Delegate,
        Inherited = false,
        AllowMultiple = true)]
    internal sealed class Il2CppSetOptionAttribute : Attribute
    {
        public Option Option { get; private set; }
        public object Value { get; private set; }

        public Il2CppSetOptionAttribute(Option option, object value)
        {
            Option = option;
            Value = value;
        }
    }
}
