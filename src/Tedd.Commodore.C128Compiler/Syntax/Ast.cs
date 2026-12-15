using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Syntax;

internal enum PrimitiveKind
{
    Void,
    Bool,
    U8,
    I8,
    U16,
    I16
}

internal sealed class TypeRef
{
    public PrimitiveKind? Primitive { get; init; }
    public string? StructName { get; init; }
    public TypeRef? Pointee { get; init; }
    public int? ArrayLength { get; init; }
    public TypeRef? ElementType { get; init; }
    public bool IsVarInferred { get; init; }
    public bool IsConst { get; set; }
    public bool IsVolatile { get; set; }
    public SourceSpan Span { get; init; }

    public bool IsPointer => Pointee is not null;
    public bool IsArray => ElementType is not null;
    public bool IsStruct => StructName is not null;
    public bool IsVoid => Primitive == PrimitiveKind.Void;

    public static TypeRef MakeVar(SourceSpan span)
        => new() { IsVarInferred = true, Span = span };

    public static TypeRef MakePrimitive(PrimitiveKind kind, SourceSpan span, bool isConst = false, bool isVolatile = false)
        => new() { Primitive = kind, Span = span, IsConst = isConst, IsVolatile = isVolatile };

    public static TypeRef MakePointer(TypeRef pointee, SourceSpan span, bool isConst = false, bool isVolatile = false)
        => new() { Pointee = pointee, Span = span, IsConst = isConst, IsVolatile = isVolatile };

    public static TypeRef MakeArray(TypeRef element, int length, SourceSpan span, bool isConst = false, bool isVolatile = false)
        => new() { ElementType = element, ArrayLength = length, Span = span, IsConst = isConst, IsVolatile = isVolatile };

    public static TypeRef MakeStruct(string name, SourceSpan span, bool isConst = false, bool isVolatile = false)
        => new() { StructName = name, Span = span, IsConst = isConst, IsVolatile = isVolatile };

    public override string ToString()
    {
        string prefix = (IsConst ? "const " : "") + (IsVolatile ? "volatile " : "");
        if (IsPointer) return $"{prefix}{Pointee}*";
        if (IsArray) return $"{prefix}{ElementType}[{ArrayLength}]";
        if (IsStruct) return $"{prefix}struct {StructName}";
        return prefix + (Primitive switch
        {
            PrimitiveKind.Void => "void",
            PrimitiveKind.Bool => "bool",
            PrimitiveKind.U8 => "byte",
            PrimitiveKind.I8 => "sbyte",
            PrimitiveKind.U16 => "word",
            PrimitiveKind.I16 => "int",
            _ => "?"
        });
    }
}

internal enum HardwareEventKind
{
    Raster,
    SpriteCollision,
    SpriteBgCollision,
    Cia1Timer,
    Irq,
    Nmi
}

internal sealed class EventHandlerDecl
{
    public HardwareEventKind Kind { get; }
    public string EventName { get; }
    public Expr? Argument { get; set; } // e.g. raster line for `on raster(100)`
    public int ResolvedParameter { get; set; }
    public BlockStmt Body { get; }
    public SourceSpan Span { get; }

    public EventHandlerDecl(HardwareEventKind kind, string eventName, Expr? argument, BlockStmt body, SourceSpan span)
    {
        Kind = kind;
        EventName = eventName;
        Argument = argument;
        Body = body;
        Span = span;
    }
}

internal sealed class EnumMemberDecl
{
    public string Name { get; }
    public Expr? Value { get; }
    public SourceSpan Span { get; }

    public EnumMemberDecl(string name, Expr? value, SourceSpan span)
    {
        Name = name;
        Value = value;
        Span = span;
    }
}

internal sealed class EnumDecl
{
    public string Name { get; }
    public List<EnumMemberDecl> Members { get; }
    public SourceSpan Span { get; }

    public EnumDecl(string name, List<EnumMemberDecl> members, SourceSpan span)
    {
        Name = name;
        Members = members;
        Span = span;
    }
}

