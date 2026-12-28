using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpES.Ast;

/// <summary>
/// Flat syntax tree handed from the parser to the bytecode compiler
/// (direct port of blood-browser pkg/engine/js/ast.blood).
/// Nodes are 20 bytes in one flat array, referencing each other by uint index.
/// </summary>
public static class AstConst
{
    public const uint MAX_DEPTH = 1200;
    public const uint NIL = 0xFFFF_FFFFu;
    public const uint GONE = 0xFFFF_FFFEu;
    public const int PADDING = 64;

    public const ushort F_COMPUTED = 1;
    public const ushort F_METHOD = 2;
    public const ushort F_GETTER = 4;
    public const ushort F_SETTER = 8;
    public const ushort F_SHORTHAND = 16;
    public const ushort F_PROTO = 32;
    public const ushort F_OPTIONAL = 64;
    public const ushort F_PREFIX = 128;
    public const ushort F_DEC = 256;
    public const ushort F_EVAL = 512;
    public const ushort F_AWAIT = 1024;
    public const ushort F_STATIC = 2048;
    public const ushort F_SOURCE = 4096;
    public const ushort F_DEFER = 8192;
    public const ushort F_PARENED = 0x8000;
}

public enum AstOp : byte
{
    // Expressions
    Num, Str, BigInt, Regex, Template, Tagged, Ident, This, Super,
    Null, True, False, NewTarget, ImportMeta, Array, Object, Prop,
    Function, Arrow, Class, Unary, Update, Binary, And, Or, Coalesce,
    Assign, AssignOp, AssignAnd, AssignOr, AssignCoalesce, Cond,
    Call, New, SuperCall, Member, Index, Private, PrivateIn, Chain,
    Seq, Spread, Yield, YieldStar, Await, ImportCall, Paren,

    // Patterns
    PatArray, PatObject, PatProp, PatDefault, PatRest,

    // Statements
    ExprStmt, VarDecl, Declarator, FunctionDecl, ClassDecl, Return,
    If, For, ForHead, ForIn, ForOf, ForInHead, While, DoWhile,
    Block, Break, Continue, Throw, Try, Catch, Switch, Case,
    Labeled, With, Empty, Debugger, ExportDefault
}

public enum UnaryOp : byte { Neg, Plus, Not, BitNot, Typeof, Void, Delete }

public enum BinaryOp : byte
{
    Add, Sub, Mul, Div, Mod, Exp, Shl, Shr, UShr, BitAnd, BitOr, BitXor,
    Eq, Ne, StrictEq, StrictNe, Lt, Le, Gt, Ge, In, InstanceOf
}

public enum DeclKind : byte { Var, Let, Const, Using, AwaitUsing }

public enum BindKind : byte
{
    Var, Let, Const, Class, Function, Param, CatchParam, Import,
    FunctionName, Arguments, This, PrivateName, NewTarget, Callee
}

public enum ScopeKind : byte { Script, Module, Function, FunctionBody, Block, Catch, Class, With, Eval, For, Switch }

public enum FuncKind : byte { Normal, Arrow, Method, Getter, Setter, ClassConstructor, DerivedConstructor, FieldInit, StaticBlock }

public enum MemberKind : byte { Method, Getter, Setter, Field, StaticBlock, Accessor }

public enum ParseGoal : byte { Script, Module, Eval, FunctionBody }

/// <summary>20-byte flat AST node stored contiguously in AstProgram.Nodes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct AstNode
{
    public AstOp Op;
    public byte _pad;
    public ushort Flags;
    public uint A;
    public uint B;
    public uint C;
    public uint Pos;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public AstNode(AstOp op, ushort flags, uint a, uint b, uint c, uint pos)
    {
        Op = op;
        _pad = 0;
        Flags = flags;
        A = a;
        B = b;
        C = c;
        Pos = pos;
    }
}

public struct AstBinding
{
    public uint Name;
    public BindKind Kind;
    public bool Captured;
    public bool Tdz;
    public bool Assigned;
    public uint Scope;
    public uint Slot;
}

public struct AstRef
{
    public uint Name;
    public uint Binding;
    public uint Scope;
    public bool Dynamic;
    public bool Tdz;
    public bool Write;
    public bool Decl;
}

public struct AstScope
{
    public ScopeKind Kind;
    public bool Heap;
    public bool HasEval;
    public bool ByName;
    public uint Parent;
    public uint Func;
    public uint Bindings;
    public uint Hoisted;
}

