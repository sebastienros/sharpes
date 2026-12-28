using System.Runtime.CompilerServices;
using System.Text;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal struct Cx
{
    public bool Strict;
    public bool IsAsync;
    public bool IsGenerator;
    public bool InParams;
    public bool CanReturn;
    public bool NewTarget;
    public bool SuperProperty;
    public bool SuperCall;
    public bool NoArguments;
    public bool StaticBlock;
    public bool InLoop;
    public bool InSwitch;
    /// <summary>`in` ends the expression: the head of a `for`.</summary>
    public bool NoIn;
    /// <summary>Labels before this one belong to an outer function.</summary>
    public uint Labels;
    public uint Func;
    public uint Scope;
    /// <summary>Index in <see cref="Parser.Open"/> of the scope `var` declares in.</summary>
    public uint VarOpen;
    /// <summary>First ref of the function's body.</summary>
    public uint BodyRef;
}

internal struct Label
{
    public uint Name;
    public bool IsLoop;
}

internal struct Body
{
    public uint List;
    public uint Scope;
}

/// <summary>`export { x as y }` waiting for the end of the module, where `x` is known.</summary>
internal struct LocalExport
{
    public uint Entry;
    public uint Local;
    public uint Pos;
}

internal sealed partial class Parser
{
    private const ushort F_PAREN = AstConst.F_PARENED;

    internal byte[] Src;
    internal int End;
    internal int At;
    internal Token Tok;
    internal Cx Cx;
    internal bool IsModule;
    internal ParseGoal Goal;
    internal ParseOptions Options;
    internal uint Depth;

    /// <summary>First `{a = 1}` or second `__proto__:` that is an error unless it turns out to be a pattern.</summary>
    internal uint CoverErr;
    internal bool CoverProto;

    /// <summary>Positions (+1) of newest `yield`/`await` expressions, and `await` as a name.</summary>
    internal uint LastYield;
    internal uint LastAwait;
    internal uint LastAwaitName;

    /// <summary>Refs of the newest direct `eval` calls.</summary>
    internal uint LastEval;
    internal ArenaVec<uint> SloppyEvals;

    /// <summary>First thing since the parameters or directives began that strict code forbids.</summary>
    internal uint StrictBad;
    internal uint OctalAt;
    internal uint DupParam;

    /// <summary>For the scope that closes next: all of its parameters live in it.</summary>
    internal bool ShareParams;
    internal bool HasTopAwait;

    internal bool Failed;
    internal string ErrMsg;
    internal uint ErrPos;

    internal ParseNames Names;
    internal uint[] One;
    internal ArenaVec<byte> Extra;
    internal ArenaVec<byte> Buf;
    internal ArenaVec<byte> Raw;

    internal uint CheckNodes;
    internal ArenaVec<AstNode> Nodes;
    internal ArenaVec<uint> Lists;
    internal ArenaVec<double> Nums;
    internal ArenaVec<AstFunc> Funcs;
    internal ArenaVec<AstClass> Classes;
    internal ArenaVec<AstMember> Members;
    internal ArenaVec<AstScope> Scopes;
    internal ArenaVec<AstBinding> Bindings;
    internal ArenaVec<BindExtra> Binds;
    internal ArenaVec<AstRef> Refs;
    internal ArenaVec<ImportRequest> Requests;
    internal ArenaVec<ImportEntry> Imports;
    internal ArenaVec<ExportEntry> Exports;
    internal ArenaVec<LocalExport> LocalExports;

    // Stacks: a construct pushes, then truncates to where it began.
    internal ArenaVec<uint> Tmp;
    internal ArenaVec<AstMember> TmpMembers;
    internal ArenaVec<OpenScope> Open;
    internal ArenaVec<uint> Hoisted;
    internal ArenaVec<AnnexEntry> Annex;
    internal ArenaVec<Label> Labels;

    // Lazy parsing / replay state
    internal ArenaVec<ParseSpan> Spans;
    internal ArenaVec<(uint DeclRef, uint CopyRef)> Copies;
    internal bool Replay;
    internal uint Target;
    internal ParseCounts Cur;
    internal ParseUndo Undo;
    /// <summary>Replaying, a function ended with different counts than the first time.</summary>
    internal bool Astray;

