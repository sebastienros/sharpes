using System.Runtime.CompilerServices;
using System.Text;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal struct OpenScope
{
    public uint Scope;
    public uint FirstRef;
    public uint FirstBind;
    public uint LastBind;
    public uint Hoisted;
    public uint Annex;
}

internal struct BindExtra
{
    /// <summary>Next binding of the same scope.</summary>
    public uint Next;
    /// <summary>The binding of the same name this one hides.</summary>
    public uint Shadow;
    /// <summary>It can't be what a ref before this one means.</summary>
    public uint Lo;
    /// <summary>Refs before this one may run before it's initialized.</summary>
    public uint Init;
    /// <summary>Most recent var declaration, even if it redeclares a parameter or function.</summary>
    public uint LastVar;
    /// <summary>Of a CatchParam: 1 in a pattern. Of a PrivateName: P_* bits.</summary>
    public uint Mark;
}

/// <summary>A function declared in a sloppy block, looking for a way out to its function (Annex B).</summary>
internal struct AnnexEntry
{
    public uint Node;
    public uint Name;
    public uint Scope;
    public uint Pos;
}

internal sealed partial class Parser
{
    private const uint P_GETTER = 1;
    private const uint P_SETTER = 2;
    private const uint P_OTHER = 4;
    private const uint P_STATIC = 8;

    /// <summary>Set in Ref.Scope while no scope has claimed the ref.</summary>
    private const uint UNCLAIMED = 0x8000_0000u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint RefCount() => Replay ? Cur.Refs : (uint)Refs.Count;

    private uint OpenNewScope(ScopeKind kind) => OpenScopeFrom(kind, RefCount());

