using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Tedd.Commodore.Assembler;

internal enum AsmValueKind
{
    Integer,
    Float,
    String,
    List,
    Payload,
}

/// <summary>
/// Dynamic compile-time value used by expressions, variables, constants, functions, and payloads.
/// </summary>
internal readonly struct AsmValue
{
    public AsmValueKind Kind { get; }
    public long IntValue { get; }
    public double FloatValue { get; }
    public string? StringValue { get; }
    public List<AsmValue>? ListValue { get; }
    public PayloadInfo? PayloadValue { get; }

    private AsmValue(AsmValueKind kind, long i = 0, double f = 0, string? s = null, List<AsmValue>? l = null, PayloadInfo? p = null)
    {
        Kind = kind;
        IntValue = i;
        FloatValue = f;
        StringValue = s;
        ListValue = l;
        PayloadValue = p;
    }

    public static AsmValue FromInt(long v) => new(AsmValueKind.Integer, i: v);
    public static AsmValue FromBool(bool v) => new(AsmValueKind.Integer, i: v ? 1 : 0);
    public static AsmValue FromFloat(double v) => new(AsmValueKind.Float, f: v);
    public static AsmValue FromString(string v) => new(AsmValueKind.String, s: v);
    public static AsmValue FromList(List<AsmValue> v) => new(AsmValueKind.List, l: v);
    public static AsmValue FromPayload(PayloadInfo v) => new(AsmValueKind.Payload, p: v);

    public bool IsNumber => Kind is AsmValueKind.Integer or AsmValueKind.Float;

    public long AsInt(string file, int line, int col) => Kind switch
    {
        AsmValueKind.Integer => IntValue,
        AsmValueKind.Float => (long)Math.Round(FloatValue),
        _ => throw new AssemblerException(file, line, col, $"Expected a numeric value, got {Kind}."),
    };

    public double AsDouble(string file, int line, int col) => Kind switch
    {
        AsmValueKind.Integer => IntValue,
        AsmValueKind.Float => FloatValue,
        _ => throw new AssemblerException(file, line, col, $"Expected a numeric value, got {Kind}."),
    };

    public bool AsBool() => Kind switch
    {
        AsmValueKind.Integer => IntValue != 0,
        AsmValueKind.Float => FloatValue != 0.0,
        AsmValueKind.String => !string.IsNullOrEmpty(StringValue),
        AsmValueKind.List => ListValue is { Count: > 0 },
        AsmValueKind.Payload => PayloadValue is { Length: > 0 },
        _ => false,
    };

    public string AsDisplayString() => Kind switch
    {
        AsmValueKind.Integer => IntValue.ToString(CultureInfo.InvariantCulture),
        AsmValueKind.Float => FloatValue.ToString("G", CultureInfo.InvariantCulture),
        AsmValueKind.String => StringValue ?? "",
        AsmValueKind.List => FormatList(ListValue!),
        AsmValueKind.Payload => $"Payload({PayloadValue!.Name}, ${PayloadValue.LogicalAddress:X4}, {PayloadValue.Length} bytes)",
        _ => "",
    };

    private static string FormatList(List<AsmValue> list)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(list[i].AsDisplayString());
        }
        sb.Append(']');
        return sb.ToString();
    }
}