internal sealed class CompilationUnit
{
    public List<EnumDecl> Enums { get; } = new();
    public List<StructDecl> Structs { get; } = new();
    public List<VarDeclStmt> Globals { get; } = new();
    public List<FunctionDecl> Functions { get; } = new();
    public List<EventHandlerDecl> Events { get; } = new();
    public List<AsmStmt> TopLevelAsm { get; } = new();
}

internal sealed class StructDecl
{
    public string Name { get; }
    public List<StructFieldDecl> Fields { get; }
    public SourceSpan Span { get; }

    public StructDecl(string name, List<StructFieldDecl> fields, SourceSpan span)
    {
        Name = name;
        Fields = fields;
        Span = span;
    }
}

internal sealed class StructFieldDecl
{
    public TypeRef Type { get; }
    public string Name { get; }
    public SourceSpan Span { get; }

    public StructFieldDecl(TypeRef type, string name, SourceSpan span)
    {
        Type = type;
        Name = name;
        Span = span;
    }
}

internal sealed class ParamDecl
{
    public TypeRef Type { get; }
    public string Name { get; }
    public SourceSpan Span { get; }

    public ParamDecl(TypeRef type, string name, SourceSpan span)
    {
        Type = type;
        Name = name;
        Span = span;
    }
}

internal sealed class FunctionDecl
{
    public TypeRef ReturnType { get; }
    public string Name { get; }
    public List<ParamDecl> Parameters { get; }
    public BlockStmt Body { get; }
    public bool IsInlineHint { get; }
    public bool IsNoInline { get; }
    public SourceSpan Span { get; }

    public FunctionDecl(TypeRef returnType, string name, List<ParamDecl> parameters, BlockStmt body, SourceSpan span,
        bool isInlineHint = false, bool isNoInline = false)
    {
        ReturnType = returnType;
        Name = name;
        Parameters = parameters;
        Body = body;
        IsInlineHint = isInlineHint;
        IsNoInline = isNoInline;
        Span = span;
    }
}

// Statements
internal abstract class Stmt
{
    public SourceSpan Span { get; }
    protected Stmt(SourceSpan span) => Span = span;
}

internal sealed class BlockStmt : Stmt
{
    public List<Stmt> Statements { get; }
    public BlockStmt(List<Stmt> statements, SourceSpan span) : base(span) => Statements = statements;
}

internal sealed class VarDeclStmt : Stmt
{
    public TypeRef Type { get; set; }
    public string Name { get; }
    public bool IsZeroPage { get; }
    public Expr? AbsoluteAddress { get; }
    public Expr? Initializer { get; set; }

    public VarDeclStmt(TypeRef type, string name, bool isZeroPage, Expr? absoluteAddress, Expr? initializer, SourceSpan span)
        : base(span)
    {
        Type = type;
        Name = name;
        IsZeroPage = isZeroPage;
        AbsoluteAddress = absoluteAddress;
        Initializer = initializer;
    }
}

internal sealed class ExprStmt : Stmt
{
    public Expr Expression { get; set; }
    public ExprStmt(Expr expression, SourceSpan span) : base(span) => Expression = expression;
}

internal sealed class IfStmt : Stmt
{
    public Expr Condition { get; set; }
    public Stmt ThenBranch { get; set; }
    public Stmt? ElseBranch { get; set; }
    public IfStmt(Expr condition, Stmt thenBranch, Stmt? elseBranch, SourceSpan span) : base(span)
    {
        Condition = condition;
        ThenBranch = thenBranch;
        ElseBranch = elseBranch;
    }
}

internal sealed class WhileStmt : Stmt
{
    public Expr Condition { get; set; }
    public Stmt Body { get; set; }
    public WhileStmt(Expr condition, Stmt body, SourceSpan span) : base(span)
    {
        Condition = condition;
        Body = body;
    }
}

