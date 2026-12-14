using System.Collections.Generic;

namespace Novilune.Compiler
{
    // 単項演算子
    public enum UnaryOp : byte
    {
        Negate,
        Not,
        Length,
        BitwiseNot,
    }

    // 二項演算子
    public enum BinaryOp : byte
    {
        Add,
        Subtract,
        Multiply,
        Divide,
        FloorDivide,
        Modulo,
        Power,
        BitwiseAnd,
        BitwiseOr,
        BitwiseXor,
        ShiftLeft,
        ShiftRight,
        Concat,
        Equal,
        NotEqual,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual,
        And,
        Or,
    }

    public abstract class AstNode
    {
        public int Line { get; }
        public int Column { get; }

        protected AstNode(int line, int column)
        {
            Line = line;
            Column = column;
        }
    }

    public abstract class Expr : AstNode
    {
        protected Expr(int line, int column) : base(line, column) { }
    }

    public abstract class Stmt : AstNode
    {
        protected Stmt(int line, int column) : base(line, column) { }
    }

    // ============================================================
    // Expressions
    // ============================================================

    public sealed class NilLiteralExpr : Expr
    {
        public NilLiteralExpr(int line, int column) : base(line, column) { }
    }

    public sealed class BoolLiteralExpr : Expr
    {
        public bool Value { get; }
        public BoolLiteralExpr(bool value, int line, int column) : base(line, column) => Value = value;
    }

    public sealed class IntLiteralExpr : Expr
    {
        public long Value { get; }
        public IntLiteralExpr(long value, int line, int column) : base(line, column) => Value = value;
    }

    public sealed class NumberLiteralExpr : Expr
    {
        public double Value { get; }
        public NumberLiteralExpr(double value, int line, int column) : base(line, column) => Value = value;
    }

    public sealed class StringLiteralExpr : Expr
    {
        public string Value { get; }
        public StringLiteralExpr(string value, int line, int column) : base(line, column) => Value = value;
    }

    public sealed class IdentifierExpr : Expr
    {
        public string Name { get; }
        public IdentifierExpr(string name, int line, int column) : base(line, column) => Name = name;
    }

    public sealed class VarargExpr : Expr
    {
        public VarargExpr(int line, int column) : base(line, column) { }
    }

    /// <summary>
    /// Preserves explicit parentheses <c>(expr)</c> so the compiler truncates multi-return calls to 1 value.
    /// </summary>
    public sealed class ParenExpr : Expr
    {
        public Expr Inner { get; }
        public ParenExpr(Expr inner, int line, int column) : base(line, column) => Inner = inner;
    }

    public sealed class UnaryExpr : Expr
    {
        public UnaryOp Op { get; }
        public Expr Operand { get; }
        public UnaryExpr(UnaryOp op, Expr operand, int line, int column) : base(line, column)
        {
            Op = op;
            Operand = operand;
        }
    }

    public sealed class BinaryExpr : Expr
    {
        public BinaryOp Op { get; }
        public Expr Left { get; }
        public Expr Right { get; }
        public BinaryExpr(BinaryOp op, Expr left, Expr right, int line, int column) : base(line, column)
        {
            Op = op;
            Left = left;
            Right = right;
        }
    }

    public sealed class CallExpr : Expr
    {
        public Expr Callee { get; }
        public IReadOnlyList<Expr> Arguments { get; }
        public CallExpr(Expr callee, IReadOnlyList<Expr> arguments, int line, int column) : base(line, column)
        {
            Callee = callee;
            Arguments = arguments;
        }
    }

    public sealed class MethodCallExpr : Expr
    {
        public Expr Receiver { get; }
        public string MethodName { get; }
        public IReadOnlyList<Expr> Arguments { get; }

        public MethodCallExpr(Expr receiver, string methodName, IReadOnlyList<Expr> arguments, int line, int column)
            : base(line, column)
        {
            Receiver = receiver;
            MethodName = methodName;
            Arguments = arguments;
        }
    }