    private uint OpenScopeFrom(ScopeKind kind, uint firstRef)
    {
        if (Replay)
        {
            uint rix = Cur.Scopes;
            Cur.Scopes += 1;
            AstScope old = Scopes[rix];
            Undo.Scopes.Push((rix, old.Bindings, old.Hoisted));
            Open.Push(new OpenScope
            {
                Scope = rix,
                FirstRef = firstRef,
                FirstBind = AstConst.NIL,
                LastBind = AstConst.NIL,
                Hoisted = (uint)Hoisted.Count,
                Annex = 0,
            });
            Cx.Scope = rix;
            return rix;
        }
        uint ix = (uint)Scopes.Count;
        Scopes.Push(new AstScope
        {
            Kind = kind,
            Heap = false,
            HasEval = false,
            ByName = false,
            Parent = Cx.Scope,
            Func = Cx.Func,
            Bindings = 0,
            Hoisted = 0,
        });
        Open.Push(new OpenScope
        {
            Scope = ix,
            FirstRef = firstRef,
            FirstBind = AstConst.NIL,
            LastBind = AstConst.NIL,
            Hoisted = (uint)Hoisted.Count,
            Annex = (uint)Annex.Count,
        });
        Cx.Scope = ix;
        return ix;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint AddRef(uint name)
    {
        if (Replay)
        {
            Cur.Refs += 1;
            return Cur.Refs - 1;
        }
        uint ix = (uint)Refs.Count;
        uint prev = Names.Info[name].Pending;
        Refs.Push(new AstRef
        {
            Name = name,
            Binding = prev,
            Scope = Cx.Scope | UNCLAIMED,
            Dynamic = false,
            Tdz = false,
            Write = false,
            Decl = false,
        });
        Names.Info[name].Pending = ix;
        return ix;
    }

    /// <summary>Adds a binding to the open scope at <paramref name="at"/> in <see cref="Open"/>.</summary>
    private uint AddBinding(int at, uint name, BindKind kind, uint lo)
    {
        if (Replay) return AstConst.NIL;
        uint ix = (uint)Bindings.Count;
        uint scope = Open[at].Scope;
        Bindings.Push(new AstBinding
        {
            Name = name,
            Kind = kind,
            Scope = scope,
            Captured = false,
            Tdz = false,
            Assigned = false,
            Slot = 0,
        });
        uint head = Names.Info[name].Bind;
        uint shadow = head;
        if (head != AstConst.NIL && Bindings[head].Scope == scope)
            Scopes[scope].ByName = true;
        if (head != AstConst.NIL && Bindings[head].Scope > scope)
        {
            // A `var` under a catch parameter of the same name.
            uint above = head;
            while (true)
            {
                shadow = Binds[above].Shadow;
                if (shadow == AstConst.NIL || Bindings[shadow].Scope <= scope) break;
                above = shadow;
            }
            Binds[above].Shadow = ix;
        }
        else
        {
            Names.Info[name].Bind = ix;
        }
        Binds.Push(new BindExtra
        {
            Next = AstConst.NIL,
            Shadow = shadow,
            Lo = lo,
            Init = AstConst.NIL,
            LastVar = AstConst.NIL,
            Mark = 0,
        });
        uint last = Open[at].LastBind;
        if (last == AstConst.NIL) Open[at].FirstBind = ix;
        else Binds[last].Next = ix;
        Open[at].LastBind = ix;
        return ix;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Redeclared(uint name, uint pos)
    {
        string text = NameText(name);
        return Fault(pos, $"Identifier '{text}' has already been declared");
    }

    internal ReadOnlySpan<byte> NameBytes(uint name)
    {
        StrRange r = Names.Strs[name];
        int at = (int)(r.From & 0x7FFF_FFFFu);
        int len = (int)r.Len;
        if (r.From >= IN_EXTRA) return new ReadOnlySpan<byte>(Extra.Items, at, len);
        return new ReadOnlySpan<byte>(Src, at, len);
    }

    private string NameText(uint name) => Encoding.UTF8.GetString(NameBytes(name));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLexical(BindKind k) =>
        k == BindKind.Let || k == BindKind.Const || k == BindKind.Class || k == BindKind.Import;

    /// <summary>Whether functions declared in this scope are like `var`s and may repeat.</summary>
    private bool VarFunctions(uint scope) => Scopes[scope].Kind switch
    {
        ScopeKind.Script or ScopeKind.Function or ScopeKind.FunctionBody or ScopeKind.Eval => true,
        _ => false,
    };

    /// <summary>`let`, `const`, `class`, an import, or a function in a block or module, in the innermost scope.</summary>
    private uint DeclareLexical(uint name, BindKind kind, uint pos, bool plainFunction)
    {
        if (Replay) return AstConst.NIL;
        int at = Open.Count - 1;
        uint cur = Open[at].Scope;
        uint firstRef = Open[at].FirstRef;
        uint floor = Open[(int)Cx.VarOpen].Scope;
        uint h = Names.Info[name].Bind;
        bool nested = cur != floor;
        while (h != AstConst.NIL)
        {
            AstBinding b = Bindings[h];
            if (b.Scope == cur)
            {
                if (plainFunction && b.Kind == BindKind.Function && Binds[h].Mark == 1 && !Cx.Strict)
                    return h;
                Redeclared(name, pos);
                return AstConst.NIL;
            }
            uint parent = Scopes[cur].Parent;
            if (b.Scope == parent)
            {
                if (b.Kind == BindKind.CatchParam && Scopes[cur].Kind == ScopeKind.Block)
                {
                    Redeclared(name, pos);
                    return AstConst.NIL;
                }
                if (b.Kind == BindKind.Param && Scopes[cur].Kind == ScopeKind.FunctionBody)
                {
                    Redeclared(name, pos);
                    return AstConst.NIL;
                }
            }
            if (b.Scope < floor) break;
            if (nested && Binds[h].LastVar != AstConst.NIL && Binds[h].LastVar >= firstRef)
            {
                Redeclared(name, pos);
                return AstConst.NIL;
            }
            h = Binds[h].Shadow;
        }
        uint binding = AddBinding(at, name, kind, Cx.BodyRef);
        if (plainFunction) Binds[binding].Mark = 1;
        return binding;
    }

    /// <summary>`var name`, whose identifier is ref <paramref name="r"/>.</summary>
    private bool DeclareVar(uint name, uint r, uint pos)
    {
        if (Replay) return true;
        int at = (int)Cx.VarOpen;
        uint floor = Open[at].Scope;
        uint h = Names.Info[name].Bind;
        while (h != AstConst.NIL)
        {
            AstBinding b = Bindings[h];
            if (b.Scope < floor) break;
            if (b.Scope == floor)
            {
                if (IsLexical(b.Kind)) return Redeclared(name, pos);
                Binds[h].LastVar = r;
                // A module's functions are lexical.
                if (b.Kind == BindKind.Function && !VarFunctions(floor)) return Redeclared(name, pos);
                return true;
            }
            if (!(b.Kind == BindKind.CatchParam && Binds[h].Mark == 0)) return Redeclared(name, pos);
            h = Binds[h].Shadow;
        }
        uint binding = AddBinding(at, name, BindKind.Var, Cx.BodyRef);
        Binds[binding].LastVar = r;
        return true;
    }

    /// <summary>A function declaration's name. <paramref name="plain"/> for one neither async nor generator.</summary>
    private bool DeclareFunction(uint name, uint r, uint pos, bool plain)
    {
        if (Replay) return true;
        int at = Open.Count - 1;
        uint cur = Open[at].Scope;
        if ((uint)at != Cx.VarOpen || !VarFunctions(cur))
        {
            DeclareLexical(name, BindKind.Function, pos, plain);
            return !Failed;
        }
        uint h = Names.Info[name].Bind;
        if (h != AstConst.NIL && Bindings[h].Scope == cur)
        {
            BindKind kind = Bindings[h].Kind;
            if (IsLexical(kind)) return Redeclared(name, pos);
            if (kind == BindKind.Var)
            {
                Bindings[h].Kind = BindKind.Function;
            }
            else if (kind == BindKind.Param)
            {
                Bindings[h].Assigned = true;
            }
            return true;
        }
        AddBinding(at, name, BindKind.Function, Cx.BodyRef);
        return true;
    }

    private void DeclareParam(uint name, uint pos)
    {
        if (Replay) return;
        int at = Open.Count - 1;
        uint h = Names.Info[name].Bind;
        if (h != AstConst.NIL && Bindings[h].Scope == Open[at].Scope)
        {
            if (DupParam == AstConst.NIL) DupParam = pos;
            return;
        }
        AddBinding(at, name, BindKind.Param, 0);
    }

    /// <summary>Marks bindings <paramref name="from"/>..<paramref name="to"/> as initialized by the time what follows runs.</summary>
    private void Initialized(int from, int to)
    {
        uint r = RefCount();
        for (int b = from; b < to; b++)
        {
            if (Bindings[b].Scope == Cx.Scope) Binds[b].Init = r;
        }
    }

    /// <summary>
    /// Whether a use in function <paramref name="f"/> can only run once the code up to it, in function <paramref name="outer"/>, has:
    /// not so for a function declaration, which can be called before it's reached.
    /// </summary>
    private bool InHoisted(uint f, uint outer)
    {
        uint g = f;
        while (true)
        {
            uint parent = Funcs[g].Parent;
            if (parent == outer || parent == AstConst.NIL) break;
            g = parent;
        }
        AstFunc func = Funcs[g];
        return func.Kind == FuncKind.Normal && !func.IsExpr;
    }

    /// <summary>Gives each binding of the innermost scope its uses and closes the scope. Returns whether it declares anything.</summary>
    private bool CloseScope()
    {
        if (Replay) return RecloseScope();
        int top = Open.Count - 1;
        uint sid = Open[top].Scope;
        uint firstRef = Open[top].FirstRef;
        uint firstBind = Open[top].FirstBind;
        int annex = (int)Open[top].Annex;
        int hoisted = (int)Open[top].Hoisted;
        bool hasEval = LastEval != AstConst.NIL && LastEval >= firstRef;
        bool shareParams = ShareParams;
        ShareParams = false;
        ScopeKind kind = Scopes[sid].Kind;
        uint func = Scopes[sid].Func;
        if (annex < Annex.Count) FilterAnnex(annex, sid);
        bool heap = kind == ScopeKind.With;
        if (firstBind != AstConst.NIL)
        {
            int @base = Lists.Count;
            Lists.Push(0);
            uint b = firstBind;
            uint slot = 0;
            while (b != AstConst.NIL)
            {
                Lists.Push(b);
                bool captured = Claim(b, sid, func, firstRef, hasEval, kind == ScopeKind.Switch);
                if (shareParams && Bindings[b].Kind == BindKind.Param)
                {
                    Bindings[b].Captured = true;
                    captured = true;
                }
                if (captured)
                {
                    heap = true;
                    Bindings[b].Slot = slot;
                    slot += 1;
                }
                b = Binds[b].Next;
            }
            Lists[@base] = (uint)(Lists.Count - @base - 1);
            Scopes[sid].Bindings = (uint)@base;
        }
        if (hoisted < Hoisted.Count)
        {
            int @base = Lists.Count;
            Lists.Push((uint)(Hoisted.Count - hoisted));
            for (int i = hoisted; i < Hoisted.Count; i++) Lists.Push(Hoisted[i]);
            Scopes[sid].Hoisted = (uint)@base;
            Hoisted.Truncate(hoisted);
        }
        // Claim eval calls only at scope close: an apparent parenthesized
        // expression containing one can still become an arrow parameter list.
        bool dynamic = kind == ScopeKind.With;
        if (kind is ScopeKind.Function or ScopeKind.FunctionBody or ScopeKind.Eval)
        {
            while (SloppyEvals.Count > 0)
            {
                int at = SloppyEvals.Count - 1;
                if (SloppyEvals[at] < firstRef) break;
                dynamic = true;
                SloppyEvals.Truncate(at);
            }
        }
        if (dynamic)
        {
            // A with object or new var can hide identifiers, but never this,
            // new.target, super or private names.
            for (int r = (int)firstRef; r < Refs.Count; r++)
            {
                if (Refs[r].Scope < UNCLAIMED) continue;
                uint name = Refs[r].Name;
                if (name != N_THIS && name != N_NEW_TARGET && name != N_CALLEE && !IsPrivateName(name))
                    Refs[r].Dynamic = true;
            }
        }
        Scopes[sid].Heap = heap;
        Scopes[sid].HasEval = hasEval;
        Open.Truncate(top);
        Cx.Scope = Scopes[sid].Parent;
        return firstBind != AstConst.NIL;
    }

    /// <summary>Hands binding <paramref name="b"/> its refs. Returns whether it's captured.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Claim(uint b, uint sid, uint func, uint firstRef, bool hasEval, bool inSwitch)
    {
        BindExtra x = Binds[b];
        AstBinding bind = Bindings[b];
        uint name = bind.Name;
        NameInfo info = Names.Info[name];
        if (info.Bind == b)
        {
            info.Bind = x.Shadow;
        }
        else
        {
            uint above = info.Bind;
            while (Binds[above].Shadow != b) above = Binds[above].Shadow;
            Binds[above].Shadow = x.Shadow;
        }
        uint lo = x.Lo > firstRef ? x.Lo : firstRef;
        bool @checked = IsLexical(bind.Kind);
        if (hasEval)
        {
            bind.Captured = true;
            bind.Assigned = true;
            bind.Tdz = @checked;
        }
        uint r = info.Pending;
        // Update in place: the pending link becomes the binding index.
        while (r != AstConst.NIL && r >= lo)
        {
            uint next = Refs[r].Binding;
            uint scope = Refs[r].Scope & 0x7FFF_FFFFu;
            uint from = scope == sid ? func : Scopes[scope].Func;
            Refs[r].Scope = scope;
            if (from != func || Refs[r].Dynamic) bind.Captured = true;
            Refs[r].Binding = Refs[r].Dynamic ? AstConst.NIL : b;
            if (Refs[r].Write && (!Refs[r].Decl || bind.Kind == BindKind.Var)) bind.Assigned = true;
            if (x.Init != AstConst.NIL && !Refs[r].Decl)
            {
                if (r < x.Init || (@checked && (inSwitch || (from != func && InHoisted(from, func)))))
                {
                    Refs[r].Tdz = true;
                    bind.Tdz = true;
                }
            }
            r = next;
        }
        info.Pending = r;
        Names.Info[name] = info;
        Bindings[b] = bind;
        return bind.Captured;
    }

    /// <summary>Scope <paramref name="sid"/> is closing: functions from blocks inside it can't pass if it declares their name lexically.</summary>
    private void FilterAnnex(int from, uint sid)
    {
        int to = from;
        for (int i = from; i < Annex.Count; i++)
        {
            AnnexEntry a = Annex[i];
            bool ok = true;
            if (a.Scope != sid)
            {
                uint h = Names.Info[a.Name].Bind;
                while (h != AstConst.NIL && Bindings[h].Scope > sid) h = Binds[h].Shadow;
                if (h != AstConst.NIL && Bindings[h].Scope == sid)
                    ok = Bindings[h].Kind == BindKind.CatchParam && Binds[h].Mark == 0;
            }
            if (ok)
            {
                Annex[to] = a;
                to += 1;
            }
        }
        Annex.Truncate(to);
    }

    /// <summary>The function scope on top is about to close: functions in its blocks that made it this far get a `var` here (Annex B.3.2).</summary>
    private void HoistAnnex()
    {
        int at = Open.Count - 1;
        uint sid = Open[at].Scope;
        int from = (int)Open[at].Annex;
        for (int i = from; i < Annex.Count; i++)
        {
            AnnexEntry a = Annex[i];
            if (a.Name == N_ARGUMENTS) continue;
            uint h = Names.Info[a.Name].Bind;
            uint b = AstConst.NIL;
            if (h != AstConst.NIL)
            {
                AstBinding found = Bindings[h];
                if (found.Scope == sid)
                {
                    if (found.Kind != BindKind.Var && found.Kind != BindKind.Function) continue;
                    b = h;
                }
                else if (Scopes[sid].Kind == ScopeKind.FunctionBody && found.Scope == Scopes[sid].Parent)
                {
                    if (found.Kind == BindKind.Param) continue;
                }
            }
            if (b == AstConst.NIL) b = AddBinding(at, a.Name, BindKind.Var, Cx.BodyRef);
            Bindings[b].Assigned = true;
            uint copyIdx = RefCount();
            Nodes[a.Node].C = copyIdx;
            if (Options.Lazy) Copies.Push((Nodes[a.Node].B, copyIdx));
            Refs.Push(new AstRef
            {
                Name = a.Name,
                Binding = b,
                Scope = sid,
                Dynamic = false,
                Tdz = false,
                Write = true,
                Decl = true,
            });
        }
        Annex.Truncate(from);
    }

    /// <summary>Declares `this` and its like in the function scope on top if something in it uses them.</summary>
    private bool Implicit(uint name, BindKind kind)
    {
        int at = Open.Count - 1;
        uint first = Open[at].FirstRef;
        uint used = Names.Info[name].Pending;
        bool evals = LastEval != AstConst.NIL && LastEval >= first;
        if (!evals && (used == AstConst.NIL || used < first)) return false;
        uint h = Names.Info[name].Bind;
        if (h != AstConst.NIL && Bindings[h].Scope == Open[at].Scope)
        {
            if (kind == BindKind.Arguments && Bindings[h].Kind == BindKind.Var)
            {
                Bindings[h].Kind = kind;
                Binds[h].Lo = 0;
                return true;
            }
            uint lo = Binds[h].Lo;
            if (lo <= first) return false;
            uint r = used;
            while (r != AstConst.NIL && r >= lo) r = Refs[r].Binding;
            if (r == AstConst.NIL || r < first) return false;
            AddBinding(at, name, kind, 0);
            return true;
        }
        AddBinding(at, name, kind, 0);
        return true;
    }

    /// <summary>Everything still unclaimed belongs to no one here.</summary>
    private bool ReleaseGlobals()
    {
        bool dynamic = Goal == ParseGoal.Eval && Options.Direct;
        for (int n = 0; n < Names.Info.Count; n++)
        {
            uint r = Names.Info[n].Pending;
            if (r == AstConst.NIL) continue;
            if (IsPrivateName((uint)n))
            {
                if (!dynamic || Options.PrivateNames is null || Array.IndexOf(Options.PrivateNames, NameText((uint)n)) < 0)
                    return UndeclaredPrivate((uint)n, r);
            }
            while (r != AstConst.NIL)
            {
                uint next = Refs[r].Binding;
                Refs[r].Binding = AstConst.NIL;
                Refs[r].Scope &= 0x7FFF_FFFFu;
                r = next;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsPrivateName(uint name) => (Names.Info[name].Word & 0xFFUL) == (byte)'#';

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool UndeclaredPrivate(uint name, uint r)
    {
        string text = NameText(name);
        uint oldest = r;
        while (Refs[oldest].Binding != AstConst.NIL) oldest = Refs[oldest].Binding;
        uint pos = 0;
        for (int i = 0; i < Nodes.Count; i++)
        {
            AstNode n = Nodes[i];
            if ((n.Op == AstOp.Private || n.Op == AstOp.PrivateIn) && n.C == oldest) pos = n.Pos;
        }
        return Fault(pos, $"Private field '{text}' must be declared in an enclosing class");
    }
}
