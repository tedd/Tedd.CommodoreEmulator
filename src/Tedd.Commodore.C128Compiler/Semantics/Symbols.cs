using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Semantics;

internal abstract class Symbol
{
    public string Name { get; }
    public C128Type Type { get; }
    public SourceSpan Span { get; }
    public int ReadCount { get; set; }
    public int WriteCount { get; set; }

    protected Symbol(string name, C128Type type, SourceSpan span)
    {
        Name = name;
        Type = type;
        Span = span;
    }
}

internal enum StorageClass
{
    Global,
    Local,
    Parameter,
    Constant,
    AbsoluteHardware
}

internal sealed class VariableSymbol : Symbol
{
    public StorageClass Storage { get; }
    public bool RequestedZeroPage { get; }
    public ushort? FixedAddress { get; set; }
    public long? CompileTimeValue { get; set; }
    public byte[]? InitialData { get; set; }
    public string UniqueLabel { get; set; }

    // Assigned during codegen layout
    public ushort AllocatedAddress { get; set; }
    public bool IsInZeroPage { get; set; }
    public int UsageScore => ReadCount + WriteCount * 2;

    public VariableSymbol(
        string name,
        C128Type type,
        StorageClass storage,
        bool requestedZeroPage,
        SourceSpan span,
        string uniqueLabel)
        : base(name, type, span)
    {
        Storage = storage;
        RequestedZeroPage = requestedZeroPage;
        UniqueLabel = uniqueLabel;
    }
}

internal sealed class FunctionSymbol : Symbol
{
    public List<VariableSymbol> Parameters { get; } = new();
    public List<VariableSymbol> Locals { get; } = new();
    public FunctionDecl? Declaration { get; }
    public bool IsIntrinsic { get; }
    public TargetPlatform? RequiredTarget { get; }
    public int CallCount { get; set; }
    public bool IsReachableFromMain { get; set; }
    public bool IsInlinedEverywhere { get; set; }

    public FunctionSymbol(string name, C128Type returnType, FunctionDecl? decl, bool isIntrinsic, SourceSpan span,
        TargetPlatform? requiredTarget = null)
        : base(name, returnType, span)
    {
        Declaration = decl;
        IsIntrinsic = isIntrinsic;
        RequiredTarget = requiredTarget;
    }
}

internal sealed class FieldSymbol
{
    public string Name { get; }
    public C128Type Type { get; }
    public int Offset { get; }
    public SourceSpan Span { get; }

    public FieldSymbol(string name, C128Type type, int offset, SourceSpan span)
    {
        Name = name;
        Type = type;
        Offset = offset;
        Span = span;
    }
}

internal sealed class StructSymbol
{
    public string Name { get; }
    public List<FieldSymbol> Fields { get; } = new();
    public Dictionary<string, FieldSymbol> FieldMap { get; } = new();
    public int TotalSize { get; set; }
    public SourceSpan Span { get; }

    public StructSymbol(string name, SourceSpan span)
    {
        Name = name;
        Span = span;
    }
}

internal sealed class EnumSymbol
{
    public string Name { get; }
    public Dictionary<string, long> Members { get; } = new();
    public SourceSpan Span { get; }

    public EnumSymbol(string name, SourceSpan span)
    {
        Name = name;
        Span = span;
    }
}

internal sealed class SemanticModel
{
    public Dictionary<string, EnumSymbol> Enums { get; } = new();
    public Dictionary<string, StructSymbol> Structs { get; } = new();
    public Dictionary<string, VariableSymbol> Globals { get; } = new();
    public List<VariableSymbol> GlobalList { get; } = new();
    public Dictionary<string, FunctionSymbol> Functions { get; } = new();
    public List<FunctionSymbol> UserFunctions { get; } = new();
    public List<EventHandlerDecl> Events { get; } = new();
    public Dictionary<EventHandlerDecl, List<VariableSymbol>> EventLocals { get; } = new();
    public Dictionary<VarDeclStmt, VariableSymbol> VarDeclSymbols { get; } = new();
    public FunctionSymbol? MainFunction { get; set; }
}
