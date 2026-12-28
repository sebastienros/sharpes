using System.Runtime.CompilerServices;
using SharpES.Ast;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Captured lexical scopes by fixed address (`ENV`, `SCOPED`, `SET_SCOPED`) and top-level
/// global/module NameIC (`TOP`, `SET_TOP`) (direct port of blood-browser lexical.blood).
/// </summary>
public sealed partial class JsRuntime
{
    // -- Compile-time lexical addressing ----------------------------------------------------------

    internal static bool Materialized(Unit u, uint sid)
    {
        AstScope s = u.Tree.Scopes[(int)sid];
        if (sid == 0) return s.Kind != ScopeKind.Script;
        bool activation = s.Kind is ScopeKind.Function or ScopeKind.FunctionBody;
        return s.Heap || (activation && s.HasEval);
    }

    internal static bool Addressed(Unit u, uint sid)
    {
        AstScope s = u.Tree.Scopes[(int)sid];
        if (sid == 0 || !s.Heap || s.ByName || s.HasEval || s.Kind == ScopeKind.With) return false;
        return !(s.Kind == ScopeKind.FunctionBody && s.Parent != NIL && u.Tree.Scopes[(int)s.Parent].ByName);
    }

    internal static uint LevelsOut(BytecodeBuilder b, Unit u, uint target)
    {
        uint depth = 0;
        int i = b.Envs.Count;
        while (i > 0)
        {
            i--;
            if (b.Envs[i] == target) return depth;
            depth++;
        }
        if (b.Outer == NIL) return NIL;
        uint s = b.Outer;
        while (s != NIL)
        {
            if (Materialized(u, s))
            {
                if (s == target) return depth;
                depth++;
            }
            s = u.Tree.Scopes[(int)s].Parent;
        }
        return NIL;
    }

    internal static (uint Levels, uint Slot) Address(BytecodeBuilder b, Unit u, uint binding)
    {
        if (binding == NIL) return (NIL, 0);
        AstBinding bind = u.Tree.Bindings[(int)binding];
        if (!bind.Captured || !Addressed(u, bind.Scope)) return (NIL, 0);
        return (LevelsOut(b, u, bind.Scope), bind.Slot);
    }

    internal static uint TopLevel(BytecodeBuilder b, Unit u, AstRef r)
    {
        if (r.Dynamic || !(r.Binding == NIL || u.Tree.Bindings[(int)r.Binding].Scope == 0)) return NIL;
        return u.Tree.Scopes[0].Kind switch
        {
            ScopeKind.Script => 0u,
            ScopeKind.Module => r.Binding == NIL
                ? 0u
                : (LevelsOut(b, u, 0) is var levels && levels > 100 ? NIL : levels + 1),
            _ => NIL
        };
    }

    internal static void ReadName(BytecodeBuilder b, Unit u, AstRef r, uint dst, bool optional)
    {
        (uint levels, uint slot) = Address(b, u, r.Binding);
        if (levels != NIL)
        {
            b.Emit(SCOPED, dst, levels, slot);
            return;
        }
        uint top = TopLevel(b, u, r);
        if (top != NIL) b.Emit(TOP, dst, r.Name, optional ? (top | TOP_OPTIONAL) : top);
        else b.Emit(READ, dst, r.Name, optional ? 1u : 0u);
    }

    internal static void WriteName(BytecodeBuilder b, Unit u, AstRef r, uint src, bool init)
    {
        (uint levels, uint slot) = Address(b, u, r.Binding);
        if (levels != NIL)
        {
            AstBinding bind = u.Tree.Bindings[(int)r.Binding];
            BindKind kind = bind.Kind;
            uint mode = BindingMode(u.Tree.Scopes[(int)bind.Scope].Kind, kind);
            if (!init && (mode == 2 || mode == 4))
            {
                uint reg = b.Reg();
                b.Emit(SCOPED, reg, levels, slot);
                b.Emit(CONST_ERR, reg, r.Name, kind == BindKind.FunctionName ? 1u : 0u);
                return;
            }
            b.Emit(SET_SCOPED, src, levels * 2 + (init ? 1u : 0u), slot);
            return;
        }
        uint top = init ? NIL : TopLevel(b, u, r);
        if (top != NIL) b.Emit(SET_TOP, src, r.Name, top);
        else b.Emit(WRITE, src, r.Name, init ? 1u : 0u);
    }