    public sealed class FieldAccessExpr : Expr
    {
        public Expr Target { get; }
        public string FieldName { get; }

        public FieldAccessExpr(Expr target, string fieldName, int line, int column) : base(line, column)
        {
            Target = target;
            FieldName = fieldName;
        }
    }

    public sealed class IndexAccessExpr : Expr
    {
        public Expr Target { get; }
        public Expr Index { get; }

        public IndexAccessExpr(Expr target, Expr index, int line, int column) : base(line, column)
        {
            Target = target;
            Index = index;
        }
    }

    public enum TableFieldKind : byte
    {
        Positional,
        Named,
        Indexed,
    }

    public sealed class TableField : AstNode
    {
        public TableFieldKind Kind { get; }
        public string? Name { get; }
        public Expr? Key { get; }
        public Expr Value { get; }

        public TableField(TableFieldKind kind, string? name, Expr? key, Expr value, int line, int column)
            : base(line, column)
        {
            Kind = kind;
            Name = name;
            Key = key;
            Value = value;
        }
    }

    public sealed class TableConstructorExpr : Expr
    {
        public IReadOnlyList<TableField> Fields { get; }
        public TableConstructorExpr(IReadOnlyList<TableField> fields, int line, int column) : base(line, column)
            => Fields = fields;
    }

    public sealed class FunctionExpr : Expr
    {
        public IReadOnlyList<string> Parameters { get; }
        public BlockStmt Body { get; }
        public bool IsVararg { get; }
        public string? VarargName { get; }

        public FunctionExpr(
            IReadOnlyList<string> parameters,
            BlockStmt body,
            int line,
            int column,
            bool isVararg = false,
            string? varargName = null) : base(line, column)
        {
            Parameters = parameters;
            Body = body;
            IsVararg = isVararg;
            VarargName = varargName;
        }
    }

    // ============================================================
    // Statements
    // ============================================================

    public sealed class BlockStmt : Stmt
    {
        public IReadOnlyList<Stmt> Statements { get; }
        public BlockStmt(IReadOnlyList<Stmt> statements, int line, int column) : base(line, column)
            => Statements = statements;
    }

    public sealed class DoStmt : Stmt
    {
        public BlockStmt Body { get; }
        public DoStmt(BlockStmt body, int line, int column) : base(line, column) => Body = body;
    }

    // 変数属性（Lua 5.4+ `<const>` / `<close>`）
    public enum VarAttribute : byte
    {
        None = 0,
        Const = 1,
        Close = 2,
    }

    public sealed class LocalDeclStmt : Stmt
    {
        public IReadOnlyList<string> Names { get; }
        public IReadOnlyList<VarAttribute> Attributes { get; }
        public IReadOnlyList<Expr> Initializers { get; }

        public LocalDeclStmt(
            IReadOnlyList<string> names,
            IReadOnlyList<VarAttribute> attributes,
            IReadOnlyList<Expr> initializers,
            int line,
            int column) : base(line, column)
        {
            Names = names;
            Attributes = attributes;
            Initializers = initializers;
        }
    }

    public enum GlobalDeclKind : byte
    {
        Wildcard, // global *
        None,     // global none
        Names,    // global a, b [= expr1, expr2]
    }

    public sealed class GlobalDeclStmt : Stmt
    {
        public GlobalDeclKind Kind { get; }
        public IReadOnlyList<string> Names { get; }
        public IReadOnlyList<VarAttribute> Attributes { get; }
        public IReadOnlyList<Expr> Initializers { get; }

        public GlobalDeclStmt(
            GlobalDeclKind kind,
            IReadOnlyList<string> names,
            IReadOnlyList<VarAttribute> attributes,
            IReadOnlyList<Expr> initializers,
            int line,
            int column) : base(line, column)
        {
            Kind = kind;
            Names = names;
            Attributes = attributes;
            Initializers = initializers;
        }
    }

