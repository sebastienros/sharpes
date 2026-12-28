using System.Runtime.CompilerServices;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal struct Key
{
    public uint Node;
    public bool Computed;
    /// <summary>String index of a plain name or string, or AstConst.NIL.</summary>
    public uint Name;
}

internal sealed partial class Parser
{
    /// <summary>On a Spread while it may become a rest element: something follows it.</summary>
    private const ushort F_COMMA = 0x4000;

    /// <summary>A comma expression.</summary>
    private uint Expression()
    {
        uint first = Assign();
        if (Failed) return AstConst.NIL;
        if (Tok.Kind != T_COMMA) return first;
        return Sequence(first);
    }

    private uint Sequence(uint first)
    {
        int @base = Tmp.Count;
        uint pos = Nodes[first].Pos;
        Tmp.Push(first);
        while (Tok.Kind == T_COMMA)
        {
            if (!NextToken()) return AstConst.NIL;
            uint e = Assign();
            if (Failed) return AstConst.NIL;
            Tmp.Push(e);
        }
        uint l = ListFrom(@base);
        return Add(AstOp.Seq, 0, l, 0, 0, pos);
    }

    /// <summary>An assignment expression that has to be one: `{a = 1}` in it is an error.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Assign()
    {
        uint e = AssignOrPattern();
        if (Failed) return AstConst.NIL;
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        return e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CoverFault()
    {
        uint pos = CoverErr;
        if (CoverProto) return Fault(pos, "Duplicate __proto__ fields are not allowed in object literals");
        return Fault(pos, "Invalid shorthand property initializer");
    }

    /// <summary>An assignment expression that may yet turn out to be a pattern.</summary>
    private uint AssignOrPattern()
    {
        if (!Deeper()) return AstConst.NIL;
        uint e = AssignInner();
        Depth -= 1;
        return e;
    }

    private uint AssignInner()
    {
        uint from = Tok.From;
        uint left;
        if (Tok.Kind == T_NAME)
        {
            uint name = Tok.Val;
            bool special = name < N_SPECIAL_END || name == N_ASYNC;
            if (special && name == N_YIELD && Cx.IsGenerator) return YieldExpression();
            if (special && name == N_AWAIT && Cx.IsAsync)
            {
                left = Unary(0);
                if (Failed) return AstConst.NIL;
            }
            else
            {
                bool esc = Tok.Esc;
                uint firstRef = RefCount();
                int firstScope = ScopeCount();
                int firstFunc = FuncCount();
                if (!NextToken()) return AstConst.NIL;
                if (special && name == N_ASYNC && !esc && !Tok.Nl)
                {
                    if (Tok.Kind == K_FUNCTION)
                    {
                        left = FunctionExpression(true, from);
                        if (Failed) return AstConst.NIL;
                    }
                    else if (Tok.Kind == T_NAME && !(Cx.NoIn && AtWord(N_OF) && Peek().Kind != T_ARROW))
                    {
                        if (Failed) return AstConst.NIL;
                        // `async x =>`
                        uint x = Tok.Val;
                        uint pos = Tok.From;
                        if (!NextToken()) return AstConst.NIL;
                        if (Tok.Kind != T_ARROW || Tok.Nl) { Unexpected(); return AstConst.NIL; }
                        if (x == N_AWAIT) { Fault(pos, "Unexpected reserved word"); return AstConst.NIL; }
                        int @base = Tmp.Count;
                        uint param = Ident(x, pos);
                        if (Failed) return AstConst.NIL;
                        Tmp.Push(param);
                        return ArrowRest(true, from, firstRef, firstScope, firstFunc, @base);
                    }
                    else if (Tok.Kind == T_LPAREN)
                    {
                        int @base = Tmp.Count;
                        if (!Arguments()) return AstConst.NIL;
                        if (Tok.Kind == T_ARROW && !Tok.Nl)
                        {
                            CoverErr = AstConst.NIL;
                            return ArrowRest(true, from, firstRef, firstScope, firstFunc, @base);
                        }
                        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
                        // Only a call (not an async arrow) reads the name async.
                        uint callee = Ident(name, from);
                        if (Failed) return AstConst.NIL;
                        uint args = ListFrom(@base);
                        left = Add(AstOp.Call, 0, callee, args, 0, from);
                    }
                    else
                    {
                        if (Failed) return AstConst.NIL;
                        left = Ident(name, from);
                        if (Failed) return AstConst.NIL;
                    }
                }
                else
                {
                    left = Ident(name, from);
                    if (Failed) return AstConst.NIL;
                }
                if (Tok.Kind == T_ARROW && !Tok.Nl && Nodes[left].Op == AstOp.Ident)
                {
                    int @base = Tmp.Count;
                    Tmp.Push(left);
                    return ArrowRest(false, from, firstRef, firstScope, firstFunc, @base);
                }
                if (Tok.Kind <= T_ARROW) return left;
                left = Postfix(left);
                if (Failed) return AstConst.NIL;
            }
        }
        else if (Tok.Kind == T_LPAREN)
        {
            left = Paren(true);
            if (Failed) return AstConst.NIL;
            if (Nodes[left].Op == AstOp.Arrow && Nodes[left].Flags == 0) return left;
            left = Postfix(left);
            if (Failed) return AstConst.NIL;
        }
        else
        {
            left = Unary(0);
            if (Failed) return AstConst.NIL;
        }
        if (Tok.Kind <= T_ARROW && CoverErr == AstConst.NIL) return left;
        uint whole = left;
        if (PREC[Tok.Kind] != 0)
        {
            left = Binary(left, 0);
            if (Failed) return AstConst.NIL;
        }
        if (Tok.Kind == T_QUESTION) return Conditional(left);
        if (Tok.Kind >= T_ASSIGN && Tok.Kind <= T_NULLISH_A) return Assignment(left);
        if (CoverErr != AstConst.NIL)
        {
            AstOp op = Nodes[left].Op;
            if (left != whole || (op != AstOp.Object && op != AstOp.Array)) { CoverFault(); return AstConst.NIL; }
        }
        return left;
    }

    private uint Conditional(uint test)
    {
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint yes = Assign();
        Cx.NoIn = noIn;
        if (Failed) return AstConst.NIL;
        if (!Expect(T_COLON)) return AstConst.NIL;
        uint no = Assign();
        if (Failed) return AstConst.NIL;
        return Add(AstOp.Cond, 0, test, yes, no, pos);
    }

    private uint Assignment(uint left)
    {
        byte kind = Tok.Kind;
        uint pos = Tok.From;
        AstNode n = Nodes[left];
        if (kind == T_ASSIGN && (n.Op == AstOp.Array || n.Op == AstOp.Object))
        {
            if (!ToPattern(left, B_ASSIGN)) return AstConst.NIL;
            CoverErr = AstConst.NIL;
        }
        else
        {
            if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
            if (!(Options.WebCompat && !Cx.Strict && n.Op == AstOp.Call && kind < T_LAND_A))
            {
                if (!SimpleTarget(left, "Invalid left-hand side in assignment")) return AstConst.NIL;
            }
        }
        if (!NextToken()) return AstConst.NIL;
        uint right = Assign();
        if (Failed) return AstConst.NIL;
        AstOp op = kind == T_ASSIGN ? AstOp.Assign
            : kind == T_LAND_A ? AstOp.AssignAnd
            : kind == T_LOR_A ? AstOp.AssignOr
            : kind == T_NULLISH_A ? AstOp.AssignCoalesce
            : AstOp.AssignOp;
        return Add(op, BINARY[kind], left, right, 0, pos);
    }

    /// <summary>Refuses what can't be assigned to, and marks a name as written.</summary>
    private bool SimpleTarget(uint e, string msg)
    {
        AstNode n = Nodes[e];
        switch (n.Op)
        {
            case AstOp.Ident:
                if (n.A < N_SPECIAL_END && !CheckName(n.A, n.Pos, true)) return false;
                Refs[n.B].Write = true;
                return true;
            case AstOp.Member:
            case AstOp.Index:
            case AstOp.Private:
                return true;
            default:
                return Fault(n.Pos, msg);
        }
    }

    private uint YieldExpression()
    {
        uint pos = Tok.From;
        if (Tok.Esc) { Fault(pos, "Keyword must not contain escaped characters"); return AstConst.NIL; }
        if (Cx.InParams) { Fault(pos, "Yield expression not allowed in formal parameter"); return AstConst.NIL; }
        LastYield = pos + 1;
        if (!NextToken()) return AstConst.NIL;
        if (!Tok.Nl)
        {
            if (Tok.Kind == T_MUL)
            {
                if (!NextToken()) return AstConst.NIL;
                uint e = Assign();
                if (Failed) return AstConst.NIL;
                return Add(AstOp.YieldStar, 0, e, 0, 0, pos);
            }
            if (Tok.Kind > T_ARROW && Tok.Kind != K_IN && Tok.Kind != T_QUESTION)
            {
                uint e = Assign();
                if (Failed) return AstConst.NIL;
                return Add(AstOp.Yield, 0, e, 0, 0, pos);
            }
        }
        return Add(AstOp.Yield, 0, AstConst.NIL, 0, 0, pos);
    }

    /// <summary>Binary operators that bind tighter than <paramref name="min"/>, with <paramref name="first"/> read already.</summary>
    private uint Binary(uint first, byte min)
    {
        uint left = first;
        while (true)
        {
            byte kind = Tok.Kind;
            byte prec = PREC[kind];
            if (prec <= min || (kind == K_IN && Cx.NoIn)) return left;
            if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
            uint pos = Tok.From;
            if (!NextToken()) return AstConst.NIL;
            uint right = Unary(prec);
            if (Failed) return AstConst.NIL;
            byte next = PREC[Tok.Kind];
            if (next > prec)
            {
                if (!Deeper()) return AstConst.NIL;
                right = Binary(right, prec);
                Depth -= 1;
                if (Failed) return AstConst.NIL;
            }
            else if (kind == T_EXP && Tok.Kind == T_EXP)
            {
                if (!Deeper()) return AstConst.NIL;
                right = Binary(right, (byte)(prec - 1));
                Depth -= 1;
                if (Failed) return AstConst.NIL;
            }
            if (kind > T_LAND)
            {
                left = Add(AstOp.Binary, BINARY[kind], left, right, 0, pos);
            }
            else if (kind == T_NULLISH)
            {
                if (IsLogical(left) || IsLogical(right)) { MixedCoalesce(pos); return AstConst.NIL; }
                left = Add(AstOp.Coalesce, 0, left, right, 0, pos);
            }
            else
            {
                if (kind == T_LOR && (IsCoalesce(left) || IsCoalesce(right))) { MixedCoalesce(pos); return AstConst.NIL; }
                left = Add(kind == T_LAND ? AstOp.And : AstOp.Or, 0, left, right, 0, pos);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool MixedCoalesce(uint pos) =>
        Fault(pos, "'??' can't be mixed with '||' or '&&' without parentheses");

    private bool IsLogical(uint e)
    {
        AstNode n = Nodes[e];
        return (n.Op == AstOp.And || n.Op == AstOp.Or) && (n.Flags & F_PAREN) == 0;
    }

    private bool IsCoalesce(uint e)
    {
        AstNode n = Nodes[e];
        return n.Op == AstOp.Coalesce && (n.Flags & F_PAREN) == 0;
    }

    /// <summary>A unary expression, as the operand of an operator of binding power <paramref name="prec"/>, or 0.</summary>
    private uint Unary(byte prec)
    {
        byte kind = Tok.Kind;
        uint pos = Tok.From;
        UnaryOp op;
        if (kind == T_NAME)
        {
            if (Tok.Val != N_AWAIT || !Cx.IsAsync)
            {
                uint pe = Primary();
                if (Failed) return AstConst.NIL;
                return Postfix(pe);
            }
            return AwaitExpression();
        }
        else if (kind == T_NOT) op = UnaryOp.Not;
        else if (kind == T_SUB) op = UnaryOp.Neg;
        else if (kind == T_ADD) op = UnaryOp.Plus;
        else if (kind == T_TILDE) op = UnaryOp.BitNot;
        else if (kind == K_TYPEOF) op = UnaryOp.Typeof;
        else if (kind == K_VOID) op = UnaryOp.Void;
        else if (kind == K_DELETE) op = UnaryOp.Delete;
        else if (kind == T_INC || kind == T_DEC)
        {
            if (!NextToken()) return AstConst.NIL;
            if (!Deeper()) return AstConst.NIL;
            uint ue = Unary(13);
            Depth -= 1;
            if (Failed) return AstConst.NIL;
            if (!SimpleTarget(ue, "Invalid left-hand side expression in prefix operation")) return AstConst.NIL;
            ushort flags = kind == T_DEC ? (ushort)(AstConst.F_PREFIX | AstConst.F_DEC) : AstConst.F_PREFIX;
            return Add(AstOp.Update, flags, ue, 0, 0, pos);
        }
        else if (kind == T_PRIVATE)
        {
            // `#x in obj`
            uint name = Tok.Val;
            if (!NextToken()) return AstConst.NIL;
            if (Tok.Kind != K_IN || Cx.NoIn || prec >= 8) { Unexpected(); return AstConst.NIL; }
            uint r = AddRef(name);
            if (!NextToken()) return AstConst.NIL;
            if (!Deeper()) return AstConst.NIL;
            uint first = Unary(8);
            if (Failed) { Depth -= 1; return AstConst.NIL; }
            uint right = Binary(first, 8);
            Depth -= 1;
            if (Failed) return AstConst.NIL;
            return Add(AstOp.PrivateIn, 0, name, right, r, pos);
        }
        else
        {
            uint pe = Primary();
            if (Failed) return AstConst.NIL;
            return Postfix(pe);
        }
        if (!NextToken()) return AstConst.NIL;
        if (!Deeper()) return AstConst.NIL;
        uint e = Unary(13);
        Depth -= 1;
        if (Failed) return AstConst.NIL;
        if (Tok.Kind == T_EXP)
        {
            Fault(pos, "Unary operator used immediately before exponentiation expression. Parenthesis must be used to disambiguate operator precedence");
            return AstConst.NIL;
        }
        if (op == UnaryOp.Delete)
        {
            AstNode n = Nodes[e];
            if (Cx.Strict && n.Op == AstOp.Ident)
            {
                Fault(n.Pos, "Delete of an unqualified identifier in strict mode.");
                return AstConst.NIL;
            }
            if (EndsPrivate(e)) { Fault(n.Pos, "Private fields can not be deleted"); return AstConst.NIL; }
        }
        return Add(AstOp.Unary, (ushort)op, e, 0, 0, pos);
    }

    private bool EndsPrivate(uint e)
    {
        AstNode n = Nodes[e];
        if (n.Op == AstOp.Chain) return Nodes[n.A].Op == AstOp.Private;
        return n.Op == AstOp.Private;
    }

    private uint AwaitExpression()
    {
        uint pos = Tok.From;
        if (Tok.Esc) { Fault(pos, "Keyword must not contain escaped characters"); return AstConst.NIL; }
        if (Cx.InParams) { Fault(pos, "Illegal await-expression in formal parameters of async function"); return AstConst.NIL; }
        LastAwait = pos + 1;
        if (Cx.Func == 0) HasTopAwait = true;
        if (!NextToken()) return AstConst.NIL;
        if (!Deeper()) return AstConst.NIL;
        uint e = Unary(13);
        Depth -= 1;
        if (Failed) return AstConst.NIL;
        if (Tok.Kind == T_EXP)
        {
            Fault(pos, "Unary operator used immediately before exponentiation expression. Parenthesis must be used to disambiguate operator precedence");
            return AstConst.NIL;
        }
        return Add(AstOp.Await, 0, e, 0, 0, pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Postfix(uint e)
    {
        if (Tok.Kind < T_LPAREN || Tok.Kind > T_BACKTICK) return e;
        uint s = Suffix(e, true);
        if (Failed) return AstConst.NIL;
        return UpdateSuffix(s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint UpdateSuffix(uint e)
    {
        if ((Tok.Kind != T_INC && Tok.Kind != T_DEC) || Tok.Nl) return e;
        uint pos = Tok.From;
        if (!SimpleTarget(e, "Invalid left-hand side expression in postfix operation")) return AstConst.NIL;
        ushort flags = Tok.Kind == T_DEC ? AstConst.F_DEC : (ushort)0;
        if (!NextToken()) return AstConst.NIL;
        return Add(AstOp.Update, flags, e, 0, 0, pos);
    }

    /// <summary>`.x`, `[x]`, `(x)`, `?.` and templates after <paramref name="first"/>.</summary>
    private uint Suffix(uint first, bool calls)
    {
        uint e = first;
        bool chained = false;
        while (true)
        {
            byte kind = Tok.Kind;
            if (kind == T_DOT)
            {
                if (!NextToken()) return AstConst.NIL;
                e = Member(e, 0);
                if (Failed) return AstConst.NIL;
            }
            else if (kind == T_LPAREN)
            {
                if (!calls) return e;
                e = Call(e, 0);
                if (Failed) return AstConst.NIL;
            }
            else if (kind == T_LBRACK)
            {
                e = Index(e, 0);
                if (Failed) return AstConst.NIL;
            }
            else if (kind == T_OPTDOT)
            {
                if (!calls) { Fault(Tok.From, "Invalid optional chain from new expression"); return AstConst.NIL; }
                chained = true;
                if (!NextToken()) return AstConst.NIL;
                if (Tok.Kind == T_LPAREN) e = Call(e, AstConst.F_OPTIONAL);
                else if (Tok.Kind == T_LBRACK) e = Index(e, AstConst.F_OPTIONAL);
                else e = Member(e, AstConst.F_OPTIONAL);
                if (Failed) return AstConst.NIL;
            }
            else if (kind == T_BACKTICK)
            {
                if (chained) { Fault(Tok.From, "Invalid tagged template on optional chain"); return AstConst.NIL; }
                uint pos = Nodes[e].Pos;
                uint t = Template(true);
                if (Failed) return AstConst.NIL;
                e = Add(AstOp.Tagged, 0, e, t, 0, pos);
            }
            else
            {
                if (!chained) return e;
                return Add(AstOp.Chain, 0, e, 0, 0, Nodes[e].Pos);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Member(uint e, ushort flags)
    {
        uint pos = Tok.From;
        if (Tok.Kind == T_PRIVATE)
        {
            if (Nodes[e].Op == AstOp.Super) { Fault(pos, "Unexpected private field"); return AstConst.NIL; }
            uint pname = Tok.Val;
            uint r = AddRef(pname);
            if (!NextToken()) return AstConst.NIL;
            return Add(AstOp.Private, flags, e, pname, r, pos);
        }
        if (!IsWord(Tok.Kind)) { Unexpected(); return AstConst.NIL; }
        uint name = Word();
        if (!NextToken()) return AstConst.NIL;
        return Add(AstOp.Member, flags, e, name, 0, pos);
    }

    private uint Index(uint e, ushort flags)
    {
        uint pos = Tok.From;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        if (!NextToken()) return AstConst.NIL;
        uint key = Expression();
        Cx.NoIn = noIn;
        if (Failed) return AstConst.NIL;
        if (!Expect(T_RBRACK)) return AstConst.NIL;
        return Add(AstOp.Index, flags, e, key, 0, pos);
    }

    private uint Call(uint callee, ushort more)
    {
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        int @base = Tmp.Count;
        AstNode n = Nodes[callee];
        ushort flags = more;
        if (n.Op == AstOp.Ident && n.A == N_EVAL && flags == 0)
        {
            flags |= AstConst.F_EVAL;
            LastEval = n.B;
            if (!Cx.Strict) SloppyEvals.Push(n.B);
        }
        if (!Arguments()) return AstConst.NIL;
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        uint args = ListFrom(@base);
        if (n.Op == AstOp.Super) return Add(AstOp.SuperCall, 0, args, callee, 0, n.Pos);
        return Add(AstOp.Call, flags, callee, args, 0, n.Pos);
    }

    /// <summary>`(a, ...b)`, pushed on <see cref="Tmp"/>. May leave <see cref="CoverErr"/> set for `async (...) =>`.</summary>
    private bool Arguments()
    {
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint cover = AstConst.NIL;
        if (!NextToken()) { Cx.NoIn = noIn; return false; }
        while (Tok.Kind != T_RPAREN)
        {
            bool spread = Tok.Kind == T_ELLIPSIS;
            uint pos = Tok.From;
            if (spread && !NextToken()) { Cx.NoIn = noIn; return false; }
            uint e = AssignOrPattern();
            if (Failed) { Cx.NoIn = noIn; return false; }
            if (CoverErr != AstConst.NIL)
            {
                if (cover == AstConst.NIL) cover = CoverErr;
                CoverErr = AstConst.NIL;
            }
            if (spread) e = Add(AstOp.Spread, Tok.Kind == T_COMMA ? F_COMMA : (ushort)0, e, 0, 0, pos);
            Tmp.Push(e);
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) { Cx.NoIn = noIn; return false; }
        }
        Cx.NoIn = noIn;
        if (Tok.Kind != T_RPAREN) return Fault(Tok.From, "missing ) after argument list");
        CoverErr = cover;
        return NextToken();
    }

    private uint NewExpression()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        if (Tok.Kind == T_DOT)
        {
            if (!NextToken()) return AstConst.NIL;
            if (!AtWord(N_TARGET)) { Unexpected(); return AstConst.NIL; }
            if (!Cx.NewTarget) { Fault(pos, "new.target expression is not allowed here"); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
            uint r = AddRef(N_NEW_TARGET);
            return Add(AstOp.NewTarget, 0, 0, r, 0, pos);
        }
        if (!Deeper()) return AstConst.NIL;
        uint callee;
        if (Tok.Kind == K_NEW)
        {
            callee = NewExpression();
        }
        else
        {
            if (Tok.Kind == K_SUPER && Peek().Kind == T_LPAREN)
            {
                Depth -= 1;
                if (!Failed) Fault(Tok.From, "Cannot construct super directly");
                return AstConst.NIL;
            }
            if (Failed) { Depth -= 1; return AstConst.NIL; }
            callee = Primary();
        }
        if (Failed) { Depth -= 1; return AstConst.NIL; }
        if (Nodes[callee].Op == AstOp.ImportCall && (Nodes[callee].Flags & F_PAREN) == 0)
        {
            Depth -= 1;
            Fault(pos, "Cannot use new with import");
            return AstConst.NIL;
        }
        callee = Suffix(callee, false);
        Depth -= 1;
        if (Failed) return AstConst.NIL;
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        int @base = Tmp.Count;
        if (Tok.Kind == T_LPAREN && !Arguments()) return AstConst.NIL;
        if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
        uint args = ListFrom(@base);
        return Add(AstOp.New, 0, callee, args, 0, pos);
    }

    private uint Primary()
    {
        byte kind = Tok.Kind;
        uint pos = Tok.From;
        if (kind == T_NAME)
        {
            uint name = Tok.Val;
            bool esc = Tok.Esc;
            if (!NextToken()) return AstConst.NIL;
            if (name == N_ASYNC && Tok.Kind == K_FUNCTION && !Tok.Nl && !esc)
                return FunctionExpression(true, pos);
            return Ident(name, pos);
        }
        if (kind == T_NUM)
        {
            uint ix = (uint)Nums.Count;
            Nums.Push(Tok.Num);
            if (!NextToken()) return AstConst.NIL;
            return Add(AstOp.Num, 0, ix, 0, 0, pos);
        }
        if (kind == T_STR || kind == T_BIGINT)
        {
            uint s = Tok.Val;
            if (!NextToken()) return AstConst.NIL;
            return Add(kind == T_STR ? AstOp.Str : AstOp.BigInt, 0, s, 0, 0, pos);
        }
        if (kind == T_LPAREN) return Paren(false);
        if (kind == T_LBRACE) return ObjectLit();
        if (kind == T_LBRACK) return ArrayLit();
        if (kind == T_BACKTICK) return Template(false);
        if (kind == T_DIV || kind == T_DIV_A)
        {
            RegexToken r = ReadRegexToken();
            if (Failed) return AstConst.NIL;
            if (!CheckRegex(r)) return AstConst.NIL;
            if (!NextToken()) return AstConst.NIL;
            return Add(AstOp.Regex, 0, r.Pattern, r.Flags, 0, pos);
        }
        switch (kind)
        {
            case K_FUNCTION: return FunctionExpression(false, pos);
            case K_THIS:
                if (!NextToken()) return AstConst.NIL;
                return ThisNode(pos);
            case K_NULL: return WordNode(AstOp.Null, pos);
            case K_TRUE: return WordNode(AstOp.True, pos);
            case K_FALSE: return WordNode(AstOp.False, pos);
            case K_NEW: return NewExpression();
            case K_CLASS: return ClassExpression();
            case K_SUPER: return SuperExpression();
            case K_IMPORT: return ImportExpression();
            default:
                Unexpected();
                return AstConst.NIL;
        }
    }

    private uint WordNode(AstOp op, uint pos)
    {
        if (!NextToken()) return AstConst.NIL;
        return Add(op, 0, 0, 0, 0, pos);
    }

    private uint ThisNode(uint pos)
    {
        uint r = ThisRef();
        return Add(AstOp.This, 0, 0, r, 0, pos);
    }

    private uint ThisRef() => AddRef(N_THIS);

    private uint SuperExpression()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        uint r = AstConst.NIL;
        if (Tok.Kind == T_LPAREN)
        {
            if (!Cx.SuperCall) { Fault(pos, "'super' keyword unexpected here"); return AstConst.NIL; }
            r = AddRef(N_NEW_TARGET);
        }
        else
        {
            if (!Cx.SuperProperty || (Tok.Kind != T_DOT && Tok.Kind != T_LBRACK))
            {
                Fault(pos, "'super' keyword unexpected here");
                return AstConst.NIL;
            }
        }
        uint t = ThisRef();
        uint callee = AddRef(N_CALLEE);
        return Add(AstOp.Super, 0, t, callee, r, pos);
    }

    /// <summary>`import(x)` or `import.meta`.</summary>
    private uint ImportExpression()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        ushort phase = 0;
        if (Tok.Kind == T_DOT)
        {
            if (!NextToken()) return AstConst.NIL;
            if (AtWord(N_META))
            {
                if (!IsModule) { Fault(pos, "Cannot use 'import.meta' outside a module"); return AstConst.NIL; }
                if (!NextToken()) return AstConst.NIL;
                return Add(AstOp.ImportMeta, 0, 0, 0, 0, pos);
            }
            if (AtWord(N_SOURCE)) phase = AstConst.F_SOURCE;
            else if (AtWord(N_DEFER)) phase = AstConst.F_DEFER;
            else { Unexpected(); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
        }
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        if (!Expect(T_LPAREN)) { Cx.NoIn = noIn; return AstConst.NIL; }
        uint specifier = Assign();
        if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
        uint options = AstConst.NIL;
        if (Eat(T_COMMA))
        {
            if (Tok.Kind != T_RPAREN)
            {
                options = Assign();
                if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                Eat(T_COMMA);
                if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
            }
        }
        else if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
        Cx.NoIn = noIn;
        if (!Expect(T_RPAREN)) return AstConst.NIL;
        return Add(AstOp.ImportCall, phase, specifier, options, 0, pos);
    }

    /// <summary>`( ... )`, or with <paramref name="arrow"/> allowed, a whole arrow function.</summary>
    private uint Paren(bool arrow)
    {
        uint from = Tok.From;
        uint firstRef = RefCount();
        int firstScope = ScopeCount();
        int firstFunc = FuncCount();
        int @base = Tmp.Count;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint cover = AstConst.NIL;
        uint onlyParams = AstConst.NIL;
        if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        while (true)
        {
            if (Tok.Kind == T_RPAREN)
            {
                onlyParams = Tok.From;
                break;
            }
            if (Tok.Kind == T_ELLIPSIS)
            {
                onlyParams = Tok.From;
                if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                uint target = BindingTarget(B_LATER);
                if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                uint rest = Add(AstOp.PatRest, 0, target, 0, 0, onlyParams);
                Tmp.Push(rest);
                if (Tok.Kind != T_RPAREN) { Cx.NoIn = noIn; Unexpected(); return AstConst.NIL; }
                break;
            }
            uint e = AssignOrPattern();
            if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
            if (CoverErr != AstConst.NIL)
            {
                if (cover == AstConst.NIL) cover = CoverErr;
                CoverErr = AstConst.NIL;
            }
            Tmp.Push(e);
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        }
        Cx.NoIn = noIn;
        if (!Expect(T_RPAREN)) return AstConst.NIL;
        if (Tok.Kind == T_ARROW && !Tok.Nl && arrow)
            return ArrowRest(false, from, firstRef, firstScope, firstFunc, @base);
        if (onlyParams != AstConst.NIL)
        {
            if (Tok.Kind == T_ARROW) { Unexpected(); return AstConst.NIL; }
            Fault(onlyParams, "Unexpected token in parentheses");
            return AstConst.NIL;
        }
        if (cover != AstConst.NIL)
        {
            CoverErr = cover;
            CoverFault();
            return AstConst.NIL;
        }
        if (Tmp.Count == @base + 1)
        {
            uint e = Tmp[@base];
            Tmp.Truncate(@base);
            AstOp op = Nodes[e].Op;
            if (op is not (AstOp.Binary or AstOp.Unary or AstOp.AssignOp))
                Nodes[e].Flags |= F_PAREN;
            return e;
        }
        uint l = ListFrom(@base);
        return Add(AstOp.Seq, 0, l, 0, 0, from);
    }

    private uint ArrayLit()
    {
        uint pos = Tok.From;
        int @base = Tmp.Count;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint cover = AstConst.NIL;
        if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        while (Tok.Kind != T_RBRACK)
        {
            if (Tok.Kind == T_COMMA)
            {
                Tmp.Push(AstConst.NIL);
                if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                continue;
            }
            bool spread = Tok.Kind == T_ELLIPSIS;
            uint at = Tok.From;
            if (spread && !NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
            uint e = AssignOrPattern();
            if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
            if (CoverErr != AstConst.NIL)
            {
                if (cover == AstConst.NIL) cover = CoverErr;
                CoverErr = AstConst.NIL;
            }
            if (spread) e = Add(AstOp.Spread, Tok.Kind == T_COMMA ? F_COMMA : (ushort)0, e, 0, 0, at);
            Tmp.Push(e);
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        }
        Cx.NoIn = noIn;
        if (!Expect(T_RBRACK)) return AstConst.NIL;
        CoverErr = cover;
        uint l = ListFrom(@base);
        return Add(AstOp.Array, 0, l, 0, 0, pos);
    }

    /// <summary>The template whose backtick is the token at hand.</summary>
    private uint Template(bool tagged)
    {
        uint pos = Tok.From;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        int @base = Tmp.Count;
        int at = (int)pos + 1;
        while (true)
        {
            TemplatePart t = ReadTemplatePart(at);
            if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
            if (t.Cooked == AstConst.NIL && !tagged)
            {
                Cx.NoIn = noIn;
                Fault(t.BadAt, "Invalid escape sequence in template");
                return AstConst.NIL;
            }
            Tmp.Push(t.Cooked);
            Tmp.Push(t.Raw);
            if (t.Last) break;
            if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
            uint e = Expression();
            if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
            Tmp.Push(e);
            if (Tok.Kind != T_RBRACE) { Cx.NoIn = noIn; Unexpected(); return AstConst.NIL; }
            at = (int)Tok.From + 1;
        }
        Cx.NoIn = noIn;
        if (!NextToken()) return AstConst.NIL;
        int n = (Tmp.Count - @base + 1) / 3;
        uint cooked = (uint)Lists.Count;
        Lists.Push((uint)n);
        for (int i = 0; i < n; i++) Lists.Push(Tmp[@base + i * 3]);
        uint raw = (uint)Lists.Count;
        Lists.Push((uint)n);
        for (int i = 0; i < n; i++) Lists.Push(Tmp[@base + i * 3 + 1]);
        uint exprs = (uint)Lists.Count;
        Lists.Push((uint)(n - 1));
        for (int i = 1; i < n; i++) Lists.Push(Tmp[@base + i * 3 - 1]);
        Tmp.Truncate(@base);
        return Add(AstOp.Template, 0, cooked, raw, exprs, pos);
    }

    // -- Objects ----------------------------------------------------------------------------------

    /// <summary>A property name. Leaves the token after it.</summary>
    private Key PropertyKey()
    {
        uint pos = Tok.From;
        byte kind = Tok.Kind;
        if (IsWord(kind) || kind == T_STR)
        {
            uint name = Word();
            if (!NextToken()) return default;
            uint node = Add(AstOp.Str, 0, name, 0, 0, pos);
            return new Key { Node = node, Computed = false, Name = name };
        }
        if (kind == T_NUM || kind == T_BIGINT)
        {
            uint node = Primary();
            return new Key { Node = node, Computed = false, Name = AstConst.NIL };
        }
        if (kind == T_LBRACK)
        {
            bool noIn = Cx.NoIn;
            Cx.NoIn = false;
            if (!NextToken()) { Cx.NoIn = noIn; return default; }
            uint node = Assign();
            Cx.NoIn = noIn;
            if (Failed) return default;
            if (!Expect(T_RBRACK)) return default;
            return new Key { Node = node, Computed = true, Name = AstConst.NIL };
        }
        Unexpected();
        return default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EndsName(byte kind) =>
        kind == T_COMMA || kind == T_COLON || kind == T_LPAREN || kind == T_RBRACE || kind == T_ASSIGN;

    private uint ObjectLit()
    {
        uint pos = Tok.From;
        int @base = Tmp.Count;
        bool noIn = Cx.NoIn;
        Cx.NoIn = false;
        uint cover = AstConst.NIL;
        bool hasProto = false;
        bool coverProto = false;
        if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        while (Tok.Kind != T_RBRACE)
        {
            uint at = Tok.From;
            byte kind = Tok.Kind;
            if (kind == T_ELLIPSIS)
            {
                if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                uint e = AssignOrPattern();
                if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                if (CoverErr != AstConst.NIL)
                {
                    if (cover == AstConst.NIL) cover = CoverErr;
                    CoverErr = AstConst.NIL;
                }
                uint s = Add(AstOp.Spread, Tok.Kind == T_COMMA ? F_COMMA : (ushort)0, e, 0, 0, at);
                Tmp.Push(s);
            }
            else
            {
                uint name = Tok.Val;
                bool esc = Tok.Esc;
                bool isAsync = false;
                bool isGenerator = false;
                ushort accessor = 0;
                Key key = new Key { Node = 0, Computed = false, Name = AstConst.NIL };
                if (kind == T_NAME)
                {
                    if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                    if (name >= N_ASYNC && name <= N_SET && name != N_OF && !esc && !EndsName(Tok.Kind))
                    {
                        if (name == N_ASYNC)
                        {
                            if (Tok.Nl) { Cx.NoIn = noIn; Unexpected(); return AstConst.NIL; }
                            isAsync = true;
                        }
                        else
                        {
                            accessor = name == N_GET ? AstConst.F_GETTER : AstConst.F_SETTER;
                        }
                    }
                    else
                    {
                        key.Name = name;
                        key.Node = Add(AstOp.Str, 0, name, 0, 0, at);
                    }
                }
                if (accessor == 0 && Tok.Kind == T_MUL && (isAsync || kind == T_MUL))
                {
                    isGenerator = true;
                    if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                }
                if (kind != T_NAME || isAsync || accessor != 0)
                {
                    key = PropertyKey();
                    if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                }
                ushort computed = key.Computed ? AstConst.F_COMPUTED : (ushort)0;
                uint prop;
                if (Tok.Kind == T_LPAREN || isAsync || isGenerator || accessor != 0)
                {
                    FuncKind fk = accessor == AstConst.F_GETTER ? FuncKind.Getter
                        : accessor == AstConst.F_SETTER ? FuncKind.Setter
                        : FuncKind.Method;
                    uint f = FunctionRest(fk, key.Name, at, isAsync, isGenerator, true, at);
                    if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                    uint v = Add(AstOp.Function, 0, f, 0, 0, at);
                    prop = Add(AstOp.Prop, (ushort)(computed | (accessor == 0 ? AstConst.F_METHOD : accessor)), key.Node, v, 0, at);
                }
                else if (Tok.Kind == T_COLON)
                {
                    if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                    uint v = AssignOrPattern();
                    if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                    if (CoverErr != AstConst.NIL)
                    {
                        if (cover == AstConst.NIL) cover = CoverErr;
                        CoverErr = AstConst.NIL;
                    }
                    ushort flags = computed;
                    if (key.Name == N_PROTO)
                    {
                        flags |= AstConst.F_PROTO;
                        if (hasProto && cover == AstConst.NIL)
                        {
                            cover = at;
                            coverProto = true;
                        }
                        hasProto = true;
                    }
                    prop = Add(AstOp.Prop, flags, key.Node, v, 0, at);
                }
                else
                {
                    // Shorthand: only an identifier can be one.
                    if (kind != T_NAME) { Cx.NoIn = noIn; Unexpected(); return AstConst.NIL; }
                    uint v = Ident(name, at);
                    if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                    if (Tok.Kind == T_ASSIGN)
                    {
                        if (cover == AstConst.NIL) cover = Tok.From;
                        uint eq = Tok.From;
                        if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
                        uint init = Assign();
                        if (Failed) { Cx.NoIn = noIn; return AstConst.NIL; }
                        v = Add(AstOp.PatDefault, 0, v, init, 0, eq);
                    }
                    prop = Add(AstOp.Prop, AstConst.F_SHORTHAND, key.Node, v, 0, at);
                }
                Tmp.Push(prop);
            }
            if (Tok.Kind != T_COMMA) break;
            if (!NextToken()) { Cx.NoIn = noIn; return AstConst.NIL; }
        }
        Cx.NoIn = noIn;
        if (!Expect(T_RBRACE)) return AstConst.NIL;
        CoverErr = cover;
        CoverProto = coverProto;
        uint l = ListFrom(@base);
        return Add(AstOp.Object, 0, l, 0, 0, pos);
    }
}
