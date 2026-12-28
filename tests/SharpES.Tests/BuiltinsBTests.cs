using SharpES.Builtins;
using Xunit;
using static SharpES.Constants;

namespace SharpES.Tests;

public class BuiltinsBTests
{
    private static JsRuntime CreateRuntime()
    {
        var rt = new JsRuntime();
        FundamentalsBuiltins.Install(rt);
        ProxyBuiltins.Install(rt);
        ArrayBuiltins.Install(rt);
        IteratorBuiltins.Install(rt);
        CollectionsBuiltins.Install(rt);
        PromiseBuiltins.Install(rt);
        TypedArrayBuiltins.Install(rt);
        return rt;
    }

    private static JsValue Global(JsRuntime rt, string name) => rt.GetStr(rt.Global(), name);

    private static JsValue CallMethod(JsRuntime rt, JsValue receiver, string method, params JsValue[] args)
    {
        JsValue res = rt.Invoke(receiver, rt.Key(method), args);
        Assert.False(res.IsEmpty, $"Unexpected JS exception calling {method}: {(rt.HasException ? rt.Describe(rt.Exc) : "empty")}");
        return res;
    }

    private static JsValue MakeNative(JsRuntime rt, NativeModFn fn, string name = "fn", uint len = 1)
    {
        uint m = rt.AddMod(new NativeMod(fn));
        return rt.NewNative(m, 0, name, len);
    }

    // ============================================================================================
    // 1. Fundamentals, Errors, Symbol, URI & DisposableStack
    // ============================================================================================