internal sealed class DoWhileStmt : Stmt
{
    public Stmt Body { get; set; }
    public Expr Condition { get; set; }
    public DoWhileStmt(Stmt body, Expr condition, SourceSpan span) : base(span)
    {
        Body = body;
        Condition = condition;
    }
}

internal sealed class ForStmt : Stmt
{
    public Stmt? Initializer { get; set; }
    public Expr? Condition { get; set; }
    public Expr? Increment { get; set; }
    public Stmt Body { get; set; }
    public ForStmt(Stmt? initializer, Expr? condition, Expr? increment, Stmt body, SourceSpan span) : base(span)
    {
        Initializer = initializer;
        Condition = condition;
        Increment = increment;
        Body = body;
    }
}

internal sealed class ForEachStmt : Stmt
{
    public TypeRef ItemType { get; }
    public string ItemName { get; }
    public Expr Collection { get; set; }
    public Stmt Body { get; set; }
    public ForStmt? LoweredFor { get; set; }
    public ForEachStmt(TypeRef itemType, string itemName, Expr collection, Stmt body, SourceSpan span) : base(span)
    {
        ItemType = itemType;
        ItemName = itemName;
        Collection = collection;
        Body = body;
    }
}

internal sealed class SwitchCase
{
    public Expr? MatchExpr { get; set; } // null => default
    public List<Stmt> Statements { get; }
    public SourceSpan Span { get; }

    public SwitchCase(Expr? matchExpr, List<Stmt> statements, SourceSpan span)
    {
        MatchExpr = matchExpr;
        Statements = statements;
        Span = span;
    }
}

internal sealed class SwitchStmt : Stmt
{
    public Expr Expression { get; set; }
    public List<SwitchCase> Cases { get; }
    public SwitchStmt(Expr expression, List<SwitchCase> cases, SourceSpan span) : base(span)
    {
        Expression = expression;
        Cases = cases;
    }
}

internal sealed class ReturnStmt : Stmt
{
    public Expr? Value { get; set; }
    public ReturnStmt(Expr? value, SourceSpan span) : base(span) => Value = value;
}

internal sealed class BreakStmt : Stmt
{
    public BreakStmt(SourceSpan span) : base(span) { }
}

internal sealed class ContinueStmt : Stmt
{
    public ContinueStmt(SourceSpan span) : base(span) { }
}

internal sealed class AsmStmt : Stmt
{
    public string Source { get; }
    public Dictionary<string, Semantics.VariableSymbol> VisibleSymbols { get; } = new();
    public AsmStmt(string source, SourceSpan span) : base(span) => Source = source;
}

// Expressions
internal enum BinaryOp
{
    Add, Sub, Mul, Div, Mod,
    BitAnd, BitOr, BitXor, Shl, Shr, UShr,
    Eq, Ne, Lt, Le, Gt, Ge,
    LogAnd, LogOr
}

internal enum UnaryOp
{
    Negate,
    BitNot,
    LogNot,
    Deref,
    AddressOf,
    PreInc,
    PreDec,
    PostInc,
    PostDec
}

internal abstract class Expr
{
    public SourceSpan Span { get; }
    public Semantics.C128Type? ResolvedType { get; set; }
    protected Expr(SourceSpan span) => Span = span;
}

internal sealed class IntLiteralExpr : Expr
{
    public long Value { get; }
    public IntLiteralExpr(long value, SourceSpan span) : base(span) => Value = value;
}

internal sealed class BoolLiteralExpr : Expr
{
    public bool Value { get; }
    public BoolLiteralExpr(bool value, SourceSpan span) : base(span) => Value = value;
}

internal sealed class StringLiteralExpr : Expr
{
    public string Value { get; }
    public bool IsScreenCode { get; }
    public StringLiteralExpr(string value, bool isScreenCode, SourceSpan span) : base(span)
    {
        Value = value;
        IsScreenCode = isScreenCode;
    }
}

