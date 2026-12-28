using System.Runtime.CompilerServices;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

/// <summary>What <see cref="JsParser.Reparse"/> changed besides appending nodes at the end.</summary>
public struct ParseUndo
{
    internal uint Func;
    internal uint Params;
    internal uint Body;
    internal int Nodes;
    internal int Lists;
    internal int Nums;
    /// <summary>Scope index, previous bindings list, previous hoisted list.</summary>
    internal ArenaVec<(uint Scope, uint Bindings, uint Hoisted)> Scopes;
    internal ArenaVec<(uint Class, uint Heritage)> Classes;
    internal ArenaVec<(uint Member, uint Key)> Members;
}

internal struct Marks
{
    public int Nodes;
    public int Lists;
    public int Nums;
}

/// <summary>
/// Public entry points for parsing, lazy reparsing, forgetting, and shedding ASTs
/// (direct port of blood-browser parser.blood &amp; parser_lazy.blood).
/// </summary>
public static class JsParser
{
    public static AstProgram Parse(ReadOnlySpan<byte> source, ParseGoal goal = ParseGoal.Script, ParseOptions options = default)
    {
        if (source.Length > 0x4000_0000)
            throw new ParseSyntaxException("Source is too long", 0);
        byte[] src = new byte[source.Length + AstConst.PADDING];
        source.CopyTo(src);
        return Parser.ParseOwned(src, source.Length, goal, options);
    }

    public static AstProgram Parse(string source, ParseGoal goal = ParseGoal.Script, ParseOptions options = default)
    {
        byte[] src = Parser.EncodeWtf8Padded(source, out int sourceLength);
        if (sourceLength > 0x4000_0000)
            throw new ParseSyntaxException("Source is too long", 0);
        return Parser.ParseOwned(src, sourceLength, goal, options);
    }

    /// <summary>Whether <see cref="Reparse"/> is needed before function <paramref name="funcIndex"/> can be compiled.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAbsent(AstProgram t, uint funcIndex) =>
        (int)funcIndex < t.Spans.Count && t.Spans[funcIndex].Absent;

    /// <summary>
    /// Brings back the syntax of function <paramref name="funcIndex"/> by replaying the parser
    /// over its source span while stepping over inner functions. Returns null only on internal mismatch.
    /// </summary>
    public static ParseUndo? Reparse(AstProgram t, uint funcIndex)
    {
        ParseSpan span = t.Spans[funcIndex];
        AstFunc func = t.Funcs[funcIndex];
        var p = new Parser(t, funcIndex, span, func);

        uint done = AstConst.NIL;
        if (p.ScanForReplay())
        {
            switch (func.Kind)
            {
                case FuncKind.Arrow:
                    p.AssignInnerForReplay();
                    break;
                case FuncKind.FieldInit:
                    p.InitializerForReplay(func.From, false);
                    break;
                case FuncKind.StaticBlock:
                    p.InitializerForReplay(func.From, true);
                    break;
                default:
                    p.FunctionRestForReplay(func.Kind, func.Name, func.From, func.IsAsync, func.IsGenerator, func.IsExpr, func.From);
                    break;
            }
            if (!p.Failed) done = p.Funcs[funcIndex].To;
        }

        bool right = done == func.To && p.Open.Count == 0 && !p.Astray;
        if (right) p.Relist(span.First.Bindings, span.End.Bindings);

        // Move arenas back to AstProgram.
        t.Source = p.Src;
        t.Names = p.Names;
        (t.Names.Strs, t.Strs) = (t.Strs, t.Names.Strs);
        t.Extra = p.Extra;
        t.Nodes = p.Nodes;
        t.Lists = p.Lists;
        t.Nums = p.Nums;
        t.Funcs = p.Funcs;
        t.Classes = p.Classes;
        t.Members = p.Members;
        t.Scopes = p.Scopes;
        t.Bindings = p.Bindings;
        t.Refs = p.Refs;
        t.Spans = p.Spans;
        t.Copies = p.Copies;

        ParseUndo undo = p.Undo;
        if (!right)
        {
            Forget(t, undo);
            return null;
        }
        return undo;
    }

    /// <summary>Undoes <see cref="Reparse"/> so the tree returns to its exact pre-reparse state.</summary>
    public static void Forget(AstProgram t, ParseUndo undo)
    {
        t.Funcs[undo.Func].Params = undo.Params;
        t.Funcs[undo.Func].Body = undo.Body;
        for (int i = 0; i < undo.Scopes.Count; i++)
        {
            var s = undo.Scopes[i];
            t.Scopes[s.Scope].Bindings = s.Bindings;
            t.Scopes[s.Scope].Hoisted = s.Hoisted;
        }
        for (int i = 0; i < undo.Classes.Count; i++)
        {
            var c = undo.Classes[i];
            t.Classes[c.Class].Heritage = c.Heritage;
        }
        for (int i = 0; i < undo.Members.Count; i++)
        {
            var m = undo.Members[i];
            t.Members[m.Member].Key = m.Key;
        }
        t.Nodes.Truncate(undo.Nodes);
        t.Lists.Truncate(undo.Lists);
        t.Nums.Truncate(undo.Nums);
    }

