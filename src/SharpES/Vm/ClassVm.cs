using System.Runtime.CompilerServices;
using SharpES.Ast;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// ES Classes, inheritance (`extends`), `super()` / `super.prop`, private `#fields` / `#methods` /
/// `#x in obj`, auto-accessors, static blocks, and `NamedEvaluation`
/// (direct port of blood-browser class.blood, lib_super.blood, and lib_fundamentals.blood).
/// </summary>
public sealed partial class JsRuntime
{
    private const uint AUTO_SLOT = 4u;

    internal void InstallClass()
    {
        ClassMod = AddMod(new NativeMod(ClassDispatch));
    }

    internal JsValue MakeClass(uint unit, uint id, JsValue parent, JsValue env)
    {
        AstClass c = Units[(int)unit].Tree.Classes[(int)id];
        JsValue name = c.Name == NIL ? JsValue.EmptyString : UnitName(unit, c.Name);
        JsValue baseObj = Proto(P_FUNCTION);
        JsValue proto = Proto(P_OBJECT);
        if (c.Heritage != NIL)
        {
            if (parent.IsNull)
            {
                proto = JsValue.Null;
            }
            else
            {
                if (!IsConstructor(parent)) return TypeErrorVal("Invalid class heritage");
                proto = VmGet(parent, Sym.PROTOTYPE);
                if (proto.IsEmpty) return JsValue.Empty;
                if (!proto.IsNull && !proto.IsObject) return TypeErrorVal("Invalid superclass prototype");
                baseObj = parent;
            }
        }
        JsValue fields = NewArray(ReadOnlySpan<JsValue>.Empty);
        JsValue statics = NewArray(ReadOnlySpan<JsValue>.Empty);
        JsValue ctor;
        if (c.Constructor == NIL)
        {
            if (ClassMod == 0 && (Mods.Count == 0 || Mods[0].Fn != ClassDispatch))
                InstallClass();
            ctor = NativeCell(ClassMod, 0, 0, NATIVE_CTOR, name, [parent, fields, statics, JsValue.Raw(unit), JsValue.Raw(id)]);
            VmUnlazy(ctor.Ix);
        }
        else
        {
            uint number = Units[(int)unit].First + c.Constructor;
            ctor = Closure(number, env);
            SetHidden(ctor, 3, fields);
            SetHidden(ctor, 4, name);
            SetHidden(ctor, 5, statics);
            VmUnlazy(ctor.Ix);
        }
        ChangeProto(ctor.Ix, baseObj.Ix);
        JsValue p = NewObjectWith(proto, CLASS_OBJECT, 0);
        DefineFlags(p, Sym.CONSTRUCTOR, ctor, HIDDEN);
        DefineFlags(ctor, Sym.PROTOTYPE, p, 0);
        if (c.Constructor != NIL) SetHidden(ctor, 2, p);
        return ctor;
    }

    internal (uint Unit, uint ClassIndex)? VmDefaultClass(JsValue f)
    {
        if (ClassOf(f) != CLASS_NATIVE) return null;
        ulong raw = Hidden(f, 0).Bits;
        if ((uint)(raw & 0xFFFUL) != ClassMod || (uint)((raw >> 36) & 15UL) != NATIVE_CTOR) return null;
        return ((uint)Hidden(f, 5).Bits, (uint)Hidden(f, 6).Bits);
    }

    internal JsValue StaticList(JsValue ctor) =>
        Hidden(ctor, ClassOf(ctor) == CLASS_NATIVE ? 4u : 5u);

    internal void SetHome(JsValue f, JsValue home, JsKey key)
    {
        if (ClassOf(f) != CLASS_FUNCTION) return;
        SetHidden(f, 2, home);
        FuncInfo info = Funcs.Items[(int)Hidden(f, 0).Ix];
        FuncKind kind = Units[(int)info.Unit].Tree.Funcs[(int)info.Index].Kind;
        JsValue name = PropertyName(key);
        if (kind is FuncKind.Getter or FuncKind.Setter)
        {
            string t = ToUtf8(name);
            name = Str(kind == FuncKind.Getter ? "get " + t : "set " + t);
        }
        SetHidden(f, 4, name);
    }