internal sealed class ArrayInitExpr : Expr
{
    public List<Expr> Elements { get; }
    public ArrayInitExpr(List<Expr> elements, SourceSpan span) : base(span) => Elements = elements;
}

internal sealed class IdentifierExpr : Expr
{
    public string Name { get; }
    public Semantics.Symbol? ResolvedSymbol { get; set; }
    public IdentifierExpr(string name, SourceSpan span) : base(span) => Name = name;
}

internal sealed class UnaryExpr : Expr
{
    public UnaryOp Op { get; }
    public Expr Operand { get; set; }
    public UnaryExpr(UnaryOp op, Expr operand, SourceSpan span) : base(span)
    {
        Op = op;
        Operand = operand;
    }
}

internal sealed class BinaryExpr : Expr
{
    public BinaryOp Op { get; }
    public Expr Left { get; set; }
    public Expr Right { get; set; }
    public BinaryExpr(BinaryOp op, Expr left, Expr right, SourceSpan span) : base(span)
    {
        Op = op;
        Left = left;
        Right = right;
    }
}

internal sealed class AssignExpr : Expr
{
    public Expr Target { get; set; }
    public BinaryOp? CompoundOp { get; } // null for simple '='
    public Expr Value { get; set; }
    public AssignExpr(Expr target, BinaryOp? compoundOp, Expr value, SourceSpan span) : base(span)
    {
        Target = target;
        CompoundOp = compoundOp;
        Value = value;
    }
}

internal sealed class TernaryExpr : Expr
{
    public Expr Condition { get; set; }
    public Expr ThenExpr { get; set; }
    public Expr ElseExpr { get; set; }
    public TernaryExpr(Expr condition, Expr thenExpr, Expr elseExpr, SourceSpan span) : base(span)
    {
        Condition = condition;
        ThenExpr = thenExpr;
        ElseExpr = elseExpr;
    }
}

internal sealed class NewArrayExpr : Expr
{
    public TypeRef ElementType { get; }
    public Expr? SizeExpr { get; }
    public ArrayInitExpr? Initializer { get; }
    public NewArrayExpr(TypeRef elementType, Expr? sizeExpr, ArrayInitExpr? initializer, SourceSpan span) : base(span)
    {
        ElementType = elementType;
        SizeExpr = sizeExpr;
        Initializer = initializer;
    }
}

internal sealed class CallExpr : Expr
{
    public string Callee { get; }
    public List<Expr> Arguments { get; }
    public Semantics.FunctionSymbol? ResolvedFunction { get; set; }
    public CallExpr(string callee, List<Expr> arguments, SourceSpan span) : base(span)
    {
        Callee = callee;
        Arguments = arguments;
    }
}

internal sealed class IndexExpr : Expr
{
    public Expr Target { get; set; }
    public Expr Index { get; set; }
    public IndexExpr(Expr target, Expr index, SourceSpan span) : base(span)
    {
        Target = target;
        Index = index;
    }
}

internal sealed class MemberExpr : Expr
{
    public Expr Target { get; set; }
    public string MemberName { get; }
    public bool IsPointerArrow { get; }
    public int ResolvedFieldOffset { get; set; }
    public long? ResolvedConstValue { get; set; }
    public Semantics.VariableSymbol? ResolvedStaticSymbol { get; set; }
    public MemberExpr(Expr target, string memberName, bool isPointerArrow, SourceSpan span) : base(span)
    {
        Target = target;
        MemberName = memberName;
        IsPointerArrow = isPointerArrow;
    }
}

internal sealed class CastExpr : Expr
{
    public TypeRef TargetType { get; }
    public Expr Operand { get; set; }
    public CastExpr(TypeRef targetType, Expr operand, SourceSpan span) : base(span)
    {
        TargetType = targetType;
        Operand = operand;
    }
}

internal sealed class SizeOfExpr : Expr
{
    public TypeRef TargetType { get; }
    public SizeOfExpr(TypeRef targetType, SourceSpan span) : base(span) => TargetType = targetType;
}
