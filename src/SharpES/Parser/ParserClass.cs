using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal sealed partial class Parser
{
    private uint ClassExpression() => ClassNode(false, false);

    private uint ClassDecl(bool anonymous) => ClassNode(true, anonymous);

    private uint ClassNode(bool decl, bool anonymous)
    {
        if (!Deeper()) return AstConst.NIL;
        bool strict = Cx.Strict;
        Cx.Strict = true;
        uint from = Tok.From;
        if (!NextToken()) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
        uint pos = Tok.From;
        uint name = AstConst.NIL;
        if (Tok.Kind == T_NAME)
        {
            name = Tok.Val;
            if (name < N_SPECIAL_END && !CheckName(name, pos, true)) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            if (!NextToken()) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
        }
        else if (decl && !anonymous)
        {
            Cx.Strict = strict;
            Depth -= 1;
            Unexpected();
            return AstConst.NIL;
        }
        uint outer = AstConst.NIL;
        uint r = AstConst.NIL;
        if (decl)
        {
            uint local = name == AstConst.NIL ? N_DEFAULT_BINDING : name;
            outer = DeclareLexical(local, BindKind.Class, pos, false);
            if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            r = AddRef(local);
            Refs[r].Decl = true;
            Refs[r].Write = true;
        }
        uint sid = OpenNewScope(ScopeKind.Class);
        uint binding = AstConst.NIL;
        if (name != AstConst.NIL) binding = AddBinding(Open.Count - 1, name, BindKind.Class, 0);
        uint heritage = AstConst.NIL;
        if (Eat(K_EXTENDS))
        {
            uint e = Primary();
            if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            heritage = Suffix(e, true);
            if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            if (CoverErr != AstConst.NIL) { Cx.Strict = strict; Depth -= 1; CoverFault(); return AstConst.NIL; }
        }
        else if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
        if (!Expect(T_LBRACE)) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
        uint firstRef = RefCount();
        int @base = TmpMembers.Count;
        uint constructor = AstConst.NIL;
        while (Tok.Kind != T_RBRACE)
        {
            if (Eat(T_SEMI)) continue;
            if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            AstMember m = ClassMember(firstRef, heritage != AstConst.NIL);
            if (Failed) { Cx.Strict = strict; Depth -= 1; return AstConst.NIL; }
            if (m.Func != AstConst.NIL && (Funcs[m.Func].Kind is FuncKind.ClassConstructor or FuncKind.DerivedConstructor))
            {
                if (constructor != AstConst.NIL)
                {
                    Cx.Strict = strict;
                    Depth -= 1;
                    Fault(Funcs[m.Func].From, "Duplicate constructor");
                    return AstConst.NIL;
                }
                constructor = m.Func;
            }
            else
            {
                TmpMembers.Push(m);
            }
        }
        uint to = Tok.To;
        uint firstMember = Replay ? Cur.Members : (uint)Members.Count;
        uint memberCount = (uint)(TmpMembers.Count - @base);
        for (int i = @base; i < TmpMembers.Count; i++)
        {
            if (Replay)
            {
                uint at = Cur.Members;
                Cur.Members += 1;
                Undo.Members.Push((at, Members[at].Key));
                Members[at].Key = TmpMembers[i].Key;
            }
            else
            {
                Members.Push(TmpMembers[i]);
            }
        }
        TmpMembers.Truncate(@base);
        // Heritage and computed keys execute before the inner name is initialized.
        if (binding != AstConst.NIL) Binds[binding].Init = RefCount();
        CloseScope();
        if (outer != AstConst.NIL) Binds[outer].Init = RefCount();
        Cx.Strict = strict;
        Depth -= 1;
        if (!NextToken()) return AstConst.NIL;
        if (Replay)
        {
            uint rix = Cur.Classes;
            Cur.Classes += 1;
            Undo.Classes.Push((rix, Classes[rix].Heritage));
            Classes[rix].Heritage = heritage;
            return Add(decl ? AstOp.ClassDecl : AstOp.Class, 0, rix, r, 0, from);
        }
        uint ix = (uint)Classes.Count;
        Classes.Push(new AstClass
        {
            Name = name,
            Heritage = heritage,
            Constructor = constructor,
            FirstMember = firstMember,
            MemberCount = memberCount,
            Scope = sid,
            Binding = binding,
            From = from,
            To = to,
        });
        return Add(decl ? AstOp.ClassDecl : AstOp.Class, 0, ix, r, 0, from);
    }

    private bool Modifier(uint name)
    {
        if (!AtWord(name)) return false;
        Token next = Peek();
        if (Failed) return false;
        if (EndsName(next.Kind) || next.Kind == T_SEMI || (next.Nl && (name == N_ASYNC || (next.Kind == T_MUL && name != N_STATIC))))
            return false;
        return NextToken();
    }

    private AstMember ClassMember(uint first, bool derived)
    {
        uint pos = Tok.From;
        bool stat = Modifier(N_STATIC);
        if (Failed) return default;
        var m = new AstMember
        {
            Kind = MemberKind.Method,
            IsStatic = stat,
            Computed = false,
            Private = false,
            Key = AstConst.NIL,
            Func = AstConst.NIL,
            Binding = AstConst.NIL,
        };
        if (stat && Tok.Kind == T_LBRACE)
        {
            m.Kind = MemberKind.StaticBlock;
            m.Func = Initializer(pos, true);
            return m;
        }
        bool accessor = false;
        if (Tok.Kind == T_NAME && !Tok.Esc && NameBytes(Tok.Val).SequenceEqual("accessor"u8))
        {
            Token next = Peek();
            if (Failed) return default;
            if (!next.Nl && !EndsName(next.Kind) && next.Kind != T_SEMI && next.Kind != T_MUL)
            {
                accessor = true;
                if (!NextToken()) return default;
            }
        }
        uint at = Tok.From;
        bool isAsync = !accessor && Modifier(N_ASYNC);
        if (Failed) return default;
        bool gen = !accessor && Eat(T_MUL);
        if (Failed) return default;
        FuncKind fk = FuncKind.Method;
        uint mark = P_OTHER;
        if (!accessor && !gen && !isAsync)
        {
            if (Modifier(N_GET))
            {
                fk = FuncKind.Getter;
                m.Kind = MemberKind.Getter;
                mark = P_GETTER;
            }
            else if (Failed) return default;
            else if (Modifier(N_SET))
            {
                fk = FuncKind.Setter;
                m.Kind = MemberKind.Setter;
                mark = P_SETTER;
            }
            else if (Failed) return default;
        }
        uint name;
        if (Tok.Kind == T_PRIVATE)
        {
            name = Tok.Val;
            if (name == N_PRIV_CONSTRUCTOR) { Fault(at, "Invalid private name #constructor"); return default; }
            m.Private = true;
            m.Key = name;
            if (!Replay)
            {
                uint h = Names.Info[name].Bind;
                if (stat) mark |= P_STATIC;
                if (h != AstConst.NIL && Bindings[h].Scope == Cx.Scope)
                {
                    uint old = Binds[h].Mark;
                    if ((old ^ mark) != (P_GETTER | P_SETTER) || (old & P_OTHER) != 0)
                    {
                        Redeclared(name, at);
                        return default;
                    }
                    m.Binding = h;
                    Binds[h].Mark |= mark;
                }
                else
                {
                    m.Binding = AddBinding(Open.Count - 1, name, BindKind.PrivateName, first);
                    Binds[m.Binding].Mark = mark;
                }
            }
            if (!NextToken()) return default;
        }
        else
        {
            Key key = PropertyKey();
            if (Failed) return default;
            name = key.Name;
            m.Computed = key.Computed;
            m.Key = key.Node;
        }
        if (stat && name == N_PROTOTYPE) { Fault(at, "Static property named prototype"); return default; }
        if (accessor && Tok.Kind == T_LPAREN) { Unexpected(); return default; }
        if (Tok.Kind == T_LPAREN || gen || isAsync || fk != FuncKind.Method)
        {
            if (!stat && name == N_CONSTRUCTOR)
            {
                if (gen || isAsync || fk != FuncKind.Method) { Fault(at, "Invalid constructor method"); return default; }
                fk = derived ? FuncKind.DerivedConstructor : FuncKind.ClassConstructor;
            }
            m.Func = FunctionRest(fk, name, at, isAsync, gen, true, at);
        }
        else
        {
            if (name == N_CONSTRUCTOR) { Fault(at, "Field named constructor"); return default; }
            m.Kind = accessor ? MemberKind.Accessor : MemberKind.Field;
            if (Eat(T_ASSIGN))
            {
                m.Func = Initializer(Tok.From, false);
                if (Failed) return default;
            }
            else if (Failed) return default;
            Semicolon();
        }
        return m;
    }

    /// <summary>A field initializer or static block behaves like a strict method with no arguments object.</summary>
    private uint Initializer(uint from, bool isBlock)
    {
        if (Skipping())
        {
            uint sf = Cur.Funcs;
            StepOver(sf);
            return sf;
        }
        Marks before = GetMarks();
        Cx saved = Cx;
        FuncKind kind = isBlock ? FuncKind.StaticBlock : FuncKind.FieldInit;
        uint f = PushFunc(kind, AstConst.NIL, from);
        Cx.Func = f;
        Cx.IsAsync = false;
        Cx.IsGenerator = false;
        Cx.CanReturn = false;
        Cx.InParams = false;
        Cx.NewTarget = true;
        Cx.SuperProperty = true;
        Cx.SuperCall = false;
        Cx.NoArguments = true;
        Cx.StaticBlock = isBlock;
        Cx.NoIn = false;
        Cx.InLoop = false;
        Cx.InSwitch = false;
        Cx.Labels = (uint)Labels.Count;
        Cx.BodyRef = RefCount();
        uint sid = OpenNewScope(ScopeKind.Function);
        Cx.VarOpen = (uint)(Open.Count - 1);
        uint body;
        if (isBlock)
        {
            if (!NextToken()) { Cx = saved; return AstConst.NIL; }
            body = Statements(false);
            if (Failed) { Cx = saved; return AstConst.NIL; }
            if (!NextToken()) { Cx = saved; return AstConst.NIL; }
        }
        else
        {
            body = Assign();
            if (Failed) { Cx = saved; return AstConst.NIL; }
        }
        FinishFunction(f, sid, new Body { List = body, Scope = sid });
        Funcs[f].To = Tok.PrevTo;
        Funcs[f].Strict = true;
        Funcs[f].ExprBody = !isBlock;
        Cx = saved;
        Settle(f, before);
        return f;
    }
}