    [Fact]
    public void ObjectStaticsAndPrototypeWork()
    {
        var rt = CreateRuntime();
        JsValue objCtor = Global(rt, "Object");

        // Object.is
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "is", JsValue.NaN, JsValue.NaN));
        Assert.Equal(JsValue.False, CallMethod(rt, objCtor, "is", JsValue.Int(0), JsValue.Double(-0.0)));
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "is", JsValue.Int(42), JsValue.Int(42)));

        // Object.create + defineProperty + getOwnPropertyDescriptor + hasOwn
        JsValue proto = rt.NewObject();
        rt.Define(proto, rt.Key("inherited"), JsValue.Int(10));
        JsValue child = CallMethod(rt, objCtor, "create", proto);
        JsValue descObj = rt.NewObject();
        rt.Define(descObj, Sym.VALUE, JsValue.Int(99));
        rt.Define(descObj, Sym.ENUMERABLE, JsValue.True);
        rt.Define(descObj, Sym.WRITABLE, JsValue.False);
        rt.Define(descObj, Sym.CONFIGURABLE, JsValue.True);
        CallMethod(rt, objCtor, "defineProperty", child, rt.Str("a"), descObj);

        Assert.Equal(JsValue.Int(99), rt.GetStr(child, "a"));
        Assert.Equal(JsValue.Int(10), rt.GetStr(child, "inherited"));
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "hasOwn", child, rt.Str("a")));
        Assert.Equal(JsValue.False, CallMethod(rt, objCtor, "hasOwn", child, rt.Str("inherited")));

        JsValue gotDesc = CallMethod(rt, objCtor, "getOwnPropertyDescriptor", child, rt.Str("a"));
        Assert.Equal(JsValue.Int(99), rt.Get(gotDesc, Sym.VALUE));
        Assert.Equal(JsValue.False, rt.Get(gotDesc, Sym.WRITABLE));
        Assert.Equal(JsValue.True, rt.Get(gotDesc, Sym.ENUMERABLE));

        // Object.assign, keys, values, entries, fromEntries
        JsValue src = rt.NewObject();
        rt.Define(src, rt.Key("x"), JsValue.Int(1));
        rt.Define(src, rt.Key("y"), JsValue.Int(2));
        JsValue target = rt.NewObject();
        CallMethod(rt, objCtor, "assign", target, src);
        Assert.Equal(JsValue.Int(1), rt.GetStr(target, "x"));
        Assert.Equal(JsValue.Int(2), rt.GetStr(target, "y"));

        JsValue keys = CallMethod(rt, objCtor, "keys", target);
        Assert.Equal(2u, rt.ArrayLen(keys.Ix));
        Assert.Equal("x", rt.ToUtf8(rt.Get(keys, JsKey.Index(0))));
        Assert.Equal("y", rt.ToUtf8(rt.Get(keys, JsKey.Index(1))));

        JsValue entries = CallMethod(rt, objCtor, "entries", target);
        JsValue rebuilt = CallMethod(rt, objCtor, "fromEntries", entries);
        Assert.Equal(JsValue.Int(1), rt.GetStr(rebuilt, "x"));
        Assert.Equal(JsValue.Int(2), rt.GetStr(rebuilt, "y"));

        // Object.freeze / isFrozen / seal / isSealed / isExtensible
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "isExtensible", rebuilt));
        Assert.Equal(JsValue.False, CallMethod(rt, objCtor, "isFrozen", rebuilt));
        CallMethod(rt, objCtor, "freeze", rebuilt);
        Assert.Equal(JsValue.False, CallMethod(rt, objCtor, "isExtensible", rebuilt));
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "isSealed", rebuilt));
        Assert.Equal(JsValue.True, CallMethod(rt, objCtor, "isFrozen", rebuilt));

        // Object.prototype.toString
        JsValue objToStr = rt.Get(rt.Proto(P_OBJECT), Sym.TO_STRING);
        Assert.Equal("[object Null]", rt.ToUtf8(rt.Call(objToStr, JsValue.Null, [])));
        Assert.Equal("[object Undefined]", rt.ToUtf8(rt.Call(objToStr, JsValue.Undefined, [])));
        Assert.Equal("[object Array]", rt.ToUtf8(rt.Call(objToStr, keys, [])));
    }

    [Fact]
    public void FunctionCallApplyBindAndBooleanWork()
    {
        var rt = CreateRuntime();
        JsValue sumFn = MakeNative(rt, (r, _, b, c) =>
        {
            var a = new JsArgs(b, c);
            int total = r.This(a).IsInt ? r.This(a).AsInt : 0;
            for (uint i = 0; i < a.Argc; i++) total += r.Arg(a, i).AsInt;
            r.Ret = JsValue.Int(total);
            return true;
        }, "sum", 2);

        Assert.Equal(JsValue.Int(16), CallMethod(rt, sumFn, "call", JsValue.Int(10), JsValue.Int(2), JsValue.Int(4)));
        JsValue argArr = rt.NewArray([JsValue.Int(3), JsValue.Int(5)]);
        Assert.Equal(JsValue.Int(18), CallMethod(rt, sumFn, "apply", JsValue.Int(10), argArr));

        JsValue bound = CallMethod(rt, sumFn, "bind", JsValue.Int(100), JsValue.Int(7));
        Assert.Equal(CLASS_BOUND, rt.ClassOf(bound));
        Assert.Equal("bound sum", rt.ToUtf8(rt.Get(bound, Sym.NAME)));
        Assert.Equal(JsValue.Int(1), rt.Get(bound, Sym.LENGTH));

        Assert.Equal("function sum() { [native code] }", rt.ToUtf8(CallMethod(rt, sumFn, "toString")));

        // Boolean
        JsValue boolCtor = Global(rt, "Boolean");
        Assert.Equal(JsValue.True, rt.Call(boolCtor, JsValue.Undefined, [JsValue.Int(1)]));
        Assert.Equal(JsValue.False, rt.Call(boolCtor, JsValue.Undefined, [JsValue.Int(0)]));
        JsValue boxed = rt.Construct(boolCtor, [JsValue.True]);
        Assert.Equal(CLASS_BOOLEAN, rt.ClassOf(boxed));
        Assert.Equal(JsValue.True, CallMethod(rt, boxed, "valueOf"));
        Assert.Equal("true", rt.ToUtf8(CallMethod(rt, boxed, "toString")));
    }

    [Fact]
    public void SymbolAndErrorsWork()
    {
        var rt = CreateRuntime();
        JsValue symCtor = Global(rt, "Symbol");

        JsValue s1 = rt.Call(symCtor, JsValue.Undefined, [rt.Str("foo")]);
        JsValue s2 = rt.Call(symCtor, JsValue.Undefined, [rt.Str("foo")]);
        Assert.True(s1.IsSymbol);
        Assert.NotEqual(s1, s2);
        Assert.Equal("foo", rt.ToUtf8(rt.Get(s1, Sym.DESCRIPTION)));
        Assert.Equal("Symbol(foo)", rt.ToUtf8(CallMethod(rt, s1, "toString")));

        JsValue g1 = CallMethod(rt, symCtor, "for", rt.Str("shared"));
        JsValue g2 = CallMethod(rt, symCtor, "for", rt.Str("shared"));
        Assert.Equal(g1, g2);
        Assert.Equal("shared", rt.ToUtf8(CallMethod(rt, symCtor, "keyFor", g1)));
        Assert.Equal(JsValue.Undefined, CallMethod(rt, symCtor, "keyFor", s1));
        Assert.Equal(new JsValue(Sym.AT_ITERATOR.Bits), rt.GetStr(symCtor, "iterator"));

        // Errors + subclasses + cause + isError + AggregateError + SuppressedError
        JsValue errCtor = Global(rt, "Error");
        JsValue typeErrCtor = Global(rt, "TypeError");
        JsValue aggErrCtor = Global(rt, "AggregateError");
        JsValue supErrCtor = Global(rt, "SuppressedError");

        JsValue opts = rt.NewObject();
        rt.Define(opts, Sym.CAUSE, rt.Str("root"));
        JsValue err = rt.Construct(typeErrCtor, [rt.Str("boom"), opts]);
        Assert.Equal(JsValue.True, CallMethod(rt, errCtor, "isError", err));
        Assert.Equal(JsValue.False, CallMethod(rt, errCtor, "isError", rt.NewObject()));
        Assert.Equal("TypeError: boom", rt.ToUtf8(CallMethod(rt, err, "toString")));
        Assert.Equal("root", rt.ToUtf8(rt.Get(err, Sym.CAUSE)));
        Assert.StartsWith("TypeError: boom", rt.ToUtf8(rt.Get(err, Sym.STACK)));
        Assert.Equal(errCtor, rt.ProtoOf(typeErrCtor.Ix));

        JsValue agg = rt.Construct(aggErrCtor, [rt.NewArray([JsValue.Int(1), JsValue.Int(2)]), rt.Str("multi")]);
        Assert.Equal(2u, rt.ArrayLen(rt.Get(agg, Sym.ERRORS).Ix));
        Assert.Equal("AggregateError: multi", rt.ToUtf8(CallMethod(rt, agg, "toString")));

        JsValue sup = rt.Construct(supErrCtor, [rt.Str("new"), rt.Str("old"), rt.Str("both")]);
        Assert.Equal("new", rt.ToUtf8(rt.Get(sup, Sym.ERROR)));
        Assert.Equal("old", rt.ToUtf8(rt.Get(sup, Sym.SUPPRESSED)));
    }

    [Fact]
    public void UriFunctionsAndEscapeWork()
    {
        var rt = CreateRuntime();
        JsValue g = rt.Global();

        JsValue encUri = CallMethod(rt, g, "encodeURI", rt.Str("https://example.com/a b?x=1&y=é🙂"));
        Assert.Equal("https://example.com/a%20b?x=1&y=%C3%A9%F0%9F%99%82", rt.ToUtf8(encUri));
        JsValue decUri = CallMethod(rt, g, "decodeURI", encUri);
        Assert.Equal("https://example.com/a b?x=1&y=é🙂", rt.ToUtf8(decUri));

        // encodeURI preserves reserved chars; encodeURIComponent encodes them
        JsValue encComp = CallMethod(rt, g, "encodeURIComponent", rt.Str("a/b?c=d&e=#"));
        Assert.Equal("a%2Fb%3Fc%3Dd%26e%3D%23", rt.ToUtf8(encComp));
        Assert.Equal("a/b?c=d&e=#", rt.ToUtf8(CallMethod(rt, g, "decodeURIComponent", encComp)));

        // decodeURI preserves %2F (reserved)
        Assert.Equal("%2f", rt.ToUtf8(CallMethod(rt, g, "decodeURI", rt.Str("%2f"))));

        // Malformed URI throws URIError
        JsValue bad = rt.Invoke(g, rt.Key("decodeURIComponent"), [rt.Str("%E0%A4%A")]);
        Assert.True(bad.IsEmpty);
        Assert.True(rt.HasException);
        Assert.Equal("URIError", rt.ToUtf8(rt.Get(rt.Exc, Sym.NAME)));
        rt.ClearException();

        // Annex B escape / unescape
        JsValue esc = CallMethod(rt, g, "escape", rt.Str("abc def@*+-./\u1234"));
        Assert.Equal("abc%20def@*+-./%u1234", rt.ToUtf8(esc));
        Assert.Equal("abc def@*+-./\u1234", rt.ToUtf8(CallMethod(rt, g, "unescape", esc)));
    }

    [Fact]
    public void DisposableStackAndAsyncDisposableStackWork()
    {
        var rt = CreateRuntime();
        var log = new List<string>();
        JsValue makeLogger(string tag, bool throwErr = false) => MakeNative(rt, (r, _, _, _) =>
        {
            log.Add(tag);
            if (throwErr) return r.TypeError($"err:{tag}");
            r.Ret = JsValue.Undefined;
            return true;
        });

        // Sync DisposableStack LIFO + move + SuppressedError chaining
        JsValue stack = rt.Construct(Global(rt, "DisposableStack"), []);
        Assert.Equal(JsValue.False, rt.GetStr(stack, "disposed"));
        CallMethod(rt, stack, "defer", makeLogger("first", throwErr: true));
        CallMethod(rt, stack, "adopt", rt.Str("res"), MakeNative(rt, (r, _, b, c) =>
        {
            log.Add("adopt:" + r.ToUtf8(r.Arg(new JsArgs(b, c), 0)));
            r.Ret = JsValue.Undefined;
            return true;
        }));
        JsValue resource = rt.NewObject();
        rt.Define(resource, Sym.AT_DISPOSE, makeLogger("use", throwErr: true));
        CallMethod(rt, stack, "use", resource);

        JsValue moved = CallMethod(rt, stack, "move");
        Assert.Equal(JsValue.True, rt.GetStr(stack, "disposed"));
        Assert.Equal(JsValue.False, rt.GetStr(moved, "disposed"));

        JsValue dispRes = rt.Invoke(moved, Sym.DISPOSE, []);
        Assert.True(dispRes.IsEmpty);
        Assert.Equal(["use", "adopt:res", "first"], log);
        Assert.Equal("SuppressedError", rt.ToUtf8(rt.Get(rt.Exc, Sym.NAME)));
        rt.ClearException();

        // AsyncDisposableStack
        log.Clear();
        JsValue astack = rt.Construct(Global(rt, "AsyncDisposableStack"), []);
        CallMethod(rt, astack, "defer", makeLogger("a1"));
        CallMethod(rt, astack, "defer", makeLogger("a2"));
        JsValue p = CallMethod(rt, astack, "disposeAsync");
        Assert.Equal(CLASS_PROMISE, rt.ClassOf(p));
        Assert.True(rt.DrainJobs());
        Assert.Equal(["a2", "a1"], log);
        Assert.Equal(1UL, rt.Hidden(p, 0).Bits); // fulfilled
    }

    // ============================================================================================
    // 2. Proxy & Reflect
    // ============================================================================================

    [Fact]
    public void ProxyAndReflectTrapsAndInvariantsWork()
    {
        var rt = CreateRuntime();
        JsValue proxyCtor = Global(rt, "Proxy");
        JsValue reflect = Global(rt, "Reflect");

        // Reflect basic operations on ordinary object
        JsValue target = rt.NewObject();
        Assert.Equal(JsValue.True, CallMethod(rt, reflect, "set", target, rt.Str("a"), JsValue.Int(42)));
        Assert.Equal(JsValue.Int(42), CallMethod(rt, reflect, "get", target, rt.Str("a")));
        Assert.Equal(JsValue.True, CallMethod(rt, reflect, "has", target, rt.Str("a")));
        Assert.Equal(JsValue.True, CallMethod(rt, reflect, "isExtensible", target));
        JsValue rKeys = CallMethod(rt, reflect, "ownKeys", target);
        Assert.Equal(1u, rt.ArrayLen(rKeys.Ix));
        Assert.Equal("a", rt.ToUtf8(rt.Get(rKeys, JsKey.Index(0))));
        Assert.Equal(JsValue.True, CallMethod(rt, reflect, "deleteProperty", target, rt.Str("a")));
        Assert.Equal(JsValue.False, CallMethod(rt, reflect, "has", target, rt.Str("a")));

        // Proxy traps tested via ProxyBuiltins hooks directly (since CoreHooks.cs isn't modified by us)
        rt.Define(target, rt.Key("x"), JsValue.Int(5));
        JsValue handler = rt.NewObject();
        rt.Define(handler, Sym.GET, MakeNative(rt, (r, _, b, c) =>
        {
            var a = new JsArgs(b, c);
            JsValue t = r.Arg(a, 0);
            JsValue prop = r.Arg(a, 1);
            r.ToKey(prop, out JsKey k);
            JsValue orig = r.Get(t, k);
            r.Ret = orig.IsInt ? JsValue.Int(orig.AsInt * 10) : orig;
            return true;
        }));
        rt.Define(handler, Sym.HAS, MakeNative(rt, (r, _, b, c) =>
        {
            string name = r.ToUtf8(r.Arg(new JsArgs(b, c), 1));
            r.Ret = JsValue.Bool(name == "virtual" || name == "x");
            return true;
        }));
        rt.Define(handler, Sym.OWN_KEYS, MakeNative(rt, (r, _, _, _) =>
        {
            r.Ret = r.NewArray([r.Str("x"), r.Str("virtual")]);
            return true;
        }));

        JsValue proxy = rt.Construct(proxyCtor, [target, handler]);
        Assert.Equal(CLASS_PROXY, rt.ClassOf(proxy));

        // ProxyAccess (get)
        JsValue got = ProxyBuiltins.ProxyAccess(rt, proxy.Ix, rt.Key("x"), proxy, JsValue.Empty);
        Assert.Equal(JsValue.Int(50), got);

        // ProxyHasDelete (has)
        Assert.True(ProxyBuiltins.ProxyHasDelete(rt, proxy.Ix, rt.Key("virtual"), isDelete: false, out bool hasVirt));
        Assert.True(hasVirt);

        // ProxyKeys
        Assert.True(ProxyBuiltins.ProxyKeys(rt, proxy.Ix, out ArenaVec<JsKey> pKeys));
        Assert.Equal(2, pKeys.Count);

        // Invariant check: non-configurable, non-writable data property cannot lie on get
        rt.OrdinaryDefine(target.Ix, rt.Key("fixed"), Desc.Data(JsValue.Int(7), 0));
        JsValue badGet = ProxyBuiltins.ProxyAccess(rt, proxy.Ix, rt.Key("fixed"), proxy, JsValue.Empty);
        Assert.True(badGet.IsEmpty);
        Assert.Equal("TypeError", rt.ToUtf8(rt.Get(rt.Exc, Sym.NAME)));
        rt.ClearException();

        // Proxy.revocable + revoke throws TypeError
        JsValue rev = CallMethod(rt, proxyCtor, "revocable", target, rt.NewObject());
        JsValue revProxy = rt.Get(rev, Sym.PROXY);
        JsValue revokeFn = rt.Get(rev, Sym.REVOKE);
        Assert.Equal(JsValue.Int(5), ProxyBuiltins.ProxyAccess(rt, revProxy.Ix, rt.Key("x"), revProxy, JsValue.Empty));
        rt.Call(revokeFn, JsValue.Undefined, []);
        JsValue afterRevoke = ProxyBuiltins.ProxyAccess(rt, revProxy.Ix, rt.Key("x"), revProxy, JsValue.Empty);
        Assert.True(afterRevoke.IsEmpty);
        Assert.Equal("TypeError", rt.ToUtf8(rt.Get(rt.Exc, Sym.NAME)));
        rt.ClearException();

        // ProxyCall (apply trap)
        JsValue targetFn = MakeNative(rt, (r, _, b, c) =>
        {
            r.Ret = JsValue.Int(r.Arg(new JsArgs(b, c), 0).AsInt + 1);
            return true;
        });
        JsValue fnHandler = rt.NewObject();
        rt.Define(fnHandler, Sym.APPLY, MakeNative(rt, (r, _, b, c) =>
        {
            JsValue argsArr = r.Arg(new JsArgs(b, c), 2);
            int v = r.Get(argsArr, JsKey.Index(0)).AsInt;
            r.Ret = JsValue.Int(v * 3);
            return true;
        }));
        JsValue fnProxy = rt.Construct(proxyCtor, [targetFn, fnHandler]);
        Assert.Equal(JsValue.Int(21), ProxyBuiltins.ProxyCall(rt, fnProxy, JsValue.Undefined, [JsValue.Int(7)], JsValue.Undefined));
    }

    // ============================================================================================
    // 3. Arrays & Sorting
    // ============================================================================================

    [Fact]
    public void ArrayDenseAndEs2025MethodsWork()
    {
        var rt = CreateRuntime();
        JsValue arrCtor = Global(rt, "Array");

        JsValue a = CallMethod(rt, arrCtor, "of", JsValue.Int(1), JsValue.Int(2), JsValue.Int(3));
        Assert.Equal(JsValue.True, CallMethod(rt, arrCtor, "isArray", a));

        // push / pop / shift / unshift
        Assert.Equal(JsValue.Int(5), CallMethod(rt, a, "push", JsValue.Int(4), JsValue.Int(5)));
        Assert.Equal(JsValue.Int(5), CallMethod(rt, a, "pop"));
        Assert.Equal(JsValue.Int(1), CallMethod(rt, a, "shift"));
        Assert.Equal(JsValue.Int(5), CallMethod(rt, a, "unshift", JsValue.Int(10), JsValue.Int(20)));
        Assert.Equal("10,20,2,3,4", rt.ToUtf8(CallMethod(rt, a, "join")));

        // splice / slice / copyWithin / fill / reverse
        JsValue removed = CallMethod(rt, a, "splice", JsValue.Int(1), JsValue.Int(2), JsValue.Int(99));
        Assert.Equal("20,2", rt.ToUtf8(CallMethod(rt, removed, "join")));
        Assert.Equal("10,99,3,4", rt.ToUtf8(CallMethod(rt, a, "join")));

        JsValue sliced = CallMethod(rt, a, "slice", JsValue.Int(1), JsValue.Int(3));
        Assert.Equal("99,3", rt.ToUtf8(CallMethod(rt, sliced, "join")));

        CallMethod(rt, a, "copyWithin", JsValue.Int(0), JsValue.Int(2));
        Assert.Equal("3,4,3,4", rt.ToUtf8(CallMethod(rt, a, "join")));

        // indexOf / lastIndexOf / includes / at
        Assert.Equal(JsValue.Int(0), CallMethod(rt, a, "indexOf", JsValue.Int(3)));
        Assert.Equal(JsValue.Int(2), CallMethod(rt, a, "lastIndexOf", JsValue.Int(3)));
        Assert.Equal(JsValue.True, CallMethod(rt, a, "includes", JsValue.Int(4)));
        Assert.Equal(JsValue.Int(4), CallMethod(rt, a, "at", JsValue.Int(-1)));

        // ES2023 non-mutating: toReversed, toSorted, toSpliced, with
        JsValue nums = rt.NewArray([JsValue.Int(3), JsValue.Int(1), JsValue.Int(2)]);
        Assert.Equal("2,1,3", rt.ToUtf8(CallMethod(rt, CallMethod(rt, nums, "toReversed"), "join")));
        Assert.Equal("1,2,3", rt.ToUtf8(CallMethod(rt, CallMethod(rt, nums, "toSorted"), "join")));
        Assert.Equal("3,99,2", rt.ToUtf8(CallMethod(rt, CallMethod(rt, nums, "with", JsValue.Int(1), JsValue.Int(99)), "join")));
        Assert.Equal("3,7,8,2", rt.ToUtf8(CallMethod(rt, CallMethod(rt, nums, "toSpliced", JsValue.Int(1), JsValue.Int(1), JsValue.Int(7), JsValue.Int(8)), "join")));
        Assert.Equal("3,1,2", rt.ToUtf8(CallMethod(rt, nums, "join"))); // original untouched

        // map / filter / reduce / reduceRight / findLast / flat / flatMap
        JsValue dbl = MakeNative(rt, (r, _, b, c) => { r.Ret = JsValue.Int(r.Arg(new JsArgs(b, c), 0).AsInt * 2); return true; });
        JsValue mapped = CallMethod(rt, nums, "map", dbl);
        Assert.Equal("6,2,4", rt.ToUtf8(CallMethod(rt, mapped, "join")));

        JsValue gt2 = MakeNative(rt, (r, _, b, c) => { r.Ret = JsValue.Bool(r.Arg(new JsArgs(b, c), 0).AsInt > 2); return true; });
        Assert.Equal("6,4", rt.ToUtf8(CallMethod(rt, CallMethod(rt, mapped, "filter", gt2), "join")));
        Assert.Equal(JsValue.Int(4), CallMethod(rt, mapped, "findLast", gt2));
        Assert.Equal(JsValue.Int(2), CallMethod(rt, mapped, "findLastIndex", gt2));

        JsValue add = MakeNative(rt, (r, _, b, c) =>
        {
            var args = new JsArgs(b, c);
            r.Ret = JsValue.Int(r.Arg(args, 0).AsInt + r.Arg(args, 1).AsInt);
            return true;
        });
        Assert.Equal(JsValue.Int(12), CallMethod(rt, mapped, "reduce", add, JsValue.Int(0)));

        JsValue nested = rt.NewArray([JsValue.Int(1), rt.NewArray([JsValue.Int(2), rt.NewArray([JsValue.Int(3)])])]);
        Assert.Equal("1,2,3", rt.ToUtf8(CallMethod(rt, CallMethod(rt, nested, "flat", JsValue.Int(2)), "join")));
    }

    [Fact]
    public void ArrayTimSortLargeAndStable()
    {
        var rt = CreateRuntime();
        // Build 200 items {k: i % 10, id: i} to test Powersort/TimSort stability + merging/galloping
        var items = new JsValue[200];
        for (int i = 0; i < 200; i++)
        {
            JsValue o = rt.NewObject();
            rt.Define(o, rt.Key("k"), JsValue.Int((i * 7) % 10));
            rt.Define(o, rt.Key("id"), JsValue.Int(i));
            items[i] = o;
        }
        JsValue arr = rt.NewArray(items);
        JsValue cmp = MakeNative(rt, (r, _, b, c) =>
        {
            var a = new JsArgs(b, c);
            int ka = r.GetStr(r.Arg(a, 0), "k").AsInt;
            int kb = r.GetStr(r.Arg(a, 1), "k").AsInt;
            r.Ret = JsValue.Int(ka - kb);
            return true;
        });

        CallMethod(rt, arr, "sort", cmp);
        int prevK = -1;
        int prevId = -1;
        for (uint i = 0; i < 200; i++)
        {
            JsValue o = rt.Get(arr, JsKey.Index(i));
            int k = rt.GetStr(o, "k").AsInt;
            int id = rt.GetStr(o, "id").AsInt;
            Assert.True(k >= prevK);
            if (k == prevK) Assert.True(id > prevId, "TimSort must be stable!");
            prevK = k;
            prevId = id;
        }
    }

    // ============================================================================================
    // 4. Iterators & Iterator Helpers
    // ============================================================================================

    [Fact]
    public void IteratorsAndEs2025HelpersWork()
    {
        var rt = CreateRuntime();
        JsValue iterCtor = Global(rt, "Iterator");
        JsValue arr = rt.NewArray([JsValue.Int(1), JsValue.Int(2), JsValue.Int(3), JsValue.Int(4), JsValue.Int(5)]);

        // Pipeline: Iterator.from(arr).filter(x => x % 2 === 1).map(x => x * 10).drop(1).take(2).toArray()
        JsValue it = CallMethod(rt, iterCtor, "from", arr);
        JsValue isOdd = MakeNative(rt, (r, _, b, c) => { r.Ret = JsValue.Bool((r.Arg(new JsArgs(b, c), 0).AsInt & 1) == 1); return true; });
        JsValue times10 = MakeNative(rt, (r, _, b, c) => { r.Ret = JsValue.Int(r.Arg(new JsArgs(b, c), 0).AsInt * 10); return true; });

        JsValue filtered = CallMethod(rt, it, "filter", isOdd);
        JsValue mapped = CallMethod(rt, filtered, "map", times10);
        JsValue dropped = CallMethod(rt, mapped, "drop", JsValue.Int(1));
        JsValue taken = CallMethod(rt, dropped, "take", JsValue.Int(2));
        JsValue result = CallMethod(rt, taken, "toArray");
        Assert.Equal("30,50", rt.ToUtf8(CallMethod(rt, result, "join")));

        // Iterator.concat & chunks & windows & zip
        JsValue a1 = rt.NewArray([JsValue.Int(1), JsValue.Int(2)]);
        JsValue a2 = rt.NewArray([JsValue.Int(3), JsValue.Int(4), JsValue.Int(5)]);
        JsValue concatted = CallMethod(rt, iterCtor, "concat", a1, a2);
        Assert.Equal("1-2-3-4-5", rt.ToUtf8(CallMethod(rt, concatted, "join", rt.Str("-"))));

        JsValue zipped = CallMethod(rt, iterCtor, "zip", rt.NewArray([a1, a2]));
        JsValue zArr = CallMethod(rt, zipped, "toArray");
        Assert.Equal(2u, rt.ArrayLen(zArr.Ix));
        Assert.Equal("1,3", rt.ToUtf8(CallMethod(rt, rt.Get(zArr, JsKey.Index(0)), "join")));
        Assert.Equal("2,4", rt.ToUtf8(CallMethod(rt, rt.Get(zArr, JsKey.Index(1)), "join")));

        // String iterator preserves surrogate pairs
        JsValue strIt = CallMethod(rt, iterCtor, "from", rt.Str("a🙂b"));
        JsValue chars = CallMethod(rt, strIt, "toArray");
        Assert.Equal(3u, rt.ArrayLen(chars.Ix));
        Assert.Equal("🙂", rt.ToUtf8(rt.Get(chars, JsKey.Index(1))));

        // Array.fromAsync
        JsValue arrCtor = Global(rt, "Array");
        JsValue p = CallMethod(rt, arrCtor, "fromAsync", rt.NewArray([
            PromiseBuiltins.PromiseOf(rt, JsValue.Int(10)),
            PromiseBuiltins.PromiseOf(rt, JsValue.Int(20))
        ]));
        Assert.True(rt.DrainJobs());
        Assert.Equal(1UL, rt.Hidden(p, 0).Bits);
        Assert.Equal("10,20", rt.ToUtf8(CallMethod(rt, rt.Hidden(p, 1), "join")));
    }

    // ============================================================================================
    // 5. Collections & Weak Collections + GC Ephemerons
    // ============================================================================================

    [Fact]
    public void MapSetAndEs2025SetMethodsWork()
    {
        var rt = CreateRuntime();
        JsValue map = rt.Construct(Global(rt, "Map"), []);

        // 10,000 sets + 10,000 gets stress
        for (int i = 0; i < 10_000; i++)
            CallMethod(rt, map, "set", JsValue.Int(i), JsValue.Int(i * 2));
        Assert.Equal(JsValue.Int(10_000), rt.Get(map, Sym.SIZE));
        for (int i = 0; i < 10_000; i++)
            Assert.Equal(JsValue.Int(i * 2), CallMethod(rt, map, "get", JsValue.Int(i)));

        // -0 normalized to +0, NaN matches NaN, getOrInsert
        CallMethod(rt, map, "set", JsValue.Double(-0.0), rt.Str("zero"));
        Assert.Equal("zero", rt.ToUtf8(CallMethod(rt, map, "get", JsValue.Int(0))));
        CallMethod(rt, map, "set", JsValue.NaN, rt.Str("nan"));
        Assert.Equal("nan", rt.ToUtf8(CallMethod(rt, map, "get", JsValue.NaN)));
        Assert.Equal(JsValue.Int(777), CallMethod(rt, map, "getOrInsert", rt.Str("missing"), JsValue.Int(777)));
        Assert.Equal(JsValue.Int(777), CallMethod(rt, map, "get", rt.Str("missing")));

        // Set + all 7 ES2025 Set methods
        JsValue setCtor = Global(rt, "Set");
        JsValue s1 = rt.Construct(setCtor, [rt.NewArray([JsValue.Int(1), JsValue.Int(2), JsValue.Int(3)])]);
        JsValue s2 = rt.Construct(setCtor, [rt.NewArray([JsValue.Int(2), JsValue.Int(3), JsValue.Int(4)])]);
        JsValue s3 = rt.Construct(setCtor, [rt.NewArray([JsValue.Int(2), JsValue.Int(3)])]);
        JsValue s4 = rt.Construct(setCtor, [rt.NewArray([JsValue.Int(9)])]);

        Assert.Equal(JsValue.Int(4), rt.Get(CallMethod(rt, s1, "union", s2), Sym.SIZE));
        Assert.Equal(JsValue.Int(2), rt.Get(CallMethod(rt, s1, "intersection", s2), Sym.SIZE));
        JsValue diff = CallMethod(rt, s1, "difference", s2);
        Assert.Equal(JsValue.Int(1), rt.Get(diff, Sym.SIZE));
        Assert.Equal(JsValue.True, CallMethod(rt, diff, "has", JsValue.Int(1)));
        JsValue symDiff = CallMethod(rt, s1, "symmetricDifference", s2);
        Assert.Equal(JsValue.Int(2), rt.Get(symDiff, Sym.SIZE));
        Assert.Equal(JsValue.True, CallMethod(rt, symDiff, "has", JsValue.Int(1)));
        Assert.Equal(JsValue.True, CallMethod(rt, symDiff, "has", JsValue.Int(4)));
        Assert.Equal(JsValue.True, CallMethod(rt, s3, "isSubsetOf", s1));
        Assert.Equal(JsValue.True, CallMethod(rt, s1, "isSupersetOf", s3));
        Assert.Equal(JsValue.True, CallMethod(rt, s1, "isDisjointFrom", s4));
        Assert.Equal(JsValue.False, CallMethod(rt, s1, "isDisjointFrom", s2));

        // Object.groupBy & Map.groupBy
        JsValue parity = MakeNative(rt, (r, _, b, c) =>
        {
            r.Ret = r.Str((r.Arg(new JsArgs(b, c), 0).AsInt & 1) == 0 ? "even" : "odd");
            return true;
        });
        JsValue groupedObj = CallMethod(rt, Global(rt, "Object"), "groupBy",
            rt.NewArray([JsValue.Int(1), JsValue.Int(2), JsValue.Int(3), JsValue.Int(4)]), parity);
        Assert.Equal("2,4", rt.ToUtf8(CallMethod(rt, rt.GetStr(groupedObj, "even"), "join")));
        Assert.Equal("1,3", rt.ToUtf8(CallMethod(rt, rt.GetStr(groupedObj, "odd"), "join")));
    }

    [Fact]
    public void WeakCollectionsAndGcEphemeronsWork()
    {
        var rt = CreateRuntime();
        JsValue wm = rt.Construct(Global(rt, "WeakMap"), []);
        JsValue ws = rt.Construct(Global(rt, "WeakSet"), []);
        Root wmRoot = rt.Root(wm);
        Root wsRoot = rt.Root(ws);

        JsValue liveKey = rt.NewObject();
        Root liveRoot = rt.Root(liveKey);
        JsValue deadKey = rt.NewObject();

        JsValue liveVal = rt.NewObject();
        rt.Define(liveVal, rt.Key("tag"), rt.Str("alive"));
        JsValue deadVal = rt.NewObject();

        CallMethod(rt, wm, "set", liveKey, liveVal);
        CallMethod(rt, wm, "set", deadKey, deadVal);
        CallMethod(rt, ws, "add", liveKey);
        CallMethod(rt, ws, "add", deadKey);

        Assert.Equal(JsValue.True, CallMethod(rt, wm, "has", liveKey));
        Assert.Equal(JsValue.True, CallMethod(rt, wm, "has", deadKey));

        // WeakRef: becomes undefined after Kept cleared and GC runs
        JsValue wrTarget = rt.NewObject();
        JsValue wr = rt.Construct(Global(rt, "WeakRef"), [wrTarget]);
        Root wrRoot = rt.Root(wr);
        Assert.Equal(wrTarget, CallMethod(rt, wr, "deref"));

        // Clear Kept & temporary stack slots, then collect!
        rt.Kept.Clear();
        rt.Ret = JsValue.Undefined;
        rt.Collect();

        // Live key's value survived via ephemeron tracing!
        JsValue survived = CallMethod(rt, wm, "get", liveKey);
        Assert.Equal("alive", rt.ToUtf8(rt.GetStr(survived, "tag")));
        Assert.Equal(JsValue.True, CallMethod(rt, ws, "has", liveKey));

        // Dead key was tombstoned by Heap.MarkEphemerons!
        uint table = rt.Hidden(wm, 0).Ix;
        bool foundTombstone = false;
        uint cap = rt.ListCap(table);
        for (uint i = 0; i + 1 < cap; i += 2)
        {
            if (rt.ListGet(table, i).IsNull) foundTombstone = true;
        }
        Assert.True(foundTombstone, "Dead WeakMap key should be tombstoned by GC MarkEphemerons");

        // Dead WeakRef was cleared by GC!
        Assert.Equal(JsValue.Undefined, CallMethod(rt, wr, "deref"));

        rt.Unroot(wmRoot);
        rt.Unroot(wsRoot);
        rt.Unroot(liveRoot);
        rt.Unroot(wrRoot);
    }

    // ============================================================================================
    // 6. Promises & Microtask Job Queue
    // ============================================================================================

    [Fact]
    public void PromisesCombinatorsAndMicrotasksWork()
    {
        var rt = CreateRuntime();
        JsValue pCtor = Global(rt, "Promise");

        // Promise.withResolvers + then + finally
        JsValue wr = CallMethod(rt, pCtor, "withResolvers");
        JsValue p = rt.Get(wr, Sym.PROMISE);
        JsValue resolve = rt.Get(wr, Sym.RESOLVE);
        bool finallyRan = false;
        JsValue chained = CallMethod(rt, p, "then", MakeNative(rt, (r, _, b, c) =>
        {
            r.Ret = JsValue.Int(r.Arg(new JsArgs(b, c), 0).AsInt + 5);
            return true;
        }));
        JsValue finalP = CallMethod(rt, chained, "finally", MakeNative(rt, (r, _, _, _) =>
        {
            finallyRan = true;
            r.Ret = JsValue.Undefined;
            return true;
        }));

        rt.Call(resolve, JsValue.Undefined, [JsValue.Int(37)]);
        Assert.True(rt.DrainJobs());
        Assert.True(finallyRan);
        Assert.Equal(1UL, rt.Hidden(finalP, 0).Bits);
        Assert.Equal(JsValue.Int(42), rt.Hidden(finalP, 1));

        // Promise.all, allSettled, race, any, try
        JsValue p1 = CallMethod(rt, pCtor, "resolve", JsValue.Int(1));
        JsValue p2 = CallMethod(rt, pCtor, "resolve", JsValue.Int(2));
        JsValue pBad = CallMethod(rt, pCtor, "reject", rt.Str("nope"));

        JsValue allP = CallMethod(rt, pCtor, "all", rt.NewArray([p1, p2]));
        JsValue settledP = CallMethod(rt, pCtor, "allSettled", rt.NewArray([p1, pBad]));
        JsValue anyP = CallMethod(rt, pCtor, "any", rt.NewArray([pBad, p2]));
        JsValue anyFailP = CallMethod(rt, pCtor, "any", rt.NewArray([pBad]));
        JsValue tryP = CallMethod(rt, pCtor, "try", MakeNative(rt, (r, _, b, c) =>
        {
            r.Ret = JsValue.Int(r.Arg(new JsArgs(b, c), 0).AsInt * 2);
            return true;
        }), JsValue.Int(21));

        Assert.True(rt.DrainJobs());
        Assert.Equal("1,2", rt.ToUtf8(CallMethod(rt, rt.Hidden(allP, 1), "join")));
        Assert.Equal(JsValue.Int(2), rt.Hidden(anyP, 1));
        Assert.Equal(2UL, rt.Hidden(anyFailP, 0).Bits);
        Assert.Equal("AggregateError", rt.ToUtf8(rt.Get(rt.Hidden(anyFailP, 1), Sym.NAME)));
        Assert.Equal(JsValue.Int(42), rt.Hidden(tryP, 1));

        JsValue settledArr = rt.Hidden(settledP, 1);
        Assert.Equal("fulfilled", rt.ToUtf8(rt.Get(rt.Get(settledArr, JsKey.Index(0)), Sym.STATUS)));
        Assert.Equal("rejected", rt.ToUtf8(rt.Get(rt.Get(settledArr, JsKey.Index(1)), Sym.STATUS)));
        Assert.Equal("nope", rt.ToUtf8(rt.Get(rt.Get(settledArr, JsKey.Index(1)), Sym.REASON)));
    }

    // ============================================================================================
    // 7. TypedArrays, ArrayBuffer, DataView & Atomics
    // ============================================================================================

    [Fact]
    public void ArrayBufferDataViewTypedArraysAndAtomicsWork()
    {
        var rt = CreateRuntime();
        JsValue abCtor = Global(rt, "ArrayBuffer");
        JsValue dvCtor = Global(rt, "DataView");
        JsValue u8Ctor = Global(rt, "Uint8Array");
        JsValue clampedCtor = Global(rt, "Uint8ClampedArray");
        JsValue f16Ctor = Global(rt, "Float16Array");
        JsValue bi64Ctor = Global(rt, "BigInt64Array");
        JsValue i32Ctor = Global(rt, "Int32Array");

        // Resizable ArrayBuffer + DataView endianness + Float16 + BigInt64
        JsValue abOpts = rt.NewObject();
        rt.Define(abOpts, rt.Key("maxByteLength"), JsValue.Int(32));
        JsValue ab = rt.Construct(abCtor, [JsValue.Int(16), abOpts]);
        Assert.Equal(JsValue.Int(16), rt.Get(ab, Sym.BYTE_LENGTH));
        Assert.Equal(JsValue.True, rt.GetStr(ab, "resizable"));

        JsValue dv = rt.Construct(dvCtor, [ab]);
        Assert.Equal(JsValue.True, CallMethod(rt, abCtor, "isView", dv));
        CallMethod(rt, dv, "setUint32", JsValue.Int(0), JsValue.UInt(0x12345678u), JsValue.False); // BE
        Assert.Equal(JsValue.UInt(0x12345678u), CallMethod(rt, dv, "getUint32", JsValue.Int(0), JsValue.False));
        Assert.Equal(JsValue.UInt(0x78563412u), CallMethod(rt, dv, "getUint32", JsValue.Int(0), JsValue.True));

        CallMethod(rt, dv, "setFloat16", JsValue.Int(4), JsValue.Double(1.5), JsValue.True);
        Assert.Equal(1.5, CallMethod(rt, dv, "getFloat16", JsValue.Int(4), JsValue.True).AsNum);

        // Resize buffer and verify tracking Uint8Array updates length
        JsValue tracking = rt.Construct(u8Ctor, [ab]);
        Assert.Equal(16UL, TypedArrayBuiltins.TypedLength(rt, tracking));
        CallMethod(rt, ab, "resize", JsValue.Int(24));
        Assert.Equal(24UL, TypedArrayBuiltins.TypedLength(rt, tracking));

        // Transfer detaches original
        JsValue ab2 = CallMethod(rt, ab, "transfer", JsValue.Int(8));
        Assert.Equal(JsValue.True, rt.GetStr(ab, "detached"));
        Assert.Equal(JsValue.Int(0), rt.Get(ab, Sym.BYTE_LENGTH));
        Assert.Equal(JsValue.Int(8), rt.Get(ab2, Sym.BYTE_LENGTH));

        // Uint8Array fast byte search (indexOf / lastIndexOf / includes), set, copyWithin, sort, hex/base64
        JsValue bytes = CallMethod(rt, u8Ctor, "of", JsValue.Int(10), JsValue.Int(20), JsValue.Int(30), JsValue.Int(20), JsValue.Int(5));
        Assert.Equal(JsValue.Int(1), CallMethod(rt, bytes, "indexOf", JsValue.Int(20)));
        Assert.Equal(JsValue.Int(3), CallMethod(rt, bytes, "lastIndexOf", JsValue.Int(20)));
        Assert.Equal(JsValue.True, CallMethod(rt, bytes, "includes", JsValue.Int(30)));
        Assert.Equal(JsValue.False, CallMethod(rt, bytes, "includes", JsValue.Int(99)));

        // TypedGetQuick / TypedSetQuick fast path
        Assert.True(TypedArrayBuiltins.TypedSetQuick(rt, bytes.Ix, 2, JsValue.Int(77)));
        Assert.Equal(JsValue.Int(77), TypedArrayBuiltins.TypedGetQuick(rt, bytes.Ix, 2));

        // Sort (numeric, not lexicographic!)
        CallMethod(rt, bytes, "sort");
        Assert.Equal("5,10,20,20,77", rt.ToUtf8(CallMethod(rt, bytes, "join")));

        // Uint8Array.fromHex / toHex / fromBase64 / toBase64
        JsValue hexArr = CallMethod(rt, u8Ctor, "fromHex", rt.Str("deadbeef"));
        Assert.Equal("deadbeef", rt.ToUtf8(CallMethod(rt, hexArr, "toHex")));
        JsValue b64 = CallMethod(rt, hexArr, "toBase64");
        Assert.Equal("3q2+7w==", rt.ToUtf8(b64));
        JsValue roundtrip = CallMethod(rt, u8Ctor, "fromBase64", b64);
        Assert.Equal("deadbeef", rt.ToUtf8(CallMethod(rt, roundtrip, "toHex")));

        // Uint8ClampedArray, Float16Array, BigInt64Array
        JsValue clamped = CallMethod(rt, clampedCtor, "of", JsValue.Int(-5), JsValue.Double(2.5), JsValue.Int(300));
        Assert.Equal("0,2,255", rt.ToUtf8(CallMethod(rt, clamped, "join")));

        JsValue f16 = CallMethod(rt, f16Ctor, "of", JsValue.Double(0.5), JsValue.Double(-2.25));
        Assert.Equal(0.5, TypedArrayBuiltins.TypedRead(rt, f16, 0).AsNum);
        Assert.Equal(-2.25, TypedArrayBuiltins.TypedRead(rt, f16, 1).AsNum);

        JsValue bi64 = CallMethod(rt, bi64Ctor, "of", rt.NewBigInt(true, [42UL]), rt.NewBigInt(false, [100UL]));
        Assert.Equal("-42,100", rt.ToUtf8(CallMethod(rt, bi64, "join")));

        // SharedArrayBuffer + Atomics
        JsValue atomics = Global(rt, "Atomics");
        Assert.Equal(JsValue.True, CallMethod(rt, atomics, "isLockFree", JsValue.Int(4)));
        Assert.Equal(JsValue.False, CallMethod(rt, atomics, "isLockFree", JsValue.Int(3)));

        JsValue sab = rt.Construct(Global(rt, "SharedArrayBuffer"), [JsValue.Int(16)]);
        JsValue ia = rt.Construct(i32Ctor, [sab]);
        Assert.Equal(JsValue.Int(10), CallMethod(rt, atomics, "store", ia, JsValue.Int(0), JsValue.Int(10)));
        Assert.Equal(JsValue.Int(10), CallMethod(rt, atomics, "add", ia, JsValue.Int(0), JsValue.Int(5)));
        Assert.Equal(JsValue.Int(15), CallMethod(rt, atomics, "load", ia, JsValue.Int(0)));
        Assert.Equal(JsValue.Int(15), CallMethod(rt, atomics, "compareExchange", ia, JsValue.Int(0), JsValue.Int(15), JsValue.Int(99)));
        Assert.Equal(JsValue.Int(99), CallMethod(rt, atomics, "load", ia, JsValue.Int(0)));

        // Atomics.waitAsync + notify
        JsValue waitRes = CallMethod(rt, atomics, "waitAsync", ia, JsValue.Int(0), JsValue.Int(99));
        Assert.Equal(JsValue.True, rt.Get(waitRes, Sym.ASYNC));
        JsValue waitP = rt.Get(waitRes, Sym.VALUE);
        Assert.Equal(JsValue.Int(1), CallMethod(rt, atomics, "notify", ia, JsValue.Int(0), JsValue.Int(1)));
        Assert.True(rt.DrainJobs());
        Assert.Equal("ok", rt.ToUtf8(rt.Hidden(waitP, 1)));
    }

    [Fact]
    public void EdgeCasesAcrossAllModulesWork()
    {
        var rt = CreateRuntime();

        // 1. Annex B __defineGetter__ / __lookupGetter__
        JsValue o = rt.NewObject();
        JsValue getter = MakeNative(rt, (r, _, _, _) => { r.Ret = JsValue.Int(123); return true; });
        CallMethod(rt, o, "__defineGetter__", rt.Str("g"), getter);
        Assert.Equal(JsValue.Int(123), rt.GetStr(o, "g"));
        Assert.Equal(getter, CallMethod(rt, o, "__lookupGetter__", rt.Str("g")));

        // 2. ProxyOwn, ProxyDefine, ProxyProto, ProxyExtensible hooks + invariants
        JsValue target = rt.NewObject();
        JsValue handler = rt.NewObject();
        JsValue protoObj = rt.NewObject();
        rt.Define(handler, Sym.GET_PROTOTYPE_OF, MakeNative(rt, (r, _, _, _) => { r.Ret = protoObj; return true; }));
        rt.Define(handler, Sym.PREVENT_EXTENSIONS, MakeNative(rt, (r, _, b, c) =>
        {
            r.PreventExtensions(r.Arg(new JsArgs(b, c), 0).Ix, out bool ok);
            r.Ret = JsValue.Bool(ok);
            return true;
        }));
        JsValue proxy = rt.Construct(Global(rt, "Proxy"), [target, handler]);
        Assert.Equal(protoObj, ProxyBuiltins.ProxyProto(rt, proxy.Ix, JsValue.Empty));
        Assert.True(ProxyBuiltins.ProxyDefine(rt, proxy.Ix, rt.Key("k"), Desc.Data(JsValue.Int(7), PLAIN), out bool defOk));
        Assert.True(defOk);
        Assert.True(ProxyBuiltins.ProxyOwn(rt, proxy.Ix, rt.Key("k"), out Desc? ownDesc));
        Assert.True(ownDesc.HasValue);
        Assert.Equal(JsValue.Int(7), ownDesc.Value.Value);
        Assert.True(ProxyBuiltins.ProxyExtensible(rt, proxy.Ix, prevent: true, out bool prevented));
        Assert.True(prevented);
        Assert.True(ProxyBuiltins.ProxyExtensible(rt, proxy.Ix, prevent: false, out bool stillExt));
        Assert.False(stillExt);

        // 3. Sparse arrays (holes preserved in slice, reverse, includes(undefined) vs indexOf(undefined))
        JsValue sparse = rt.Construct(Global(rt, "Array"), [JsValue.Int(3)]);
        rt.Set(sparse, JsKey.Index(1), JsValue.Int(5));
        Assert.Equal(JsValue.True, CallMethod(rt, sparse, "includes", JsValue.Undefined));
        Assert.Equal(JsValue.Int(-1), CallMethod(rt, sparse, "indexOf", JsValue.Undefined));
        Assert.Equal(",5,", rt.ToUtf8(CallMethod(rt, sparse, "join")));

        // 4. Iterator helpers: flatMap, chunks, windows, zipKeyed, includes
        JsValue iterCtor = Global(rt, "Iterator");
        JsValue nums = rt.NewArray([JsValue.Int(1), JsValue.Int(2), JsValue.Int(3), JsValue.Int(4), JsValue.Int(5)]);
        JsValue chunked = CallMethod(rt, CallMethod(rt, iterCtor, "from", nums), "chunks", JsValue.Int(2));
        JsValue chunkArr = CallMethod(rt, chunked, "toArray");
        Assert.Equal(3u, rt.ArrayLen(chunkArr.Ix));
        Assert.Equal("1,2", rt.ToUtf8(CallMethod(rt, rt.Get(chunkArr, JsKey.Index(0)), "join")));
        Assert.Equal("5", rt.ToUtf8(CallMethod(rt, rt.Get(chunkArr, JsKey.Index(2)), "join")));

        JsValue win = CallMethod(rt, CallMethod(rt, iterCtor, "from", nums), "windows", JsValue.Int(3));
        JsValue winArr = CallMethod(rt, win, "toArray");
        Assert.Equal(3u, rt.ArrayLen(winArr.Ix));
        Assert.Equal("2,3,4", rt.ToUtf8(CallMethod(rt, rt.Get(winArr, JsKey.Index(1)), "join")));

        JsValue keyedIn = rt.NewObject();
        rt.Define(keyedIn, rt.Key("a"), rt.NewArray([JsValue.Int(1), JsValue.Int(2)]));
        rt.Define(keyedIn, rt.Key("b"), rt.NewArray([rt.Str("x"), rt.Str("y")]));
        JsValue zk = CallMethod(rt, CallMethod(rt, iterCtor, "zipKeyed", keyedIn), "toArray");
        Assert.Equal(2u, rt.ArrayLen(zk.Ix));
        Assert.Equal("y", rt.ToUtf8(rt.GetStr(rt.Get(zk, JsKey.Index(1)), "b")));

        // 5. Promise.allKeyed, Promise.race, thenable assimilation, cycle detection
        JsValue pCtor = Global(rt, "Promise");
        JsValue dict = rt.NewObject();
        rt.Define(dict, rt.Key("first"), CallMethod(rt, pCtor, "resolve", JsValue.Int(10)));
        rt.Define(dict, rt.Key("second"), JsValue.Int(20));
        JsValue allKeyedP = CallMethod(rt, pCtor, "allKeyed", dict);

        JsValue thenable = rt.NewObject();
        rt.Define(thenable, Sym.THEN, MakeNative(rt, (r, _, b, c) =>
        {
            JsValue resFn = r.Arg(new JsArgs(b, c), 0);
            r.Call(resFn, JsValue.Undefined, [JsValue.Int(88)]);
            r.Ret = JsValue.Undefined;
            return true;
        }));
        JsValue assimP = CallMethod(rt, pCtor, "resolve", thenable);

        JsValue cyc = PromiseBuiltins.NewPromise(rt);
        PromiseBuiltins.ResolvePromise(rt, cyc, cyc);

        Assert.True(rt.DrainJobs());
        Assert.Equal(JsValue.Int(10), rt.GetStr(rt.Hidden(allKeyedP, 1), "first"));
        Assert.Equal(JsValue.Int(20), rt.GetStr(rt.Hidden(allKeyedP, 1), "second"));
        Assert.Equal(JsValue.Int(88), rt.Hidden(assimP, 1));
        Assert.Equal(2UL, rt.Hidden(cyc, 0).Bits); // rejected with TypeError

        // 6. Immutable ArrayBuffer + TypedIndex edge cases + overlapping TypedArray.set
        JsValue ab = rt.Construct(Global(rt, "ArrayBuffer"), [JsValue.Int(4)]);
        JsValue u8 = rt.Construct(Global(rt, "Uint8Array"), [ab]);
        TypedArrayBuiltins.TypedWrite(rt, u8, 0, JsValue.Int(1));
        TypedArrayBuiltins.TypedWrite(rt, u8, 1, JsValue.Int(2));
        TypedArrayBuiltins.TypedWrite(rt, u8, 2, JsValue.Int(3));
        CallMethod(rt, u8, "set", CallMethod(rt, u8, "subarray", JsValue.Int(0), JsValue.Int(3)), JsValue.Int(1));
        Assert.Equal("1,1,2,3", rt.ToUtf8(CallMethod(rt, u8, "join")));

        JsValue imm = CallMethod(rt, ab, "sliceToImmutable", JsValue.Int(0), JsValue.Int(4));
        Assert.Equal(JsValue.True, rt.GetStr(imm, "immutable"));
        JsValue immView = rt.Construct(Global(rt, "Uint8Array"), [imm]);
        Assert.True(TypedArrayBuiltins.ImmutableView(rt, immView));
        Assert.False(TypedArrayBuiltins.TypedWrite(rt, immView, 0, JsValue.Int(9)));
        rt.ClearException();

        Assert.True(TypedArrayBuiltins.TypedIndex(rt, rt.Key("-0"), out ulong negZeroIdx));
        Assert.Equal(ulong.MaxValue, negZeroIdx);
        Assert.True(TypedArrayBuiltins.TypedIndex(rt, rt.Key("NaN"), out ulong nanIdx));
        Assert.Equal(ulong.MaxValue, nanIdx);
        Assert.False(TypedArrayBuiltins.TypedIndex(rt, rt.Key("foo"), out _));

        // 7. FinalizationRegistry register + unregister + ClearWeakRef cleanup enqueue
        JsValue cleanupHeld = JsValue.Undefined;
        JsValue reg = rt.Construct(Global(rt, "FinalizationRegistry"), [MakeNative(rt, (r, _, b, c) =>
        {
            cleanupHeld = r.Arg(new JsArgs(b, c), 0);
            r.Ret = JsValue.Undefined;
            return true;
        })]);
        JsValue regTarget = rt.NewObject();
        JsValue unregToken = rt.NewObject();
        CallMethod(rt, reg, "register", regTarget, rt.Str("held-1"), unregToken);
        Assert.Equal(JsValue.True, CallMethod(rt, reg, "unregister", unregToken));
        Assert.Equal(JsValue.False, CallMethod(rt, reg, "unregister", unregToken));

        CallMethod(rt, reg, "register", regTarget, rt.Str("held-2"));
        JsValue cleanupNode = rt.Hidden(reg, 2);
        JsValue weakTargetCell = rt.Hidden(cleanupNode, 6);
        CollectionsBuiltins.ClearWeakRef(rt, weakTargetCell.Ix);
        Assert.True(rt.DrainJobs());
        Assert.Equal("held-2", rt.ToUtf8(cleanupHeld));
    }
}