    public sealed class GlobalFunctionStmt : Stmt
    {
        public string Name { get; }
        public FunctionExpr Function { get; }

        public GlobalFunctionStmt(string name, FunctionExpr function, int line, int column) : base(line, column)
        {
            Name = name;
            Function = function;
        }
    }

    public sealed class LocalFunctionStmt : Stmt
    {
        public string Name { get; }
        public FunctionExpr Function { get; }
        public LocalFunctionStmt(string name, FunctionExpr function, int line, int column) : base(line, column)
        {
            Name = name;
            Function = function;
        }
    }

    public sealed class AssignStmt : Stmt
    {
        public IReadOnlyList<Expr> Targets { get; }
        public IReadOnlyList<Expr> Values { get; }
        public AssignStmt(IReadOnlyList<Expr> targets, IReadOnlyList<Expr> values, int line, int column)
            : base(line, column)
        {
            Targets = targets;
            Values = values;
        }
    }

    public sealed class CallStmt : Stmt
    {
        public Expr Call { get; }
        public CallStmt(Expr call, int line, int column) : base(line, column) => Call = call;
    }

    public sealed class IfBranch
    {
        public Expr Condition { get; }
        public BlockStmt Body { get; }
        public IfBranch(Expr condition, BlockStmt body)
        {
            Condition = condition;
            Body = body;
        }
    }

    public sealed class IfStmt : Stmt
    {
        public IReadOnlyList<IfBranch> Branches { get; }
        public BlockStmt? ElseBody { get; }
        public IfStmt(IReadOnlyList<IfBranch> branches, BlockStmt? elseBody, int line, int column) : base(line, column)
        {
            Branches = branches;
            ElseBody = elseBody;
        }
    }

    public sealed class WhileStmt : Stmt
    {
        public Expr Condition { get; }
        public BlockStmt Body { get; }
        public WhileStmt(Expr condition, BlockStmt body, int line, int column) : base(line, column)
        {
            Condition = condition;
            Body = body;
        }
    }

    public sealed class RepeatStmt : Stmt
    {
        public BlockStmt Body { get; }
        public Expr Condition { get; }
        public RepeatStmt(BlockStmt body, Expr condition, int line, int column) : base(line, column)
        {
            Body = body;
            Condition = condition;
        }
    }

    public sealed class NumericForStmt : Stmt
    {
        public string VariableName { get; }
        public Expr Init { get; }
        public Expr Limit { get; }
        public Expr? Step { get; }
        public BlockStmt Body { get; }

        public NumericForStmt(string variableName, Expr init, Expr limit, Expr? step, BlockStmt body, int line, int column)
            : base(line, column)
        {
            VariableName = variableName;
            Init = init;
            Limit = limit;
            Step = step;
            Body = body;
        }
    }

    public sealed class GenericForStmt : Stmt
    {
        public IReadOnlyList<string> VariableNames { get; }
        public IReadOnlyList<Expr> Iterators { get; }
        public BlockStmt Body { get; }

        public GenericForStmt(
            IReadOnlyList<string> variableNames,
            IReadOnlyList<Expr> iterators,
            BlockStmt body,
            int line,
            int column) : base(line, column)
        {
            VariableNames = variableNames;
            Iterators = iterators;
            Body = body;
        }
    }

    public sealed class BreakStmt : Stmt
    {
        public BreakStmt(int line, int column) : base(line, column) { }
    }

    public sealed class LabelStmt : Stmt
    {
        public string Name { get; }
        public LabelStmt(string name, int line, int column) : base(line, column) => Name = name;
    }

    public sealed class GotoStmt : Stmt
    {
        public string LabelName { get; }
        public GotoStmt(string labelName, int line, int column) : base(line, column) => LabelName = labelName;
    }

    public sealed class ReturnStmt : Stmt
    {
        public IReadOnlyList<Expr> Values { get; }
        public ReturnStmt(IReadOnlyList<Expr> values, int line, int column) : base(line, column) => Values = values;
    }
}