    internal Parser(byte[] src, int end, ParseGoal goal, ParseOptions options)
    {
        Src = src;
        End = end;
        At = 0;
        IsModule = goal == ParseGoal.Module;
        Goal = goal;
        Options = options;
        Cx = new Cx
        {
            Strict = IsModule || options.Strict,
            IsAsync = IsModule,
            IsGenerator = false,
            InParams = false,
            CanReturn = false,
            NewTarget = options.NewTarget,
            SuperProperty = options.SuperProperty,
            SuperCall = options.SuperCall,
            NoArguments = options.NoArguments,
            StaticBlock = false,
            InLoop = false,
            InSwitch = false,
            NoIn = false,
            Labels = 0,
            Func = 0,
            Scope = AstConst.NIL,
            VarOpen = 0,
            BodyRef = 0,
        };
        Tok = default;
        Depth = 0;
        CoverErr = AstConst.NIL;
        CoverProto = false;
        LastYield = 0;
        LastAwait = 0;
        LastAwaitName = 0;
        LastEval = AstConst.NIL;
        SloppyEvals = ArenaVec<uint>.Empty;
        StrictBad = AstConst.NIL;
        OctalAt = AstConst.NIL;
        DupParam = AstConst.NIL;
        ShareParams = false;
        HasTopAwait = false;
        Failed = false;
        ErrMsg = string.Empty;
        ErrPos = 0;

        int hint = Math.Min(end, 4_194_304);
        int guess = Estimate(src, end);
        Names = LexerNames.New(hint / 32);
        One = new uint[128];
        Extra = ArenaVec<byte>.Empty;
        Buf = ArenaVec<byte>.Empty;
        Raw = ArenaVec<byte>.Empty;

        Nodes = new ArenaVec<AstNode>(guess);
        Lists = new ArenaVec<uint>(guess * 2 / 3);
        Nums = new ArenaVec<double>(guess / 16);
        Funcs = ArenaVec<AstFunc>.Empty;
        Classes = ArenaVec<AstClass>.Empty;
        Members = ArenaVec<AstMember>.Empty;
        Scopes = ArenaVec<AstScope>.Empty;
        Bindings = ArenaVec<AstBinding>.Empty;
        Binds = ArenaVec<BindExtra>.Empty;
        Refs = new ArenaVec<AstRef>(guess / 2);
        Requests = ArenaVec<ImportRequest>.Empty;
        Imports = ArenaVec<ImportEntry>.Empty;
        Exports = ArenaVec<ExportEntry>.Empty;
        LocalExports = ArenaVec<LocalExport>.Empty;

        Tmp = ArenaVec<uint>.Empty;
        TmpMembers = ArenaVec<AstMember>.Empty;
        Open = ArenaVec<OpenScope>.Empty;
        Hoisted = ArenaVec<uint>.Empty;
        Annex = ArenaVec<AnnexEntry>.Empty;
        Labels = ArenaVec<Label>.Empty;

        Spans = ArenaVec<ParseSpan>.Empty;
        Copies = ArenaVec<(uint, uint)>.Empty;
        Replay = false;
        Target = AstConst.NIL;
        Cur = default;
        Undo = default;
        Astray = false;

        CheckNodes = AstConst.NIL;
        if (guess >= 16384 && guess <= 8388608 / Unsafe.SizeOf<AstNode>())
            CheckNodes = (uint)Nodes.Capacity;

        Seed();
        Lists.Push(0);
    }

    /// <summary>Replay constructor used by <see cref="JsParser.Reparse"/>.</summary>
    internal Parser(AstProgram t, uint f, ParseSpan span, AstFunc func)
    {
        Src = t.Source;
        End = t.SourceLength;
        At = (int)span.Open;
        Tok = new Token
        {
            Kind = T_EOF,
            Nl = false,
            Esc = false,
            From = span.Open,
            To = span.Open,
            Val = 0,
            PrevTo = span.Open,
            Num = 0.0,
        };
        Cx = new Cx
        {
            Strict = func.Strict,
            IsAsync = false,
            IsGenerator = false,
            InParams = false,
            CanReturn = true,
            NewTarget = true,
            SuperProperty = true,
            SuperCall = true,
            NoArguments = false,
            StaticBlock = false,
            InLoop = false,
            InSwitch = false,
            NoIn = false,
            Labels = 0,
            Func = func.Parent,
            Scope = t.Scopes[func.Scope].Parent,
            VarOpen = 0,
            BodyRef = 0,
        };
        IsModule = t.IsModule;
        Goal = t.IsModule ? ParseGoal.Module : ParseGoal.Script;
        Options = new ParseOptions { WebCompat = true };
        Depth = 0;
        CoverErr = AstConst.NIL;
        CoverProto = false;
        LastYield = 0;
        LastAwait = 0;
        LastAwaitName = 0;
        LastEval = AstConst.NIL;
        SloppyEvals = ArenaVec<uint>.Empty;
        StrictBad = AstConst.NIL;
        OctalAt = AstConst.NIL;
        DupParam = AstConst.NIL;
        ShareParams = false;
        HasTopAwait = false;
        Failed = false;
        ErrMsg = string.Empty;
        ErrPos = 0;

        One = new uint[128];
        Buf = ArenaVec<byte>.Empty;
        Raw = ArenaVec<byte>.Empty;

        Names = t.Names;
        (Names.Strs, t.Strs) = (t.Strs, Names.Strs);
        Extra = t.Extra;
        Nodes = t.Nodes;
        Lists = t.Lists;
        Nums = t.Nums;
        Funcs = t.Funcs;
        Classes = t.Classes;
        Members = t.Members;
        Scopes = t.Scopes;
        Bindings = t.Bindings;
        Refs = t.Refs;
        Spans = t.Spans;
        Copies = t.Copies;

        Binds = ArenaVec<BindExtra>.Empty;
        Requests = ArenaVec<ImportRequest>.Empty;
        Imports = ArenaVec<ImportEntry>.Empty;
        Exports = ArenaVec<ExportEntry>.Empty;
        LocalExports = ArenaVec<LocalExport>.Empty;
        Tmp = ArenaVec<uint>.Empty;
        TmpMembers = ArenaVec<AstMember>.Empty;
        Open = ArenaVec<OpenScope>.Empty;
        Hoisted = ArenaVec<uint>.Empty;
        Annex = ArenaVec<AnnexEntry>.Empty;
        Labels = ArenaVec<Label>.Empty;

        CheckNodes = AstConst.NIL;
        Replay = true;
        Target = f;
        Cur = span.First;
        Astray = false;
        Undo = new ParseUndo
        {
            Func = f,
            Params = func.Params,
            Body = func.Body,
            Nodes = Nodes.Count,
            Lists = Lists.Count,
            Nums = Nums.Count,
            Scopes = ArenaVec<(uint, uint, uint)>.Empty,
            Classes = ArenaVec<(uint, uint)>.Empty,
            Members = ArenaVec<(uint, uint)>.Empty,
        };
    }