    /// <summary>
    /// Lets all nodes of a program go after its top level has been compiled.
    /// Returns the estimated freed bytes.
    /// </summary>
    public static ulong Shed(AstProgram t)
    {
        if (t.Spans.Count != t.Funcs.Count || t.Nodes.IsEmpty) return 0UL;
        ulong freed = (ulong)t.Nodes.Count * 24UL + (ulong)t.Lists.Count * 4UL + (ulong)t.Nums.Count * 8UL;
        t.Nodes = ArenaVec<AstNode>.Empty;
        // List 0 is the empty list of every scope without bindings.
        t.Lists = new ArenaVec<uint>(1);
        t.Lists.Push(0);
        t.Nums = ArenaVec<double>.Empty;
        for (int i = 1; i < t.Spans.Count; i++) t.Spans[i].Absent = true;
        Parser.PartWith(ref t.Funcs, ref t.Scopes, ref t.Classes, ref t.Members, default);
        for (int i = 0; i < t.Requests.Count; i++)
        {
            if (t.Requests[i].Attributes != 0) t.Requests[i].Attributes = AstConst.GONE;
        }
        t.Body = AstConst.GONE;
        return freed;
    }
}

internal sealed partial class Parser
{
    /// <summary>Shorter functions keep their nodes, unless an enclosing function goes.</summary>
    private const uint KEEP_BELOW = 120;