    internal bool AddMember(uint unit, uint id, JsValue ctor, JsValue name, JsValue env)
    {
        AstMember member = Units[(int)unit].Tree.Members[(int)id];
        JsValue proto = VmGet(ctor, Sym.PROTOTYPE);
        if (proto.IsEmpty) return false;
        JsValue obj = member.IsStatic ? ctor : proto;
        if (!ToKey(name, out JsKey key)) return false;
        if (member.IsStatic && key == Sym.PROTOTYPE) return TypeError("Invalid static member");
        JsValue f = JsValue.Undefined;
        if (member.Func != NIL)
        {
            uint number = Units[(int)unit].First + member.Func;
            f = Closure(number, env);
            SetHome(f, obj, key);
        }
        if (member.Private || member.Kind is MemberKind.Field or MemberKind.StaticBlock or MemberKind.Accessor)
        {
            JsValue fields = member.IsStatic ? StaticList(ctor) : Hidden(ctor, 3);
            JsValue k = member.Kind == MemberKind.StaticBlock ? JsValue.Undefined : KeyValue(key);
            if (member.Kind == MemberKind.Accessor)
            {
                k = AutoAccessor(obj, fields, key, member.Private);
                if (k.IsEmpty) return false;
            }
            ArrayPush(fields, k);
            ArrayPush(fields, f);
            ulong kind = member.Kind switch
            {
                MemberKind.Method => 1UL,
                MemberKind.Getter => 2UL,
                MemberKind.Setter => 3UL,
                MemberKind.Accessor => AUTO_SLOT,
                _ => 0UL
            };
            ArrayPush(fields, JsValue.Raw(kind));
        }
        else if (member.Kind == MemberKind.Method)
        {
            DefineFlags(obj, key, f, HIDDEN);
        }
        else
        {
            bool getter = member.Kind == MemberKind.Getter;
            var d = new Desc
            {
                Get = getter ? f : JsValue.Undefined,
                Set = getter ? JsValue.Undefined : f,
                Value = JsValue.Undefined,
                Flags = HAS_CONFIGURABLE | CONFIGURABLE | HAS_ENUMERABLE | (getter ? HAS_GET : HAS_SET)
            };
            if (!DefineOwn(obj.Ix, key, d, out _)) return false;
        }
        return true;
    }

    private JsValue AutoAccessor(JsValue obj, JsValue fields, JsKey key, bool isPrivate)
    {
        JsValue name = PropertyName(key);
        JsValue storage = new(NewPrivateName(name).Bits);
        string text = ToUtf8(name);
        if (ClassMod == 0 && (Mods.Count == 0 || Mods[0].Fn != ClassDispatch))
            InstallClass();
        JsValue getter = NewNativeWith(ClassMod, 1, "get " + text, 0, [storage]);
        JsValue setter = NewNativeWith(ClassMod, 2, "set " + text, 1, [storage]);
        if (isPrivate)
        {
            JsValue member = KeyValue(key);
            ArrayPush(fields, member);
            ArrayPush(fields, getter);
            ArrayPush(fields, JsValue.Raw(AUTO_SLOT | 2UL));
            ArrayPush(fields, member);
            ArrayPush(fields, setter);
            ArrayPush(fields, JsValue.Raw(AUTO_SLOT | 3UL));
        }
        else
        {
            if (!DefineOwn(obj.Ix, key, Desc.Accessor(getter, setter, CONFIGURABLE), out _))
                return JsValue.Empty;
        }
        return storage;
    }

