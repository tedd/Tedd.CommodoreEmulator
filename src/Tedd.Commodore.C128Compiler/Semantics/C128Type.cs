using System;
using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Semantics;

internal sealed class C128Type : IEquatable<C128Type>
{
    public static readonly C128Type Void = new(PrimitiveKind.Void);
    public static readonly C128Type Bool = new(PrimitiveKind.Bool);
    public static readonly C128Type U8 = new(PrimitiveKind.U8);
    public static readonly C128Type I8 = new(PrimitiveKind.I8);
    public static readonly C128Type U16 = new(PrimitiveKind.U16);
    public static readonly C128Type I16 = new(PrimitiveKind.I16);

    public PrimitiveKind? Primitive { get; }
    public C128Type? Pointee { get; }
    public C128Type? ElementType { get; }
    public int ArrayLength { get; }
    public StructSymbol? Struct { get; }
    public bool IsConst { get; }
    public bool IsVolatile { get; }

    public bool IsVoid => Primitive == PrimitiveKind.Void;
    public bool IsBool => Primitive == PrimitiveKind.Bool;
    public bool IsPointer => Pointee is not null;
    public bool IsArray => ElementType is not null;
    public bool IsStruct => Struct is not null;
    public bool IsInteger => Primitive is PrimitiveKind.U8 or PrimitiveKind.I8 or PrimitiveKind.U16 or PrimitiveKind.I16;
    public bool IsNumeric => IsInteger || IsBool;
    public bool IsSigned => Primitive is PrimitiveKind.I8 or PrimitiveKind.I16;
    public bool IsUnsigned => Primitive is PrimitiveKind.U8 or PrimitiveKind.U16 or PrimitiveKind.Bool;
    public bool Is8Bit => SizeBytes == 1;
    public bool Is16Bit => SizeBytes == 2;

    public int SizeBytes =>
        IsPointer ? 2 :
        IsArray ? ElementType!.SizeBytes * Math.Max(0, ArrayLength) :
        IsStruct ? Struct!.TotalSize :
        Primitive switch
        {
            PrimitiveKind.Void => 0,
            PrimitiveKind.Bool or PrimitiveKind.U8 or PrimitiveKind.I8 => 1,
            PrimitiveKind.U16 or PrimitiveKind.I16 => 2,
            _ => 0
        };

    public int BitWidth => SizeBytes * 8;

    public long MinValue => Primitive switch
    {
        PrimitiveKind.Bool => 0,
        PrimitiveKind.U8 => 0,
        PrimitiveKind.I8 => -128,
        PrimitiveKind.U16 => 0,
        PrimitiveKind.I16 => -32768,
        _ => 0
    };

    public long MaxValue => Primitive switch
    {
        PrimitiveKind.Bool => 1,
        PrimitiveKind.U8 => 255,
        PrimitiveKind.I8 => 127,
        PrimitiveKind.U16 => 65535,
        PrimitiveKind.I16 => 32767,
        _ => 65535
    };

    private C128Type(PrimitiveKind prim, bool isConst = false, bool isVolatile = false)
    {
        Primitive = prim;
        IsConst = isConst;
        IsVolatile = isVolatile;
    }

    private C128Type(C128Type? pointee, C128Type? elementType, int arrayLength, StructSymbol? @struct, bool isConst, bool isVolatile)
    {
        Pointee = pointee;
        ElementType = elementType;
        ArrayLength = arrayLength;
        Struct = @struct;
        IsConst = isConst;
        IsVolatile = isVolatile;
    }

    public static C128Type PointerOf(C128Type pointee, bool isConst = false, bool isVolatile = false)
        => new(pointee, null, 0, null, isConst, isVolatile);

    public static C128Type ArrayOf(C128Type element, int length, bool isConst = false, bool isVolatile = false)
        => new(null, element, length, null, isConst, isVolatile);

    public static C128Type StructOf(StructSymbol s, bool isConst = false, bool isVolatile = false)
        => new(null, null, 0, s, isConst, isVolatile);

    public C128Type WithQualifiers(bool isConst, bool isVolatile)
    {
        if (IsConst == isConst && IsVolatile == isVolatile) return this;
        if (Primitive.HasValue) return new C128Type(Primitive.Value, isConst, isVolatile);
        return new C128Type(Pointee, ElementType, ArrayLength, Struct, isConst, isVolatile);
    }

    public C128Type Unqualified() => WithQualifiers(false, false);

    public bool IsAssignableFrom(C128Type source)
    {
        if (IsVoid || source.IsVoid) return false;
        if (IsStruct) return source.IsStruct && ReferenceEquals(Struct, source.Struct);
        if (IsArray) return false; // arrays are not directly assignable
        if (IsPointer)
        {
            if (source.IsPointer) return true; // allow pointer-to-pointer (e.g. byte* <-> volatile byte*)
            if (source.IsArray) return true;   // array decays to pointer
            if (source.IsInteger) return true; // allow integer address -> pointer on 6502 (with warning if needed)
            return false;
        }
        if (IsNumeric && source.IsNumeric) return true;
        return false;
    }

    /// <summary>
    /// Computes the common arithmetic result type for binary operations (6502-friendly: keeps 8-bit ops 8-bit when both operands are 8-bit).
    /// </summary>
    public static C128Type CommonArithmetic(C128Type left, C128Type right)
    {
        if (left.IsPointer) return left.Unqualified();
        if (right.IsPointer) return right.Unqualified();
        if (left.Is16Bit || right.Is16Bit)
        {
            if (left.Primitive == PrimitiveKind.U16 || right.Primitive == PrimitiveKind.U16)
                return U16;
            return I16;
        }
        if (left.Primitive == PrimitiveKind.I8 || right.Primitive == PrimitiveKind.I8)
            return I8;
        return U8;
    }

    public bool Equals(C128Type? other)
    {
        if (other is null) return false;
        if (Primitive != other.Primitive) return false;
        if (IsPointer != other.IsPointer || IsArray != other.IsArray || IsStruct != other.IsStruct) return false;
        if (IsPointer) return Pointee!.Equals(other.Pointee);
        if (IsArray) return ArrayLength == other.ArrayLength && ElementType!.Equals(other.ElementType);
        if (IsStruct) return ReferenceEquals(Struct, other.Struct);
        return true;
    }

    public override bool Equals(object? obj) => obj is C128Type t && Equals(t);
    public override int GetHashCode() => HashCode.Combine(Primitive, Pointee, ElementType, ArrayLength, Struct?.Name);

    public override string ToString()
    {
        string q = (IsConst ? "const " : "") + (IsVolatile ? "volatile " : "");
        if (IsPointer) return $"{q}{Pointee}*";
        if (IsArray) return $"{q}{ElementType}[{ArrayLength}]";
        if (IsStruct) return $"{q}struct {Struct!.Name}";
        return q + (Primitive switch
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