    private ParseCounts Counts()
    {
        if (Replay) return Cur;
        return new ParseCounts
        {
            Refs = (uint)Refs.Count,
            Scopes = (uint)Scopes.Count,
            Funcs = (uint)Funcs.Count,
            Classes = (uint)Classes.Count,
            Members = (uint)Members.Count,
            Bindings = (uint)Bindings.Count,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ScopeCount() => Replay ? (int)Cur.Scopes : Scopes.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FuncCount() => Replay ? (int)Cur.Funcs : Funcs.Count;

    /// <summary>Where an arrow function began, before what is now known to be its parameters.</summary>
    private ParseCounts ArrowStart(uint from, uint refs, int scopes, int funcs)
    {
        ParseCounts c = Counts();
        c.Refs = refs;
        c.Scopes = (uint)scopes;
        c.Funcs = (uint)funcs;
        while (c.Classes > 0 && Classes[c.Classes - 1].From >= from)
        {
            c.Classes -= 1;
            uint fm = Classes[c.Classes].FirstMember;
            if (fm < c.Members) c.Members = fm;
        }
        // Rewind bindings created inside scopes opened while parsing arrow parameters
        // (e.g., `([x = class X {}]) => ...`), so Relist during lazy Reparse restores them.
        while (c.Bindings > 0 && Bindings[c.Bindings - 1].Scope >= c.Scopes)
        {
            c.Bindings -= 1;
        }
        return c;
    }

    /// <summary>Whether the function that comes next is only stepped over during replay.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Skipping() => Replay && Cur.Funcs != Target;

    /// <summary>Steps over function <paramref name="f"/> during replay, leaving the token after it.</summary>
    private bool StepOver(uint f)
    {
        Cur = Spans[f].End;
        uint to = Funcs[f].To;
        At = (int)to;
        Tok.To = to;
        return NextToken();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Marks GetMarks() => new Marks { Nodes = Nodes.Count, Lists = Lists.Count, Nums = Nums.Count };

    /// <summary>
    /// Function <paramref name="f"/> is over, and the token after it is at hand.
    /// Lets its syntax go unless it's called on the spot or shorter than <see cref="KEEP_BELOW"/>.
    /// </summary>
    private void Settle(uint f, Marks before)
    {
        if (Replay) return;
        ParseCounts end = Counts();
        Spans[f].End = end;
        if (!Options.Lazy || Funcs[f].To - Funcs[f].From < KEEP_BELOW) return;
        // `(function(){})()`, `(function(){}.call(this))`, and the last argument of a call
        if (Tok.Kind is T_LPAREN or T_RPAREN or T_DOT) return;
        Nodes.Truncate(before.Nodes);
        Lists.Truncate(before.Lists);
        Nums.Truncate(before.Nums);
        ParseCounts first = Spans[f].First;
        for (int g = (int)first.Funcs; g < Spans.Count; g++) Spans[g].Absent = true;
        PartWith(ref Funcs, ref Scopes, ref Classes, ref Members, first);
    }

    /// <summary>Marks everything counted since <paramref name="from"/> as pointing to no live node or list.</summary>
    internal static void PartWith(
        ref ArenaVec<AstFunc> funcs,
        ref ArenaVec<AstScope> scopes,
        ref ArenaVec<AstClass> classes,
        ref ArenaVec<AstMember> members,
        ParseCounts from)
    {
        for (int i = (int)from.Funcs; i < funcs.Count; i++)
        {
            if (funcs[i].Params != 0) funcs[i].Params = AstConst.GONE;
            funcs[i].Body = AstConst.GONE;
        }
        for (int i = (int)from.Scopes; i < scopes.Count; i++)
        {
            if (scopes[i].Bindings != 0) scopes[i].Bindings = AstConst.GONE;
            if (scopes[i].Hoisted != 0) scopes[i].Hoisted = AstConst.GONE;
        }
        for (int i = (int)from.Classes; i < classes.Count; i++)
        {
            if (classes[i].Heritage != AstConst.NIL) classes[i].Heritage = AstConst.GONE;
        }
        // A private name is a string, not a node.
        for (int i = (int)from.Members; i < members.Count; i++)
        {
            if (!members[i].Private && members[i].Key != AstConst.NIL) members[i].Key = AstConst.GONE;
        }
    }

    /// <summary>CloseScope while replaying: bindings are already known and relisted in <see cref="Relist"/>.</summary>
    private bool RecloseScope()
    {
        int top = Open.Count - 1;
        uint sid = Open[top].Scope;
        int hoisted = (int)Open[top].Hoisted;
        Scopes[sid].Hoisted = 0;
        if (hoisted < Hoisted.Count)
        {
            Scopes[sid].Hoisted = (uint)Lists.Count;
            Lists.Push((uint)(Hoisted.Count - hoisted));
            for (int i = hoisted; i < Hoisted.Count; i++) Lists.Push(Hoisted[i]);
            Hoisted.Truncate(hoisted);
        }
        Open.Truncate(top);
        Cx.Scope = Scopes[sid].Parent;
        return Scopes[sid].Bindings != 0;
    }

    /// <summary>Rebuilds binding lists of the scopes that were opened during replay, in declaration order.</summary>
    internal void Relist(uint first, uint end)
    {
        int scopeCount = Undo.Scopes.Count;
        var at = ArenaVec<uint>.Filled(scopeCount, 0u);
        var find = new ArenaVec<uint>((int)(end - first));
        for (uint b = first; b < end; b++)
        {
            uint sid = Bindings[b].Scope;
            int lo = 0;
            int hi = scopeCount;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (Undo.Scopes[mid].Scope < sid) lo = mid + 1;
                else hi = mid;
            }
            if (lo < scopeCount && Undo.Scopes[lo].Scope == sid)
            {
                at[lo] += 1;
                find.Push((uint)lo);
            }
            else
            {
                find.Push(AstConst.NIL);
            }
        }
        for (int k = 0; k < scopeCount; k++)
        {
            uint n = at[k];
            if (n == 0) continue;
            uint list = (uint)Lists.Count;
            Scopes[Undo.Scopes[k].Scope].Bindings = list;
            Lists.Push(n);
            for (uint j = 0; j < n; j++) Lists.Push(0);
            at[k] = list + 1;
        }
        for (int i = 0; i < find.Count; i++)
        {
            uint k = find[i];
            if (k == AstConst.NIL) continue;
            Lists[at[k]] = first + (uint)i;
            at[k] += 1;
        }
    }

    /// <summary>Looks up the Annex B copy ref for declaration ref <paramref name="r"/>, or AstConst.NIL.</summary>
    private uint CopyRef(uint r)
    {
        int lo = 0;
        int hi = Copies.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (Copies[mid].DeclRef < r) lo = mid + 1;
            else hi = mid;
        }
        return lo < Copies.Count && Copies[lo].DeclRef == r ? Copies[lo].CopyRef : AstConst.NIL;
    }

    internal bool ScanForReplay() => Scan();
    internal void AssignInnerForReplay() => AssignInner();
    internal void InitializerForReplay(uint from, bool isBlock) => Initializer(from, isBlock);
    internal void FunctionRestForReplay(FuncKind kind, uint name, uint namePos, bool isAsync, bool isGenerator, bool isExpr, uint from) =>
        FunctionRest(kind, name, namePos, isAsync, isGenerator, isExpr, from);
}