    internal bool InitFields(JsValue obj, JsValue fields)
    {
        if (!fields.IsObject) return true;
        uint n = ArrayLen(fields.Ix) / 3;
        for (uint pass = 0; pass < 2; pass++)
        {
            for (uint i = 0; i < n; i++)
            {
                uint list = Elems(fields.Ix);
                uint tag = ListGet(list, i * 3 + 2).Ix;
                uint kind = tag & ~AUTO_SLOT;
                if ((kind == 0) != (pass == 1)) continue;
                JsValue key = ListGet(list, i * 3);
                JsValue init = ListGet(list, i * 3 + 1);
                JsValue value;
                if (kind == 0 && !init.IsUndefined)
                {
                    value = VmCall(init, obj, ReadOnlySpan<JsValue>.Empty);
                    if (value.IsEmpty) return false;
                }
                else
                {
                    value = init;
                }
                if (key.IsUndefined) continue;
                if (!ToKey(key, out JsKey k)) return false;
                if (kind == 0 && ClassOf(init) == CLASS_FUNCTION)
                {
                    FuncInfo info = Funcs.Items[(int)Hidden(init, 0).Ix];
                    if (info.NamesValue) NameValue(value, k);
                }
                if (IsPrivate(k))
                {
                    if (!InstallPrivate(obj, k, kind, value, (tag & AUTO_SLOT) != 0)) return false;
                }
                else
                {
                    if (!Create(obj, k, value)) return false;
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsPrivate(JsKey k) =>
        k.IsSymbol && (Heap.Items[(int)k.Ix] & HF_PRIVATE) != 0;

    internal bool InstallPrivate(JsValue obj, JsKey k, uint kind, JsValue v, bool isInternal)
    {
        if (!isInternal && (Heap.Items[(int)obj.Ix] & HF_NO_EXTEND) != 0)
            return TypeError("Cannot add private member");
        if (!PrivateSlots.TryGetValue(obj.Ix, out JsValue record))
        {
            record = NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
            PrivateSlots[obj.Ix] = record;
        }
        Desc? existing = OrdinaryGetOwn(record.Ix, k);
        if (existing.HasValue)
        {
            Desc d = existing.Value;
            if (kind < 2 || !d.IsAccessor || !(kind == 2 ? d.Get : d.Set).IsUndefined)
                return TypeError("Duplicate private member");
        }
        if (kind < 2)
        {
            DefineFlags(record, k, v, kind == 0 ? WRITABLE : 0u);
        }
        else
        {
            var d = new Desc
            {
                Get = kind == 2 ? v : JsValue.Undefined,
                Set = kind == 3 ? v : JsValue.Undefined,
                Value = JsValue.Undefined,
                Flags = HAS_CONFIGURABLE | CONFIGURABLE | (kind == 2 ? HAS_GET : HAS_SET)
            };
            OrdinaryDefine(record.Ix, k, d);
        }
        return true;
    }

    internal JsValue PrivateAccess(JsValue obj, JsKey k, bool write, JsValue value)
    {
        if (!obj.IsObject) return TypeErrorVal("Invalid private field receiver");
        if (!PrivateSlots.TryGetValue(obj.Ix, out JsValue record))
            return TypeErrorVal("Private member not present");
        Desc? descOpt = OrdinaryGetOwn(record.Ix, k);
        if (!descOpt.HasValue) return TypeErrorVal("Private member not present");
        Desc d = descOpt.Value;
        if (d.IsAccessor)
        {
            JsValue f = write ? d.Set : d.Get;
            if (f.IsUndefined) return TypeErrorVal("Missing private accessor");
            return write ? VmCall(f, obj, [value]) : VmCall(f, obj, ReadOnlySpan<JsValue>.Empty);
        }
        if (!write) return d.Value;
        if ((d.Flags & WRITABLE) == 0) return TypeErrorVal("Cannot overwrite private method");
        if (!Set(record, k, value)) return JsValue.Empty;
        return value;
    }

    private JsValue DefaultCtor(JsArgs a)
    {
        JsValue f = Callee(a);
        JsValue target = NewTarget;
        if (target.IsUndefined) return TypeErrorVal("Class constructor requires new");
        JsValue parent = Hidden(f, 2);
        JsValue obj;
        if (parent.IsUndefined)
        {
            JsValue p = VmProtoFromNewTarget(P_OBJECT);
            if (p.IsEmpty) return JsValue.Empty;
            obj = NewObjectWith(p, CLASS_OBJECT, 0);
        }
        else
        {
            if (!IsConstructor(parent)) return TypeErrorVal("Invalid superclass");
            ReadOnlySpan<JsValue> args = Stack.Items.AsSpan((int)a.Base, (int)a.Argc);
            obj = VmApply(parent, JsValue.Undefined, args, target);
            if (obj.IsEmpty) return JsValue.Empty;
        }
        JsValue fields = Hidden(f, 3);
        if (!InitFields(obj, fields)) return JsValue.Empty;
        return obj;
    }

    private static bool ClassDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue result;
        if (id == 0)
        {
            result = rt.DefaultCtor(a);
        }
        else
        {
            var key = new JsKey(rt.Hidden(rt.Callee(a), 2).Bits);
            result = rt.PrivateAccess(rt.This(a), key, id == 2, rt.Arg(a, 0));
        }
        if (result.IsEmpty) return false;
        rt.Ret = id == 2 ? JsValue.Undefined : result;
        return true;
    }

    internal JsValue PropertyName(JsKey key)
    {
        if (!key.IsSymbol) return KeyValue(key);
        JsValue description = Val(key.Ix + 1);
        if (!description.IsString) return JsValue.EmptyString;
        if ((Heap.Items[(int)key.Ix] & HF_PRIVATE) != 0) return description;
        string s = ToUtf8(description);
        return Str($"[{s}]");
    }

    internal void NameValue(JsValue value, JsKey key)
    {
        JsValue name = PropertyName(key);
        if (ClassOf(value) == CLASS_FUNCTION && (Heap.Items[(int)value.Ix] & HF_LAZY) != 0)
        {
            SetHidden(value, 4, name);
        }
        else if (IsCallable(value))
        {
            Desc? d = OrdinaryGetOwn(value.Ix, Sym.NAME);
            if (d.HasValue && d.Value.Value == JsValue.EmptyString && (d.Value.Flags & 7u) == CONFIGURABLE)
                DefineFlags(value, Sym.NAME, name, CONFIGURABLE);
        }
    }

    internal JsValue VmClassSource(uint funcIndex)
    {
        FuncInfo info = Funcs.Items[(int)funcIndex];
        AstProgram tree = Units[(int)info.Unit].Tree;
        AstFunc ast = tree.Funcs[(int)info.Index];
        uint start = ast.From;
        uint end = ast.To;
        if (ast.Kind is FuncKind.ClassConstructor or FuncKind.DerivedConstructor)
        {
            for (int i = 0; i < tree.Classes.Count; i++)
            {
                AstClass c = tree.Classes.Items[i];
                if (c.Constructor == info.Index)
                {
                    start = c.From;
                    end = c.To;
                    break;
                }
            }
        }
        return StrWtf8(tree.Source.AsSpan((int)start, (int)(end - start)));
    }

    // -- Super & derived constructor `this` binding (lib_super.blood) -----------------------------

    internal uint SharedThisSlot(Frame frame)
    {
        JsKey k = SharedThisKey(frame);
        if (k.Bits == 0) return 0;
        JsValue env = Stack.Items[(int)(frame.Base + 1)];
        while (ClassOf(env) == CLASS_ENV)
        {
            uint shape = ShapeOf(env.Ix);
            uint pos = FindProp(shape, k);
            if (pos != NIL) return SlotAt(env.Ix, shape, PropAt(shape, pos).Slot);
            env = Hidden(env, 0);
        }
        return 0;
    }

    private JsKey SharedThisKey(Frame frame)
    {
        FuncInfo info = Funcs.Items[(int)frame.Func];
        AstProgram tree = Units[(int)info.Unit].Tree;
        uint index = info.Index;
        while (index != NIL && tree.Funcs[(int)index].Kind == FuncKind.Arrow)
            index = tree.Funcs[(int)index].Parent;
        bool evaluated = index == 0 && tree.InFunction && tree.OuterKind == FuncKind.DerivedConstructor;
        if (evaluated) return Key("this");
        if (index == NIL || tree.Funcs[(int)index].Kind != FuncKind.DerivedConstructor) return default;
        uint name = Funcs.Items[(int)(Units[(int)info.Unit].First + index)].ThisName;
        return name == NIL ? default : UnitKey(info.Unit, name);
    }

    internal bool BindSuperThis(Frame frame, JsValue obj)
    {
        uint at = SharedThisSlot(frame);
        FuncInfo info = Funcs.Items[(int)frame.Func];
        bool arrow = Units[(int)info.Unit].Tree.Funcs[(int)info.Index].Kind == FuncKind.Arrow;
        JsValue current = at == 0 ? Stack.Items[(int)(frame.Base + 2)] : Val(at);
        if (!current.IsEmpty) return ReferenceError("Duplicate super call");
        if (!arrow) Stack.Items[(int)(frame.Base + 2)] = obj;
        return true;
    }
}
