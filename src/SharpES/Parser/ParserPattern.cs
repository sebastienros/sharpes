using System.Runtime.CompilerServices;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal sealed partial class Parser
{
    // What a pattern's names are.
    private const byte B_VAR = 0;
    private const byte B_LET = 1;
    private const byte B_CONST = 2;
    private const byte B_PARAM = 3;
    private const byte B_CATCH = 4;
    /// <summary>Names that exist: an assignment.</summary>
    private const byte B_ASSIGN = 5;
    /// <summary>Parameters of an arrow function whose scope isn't open yet: ToPattern declares them later.</summary>
    private const byte B_LATER = 6;

    /// <summary>Declares the name of the Ident node <paramref name="e"/>.</summary>
    private bool BindName(uint e, byte kind)
    {
        AstNode n = Nodes[e];
        if (n.A < N_SPECIAL_END && !CheckName(n.A, n.Pos, true)) return false;
        uint r = n.B;
        Refs[r].Write = true;
        if (kind == B_ASSIGN || kind == B_LATER) return true;
        Refs[r].Decl = true;
        switch (kind)
        {
            case B_VAR:
                return DeclareVar(n.A, n.B, n.Pos);
            case B_PARAM:
                DeclareParam(n.A, n.Pos);
                return true;
            case B_CATCH:
            {
                if (!Replay)
                {
                    uint h = Names.Info[n.A].Bind;
                    if (h != AstConst.NIL && Bindings[h].Scope == Cx.Scope) return Redeclared(n.A, n.Pos);
                    AddBinding(Open.Count - 1, n.A, BindKind.CatchParam, 0);
                }
                return true;
            }
            default:
            {
                if (n.A == N_LET) return Fault(n.Pos, "let is disallowed as a lexically bound name");
                DeclareLexical(n.A, kind == B_LET ? BindKind.Let : BindKind.Const, n.Pos, false);
                return !Failed;
            }
        }
    }

    /// <summary>A name, `[...]` or `{...}`.</summary>
    private uint BindingTarget(byte kind)
    {
        byte tok = Tok.Kind;
        uint pos = Tok.From;
        if (tok == T_NAME)
        {
            uint name = Tok.Val;
            if (!NextToken()) return AstConst.NIL;
            if (name == N_YIELD && Cx.IsGenerator && !CheckName(name, pos, true)) return AstConst.NIL;
            uint r = AddRef(name);
            uint e = Add(AstOp.Ident, 0, name, r, 0, pos);
            if (!BindName(e, kind)) return AstConst.NIL;
            return e;
        }
        if (tok == T_LBRACK) return ArrayPattern(kind);
        if (tok == T_LBRACE) return ObjectPattern(kind);
        Unexpected();
        return AstConst.NIL;
    }

    /// <summary>A binding target and its optional default.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint BindingElement(byte kind)
    {
        uint e = BindingTarget(kind);
        if (Failed) return AstConst.NIL;
        if (Tok.Kind != T_ASSIGN) return e;
        return WithDefault(e);
    }

    private uint WithDefault(uint e)
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint init = Assign();
        Cx.NoIn = noIn;
        if (Failed) return AstConst.NIL;
        return Add(AstOp.PatDefault, 0, e, init, 0, pos);
    }

    private uint RestElement(byte kind, byte end)
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        if (end == T_RBRACE && Tok.Kind != T_NAME)
        {
            Fault(Tok.From, "`...` must be followed by an identifier in declaration contexts");
            return AstConst.NIL;
        }
        uint e = BindingTarget(kind);
        if (Failed) return AstConst.NIL;
        if (Tok.Kind != end)
        {
            Fault(Tok.From, "Rest element must be last element");
            return AstConst.NIL;
        }
        return Add(AstOp.PatRest, 0, e, 0, 0, pos);
    }

    private uint ArrayPattern(byte kind)
    {
        if (!Deeper()) return AstConst.NIL;
        uint pos = Tok.From;
        int @base = Tmp.Count;
        if (!NextToken()) return AstConst.NIL;
        while (Tok.Kind != T_RBRACK)
        {
            if (Tok.Kind == T_COMMA)
            {
                Tmp.Push(AstConst.NIL);
                if (!NextToken()) return AstConst.NIL;
                continue;
            }
            uint e = Tok.Kind == T_ELLIPSIS ? RestElement(kind, T_RBRACK) : BindingElement(kind);
            if (Failed) return AstConst.NIL;
            Tmp.Push(e);
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) return AstConst.NIL;
        }
        if (!Expect(T_RBRACK)) return AstConst.NIL;
        Depth -= 1;
        uint l = ListFrom(@base);
        return Add(AstOp.PatArray, 0, l, 0, 0, pos);
    }

    private uint ObjectPattern(byte kind)
    {
        if (!Deeper()) return AstConst.NIL;
        uint pos = Tok.From;
        int @base = Tmp.Count;
        if (!NextToken()) return AstConst.NIL;
        while (Tok.Kind != T_RBRACE)
        {
            uint at = Tok.From;
            if (Tok.Kind == T_ELLIPSIS)
            {
                uint e = RestElement(kind, T_RBRACE);
                if (Failed) return AstConst.NIL;
                Tmp.Push(e);
                break;
            }
            bool isName = Tok.Kind == T_NAME;
            Key key = PropertyKey();
            if (Failed) return AstConst.NIL;
            uint target;
            ushort flags = key.Computed ? AstConst.F_COMPUTED : (ushort)0;
            if (Tok.Kind == T_COLON)
            {
                if (!NextToken()) return AstConst.NIL;
                target = BindingElement(kind);
                if (Failed) return AstConst.NIL;
            }
            else
            {
                if (!isName) { Unexpected(); return AstConst.NIL; }
                flags = AstConst.F_SHORTHAND;
                if (key.Name == N_YIELD && Cx.IsGenerator && !CheckName(key.Name, at, true)) return AstConst.NIL;
                uint r = AddRef(key.Name);
                target = Add(AstOp.Ident, 0, key.Name, r, 0, at);
                if (!BindName(target, kind)) return AstConst.NIL;
                if (Tok.Kind == T_ASSIGN)
                {
                    target = WithDefault(target);
                    if (Failed) return AstConst.NIL;
                }
            }
            uint prop = Add(AstOp.PatProp, flags, key.Node, target, 0, at);
            Tmp.Push(prop);
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) return AstConst.NIL;
        }
        if (!Expect(T_RBRACE)) return AstConst.NIL;
        Depth -= 1;
        uint l = ListFrom(@base);
        return Add(AstOp.PatObject, 0, l, 0, 0, pos);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool BadTarget(uint pos) => Fault(pos, "Invalid destructuring assignment target");

    /// <summary>Turns the expression <paramref name="e"/> into a pattern, in place.</summary>
    private bool ToPattern(uint e, byte kind)
    {
        AstNode n = Nodes[e];
        bool parened = (n.Flags & F_PAREN) != 0;
        switch (n.Op)
        {
            case AstOp.Ident:
                if (parened && kind != B_ASSIGN) return BadTarget(n.Pos);
                return BindName(e, kind);
            case AstOp.Member:
            case AstOp.Index:
            case AstOp.Private:
                if (kind != B_ASSIGN) return BadTarget(n.Pos);
                return true;
            case AstOp.Array:
            case AstOp.Object:
            {
                if (parened) return BadTarget(n.Pos);
                Nodes[e].Op = n.Op == AstOp.Array ? AstOp.PatArray : AstOp.PatObject;
                int from = (int)n.A + 1;
                int end = from + (int)Lists[n.A];
                for (int i = from; i < end; i++)
                {
                    uint x = Lists[i];
                    if (x == AstConst.NIL) continue;
                    AstNode item = Nodes[x];
                    if (item.Op == AstOp.Prop)
                    {
                        if ((item.Flags & (AstConst.F_METHOD | AstConst.F_GETTER | AstConst.F_SETTER)) != 0)
                            return BadTarget(item.Pos);
                        Nodes[x].Op = AstOp.PatProp;
                        Nodes[x].Flags = (ushort)(item.Flags & (AstConst.F_COMPUTED | AstConst.F_SHORTHAND));
                        if (!ToPattern(item.B, kind)) return false;
                    }
                    else if (item.Op == AstOp.Spread)
                    {
                        if ((item.Flags & F_COMMA) != 0) return Fault(item.Pos, "Rest element must be last element");
                        AstOp target = Nodes[item.A].Op;
                        if (n.Op == AstOp.Object && (target == AstOp.Array || target == AstOp.Object))
                            return Fault(item.Pos, "`...` must be followed by an assignable reference in assignment contexts");
                        if (target == AstOp.Assign) return BadTarget(item.Pos);
                        Nodes[x].Op = AstOp.PatRest;
                        if (!ToPattern(item.A, kind)) return false;
                    }
                    else
                    {
                        if (!ToPattern(x, kind)) return false;
                    }
                }
                return true;
            }
            case AstOp.Assign:
            {
                if (parened) return BadTarget(n.Pos);
                Nodes[e].Op = AstOp.PatDefault;
                AstOp left = Nodes[n.A].Op;
                if (kind != B_ASSIGN || left == AstOp.Ident)
                    return ToPattern(n.A, kind);
                return true;
            }
            case AstOp.PatDefault:
                return ToPattern(n.A, kind);
            case AstOp.PatArray:
            case AstOp.PatObject:
            {
                if (kind == B_ASSIGN) return true;
                int from = (int)n.A + 1;
                int end = from + (int)Lists[n.A];
                for (int i = from; i < end; i++)
                {
                    uint x = Lists[i];
                    if (x != AstConst.NIL && !ToPattern(x, kind)) return false;
                }
                return true;
            }
            case AstOp.PatProp:
                return ToPattern(n.B, kind);
            case AstOp.PatRest:
                return ToPattern(n.A, kind);
            case AstOp.Spread:
                if ((n.Flags & F_COMMA) != 0) return Fault(n.Pos, "Rest parameter must be last formal parameter");
                if (Nodes[n.A].Op == AstOp.Assign) return BadTarget(n.Pos);
                Nodes[e].Op = AstOp.PatRest;
                return ToPattern(n.A, kind);
            default:
                return BadTarget(n.Pos);
        }
    }
}