    internal static AstProgram ParseOwned(byte[] src, int end, ParseGoal goal, ParseOptions options)
    {
        var p = new Parser(src, end, goal, options);
        p.ParseProgram();
        if (p.Failed)
            throw new ParseSyntaxException(p.ErrMsg, p.ErrPos);
        return p.Finish();
    }

    /// <summary>Encodes a C# UTF-16 string into a WTF-8 buffer with <see cref="AstConst.PADDING"/> trailing zero bytes.</summary>
    internal static byte[] EncodeWtf8Padded(string source, out int sourceLength)
    {
        bool hasUnpaired = false;
        int len = source.Length;
        for (int i = 0; i < len; i++)
        {
            char c = source[i];
            if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(source[i + 1]))
                {
                    i++;
                }
                else
                {
                    hasUnpaired = true;
                    break;
                }
            }
        }
        if (!hasUnpaired)
        {
            int byteCount = Encoding.UTF8.GetByteCount(source);
            byte[] buf = new byte[byteCount + AstConst.PADDING];
            Encoding.UTF8.GetBytes(source, buf);
            sourceLength = byteCount;
            return buf;
        }
        var vec = new ArenaVec<byte>(len * 3 + AstConst.PADDING);
        for (int i = 0; i < len; i++)
        {
            char c = source[i];
            if (c < 0x80)
            {
                vec.Push((byte)c);
            }
            else if (c < 0x800)
            {
                vec.Push((byte)(0xC0 | (c >> 6)));
                vec.Push((byte)(0x80 | (c & 63)));
            }
            else if (char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(source[i + 1]))
            {
                uint cp = 0x1_0000u + (((uint)(c - 0xD800) << 10) | (uint)(source[++i] - 0xDC00));
                vec.Push((byte)(0xF0 | (cp >> 18)));
                vec.Push((byte)(0x80 | ((cp >> 12) & 63)));
                vec.Push((byte)(0x80 | ((cp >> 6) & 63)));
                vec.Push((byte)(0x80 | (cp & 63)));
            }
            else
            {
                // BMP or unpaired surrogate (3-byte WTF-8)
                vec.Push((byte)(0xE0 | (c >> 12)));
                vec.Push((byte)(0x80 | ((c >> 6) & 63)));
                vec.Push((byte)(0x80 | (c & 63)));
            }
        }
        sourceLength = vec.Count;
        byte[] result = new byte[sourceLength + AstConst.PADDING];
        vec.AsReadOnlySpan().CopyTo(result);
        return result;
    }

    /// <summary>Punctuation density predicts the node count much better than byte length.</summary>
    private static int Estimate(byte[] src, int end)
    {
        if (end < 4096) return end / 3 + 16;
        int stride = end / 1024;
        long marks = 0;
        ReadOnlySpan<byte> cls = CLASS;
        for (int i = 0; i < 1024; i++)
        {
            byte c = src[i * stride];
            byte kind = cls[c];
            if (c > 32 && (kind == 0 || kind >= 16)) marks += 1;
        }
        long hint = Math.Min(end, 12_582_912);
        return (int)Math.Min(2_097_152L, (marks + 8L) * (hint / 1024L) * 5L / 4L);
    }

    /// <summary>Gives the names in SEEDS their fixed indexes using precomputed hashes.</summary>
    private void Seed()
    {
        Extra.PushRange(SEEDS_BYTES);
        ReadOnlySpan<ulong> hashes = SEED_HASH;
        ReadOnlySpan<ulong> words = SEED_WORD;
        ReadOnlySpan<uint> froms = SEED_FROM;
        ReadOnlySpan<uint> lens = SEED_LEN;
        ulong mask = Names.Mask;
        ulong[] slots = Names.Slots.Items;
        for (int i = 0; i < hashes.Length; i++)
        {
            ulong h = hashes[i];
            ulong at = h & mask;
            while (slots[(int)at] != 0) at = (at + 1UL) & mask;
            slots[(int)at] = ((h >> 32) << 32) | ((ulong)i + 1UL);
            Names.Strs.Push(new StrRange { From = froms[i] | IN_EXTRA, Len = lens[i] });
            Names.Info.Push(new NameInfo { Word = words[i], Pending = AstConst.NIL, Bind = AstConst.NIL });
        }
    }

    private AstProgram Finish()
    {
        bool strict = Funcs[0].Strict;
        uint body = Funcs[0].Body;
        bool lazy = Options.Lazy;
        ArenaVec<StrRange> strs = Names.Strs;
        Names.Strs = ArenaVec<StrRange>.Empty;

        ArenaVec<AstNode> nodes = Nodes;
        ArenaVec<uint> lists = Lists;
        ArenaVec<double> nums = Nums;
        ParseNames names = Names;
        ArenaVec<ParseSpan> spans = Spans;
        ArenaVec<(uint DeclRef, uint CopyRef)> copies = Copies;

        if (lazy)
        {
            nodes = Fitted(nodes);
            lists = Fitted(lists);
            nums = Fitted(nums);
            if (copies.Count > 1)
                copies.AsSpan().Sort(static (a, b) => a.DeclRef.CompareTo(b.DeclRef));
        }
        else
        {
            names = default;
            spans = ArenaVec<ParseSpan>.Empty;
            copies = ArenaVec<(uint, uint)>.Empty;
        }

        return new AstProgram
        {
            Nodes = nodes,
            Lists = lists,
            Nums = nums,
            Strs = strs,
            Extra = Extra,
            Funcs = Funcs,
            Classes = Classes,
            Members = Members,
            Scopes = Scopes,
            Bindings = Bindings,
            Refs = Refs,
            Body = body,
            Strict = strict,
            IsModule = IsModule,
            HasTopAwait = HasTopAwait,
            Requests = Requests,
            Imports = Imports,
            Exports = Exports,
            Source = Src,
            SourceLength = End,
            Spans = spans,
            Names = names,
            Copies = copies,
        };
    }

    private static ArenaVec<T> Fitted<T>(ArenaVec<T> v) where T : struct
    {
        if (v.Capacity < v.Count * 2 + 1024) return v;
        var @out = new ArenaVec<T>(v.Count + v.Count / 8 + 8);
        @out.PushRange(v.AsReadOnlySpan());
        return @out;
    }

    private void ParseProgram()
    {
        bool function = Goal == ParseGoal.FunctionBody;
        if (!function && Src[0] == (byte)'#' && Src[1] == (byte)'!')
            At = LineEnd(Src, 2, End);
        ScopeKind kind = Goal switch
        {
            ParseGoal.Module => ScopeKind.Module,
            ParseGoal.Eval => ScopeKind.Eval,
            ParseGoal.FunctionBody => ScopeKind.Function,
            _ => ScopeKind.Script,
        };
        PushFunc(FuncKind.Normal, AstConst.NIL, 0);
        Funcs[0].Parent = AstConst.NIL;
        OpenNewScope(kind);
        Tok.Nl = true;
        if (!Scan()) return;
        if (function)
        {
            Cx.CanReturn = true;
            Cx.NewTarget = true;
        }
        if (!Directives(false)) return;
        while (Tok.Kind != T_EOF)
        {
            uint s = IsModule ? ModuleItem() : Statement(true);
            if (Failed) return;
            Tmp.Push(s);
        }
        uint body = ListFrom(0);
        if (IsModule && !ResolveExports()) return;
        bool evals = LastEval != AstConst.NIL;
        if (function)
        {
            FinishFunction(0, 0, new Body { List = body, Scope = 0 });
        }
        else
        {
            HoistAnnex();
            CloseScope();
        }
        if (!ReleaseGlobals()) return;
        Funcs[0].Strict = Cx.Strict;
        Funcs[0].Body = body;
        Funcs[0].HasDirectEval = evals;
        Funcs[0].To = (uint)End;
    }

    private uint PushFunc(FuncKind kind, uint name, uint from)
    {
        if (Replay)
        {
            Cur.Funcs += 1;
            return Cur.Funcs - 1;
        }
        uint ix = (uint)Funcs.Count;
        ParseCounts first = Counts();
        Spans.Push(new ParseSpan { Open = Tok.From, First = first, End = first, Absent = false });
        Funcs.Push(new AstFunc
        {
            Name = name,
            Kind = kind,
            IsAsync = false,
            IsGenerator = false,
            Strict = false,
            IsExpr = true,
            SimpleParams = true,
            ExprBody = false,
            UsesThis = false,
            UsesArguments = false,
            HasDirectEval = false,
            Params = 0,
            Arity = 0,
            Body = 0,
            Scope = 0,
            BodyScope = 0,
            Parent = Cx.Func,
            From = from,
            To = from,
        });
        return ix;
    }

    // -- Small tools ------------------------------------------------------------------------------

    private void GrowNodes()
    {
        CheckNodes = AstConst.NIL;
        if (At == 0 || (long)At * 3 < (long)End * 2) return;
        long used = Nodes.Count;
        long target = used * End / At + used / 8;
        if (target <= used) return;
        var next = new ArenaVec<AstNode>((int)target);
        next.PushRange(Nodes.AsReadOnlySpan());
        Nodes = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Add(AstOp op, ushort flags, uint a, uint b, uint c, uint pos)
    {
        uint ix = (uint)Nodes.Count;
        if (ix == CheckNodes) GrowNodes();
        Nodes.Push(new AstNode(op, flags, a, b, c, pos));
        return ix;
    }

    /// <summary>Moves what's on <see cref="Tmp"/> from <paramref name="baseIdx"/> on into a new list.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ListFrom(int baseIdx)
    {
        int n = Tmp.Count;
        if (n == baseIdx) return 0;
        uint at = (uint)Lists.Count;
        Lists.Push((uint)(n - baseIdx));
        for (int i = baseIdx; i < n; i++) Lists.Push(Tmp[i]);
        Tmp.Truncate(baseIdx);
        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Expect(byte kind)
    {
        if (Tok.Kind != kind) return Unexpected();
        return NextToken();
    }

    /// <summary>Moves past the token if it's <paramref name="kind"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Eat(byte kind)
    {
        if (Tok.Kind != kind) return false;
        return NextToken();
    }

    /// <summary>The word <paramref name="name"/>, written without escapes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AtWord(uint name) => Tok.Kind == T_NAME && Tok.Val == name && !Tok.Esc;

    /// <summary>The token after the current one.</summary>
    private Token Peek()
    {
        Token tok = Tok;
        int at = At;
        uint octalAt = OctalAt;
        NextToken();
        Token t = Tok;
        Tok = tok;
        At = at;
        OctalAt = octalAt;
        return t;
    }

    private bool Semicolon()
    {
        if (Tok.Kind == T_SEMI) return NextToken();
        if (Tok.Kind == T_RBRACE || Tok.Kind == T_EOF || Tok.Nl) return true;
        return Unexpected();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Deeper()
    {
        Depth += 1;
        if (Depth > AstConst.MAX_DEPTH) return TooDeep();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TooDeep() => Fault(Tok.From, "Source is nested too deeply");

    /// <summary>Refuses a name from the special range (name &lt; N_SPECIAL_END) where it can't be an identifier.</summary>
    private bool CheckName(uint name, uint pos, bool binding)
    {
        if (name == N_AWAIT)
        {
            if (Cx.IsAsync || IsModule || Cx.StaticBlock)
                return Fault(pos, "Unexpected reserved word");
            LastAwaitName = pos + 1;
            return true;
        }
        if (name == N_YIELD && Cx.IsGenerator)
            return Fault(pos, "Unexpected identifier 'yield'");
        if (name == N_ARGUMENTS && Cx.NoArguments && !binding)
            return Fault(pos, "'arguments' is not allowed in class field initializer or static initialization block");
        if (name >= N_EVAL)
        {
            if (!binding) return true;
            if (Cx.Strict) return Fault(pos, "Unexpected eval or arguments in strict mode");
        }
        else if (Cx.Strict)
        {
            if (name == N_LET) return Fault(pos, "let is disallowed as a lexically bound name");
            return Fault(pos, "Unexpected strict mode reserved word");
        }
        if (StrictBad == AstConst.NIL) StrictBad = pos;
        return true;
    }

    /// <summary>An Ident node with a ref for the name token.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Ident(uint name, uint pos)
    {
        if (name < N_SPECIAL_END && !CheckName(name, pos, false)) return AstConst.NIL;
        uint r = AddRef(name);
        return Add(AstOp.Ident, 0, name, r, 0, pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWord(byte kind) => kind >= T_ESCKW;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Word() => Tok.Kind >= T_KEYWORD ? (uint)(Tok.Kind - T_KEYWORD) : Tok.Val;

    // -- Functions --------------------------------------------------------------------------------

    /// <summary>A function from its `(` on. Leaves the token after the `}`.</summary>
    private uint FunctionRest(FuncKind kind, uint name, uint namePos, bool isAsync, bool isGenerator, bool isExpr, uint from)
    {
        if (Skipping())
        {
            uint sf = Cur.Funcs;
            StepOver(sf);
            return sf;
        }
        if (!Deeper()) return AstConst.NIL;
        Marks before = GetMarks();
        Cx saved = Cx;
        uint lastYield = LastYield;
        uint lastAwait = LastAwait;
        uint lastAwaitName = LastAwaitName;
        uint strictBad = StrictBad;
        uint dupParam = DupParam;
        uint f = PushFunc(kind, name, from);
        Funcs[f].IsExpr = isExpr;
        StrictBad = AstConst.NIL;
        DupParam = AstConst.NIL;
        if (name != AstConst.NIL && name != N_AWAIT && name < N_SPECIAL_END && name >= N_RESERVED && kind == FuncKind.Normal)
            StrictBad = namePos;
        Cx.Func = f;
        Cx.IsAsync = isAsync;
        Cx.IsGenerator = isGenerator;
        Cx.CanReturn = true;
        Cx.NewTarget = true;
        Cx.SuperProperty = kind != FuncKind.Normal;
        Cx.SuperCall = kind == FuncKind.DerivedConstructor;
        Cx.NoArguments = false;
        Cx.StaticBlock = false;
        Cx.NoIn = false;
        Cx.BodyRef = 0;
        uint scope = OpenNewScope(ScopeKind.Function);
        Cx.VarOpen = (uint)(Open.Count - 1);
        int firstBind = Bindings.Count;
        int firstScope = ScopeCount();
        uint firstRef = RefCount();

        if (Tok.Kind != T_LPAREN) { Unexpected(); return AstConst.NIL; }
        Cx.InParams = true;
        uint paramsAt = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        int @base = Tmp.Count;
        bool simple = true;
        uint arity = 0;
        while (Tok.Kind != T_RPAREN)
        {
            if (Tok.Kind == T_ELLIPSIS)
            {
                uint pos = Tok.From;
                if (!NextToken()) return AstConst.NIL;
                uint target = BindingTarget(B_PARAM);
                if (Failed) return AstConst.NIL;
                uint rest = Add(AstOp.PatRest, 0, target, 0, 0, pos);
                Tmp.Push(rest);
                simple = false;
                if (Tok.Kind != T_RPAREN)
                {
                    Fault(Tok.From, "Rest parameter must be last formal parameter");
                    return AstConst.NIL;
                }
                break;
            }
            uint e = BindingElement(B_PARAM);
            if (Failed) return AstConst.NIL;
            Tmp.Push(e);
            AstOp op = Nodes[e].Op;
            if (op != AstOp.Ident) simple = false;
            if (op != AstOp.PatDefault && (int)arity == Tmp.Count - @base - 1) arity += 1;
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) return AstConst.NIL;
        }
        if (Tok.Kind != T_RPAREN) { Unexpected(); return AstConst.NIL; }
        if (f == 1 && Options.DynamicParamsEnd != 0 && (int)Tok.From != Options.DynamicParamsEnd)
        {
            Fault(Tok.From, "Invalid dynamic function parameter list");
            return AstConst.NIL;
        }
        int count = Tmp.Count - @base;
        if (kind == FuncKind.Getter && count != 0)
        {
            Fault(paramsAt, "Getter must not have any formal parameters.");
            return AstConst.NIL;
        }
        if (kind == FuncKind.Setter)
        {
            if (count != 1) { Fault(paramsAt, "Setter must have exactly one formal parameter."); return AstConst.NIL; }
            if (Nodes[Tmp[@base]].Op == AstOp.PatRest)
            {
                Fault(paramsAt, "Setter function argument must not be a rest parameter");
                return AstConst.NIL;
            }
        }
        uint @params = ListFrom(@base);
        Cx.InParams = false;
        if (!NextToken()) return AstConst.NIL;
        if (!simple) Initialized(firstBind, Bindings.Count);
        bool unique = !simple || kind != FuncKind.Normal;
        Body body = FunctionBody(scope, firstScope, firstRef, simple, unique);
        if (Failed) return AstConst.NIL;
        FinishFunction(f, scope, body);
        uint to = Tok.To;
        bool strict = Cx.Strict;
        Funcs[f].IsAsync = isAsync;
        Funcs[f].IsGenerator = isGenerator;
        Funcs[f].IsExpr = isExpr;
        Funcs[f].Strict = strict;
        Funcs[f].SimpleParams = simple;
        Funcs[f].Arity = arity;
        Funcs[f].Params = @params;
        Funcs[f].To = to;
        Cx = saved;
        LastYield = lastYield;
        LastAwait = lastAwait;
        LastAwaitName = lastAwaitName;
        StrictBad = strictBad;
        DupParam = dupParam;
        Depth -= 1;
        if (!NextToken()) return AstConst.NIL;
        Settle(f, before);
        return f;
    }

    /// <summary>`{ ... }` of a function whose parameters are done. Leaves the `}` as the token at hand.</summary>
    private Body FunctionBody(uint scope, int firstScope, uint firstRef, bool simple, bool unique)
    {
        if (Tok.Kind != T_LBRACE) { Unexpected(); return default; }
        Cx.BodyRef = RefCount();
        Cx.InLoop = false;
        Cx.InSwitch = false;
        Cx.NoIn = false;
        Cx.Labels = (uint)Labels.Count;
        uint bodyScope = scope;
        bool apart = Replay
            ? Funcs[Cx.Func].BodyScope != scope
            : (Scopes.Count != firstScope || (LastEval != AstConst.NIL && LastEval >= firstRef));
        if (apart)
        {
            bodyScope = OpenNewScope(ScopeKind.FunctionBody);
            Cx.VarOpen = (uint)(Open.Count - 1);
        }
        OctalAt = AstConst.NIL;
        int @base = Tmp.Count;
        if (!NextToken()) return default;
        if (!Directives(!simple)) return default;
        if (DupParam != AstConst.NIL && (unique || Cx.Strict))
        {
            Fault(DupParam, "Duplicate parameter name not allowed in this context");
            return default;
        }
        while (Tok.Kind != T_RBRACE)
        {
            uint s = Statement(true);
            if (Failed) return default;
            Tmp.Push(s);
        }
        uint list = ListFrom(@base);
        return new Body { List = list, Scope = bodyScope };
    }

    /// <summary>Closes the scopes of function <paramref name="f"/>, whose body has been read.</summary>
    private void FinishFunction(uint f, uint scope, Body body)
    {
        if (Replay)
        {
            if (body.Scope != scope) RecloseScope();
            RecloseScope();
            ParseCounts end = Spans[f].End;
            if (Cur.Scopes != end.Scopes || Cur.Funcs != end.Funcs || Cur.Classes != end.Classes ||
                Cur.Members != end.Members || Cur.Refs > end.Refs)
                Astray = true;
            Cur = end;
            Funcs[f].Body = body.List;
            return;
        }
        bool forceArguments = false;
        HoistAnnex();
        if (body.Scope != scope)
        {
            uint h = Names.Info[N_ARGUMENTS].Bind;
            forceArguments = h != AstConst.NIL && Bindings[h].Scope == body.Scope && Bindings[h].Kind == BindKind.Var;
            CloseScope();
        }
        AstFunc func = Funcs[f];
        if (func.Kind != FuncKind.Arrow)
        {
            func.UsesThis = Implicit(N_THIS, BindKind.This);
            if (func.UsesThis && func.Kind == FuncKind.DerivedConstructor)
            {
                uint b = Names.Info[N_THIS].Bind;
                Binds[b].Init = AstConst.NIL - 1;
            }
            Implicit(N_NEW_TARGET, BindKind.NewTarget);
            Implicit(N_CALLEE, BindKind.Callee);
            if (func.Kind != FuncKind.FieldInit && func.Kind != FuncKind.StaticBlock)
            {
                func.UsesArguments = Implicit(N_ARGUMENTS, BindKind.Arguments);
                uint existing = Names.Info[N_ARGUMENTS].Bind;
                if (forceArguments && !func.UsesArguments && (existing == AstConst.NIL || Bindings[existing].Scope != scope))
                {
                    AddBinding(Open.Count - 1, N_ARGUMENTS, BindKind.Arguments, 0);
                    func.UsesArguments = true;
                }
            }
            bool dynamic = f == 1 && Options.DynamicParamsEnd != 0;
            if (func.Name != AstConst.NIL && func.Kind == FuncKind.Normal && func.IsExpr && !dynamic)
                Implicit(func.Name, BindKind.FunctionName);
        }
        uint firstRef = Open[Open.Count - 1].FirstRef;
        func.HasDirectEval = LastEval != AstConst.NIL && LastEval >= firstRef;
        ShareParams = func.UsesArguments && func.SimpleParams && !func.Strict;
        CloseScope();
        func.Scope = scope;
        func.BodyScope = body.Scope;
        func.Body = body.List;
        Funcs[f] = func;
    }

    /// <summary>The string statements a function or program may begin with, pushed on <see cref="Tmp"/>.</summary>
    private bool Directives(bool complexParams)
    {
        while (Tok.Kind == T_STR)
        {
            Token t = Tok;
            uint s = Statement(true);
            if (Failed) return false;
            Tmp.Push(s);
            uint e = Nodes[s].A;
            if (Nodes[e].Op != AstOp.Str) return true;
            if (t.Val != N_USE_STRICT || t.Esc) continue;
            if (complexParams)
                return Fault(t.From, "Illegal 'use strict' directive in function with non-simple parameter list");
            if (Cx.Strict) continue;
            Cx.Strict = true;
            if (StrictBad != AstConst.NIL)
                return Fault(StrictBad, "Unexpected strict mode reserved word, eval or arguments");
            if (OctalAt != AstConst.NIL)
                return Fault(OctalAt, OCTAL_ESCAPE);
        }
        return true;
    }

    /// <summary>An arrow function from its `=>` on.</summary>
    private uint ArrowRest(bool isAsync, uint from, uint firstRef, int firstScope, int firstFunc, int baseIdx)
    {
        if (Skipping())
        {
            uint sf = Cur.Funcs;
            Tmp.Truncate(baseIdx);
            StepOver(sf);
            return Add(AstOp.Arrow, 0, sf, 0, 0, from);
        }
        if (LastYield > from) { Fault(LastYield - 1, "Yield expression not allowed in formal parameter"); return AstConst.NIL; }
        if (LastAwait > from) { Fault(LastAwait - 1, "Illegal await-expression in formal parameters of async function"); return AstConst.NIL; }
        if (isAsync && LastAwaitName > from) { Fault(LastAwaitName - 1, "Unexpected reserved word"); return AstConst.NIL; }
        if (!Deeper()) return AstConst.NIL;
        Marks before = GetMarks();
        ParseCounts start = ArrowStart(from, firstRef, firstScope, firstFunc);
        Cx saved = Cx;
        uint strictBad = StrictBad;
        uint dupParam = DupParam;
        StrictBad = AstConst.NIL;
        DupParam = AstConst.NIL;
        uint lastAwait = LastAwait;
        uint lastYield = LastYield;
        uint lastAwaitName = LastAwaitName;
        uint f = PushFunc(FuncKind.Arrow, AstConst.NIL, from);
        if (!Replay)
        {
            Spans[f].Open = from;
            Spans[f].First = start;
        }
        Cx.Func = f;
        int firstOpen = ScopeCount();
        uint scope = OpenScopeFrom(ScopeKind.Function, firstRef);
        Cx.VarOpen = (uint)(Open.Count - 1);
        Cx.BodyRef = 0;
        if (!Replay)
        {
            for (int r = (int)firstRef; r < Refs.Count; r++)
            {
                if (Refs[r].Scope == (saved.Scope | UNCLAIMED)) Refs[r].Scope = scope | UNCLAIMED;
            }
            for (int s = firstScope; s < firstOpen; s++)
            {
                if (Scopes[s].Parent == saved.Scope) Scopes[s].Parent = scope;
                if (Scopes[s].Func == saved.Func) Scopes[s].Func = f;
            }
            for (int g = firstFunc; g < (int)f; g++)
            {
                if (Funcs[g].Parent == saved.Func) Funcs[g].Parent = f;
            }
        }
        int firstBind = Bindings.Count;
        bool simple = true;
        uint arity = 0;
        for (int i = baseIdx; i < Tmp.Count; i++)
        {
            uint e = Tmp[i];
            if (Nodes[e].Op != AstOp.Ident) simple = false;
            if (!ToPattern(e, B_PARAM)) return AstConst.NIL;
            AstOp op = Nodes[e].Op;
            if (op != AstOp.PatDefault && op != AstOp.PatRest && (int)arity == i - baseIdx) arity += 1;
        }
        if (DupParam != AstConst.NIL)
        {
            Fault(DupParam, "Duplicate parameter name not allowed in this context");
            return AstConst.NIL;
        }
        uint @params = ListFrom(baseIdx);
        if (!simple) Initialized(firstBind, Bindings.Count);
        Cx.IsAsync = isAsync;
        Cx.IsGenerator = false;
        Cx.StaticBlock = false;
        Cx.InParams = false;
        Cx.CanReturn = true;
        if (!NextToken()) return AstConst.NIL;
        Body body = new Body { List = 0, Scope = scope };
        bool expr = Tok.Kind != T_LBRACE;
        if (expr)
        {
            Cx.BodyRef = RefCount();
            Cx.InLoop = false;
            Cx.InSwitch = false;
            Cx.Labels = (uint)Labels.Count;
            body.List = Assign();
            if (Failed) return AstConst.NIL;
        }
        else
        {
            int bodyFirstScope = (ScopeCount() == firstOpen + 1 && firstOpen == firstScope) ? ScopeCount() : 0;
            body = FunctionBody(scope, bodyFirstScope, firstRef, simple, true);
            if (Failed) return AstConst.NIL;
        }
        FinishFunction(f, scope, body);
        uint to = expr ? Tok.PrevTo : Tok.To;
        bool strict = Cx.Strict;
        Funcs[f].IsAsync = isAsync;
        Funcs[f].ExprBody = expr;
        Funcs[f].Strict = strict;
        Funcs[f].SimpleParams = simple;
        Funcs[f].Arity = arity;
        Funcs[f].Params = @params;
        Funcs[f].To = to;
        Cx = saved;
        StrictBad = strictBad;
        DupParam = dupParam;
        Depth -= 1;
        LastAwait = lastAwait;
        LastYield = lastYield;
        LastAwaitName = lastAwaitName;
        if (!expr && !NextToken()) return AstConst.NIL;
        Settle(f, before);
        return Add(AstOp.Arrow, 0, f, 0, 0, from);
    }

    private uint FunctionExpression(bool isAsync, uint from)
    {
        if (!NextToken()) return AstConst.NIL;
        bool isGenerator = Eat(T_MUL);
        if (Failed) return AstConst.NIL;
        uint name = AstConst.NIL;
        uint namePos = Tok.From;
        if (Tok.Kind != T_LPAREN)
        {
            if (Tok.Kind != T_NAME) { Unexpected(); return AstConst.NIL; }
            name = Tok.Val;
            if (name < N_SPECIAL_END)
            {
                Cx saved = Cx;
                Cx.IsAsync = isAsync;
                Cx.IsGenerator = isGenerator;
                Cx.StaticBlock = false;
                bool ok = CheckName(name, namePos, true);
                Cx = saved;
                if (!ok) return AstConst.NIL;
            }
            if (!NextToken()) return AstConst.NIL;
        }
        uint f = FunctionRest(FuncKind.Normal, name, namePos, isAsync, isGenerator, true, from);
        if (Failed) return AstConst.NIL;
        return Add(AstOp.Function, 0, f, 0, 0, from);
    }

    private uint FunctionDeclaration(bool isAsync, uint from, bool isDefault)
    {
        if (!NextToken()) return AstConst.NIL;
        bool isGenerator = Eat(T_MUL);
        if (Failed) return AstConst.NIL;
        uint name = N_DEFAULT_BINDING;
        uint pos = Tok.From;
        if (Tok.Kind == T_NAME)
        {
            name = Tok.Val;
            if (name < N_SPECIAL_END && !CheckName(name, pos, true)) return AstConst.NIL;
            if (!NextToken()) return AstConst.NIL;
        }
        else if (!isDefault || Tok.Kind != T_LPAREN)
        {
            Unexpected();
            return AstConst.NIL;
        }
        uint r = AddRef(name);
        Refs[r].Decl = true;
        Refs[r].Write = true;
        if (!DeclareFunction(name, r, pos, !isAsync && !isGenerator)) return AstConst.NIL;
        uint written = name == N_DEFAULT_BINDING ? N_DEFAULT : name;
        uint f = FunctionRest(FuncKind.Normal, written, pos, isAsync, isGenerator, false, from);
        if (Failed) return AstConst.NIL;
        uint node = Add(AstOp.FunctionDecl, 0, f, r, AstConst.NIL, from);
        Hoisted.Push(node);
        if (Replay)
        {
            Nodes[node].C = CopyRef(r);
            return node;
        }
        int top = Open.Count - 1;
        if (!Cx.Strict && !isAsync && !isGenerator && (uint)top != Cx.VarOpen)
            Annex.Push(new AnnexEntry { Node = node, Name = name, Scope = Cx.Scope, Pos = pos });
        return node;
    }
}