    internal uint ScopeShape(uint unit, uint sid)
    {
        AstProgram tree = Units[(int)unit].Tree;
        ReadOnlySpan<uint> list = tree.List(tree.Scopes[(int)sid].Bindings);
        var props = new ArenaVec<Prop>(list.Length);
        ScopeKind scopeKind = tree.Scopes[(int)sid].Kind;
        for (int i = 0; i < list.Length; i++)
        {
            AstBinding bind = tree.Bindings[(int)list[i]];
            if (!bind.Captured) continue;
            uint flags = BindingMode(scopeKind, bind.Kind) switch
            {
                2 => CONFIGURABLE,
                3 => WRITABLE | ENUMERABLE,
                4 => ENUMERABLE,
                _ => HIDDEN
            };
            props.Push(new Prop { Key = UnitKey(unit, bind.Name).Bits, Slot = bind.Slot, Flags = flags });
        }
        uint root = RootShape(0, CLASS_ENV, 3, (uint)Math.Min(props.Count, (int)ENV_INLINE));
        if (props.Count == 0) return root;
        var t = new PropTable
        {
            Props = new ArenaVec<Prop>(props.Count),
            Index = ArenaVec<uint>.Empty,
            Live = 0,
            Marked = false
        };
        for (int i = 0; i < props.Count; i++) PushProp(ref t, props.Items[i]);
        Tables.Push(t);
        ChargeMetadata((ulong)props.Count * 24UL + 80UL);
        Shape s = Shapes.Items[(int)root];
        s.Table = (uint)(Tables.Count - 1);
        s.Count = (uint)props.Count;
        s.Marked = false;
        return AddShape(s);
    }

    internal static uint BindingMode(ScopeKind scope, BindKind kind)
    {
        if (scope == ScopeKind.Script && kind is BindKind.Var or BindKind.Function) return 1;
        if (kind == BindKind.FunctionName) return 4;
        if (kind is BindKind.Const or BindKind.Import || (kind == BindKind.Class && scope == ScopeKind.Class)) return 2;
        if (scope is ScopeKind.Function or ScopeKind.FunctionBody && kind is BindKind.Param or BindKind.Var or BindKind.Function or BindKind.Arguments) return 3;
        return 0;
    }