public struct AstFunc
{
    public uint Name;
    public FuncKind Kind;
    public bool IsAsync;
    public bool IsGenerator;
    public bool Strict;
    public bool IsExpr;
    public bool SimpleParams;
    public bool ExprBody;
    public bool UsesThis;
    public bool UsesArguments;
    public bool HasDirectEval;
    public uint Params;
    public uint Arity;
    public uint Body;
    public uint Scope;
    public uint BodyScope;
    public uint Parent;
    public uint From;
    public uint To;
}

public struct AstClass
{
    public uint Name;
    public uint Heritage;
    public uint Constructor;
    public uint FirstMember;
    public uint MemberCount;
    public uint Scope;
    public uint Binding;
    public uint From;
    public uint To;
}

public struct AstMember
{
    public MemberKind Kind;
    public bool IsStatic;
    public bool Computed;
    public bool Private;
    public uint Key;
    public uint Func;
    public uint Binding;
}

public struct ImportRequest
{
    public ushort Phase;
    public uint Specifier;
    public uint Attributes;
}

public struct ImportEntry
{
    public uint Module;
    public uint Name;
    public uint Binding;
    public bool Whole;
    public uint Pos;
}

public struct ExportEntry
{
    public uint Name;
    public uint Binding;
    public uint Module;
    public uint ImportName;
    public bool Whole;
    public uint Pos;
}

public struct StrRange
{
    public uint From;
    public uint Len;
}

public struct ParseCounts
{
    public uint Refs;
    public uint Scopes;
    public uint Funcs;
    public uint Classes;
    public uint Members;
    public uint Bindings;
}

public struct ParseSpan
{
    public uint Open;
    public ParseCounts First;
    public ParseCounts End;
    public bool Absent;
}

public struct NameInfo
{
    public ulong Word;
    public uint Pending;
    public uint Bind;
}

public struct ParseNames
{
    public ArenaVec<ulong> Slots;
    public ulong Mask;
    public ArenaVec<NameInfo> Info;
    public ArenaVec<StrRange> Strs;
}

public struct ParseOptions
{
    public bool WebCompat;
    public int DynamicParamsEnd;
    public bool Lazy;
    public bool Strict;
    public bool Direct;
    public bool NewTarget;
    public bool SuperProperty;
    public bool SuperCall;
    public bool NoArguments;
    public string[]? PrivateNames;
}

public sealed class ParseSyntaxException : Exception
{
    public uint Pos { get; }
    public ParseSyntaxException(string message, uint pos) : base(message) => Pos = pos;
}

public sealed class AstProgram
{
    public ArenaVec<AstNode> Nodes;
    public ArenaVec<uint> Lists;
    public ArenaVec<double> Nums;
    public ArenaVec<StrRange> Strs;
    public ArenaVec<byte> Extra;
    public ArenaVec<AstFunc> Funcs;
    public ArenaVec<AstClass> Classes;
    public ArenaVec<AstMember> Members;
    public ArenaVec<AstScope> Scopes;
    public ArenaVec<AstBinding> Bindings;
    public ArenaVec<AstRef> Refs;

    public uint Body;
    public bool Strict;
    public bool IsModule;
    public bool HasTopAwait;

    public ArenaVec<ImportRequest> Requests;
    public ArenaVec<ImportEntry> Imports;
    public ArenaVec<ExportEntry> Exports;

    /// <summary>UTF-8 source followed by AstConst.PADDING zero bytes.</summary>
    public byte[] Source = Array.Empty<byte>();
    public int SourceLength;

    /// <summary>Lazy reparsing spans, interned names table, and Annex B copy pairs.</summary>
    public ArenaVec<ParseSpan> Spans;
    public ParseNames Names;
    public ArenaVec<(uint DeclRef, uint CopyRef)> Copies;

    public bool InFunction;
    public FuncKind OuterKind;

    public bool IsWhole => Body != AstConst.GONE;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<uint> List(uint x)
    {
        int at = (int)x + 1;
        int len = (int)Lists.Items[at - 1];
        return new ReadOnlySpan<uint>(Lists.Items, at, len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Str(uint x)
    {
        StrRange r = Strs.Items[(int)x];
        int at = (int)(r.From & 0x7FFF_FFFFu);
        int len = (int)r.Len;
        if (r.From >= 0x8000_0000u)
            return new ReadOnlySpan<byte>(Extra.Items, at, len);
        return new ReadOnlySpan<byte>(Source, at, len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Text() => new ReadOnlySpan<byte>(Source, 0, SourceLength);
}
