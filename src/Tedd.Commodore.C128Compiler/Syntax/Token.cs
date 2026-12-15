using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Syntax;

internal enum TokenKind
{
    EndOfFile,
    Identifier,
    IntLiteral,
    CharLiteral,
    StringLiteral,
    ScreenStringLiteral, // @"HELLO" -> C128 screen codes
    AsmBlockBody,        // raw { ... } body after `asm` keyword

    // Keywords
    KwVoid,
    KwBool,
    KwByte,
    KwSByte,
    KwWord,
    KwInt,
    KwConst,
    KwVolatile,
    KwZeroPage,
    KwStruct,
    KwIf,
    KwElse,
    KwWhile,
    KwDo,
    KwFor,
    KwSwitch,
    KwCase,
    KwDefault,
    KwBreak,
    KwContinue,
    KwReturn,
    KwTrue,
    KwFalse,
    KwSizeOf,
    KwAsm,
    KwInline,
    KwNoInline,
    KwOn,
    KwUnsigned,
    KwSigned,
    KwChar,

    // Punctuation & delimiters
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    Semicolon,
    Comma,
    Colon,
    Dot,
    Arrow,      // ->
    At,         // @ (absolute hardware address mapping)
    Question,   // ?

    // Operators
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    Amp,
    Pipe,
    Caret,
    Tilde,
    Bang,
    PlusPlus,
    MinusMinus,
    LShift,
    RShift,
    Assign,
    PlusAssign,
    MinusAssign,
    StarAssign,
    SlashAssign,
    PercentAssign,
    AmpAssign,
    PipeAssign,
    CaretAssign,
    LShiftAssign,
    RShiftAssign,
    Equal,
    NotEqual,
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
    AmpAmp,
    PipePipe,
}

internal readonly record struct Token(
    TokenKind Kind,
    string Text,
    SourceSpan Span,
    long IntValue = 0,
    string? StringValue = null);