    // -- Runtime scope & NameIC operations --------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue NewEnvScope(JsValue parent, uint shape, uint marker)
    {
        uint o = NewCell(shape);
        Heap.Items[(int)(o + 2)] = parent.Bits;
        Heap.Items[(int)(o + 4)] = JsValue.Raw(marker & 127u).Bits;
        uint n = Shapes.Items[(int)shape].Count;
        if (n > ENV_INLINE)
        {
            uint list = NewList(n - ENV_INLINE);
            Heap.Items[(int)(o + 1)] = (ulong)list << 32;
            ulong undef = JsValue.Undefined.Bits;
            ulong[] heap = Heap.Items;
            for (uint i = 0; i < n - ENV_INLINE; i++) heap[(int)(list + 1 + i)] = undef;
        }
        if ((marker & 128) != 0)
        {
            uint t = Shapes.Items[(int)shape].Table;
            Prop[] props = Tables.Items[(int)t].Props.Items;
            ulong empty = JsValue.Empty.Bits;
            for (uint i = 0; i < n; i++)
            {
                if ((props[(int)i].Flags & ENUMERABLE) == 0)
                {
                    uint at = EnvSlot(o, i);
                    Heap.Items[(int)at] = empty;
                }
            }
        }
        return JsValue.Object(o);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint EnvSlot(uint env, uint slot) =>
        slot < ENV_INLINE
            ? env + ENV_FIRST + slot
            : (uint)(Heap.Items[(int)(env + 1)] >> 32) + 1u + slot - ENV_INLINE;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint ScopeOut(JsValue env, uint levels)
    {
        uint e = (uint)env.Bits;
        ulong[] heap = Heap.Items;
        for (uint i = 0; i < levels; i++) e = (uint)heap[(int)(e + 2)];
        return e;
    }

    internal JsValue CopyScope(JsValue env)
    {
        uint shape = ShapeOf(env.Ix);
        Shape s = Shapes.Items[(int)shape];
        if ((s.Flags & SF_DICT) == 0)
        {
            uint outCell = NewCell(shape);
            ulong[] heap = Heap.Items;
            for (uint i = 2; i < s.Words; i++) heap[(int)(outCell + i)] = heap[(int)(env.Ix + i)];
            uint list = (uint)(heap[(int)(env.Ix + 1)] >> 32);
            if (list != 0)
            {
                uint n = ListCap(list);
                uint to = NewList(n);
                heap = Heap.Items;
                for (uint i = 1; i <= n; i++) heap[(int)(to + i)] = heap[(int)(list + i)];
                heap[(int)(outCell + 1)] = (ulong)to << 32;
            }
            return JsValue.Object(outCell);
        }
        JsValue o = NewObjectWith(JsValue.Null, CLASS_ENV, 3);
        SetHidden(o, 0, Hidden(env, 0));
        if (!OwnKeys(env.Ix, out ArenaVec<JsKey> keys)) return JsValue.Empty;
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey k = keys.Items[i];
            if (!GetOwn(env.Ix, k, out Desc? d)) return JsValue.Empty;
            if (d.HasValue) OrdinaryDefine(o.Ix, k, d.Value);
        }
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint TopScope(JsValue env, uint c)
    {
        uint level = c & 127u;
        return level == 0 ? Realms.Items[(int)Realm].Lexical.Ix : ScopeOut(env, level - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint TopSlot(uint unit, JsValue env, uint name, uint c)
    {
        NameIC hit = Units[(int)unit].Bindings.Items[(int)name];
        if (hit.Scope == 0) return 0;
        uint at = TopScope(env, c);
        if (ShapeOf(at) != hit.Scope) return 0;
        if (hit.Owner == 0) return SlotAt(at, hit.Scope, hit.Slot);
        uint target = hit.Module != 0 ? hit.Module : Global().Ix;
        if (ShapeOf(target) != hit.Owner) return 0;
        return SlotAt(target, hit.Owner, hit.Slot);
    }

    internal void RememberTop(uint unit, uint name, JsValue start, JsValue obj, uint pos)
    {
        if (ClassOf(start) != CLASS_ENV || Hidden(start, 1).IsObject) return;
        uint scope = ShapeOf(start.Ix);
        uint shape = ShapeOf(obj.Ix);
        Prop p = PropAt(shape, pos);
        var hit = new NameIC
        {
            Scope = scope,
            Slot = p.Slot,
            Writable = (p.Flags & WRITABLE) != 0,
            Accessor = (p.Flags & ACCESSOR) != 0
        };
        if (obj == start)
        {
            if (hit.Accessor)
            {
                // Imported binding accessor (module support hook)
                (uint from, JsKey key) = ImportSource(Val(SlotAt(obj.Ix, shape, p.Slot)));
                if (from == 0) return;
                uint there = ShapeOf(from);
                uint at = FindProp(there, key);
                if (at == NIL) return;
                Prop q = PropAt(there, at);
                if ((q.Flags & ACCESSOR) != 0) return;
                if ((Shapes.Items[(int)there].Flags & SF_DICT) != 0) Shapes.Items[(int)there].Flags |= SF_CACHED;
                hit = new NameIC { Scope = scope, Owner = there, Slot = q.Slot, Module = from };
            }
        }
        else
        {
            if (start != Realms.Items[(int)Realm].Lexical || obj != Global() || ClassOf(obj) != CLASS_GLOBAL) return;
            if ((Shapes.Items[(int)scope].Flags & SF_DICT) != 0) Shapes.Items[(int)scope].Flags |= SF_CACHED_MISS;
            hit.Owner = shape;
        }
        if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0) Shapes.Items[(int)shape].Flags |= SF_CACHED;
        Units[(int)unit].Bindings.Items[(int)name] = hit;
    }

    /// <summary>Hook for module import accessor resolution (returns (0, default) when modules are not active).</summary>
    internal Func<JsRuntime, JsValue, (uint From, JsKey Key)>? ImportSourceHook;

    private (uint From, JsKey Key) ImportSource(JsValue pair) =>
        ImportSourceHook is not null ? ImportSourceHook(this, pair) : (0u, default);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TopSlow(Frame frame, uint op, uint dst, uint name, uint c)
    {
        uint unit = Funcs.Items[(int)frame.Func].Unit;
        bool strict = Funcs.Items[(int)frame.Func].Strict;
        JsValue env = Stack.Items[(int)(frame.Base + 1)];
        JsKey key = UnitKey(unit, name);
        if (op == TOP && Units[(int)unit].Bindings.Items[(int)name].Accessor)
        {
            uint at = TopSlot(unit, env, name, c);
            if (at != 0)
            {
                uint pair = (uint)Heap.Items[(int)at];
                JsValue gv = CallGetter(new JsValue(Heap.Items[(int)(pair + 1)]), Global());
                if (gv.IsEmpty) return false;
                Stack.Items[(int)dst] = gv;
                return true;
            }
        }
        JsValue start = JsValue.Object(TopScope(env, c));
        if (!ResolveName(start, key, out JsValue obj, out uint pos)) return false;
        if (pos != NIL) RememberTop(unit, name, start, obj, pos);
        if (op == TOP)
        {
            if (obj.IsUndefined)
            {
                if ((c & TOP_OPTIONAL) == 0)
                {
                    string t = KeyText(key);
                    return ReferenceError($"{t} is not defined");
                }
                Stack.Items[(int)dst] = JsValue.Undefined;
                return true;
            }
            JsValue v = VmGet(obj, key);
            if (HasException) return false;
            if (v.IsEmpty) return ReferenceError("Cannot access before initialization");
            Stack.Items[(int)dst] = v;
            return true;
        }
        JsValue x = Stack.Items[(int)dst];
        if (ClassOf(obj) == CLASS_ENV)
        {
            if (!GetOwn(obj.Ix, key, out Desc? d)) return false;
            if (d.HasValue)
            {
                Desc desc = d.Value;
                if ((desc.Flags & ACCESSOR) == 0 && desc.Value.IsEmpty)
                    return ReferenceError("Cannot access before initialization");
                if ((desc.Flags & WRITABLE) == 0)
                    return TypeError("Assignment to constant variable");
                DefineFlags(obj, key, x, desc.Flags & 7u);
            }
            return true;
        }
        if (obj.IsUndefined && strict) return ReferenceError($"{KeyText(key)} is not defined");
        return AssignProperty(obj.IsUndefined ? Global() : obj, key, x, strict);
    }
}
