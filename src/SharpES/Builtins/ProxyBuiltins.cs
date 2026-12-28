using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Proxy, Proxy.revocable, Reflect.*, and all Proxy internal method hooks
/// (direct port of blood-browser pkg/engine/js/lib_proxy.blood).
/// </summary>
public static class ProxyBuiltins
{
    /// <summary>Third hidden slot bit marking an engine cross-realm proxy.</summary>
    internal const ulong PROXY_FAR = 4;

    private struct ProxyTrap
    {
        public JsValue Target;
        public JsValue Handler;
        public JsValue Trap;
        public bool Far;
    }

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(ProxyDispatch));
        JsValue ctor = rt.NewCtor(m, 0, "Proxy", 2, JsValue.Undefined);
        rt.Unlazy(ctor.Ix);
        rt.DefineGlobal("Proxy", ctor);
        rt.Install(ctor, m, [new Def("revocable", 1, 2)]);

        JsValue r = rt.NewObject();
        rt.DefineGlobal("Reflect", r);
        rt.Install(r, m,
        [
            new Def("apply", 3, 3),
            new Def("construct", 4, 2),
            new Def("defineProperty", 5, 3),
            new Def("deleteProperty", 6, 2),
            new Def("get", 7, 2),
            new Def("getOwnPropertyDescriptor", 8, 2),
            new Def("getPrototypeOf", 9, 1),
            new Def("has", 10, 2),
            new Def("isExtensible", 11, 1),
            new Def("ownKeys", 12, 1),
            new Def("preventExtensions", 13, 1),
            new Def("set", 14, 3),
            new Def("setPrototypeOf", 15, 2)
        ]);
        rt.SetTag(r, "Reflect");
    }

    private static bool ProxyDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = ReflectCall(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static JsValue ReflectCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);
        JsValue z = rt.Arg(a, 2);

        if (id == 2)
        {
            JsValue revoke = rt.Callee(a);
            JsValue o = rt.Hidden(revoke, 2);
            if (o.IsObject)
            {
                rt.SetHidden(revoke, 2, JsValue.Null);
                rt.SetHidden(o, 0, JsValue.Null);
                rt.SetHidden(o, 1, JsValue.Null);
            }
            return JsValue.Undefined;
        }

        if (!x.IsObject) return rt.TypeErrorVal("Target must be an object");

        if (id <= 1)
        {
            if (id == 0 && rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Proxy requires new");
            if (!y.IsObject) return rt.TypeErrorVal("Handler must be an object");
            JsValue p = rt.NewObjectWith(JsValue.Null, CLASS_PROXY, 3);
            rt.SetHidden(p, 0, x);
            rt.SetHidden(p, 1, y);
            rt.SetHidden(p, 2, JsValue.Raw(rt.IsConstructor(x) ? 2UL : rt.IsCallable(x) ? 1UL : 0UL));
            if (id == 0) return p;

            JsValue o = rt.NewObject();
            uint m = rt.Hidden(rt.Callee(a), 0).Ix & 4095u;
            JsValue revoke = rt.NewNativeWith(m, 2, "", 0, [p]);
            rt.Define(o, Sym.PROXY, p);
            rt.Define(o, Sym.REVOKE, revoke);
            return o;
        }

        switch (id)
        {
            case 3:
                {
                    if (!rt.IsCallable(x) || !z.IsObject)
                        return rt.TypeErrorVal("Invalid arguments to Reflect.apply");
                    if (!FundamentalsBuiltins.Elements(rt, z, out JsValue[] args)) return JsValue.Empty;
                    return rt.Call(x, y, args);
                }
            case 4:
                {
                    JsValue target = a.Argc < 3 ? x : z;
                    if (!rt.IsConstructor(x) || !rt.IsConstructor(target) || !y.IsObject)
                        return rt.TypeErrorVal("Invalid arguments to Reflect.construct");
                    if (!FundamentalsBuiltins.Elements(rt, y, out JsValue[] args)) return JsValue.Empty;
                    return rt.ApplyHere(x, JsValue.Undefined, args, target);
                }
            case 9:
                return rt.ProtoOf(x.Ix);
            case 11:
                return rt.IsExtensible(x.Ix, out bool ext) ? JsValue.Bool(ext) : JsValue.Empty;
            case 12:
                {
                    if (!rt.OwnKeys(x.Ix, out ArenaVec<JsKey> keys)) return JsValue.Empty;
                    JsValue arr = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                    for (int i = 0; i < keys.Count; i++)
                        rt.ArrayPush(arr, rt.KeyValue(keys.Items[i]));
                    return arr;
                }
            case 13:
                return rt.PreventExtensions(x.Ix, out bool prevented) ? JsValue.Bool(prevented) : JsValue.Empty;
            case 15:
                {
                    if (!y.IsObject && !y.IsNull) return rt.TypeErrorVal("Invalid prototype");
                    return rt.SetProtoOf(x.Ix, y, out bool ok) ? JsValue.Bool(ok) : JsValue.Empty;
                }
        }

        if (!rt.ToKey(y, out JsKey k)) return JsValue.Empty;
        switch (id)
        {
            case 5:
                {
                    if (!FundamentalsBuiltins.ToDescriptor(rt, z, out Desc d)) return JsValue.Empty;
                    return rt.DefineOwn(x.Ix, k, d, out bool ok) ? JsValue.Bool(ok) : JsValue.Empty;
                }
            case 6:
                return rt.Delete(x, k, out bool del) ? JsValue.Bool(del) : JsValue.Empty;
            case 7:
                return rt.GetProp(x.Ix, k, a.Argc >= 3 ? z : x);
            case 8:
                {
                    if (!rt.GetOwn(x.Ix, k, out Desc? d)) return JsValue.Empty;
                    return d.HasValue ? FundamentalsBuiltins.FromDescriptor(rt, d.Value) : JsValue.Undefined;
                }
            case 10:
                return rt.Has(x, k, out bool has) ? JsValue.Bool(has) : JsValue.Empty;
            default:
                return rt.SetProp(x.Ix, k, z, a.Argc >= 4 ? rt.Arg(a, 3) : x, out bool setOk)
                    ? JsValue.Bool(setOk)
                    : JsValue.Empty;
        }
    }

    // ============================================================================================
    // Proxy Internal Method Hooks
    // ============================================================================================

    private static bool ProxyEnter(JsRuntime rt)
    {
        if (rt.Depth >= rt.MaxDepth) return rt.RangeError("Proxy recursion limit");
        rt.Depth++;
        rt.NoGc++;
        return true;
    }

    private static bool GetProxyTrap(JsRuntime rt, uint o, JsKey k, out ProxyTrap trap)
    {
        JsValue t = rt.Val(o + 2);
        JsValue h = rt.Val(o + 3);
        if (!t.IsObject)
        {
            trap = default;
            return rt.TypeError("Cannot perform operation on a revoked proxy");
        }
        bool far = (rt.Val(o + 4).Bits & PROXY_FAR) != 0;
        JsValue f = rt.GetMethod(h, k);
        if (f.IsEmpty)
        {
            trap = default;
            return false;
        }
        trap = new ProxyTrap { Target = t, Handler = h, Trap = f, Far = far };
        return true;
    }

    private static bool ProxyInvariant(JsRuntime rt) =>
        rt.TypeError("Proxy result violates a target invariant");

    private static JsValue ProxyInvariantVal(JsRuntime rt) =>
        rt.TypeErrorVal("Proxy result violates a target invariant");

    private static bool ProxyLies(JsRuntime rt, string trap, JsKey key, string said, string why)
    {
        string name = rt.KeyText(key);
        string prefix = said.Length == 0 ? "" : said + " ";
        return rt.TypeError($"'{trap}' on proxy: {prefix}property '{name}'{why}");
    }

    private static JsValue ProxyLiesVal(JsRuntime rt, string trap, JsKey key, string said, string why)
    {
        ProxyLies(rt, trap, key, said, why);
        return JsValue.Empty;
    }

    private static bool Compatible(JsRuntime rt, Desc cur, Desc d)
    {
        if ((cur.Flags & CONFIGURABLE) != 0) return true;
        if ((d.Flags & HAS_CONFIGURABLE) != 0 && (d.Flags & CONFIGURABLE) != 0) return false;
        if ((d.Flags & HAS_ENUMERABLE) != 0 && ((d.Flags ^ cur.Flags) & ENUMERABLE) != 0) return false;
        if (!d.IsAccessor && !d.IsData) return true;
        if (d.IsAccessor != ((cur.Flags & ACCESSOR) != 0)) return false;
        if ((cur.Flags & ACCESSOR) != 0)
        {
            if ((d.Flags & HAS_GET) != 0 && d.Get != cur.Get) return false;
            if ((d.Flags & HAS_SET) != 0 && d.Set != cur.Set) return false;
            return true;
        }
        if ((cur.Flags & WRITABLE) != 0) return true;
        if ((d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) != 0) return false;
        if ((d.Flags & HAS_VALUE) != 0 && !rt.SameValue(d.Value, cur.Value)) return false;
        return true;
    }

    internal static JsValue ProxyCall(JsRuntime rt, JsValue o, JsValue thisVal, ReadOnlySpan<JsValue> args, JsValue target)
    {
        if (!rt.IsCallable(o) || (target.IsObject && !rt.IsConstructor(o)))
            return rt.TypeErrorVal("Proxy is not callable");
        rt.NoGc++;
        try
        {
            if (!GetProxyTrap(rt, o.Ix, target.IsObject ? Sym.CONSTRUCT : Sym.APPLY, out ProxyTrap p))
                return JsValue.Empty;
            if (p.Trap.IsUndefined)
                return rt.ApplyHere(p.Target, thisVal, args, target);
            JsValue arr = rt.NewArray(args);
            if (target.IsUndefined)
                return rt.Call(p.Trap, p.Handler, [p.Target, thisVal, arr]);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target, arr, target]);
            if (v.IsEmpty) return JsValue.Empty;
            if (!v.IsObject) return rt.TypeErrorVal("Proxy construct must return an object");
            return v;
        }
        finally
        {
            rt.NoGc--;
        }
    }

    internal static JsValue ProxyAccess(JsRuntime rt, uint o, JsKey key, JsValue receiver, JsValue setVal)
    {
        if (!ProxyEnter(rt)) return JsValue.Empty;
        try
        {
            bool get = setVal.IsEmpty;
            if (!GetProxyTrap(rt, o, get ? Sym.GET : Sym.SET, out ProxyTrap p))
                return JsValue.Empty;
            if (p.Trap.IsUndefined)
            {
                if (get) return rt.GetProp(p.Target.Ix, key, receiver);
                return rt.SetProp(p.Target.Ix, key, setVal, receiver, out bool ok)
                    ? JsValue.Bool(ok)
                    : JsValue.Empty;
            }
            JsValue k = rt.KeyValue(key);
            JsValue v = get
                ? rt.Call(p.Trap, p.Handler, [p.Target, k, receiver])
                : rt.Call(p.Trap, p.Handler, [p.Target, k, setVal, receiver]);
            if (v.IsEmpty) return JsValue.Empty;
            if (!get && !rt.Truthy(v)) return JsValue.False;
            if (p.Far) return get ? v : JsValue.True;

            if (!rt.GetOwn(p.Target.Ix, key, out Desc? own)) return JsValue.Empty;
            if (own.HasValue && (own.Value.Flags & CONFIGURABLE) == 0)
            {
                Desc d = own.Value;
                if (d.IsAccessor)
                {
                    if (get && d.Get.IsUndefined && !v.IsUndefined)
                    {
                        string got = rt.Describe(v);
                        return ProxyLiesVal(rt, "get", key, "",
                            $" is a non-configurable accessor property on the proxy target and does not have a getter function, but the trap did not return 'undefined' (got '{got}')");
                    }
                    if (!get && d.Set.IsUndefined)
                    {
                        return ProxyLiesVal(rt, "set", key, "trap returned truish for",
                            " which exists in the proxy target as a non-configurable and non-writable accessor property without a setter");
                    }
                }
                else if ((d.Flags & WRITABLE) == 0 && !rt.SameValue(d.Value, get ? v : setVal))
                {
                    if (!get)
                    {
                        return ProxyLiesVal(rt, "set", key, "trap returned truish for",
                            " which exists in the proxy target as a non-configurable and non-writable data property with a different value");
                    }
                    string want = rt.Describe(d.Value);
                    string got = rt.Describe(v);
                    return ProxyLiesVal(rt, "get", key, "",
                        $" is a read-only and non-configurable data property on the proxy target but the proxy did not return its actual value (expected '{want}' but got '{got}')");
                }
            }
            return get ? v : JsValue.True;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static bool ProxyHasDelete(JsRuntime rt, uint o, JsKey key, bool isDelete, out bool result)
    {
        result = false;
        if (!ProxyEnter(rt)) return false;
        try
        {
            if (!GetProxyTrap(rt, o, isDelete ? Sym.DELETE_PROPERTY : Sym.HAS, out ProxyTrap p))
                return false;
            if (p.Trap.IsUndefined)
                return isDelete ? rt.Delete(p.Target, key, out result) : rt.Has(p.Target, key, out result);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target, rt.KeyValue(key)]);
            if (v.IsEmpty) return false;
            bool answer = rt.Truthy(v);
            if (p.Far)
            {
                result = answer;
                return true;
            }
            if (answer == isDelete)
            {
                if (!rt.GetOwn(p.Target.Ix, key, out Desc? own)) return false;
                if (own.HasValue)
                {
                    bool fixedProp = (own.Value.Flags & CONFIGURABLE) == 0;
                    if (!fixedProp)
                    {
                        if (!rt.IsExtensible(p.Target.Ix, out bool ext)) return false;
                        if (ext)
                        {
                            result = answer;
                            return true;
                        }
                    }
                    if (isDelete)
                        return ProxyLies(rt, "deleteProperty", key, "trap returned truish for",
                            fixedProp ? " which is non-configurable in the proxy target" : " but the proxy target is non-extensible");
                    return ProxyLies(rt, "has", key, "trap returned falsish for",
                        fixedProp ? " which exists in the proxy target as non-configurable" : " but the proxy target is not extensible");
                }
            }
            result = answer;
            return true;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static JsValue ProxyProto(JsRuntime rt, uint o, JsValue setProto)
    {
        if (!ProxyEnter(rt)) return JsValue.Empty;
        try
        {
            bool get = setProto.IsEmpty;
            if (!GetProxyTrap(rt, o, get ? Sym.GET_PROTOTYPE_OF : Sym.SET_PROTOTYPE_OF, out ProxyTrap p))
                return JsValue.Empty;
            if (p.Trap.IsUndefined)
            {
                if (get) return rt.ProtoOf(p.Target.Ix);
                return rt.SetProtoOf(p.Target.Ix, setProto, out bool ok) ? JsValue.Bool(ok) : JsValue.Empty;
            }
            JsValue result = get
                ? rt.Call(p.Trap, p.Handler, [p.Target])
                : rt.Call(p.Trap, p.Handler, [p.Target, setProto]);
            if (result.IsEmpty) return JsValue.Empty;
            if (get && !result.IsObject && !result.IsNull) return ProxyInvariantVal(rt);
            if (!get && !rt.Truthy(result)) return JsValue.False;
            if (p.Far) return get ? result : JsValue.True;

            if (!rt.IsExtensible(p.Target.Ix, out bool ext)) return JsValue.Empty;
            if (!ext)
            {
                JsValue targetProto = rt.ProtoOf(p.Target.Ix);
                if (targetProto.IsEmpty) return JsValue.Empty;
                if (targetProto != (get ? result : setProto)) return ProxyInvariantVal(rt);
            }
            return get ? result : JsValue.True;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static bool ProxyExtensible(JsRuntime rt, uint o, bool prevent, out bool result)
    {
        result = false;
        if (!ProxyEnter(rt)) return false;
        try
        {
            if (!GetProxyTrap(rt, o, prevent ? Sym.PREVENT_EXTENSIONS : Sym.IS_EXTENSIBLE, out ProxyTrap p))
                return false;
            if (p.Trap.IsUndefined)
                return prevent ? rt.PreventExtensions(p.Target.Ix, out result) : rt.IsExtensible(p.Target.Ix, out result);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target]);
            if (v.IsEmpty) return false;
            bool answer = rt.Truthy(v);
            if (p.Far || (prevent && !answer))
            {
                result = answer;
                return true;
            }
            if (!rt.IsExtensible(p.Target.Ix, out bool ext)) return false;
            if (ext != (answer && !prevent)) return ProxyInvariant(rt);
            result = answer;
            return true;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static bool ProxyOwn(JsRuntime rt, uint o, JsKey key, out Desc? result)
    {
        result = null;
        if (!ProxyEnter(rt)) return false;
        try
        {
            if (!GetProxyTrap(rt, o, Sym.GET_OWN_PROPERTY_DESCRIPTOR, out ProxyTrap p))
                return false;
            if (p.Trap.IsUndefined)
                return rt.GetOwn(p.Target.Ix, key, out result);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target, rt.KeyValue(key)]);
            if (v.IsEmpty) return false;
            if (!v.IsObject && !v.IsUndefined) return ProxyInvariant(rt);
            if (p.Far)
            {
                if (v.IsUndefined) { result = null; return true; }
                if (!FundamentalsBuiltins.ToDescriptor(rt, v, out Desc real)) return false;
                result = real.IsAccessor
                    ? Desc.Accessor(real.Get, real.Set, real.Flags & 6u)
                    : Desc.Data(real.Value, real.Flags & 7u);
                return true;
            }
            if (!rt.GetOwn(p.Target.Ix, key, out Desc? current)) return false;
            if (v.IsUndefined)
            {
                if (current.HasValue)
                {
                    if ((current.Value.Flags & CONFIGURABLE) == 0) return ProxyInvariant(rt);
                    if (!rt.IsExtensible(p.Target.Ix, out bool ext)) return false;
                    if (!ext) return ProxyInvariant(rt);
                }
                result = null;
                return true;
            }
            if (!rt.IsExtensible(p.Target.Ix, out bool extend)) return false;
            if (!FundamentalsBuiltins.ToDescriptor(rt, v, out Desc raw)) return false;
            Desc d = raw.IsAccessor
                ? Desc.Accessor(raw.Get, raw.Set, raw.Flags & 6u)
                : Desc.Data(raw.Value, raw.Flags & 7u);
            if (current.HasValue)
            {
                Desc cur = current.Value;
                if (!Compatible(rt, cur, d)) return ProxyInvariant(rt);
                if ((d.Flags & CONFIGURABLE) == 0 && ((cur.Flags & CONFIGURABLE) != 0 ||
                    (d.IsData && (d.Flags & WRITABLE) == 0 && (cur.Flags & WRITABLE) != 0)))
                    return ProxyInvariant(rt);
            }
            else if (!extend || (d.Flags & CONFIGURABLE) == 0)
            {
                return ProxyInvariant(rt);
            }
            result = d;
            return true;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static bool ProxyDefine(JsRuntime rt, uint o, JsKey key, Desc d, out bool ok)
    {
        ok = false;
        if (!ProxyEnter(rt)) return false;
        try
        {
            if (!GetProxyTrap(rt, o, Sym.DEFINE_PROPERTY, out ProxyTrap p))
                return false;
            if (p.Trap.IsUndefined)
                return rt.DefineOwn(p.Target.Ix, key, d, out ok);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target, rt.KeyValue(key), FundamentalsBuiltins.FromDescriptor(rt, d)]);
            if (v.IsEmpty) return false;
            if (!rt.Truthy(v)) { ok = false; return true; }
            if (p.Far) { ok = true; return true; }

            if (!rt.GetOwn(p.Target.Ix, key, out Desc? current)) return false;
            if (!rt.IsExtensible(p.Target.Ix, out bool extend)) return false;
            bool lockProp = (d.Flags & (HAS_CONFIGURABLE | CONFIGURABLE)) == HAS_CONFIGURABLE;
            if (current.HasValue)
            {
                Desc cur = current.Value;
                if (!Compatible(rt, cur, d))
                    return ProxyLies(rt, "defineProperty", key, "trap returned truish for adding",
                        "  that is incompatible with the existing property in the proxy target");
                if (lockProp && (cur.Flags & CONFIGURABLE) != 0)
                    return ProxyLies(rt, "defineProperty", key, "trap returned truish for defining non-configurable",
                        " which is either non-existent or configurable in the proxy target");
                if ((cur.Flags & (WRITABLE | CONFIGURABLE)) == WRITABLE && (d.Flags & (HAS_WRITABLE | WRITABLE)) == HAS_WRITABLE)
                    return ProxyInvariant(rt);
            }
            else if (!extend)
            {
                return ProxyLies(rt, "defineProperty", key, "trap returned truish for adding",
                    "  to the non-extensible proxy target");
            }
            else if (lockProp)
            {
                return ProxyLies(rt, "defineProperty", key, "trap returned truish for defining non-configurable",
                    " which is either non-existent or configurable in the proxy target");
            }
            ok = true;
            return true;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }

    internal static bool ProxyKeys(JsRuntime rt, uint o, out ArenaVec<JsKey> keys)
    {
        keys = ArenaVec<JsKey>.Empty;
        if (!ProxyEnter(rt)) return false;
        try
        {
            if (!GetProxyTrap(rt, o, Sym.OWN_KEYS, out ProxyTrap p))
                return false;
            if (p.Trap.IsUndefined)
                return rt.OwnKeys(p.Target.Ix, out keys);
            JsValue v = rt.Call(p.Trap, p.Handler, [p.Target]);
            if (v.IsEmpty) return false;
            if (!v.IsObject) return ProxyInvariant(rt);
            if (!rt.LengthOf(v, out ulong n)) return false;
            if (n > rt.MaxStack) return rt.RangeError("Too many proxy keys");

            var outKeys = new ArenaVec<JsKey>((int)n);
            var seen = new HashSet<ulong>((int)n);
            for (ulong i = 0; i < n; i++)
            {
                JsValue x = rt.Get(v, JsKey.Index((uint)i));
                if (x.IsEmpty) return false;
                if (!x.IsString && !x.IsSymbol) return ProxyInvariant(rt);
                if (!rt.ToKey(x, out JsKey k)) return false;
                if (!seen.Add(k.Bits)) return ProxyInvariant(rt);
                outKeys.Push(k);
            }
            if (p.Far)
            {
                keys = outKeys;
                return true;
            }
            if (!rt.IsExtensible(p.Target.Ix, out bool extend)) return false;
            if (!rt.OwnKeys(p.Target.Ix, out ArenaVec<JsKey> targetKeys)) return false;
            bool invalid = !extend && (ulong)targetKeys.Count != n;
            for (int i = 0; i < targetKeys.Count; i++)
            {
                JsKey k = targetKeys.Items[i];
                if (!rt.GetOwn(p.Target.Ix, k, out Desc? d)) return false;
                bool fixedProp = d.HasValue && (d.Value.Flags & CONFIGURABLE) == 0;
                if ((fixedProp || !extend) && !seen.Contains(k.Bits)) invalid = true;
            }
            if (invalid) return ProxyInvariant(rt);
            keys = outKeys;
            return true;
        }
        finally
        {
            rt.Depth--;
            rt.NoGc--;
        }
    }
}
