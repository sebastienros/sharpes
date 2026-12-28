using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Promise, Promise.prototype.{then, catch, finally}, Promise.{resolve, reject, all, allSettled,
/// race, any, withResolvers, allKeyed, allSettledKeyed, try}, and the microtask job queue.
/// Direct port of blood-browser pkg/engine/js/promise.blood.
/// </summary>
public static class PromiseBuiltins
{
    private const byte JOB_THEN = 1;
    private const byte JOB_ASSIMILATE = 2;
    private const byte JOB_CALL = 3;

    // Distinct from Constants.STATE_WEAK_SET (12)
    private const uint STATE_CAPABILITY = 13;

    /// <summary>Optional hook wired by VM for resuming async functions/generators from microtasks.</summary>
    internal static Func<JsRuntime, JsValue, JsValue, bool, bool>? ResumeAsyncHook;

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(PromiseDispatch));
        rt.PromiseMod = m;
        JsValue p = rt.Proto(P_PROMISE);
        JsValue ctor = rt.NewCtor(m, 0, "Promise", 1, p);
        rt.SetIntrinsic(F_PROMISE, ctor);
        rt.DefineGlobal("Promise", ctor);
        rt.SetTag(p, "Promise");

        JsValue thenFn = rt.NewNative(m, 3, "then", 2);
        JsValue resolveFn = rt.NewNative(m, 5, "resolve", 1);
        rt.SetIntrinsic(F_PROMISE_THEN, thenFn);
        rt.SetIntrinsic(F_PROMISE_RESOLVE, resolveFn);
        rt.DefineFlags(p, Sym.THEN, thenFn, HIDDEN);
        rt.DefineFlags(ctor, Sym.RESOLVE, resolveFn, HIDDEN);

        rt.Install(p, m,
        [
            new Def("catch", 4, 1),
            new Def("finally", 14, 1)
        ]);
        rt.Install(ctor, m,
        [
            new Def("reject", 6, 1),
            new Def("all", 7, 1),
            new Def("race", 8, 1),
            new Def("any", 9, 1),
            new Def("allSettled", 10, 1),
            new Def("withResolvers", 11),
            new Def("allKeyed", 22, 1),
            new Def("allSettledKeyed", 23, 1),
            new Def("try", 12, 1),
            new Def("@@species", 13, 0, DefKind.Getter)
        ]);

        rt.NewPromiseHook = NewPromise;
        rt.ResolvePromiseHook = ResolvePromise;
        rt.RejectPromiseHook = RejectPromise;
        rt.ThenPromiseHook = static (r, pr, ok, err) => ThenPromise(r, pr, ok, err);
        rt.PromiseOfHook = PromiseOf;
        rt.DrainJobsHook = DrainJobs;
    }

    // ============================================================================================
    // Public/Internal Promise & Job Queue Hooks
    // ============================================================================================

    internal static JsValue NewPromise(JsRuntime rt)
    {
        JsValue v = rt.NewObjectWith(rt.Proto(P_PROMISE), CLASS_PROMISE, 6);
        rt.SetHidden(v, 0, JsValue.Raw(0));
        return v;
    }

    internal static JsValue PromiseOf(JsRuntime rt, JsValue v)
    {
        if (rt.ClassOf(v) == CLASS_PROMISE)
        {
            JsValue c = rt.Get(v, Sym.CONSTRUCTOR);
            if (c.IsEmpty) return JsValue.Empty;
            if (c == rt.Proto(F_PROMISE)) return v;
        }
        JsValue p = NewPromise(rt);
        ResolvePromise(rt, p, v);
        return p;
    }

    internal static void ResolvePromise(JsRuntime rt, JsValue p, JsValue v)
    {
        if (rt.ClassOf(p) != CLASS_PROMISE || rt.Hidden(p, 5) == JsValue.True) return;
        rt.SetHidden(p, 5, JsValue.True);
        ResolveValue(rt, p, v);
    }

    private static void ResolveValue(JsRuntime rt, JsValue p, JsValue value)
    {
        if (p == value)
        {
            JsValue e = rt.NewError(P_TYPE_ERROR, "Chaining cycle detected for promise");
            Settle(rt, p, e, true);
            return;
        }
        if (value.IsObject)
        {
            JsValue then = rt.Get(value, Sym.THEN);
            if (then.IsEmpty)
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                Settle(rt, p, err, true);
                return;
            }
            if (rt.IsCallable(then))
            {
                rt.Jobs.Push(new Job
                {
                    Kind = JOB_ASSIMILATE,
                    A = p,
                    B = value,
                    C = then,
                    D = JsValue.Undefined,
                    Realm = rt.Realm
                });
                return;
            }
        }
        Settle(rt, p, value, false);
    }

    internal static void RejectPromise(JsRuntime rt, JsValue p, JsValue v)
    {
        if (rt.ClassOf(p) != CLASS_PROMISE || rt.Hidden(p, 5) == JsValue.True) return;
        rt.SetHidden(p, 5, JsValue.True);
        Settle(rt, p, v, true);
    }

    private static void Settle(JsRuntime rt, JsValue p, JsValue v, bool rejected)
    {
        if (rt.Hidden(p, 0).Bits != 0) return;
        rt.SetHidden(p, 0, JsValue.Raw(rejected ? 2UL : 1UL));
        rt.SetHidden(p, 1, v);
        if (rejected && rt.Hidden(p, 4) != JsValue.True) rt.Unhandled.Push(p);

        JsValue r = rt.Hidden(p, 2);
        while (r.IsCell)
        {
            uint at = r.Ix;
            JsValue child = rt.ListGet(at, 0);
            JsValue handler = rt.ListGet(at, rejected ? 2u : 1u);
            EnqueueReaction(rt, child, handler, v, rejected);
            r = rt.ListGet(at, 3);
        }
        rt.SetHidden(p, 2, JsValue.Undefined);
        rt.SetHidden(p, 3, JsValue.Undefined);
    }

    private static void EnqueueReaction(JsRuntime rt, JsValue child, JsValue f, JsValue x, bool rejected)
    {
        rt.Jobs.Push(new Job
        {
            Kind = JOB_THEN,
            A = child,
            B = f,
            C = x,
            D = JsValue.Bool(rejected),
            Realm = rt.Realm
        });
    }

    internal static void MarkPromiseHandled(JsRuntime rt, JsValue p)
    {
        if (rt.ClassOf(p) != CLASS_PROMISE) return;
        ulong state = rt.Hidden(p, 0).Bits;
        if (state == 2 && rt.Hidden(p, 4) != JsValue.True)
        {
            for (int i = 0; i < rt.Unhandled.Count; i++)
            {
                if (rt.Unhandled.Items[i] == p)
                {
                    int last = rt.Unhandled.Count - 1;
                    for (int j = i; j < last; j++) rt.Unhandled.Items[j] = rt.Unhandled.Items[j + 1];
                    rt.Unhandled.Truncate(last);
                    break;
                }
            }
        }
        rt.SetHidden(p, 4, JsValue.True);
    }

    internal static bool PromiseObserved(JsRuntime rt, JsValue promise) =>
        rt.ClassOf(promise) != CLASS_PROMISE || rt.Hidden(promise, 4) == JsValue.True;

    internal static JsValue ThenPromise(JsRuntime rt, JsValue p, JsValue ok, JsValue err)
    {
        JsValue child = NewPromise(rt);
        if (rt.ClassOf(p) != CLASS_PROMISE)
        {
            JsValue e = rt.NewError(P_TYPE_ERROR, "Not a promise");
            RejectPromise(rt, child, e);
            return child;
        }
        React(rt, p, ok, err, child);
        return child;
    }

    internal static void React(JsRuntime rt, JsValue p, JsValue ok, JsValue err, JsValue child)
    {
        ulong state = rt.Hidden(p, 0).Bits;
        MarkPromiseHandled(rt, p);
        if (state != 0)
        {
            JsValue x = rt.Hidden(p, 1);
            EnqueueReaction(rt, child, state == 1 ? ok : err, x, state == 2);
        }
        else
        {
            uint r = rt.NewList(4);
            rt.ListSet(r, 0, child);
            rt.ListSet(r, 1, ok);
            rt.ListSet(r, 2, err);
            JsValue tail = rt.Hidden(p, 3);
            if (tail.IsCell) rt.ListSet(tail.Ix, 3, JsValue.Cell(r));
            else rt.SetHidden(p, 2, JsValue.Cell(r));
            rt.SetHidden(p, 3, JsValue.Cell(r));
        }
    }

    internal static void Enqueue(JsRuntime rt, JsValue f)
    {
        rt.Jobs.Push(new Job
        {
            Kind = JOB_CALL,
            A = f,
            B = JsValue.Undefined,
            C = JsValue.Undefined,
            D = JsValue.Undefined,
            Realm = rt.Realm
        });
    }

    internal static bool DrainJobs(JsRuntime rt)
    {
        while (rt.NextJob < (ulong)rt.Jobs.Count)
        {
            rt.Safepoint();
            if (!rt.Poll()) return false;
            int i = (int)rt.NextJob;
            Job j = rt.Jobs.Items[i];
            rt.NextJob++;
            if (rt.CountJobs)
            {
                if (j.Kind == JOB_THEN) rt.JobThen++;
                else if (j.Kind == JOB_ASSIMILATE) rt.JobAssimilate++;
                else if (j.Kind == JOB_CALL) rt.JobCall++;
            }
            uint oldRealm = rt.Realm;
            rt.Realm = j.Realm;
            bool ok = RunJob(rt, j);
            rt.Realm = oldRealm;
            rt.Jobs.Items[i] = new Job
            {
                Kind = 0,
                A = JsValue.Undefined,
                B = JsValue.Undefined,
                C = JsValue.Undefined,
                D = JsValue.Undefined,
                Realm = 0
            };
            if (!ok) return false;

            if (rt.NextJob >= 128 && rt.NextJob >= (ulong)rt.Jobs.Count - rt.NextJob)
            {
                int count = rt.Jobs.Count - (int)rt.NextJob;
                for (int k = 0; k < count; k++)
                    rt.Jobs.Items[k] = rt.Jobs.Items[(int)rt.NextJob + k];
                rt.Jobs.Truncate(count);
                rt.NextJob = 0;
            }
        }
        rt.NextJob = 0;
        rt.Jobs.Clear();
        rt.Kept.Clear();
        return rt.Poll();
    }

    private static bool RunJob(JsRuntime rt, Job j)
    {
        if (j.Kind == JOB_CALL)
            return !rt.CallOpen(j.A, JsValue.Undefined, ReadOnlySpan<JsValue>.Empty).IsEmpty;
        if (j.Kind == JOB_ASSIMILATE)
        {
            RunExecutor(rt, j.A, j.C, j.B);
            return true;
        }
        if (rt.ClassOf(j.A) == CLASS_GENERATOR)
            return ResumeAsyncHook is null || ResumeAsyncHook(rt, j.A, j.C, j.D == JsValue.True);
        if (rt.IsState(j.A, STATE_CAPABILITY))
        {
            JsValue v = j.C;
            bool rejected = j.D == JsValue.True;
            if (rt.IsCallable(j.B))
            {
                rejected = false;
                v = rt.CallOpen(j.B, JsValue.Undefined, [j.C]);
                if (v.IsEmpty)
                {
                    rejected = true;
                    v = rt.Exc;
                    rt.ClearException();
                }
            }
            JsValue fn = rt.Hidden(j.A, rejected ? 3u : 2u);
            return !rt.Call(fn, JsValue.Undefined, [v]).IsEmpty;
        }
        if (!rt.IsCallable(j.B))
        {
            if (j.D == JsValue.True) RejectPromise(rt, j.A, j.C);
            else ResolvePromise(rt, j.A, j.C);
            return true;
        }
        JsValue result = rt.CallOpen(j.B, JsValue.Undefined, [j.C]);
        if (result.IsEmpty)
        {
            JsValue err = rt.Exc;
            rt.ClearException();
            RejectPromise(rt, j.A, err);
            return true;
        }
        ResolvePromise(rt, j.A, result);
        return true;
    }

    private static void RunExecutor(JsRuntime rt, JsValue p, JsValue executor, JsValue receiver)
    {
        uint gate = rt.NewList(1);
        rt.ListSet(gate, 0, p);
        uint m = rt.PromiseMod;
        JsValue yes = rt.NewNativeWith(m, 1, "", 1, [JsValue.Cell(gate)]);
        JsValue no = rt.NewNativeWith(m, 2, "", 1, [JsValue.Cell(gate)]);
        JsValue r = rt.Call(executor, receiver, [yes, no]);
        if (r.IsEmpty)
        {
            JsValue err = rt.Exc;
            rt.ClearException();
            if (rt.ListGet(gate, 0) == p)
            {
                rt.ListSet(gate, 0, JsValue.Empty);
                Settle(rt, p, err, true);
            }
        }
    }

    // ============================================================================================
    // Promise Dispatch & Combinators
    // ============================================================================================

    private static bool PromiseDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = PromiseCall(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static JsValue PromiseCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue arg = rt.Arg(a, 0);
        JsValue thisVal = rt.This(a);
        switch (id)
        {
            case 0: // new Promise(executor)
                {
                    if (rt.NewTarget.IsUndefined || !rt.IsCallable(arg))
                        return rt.TypeErrorVal("Invalid Promise constructor call");
                    JsValue proto = rt.ProtoFromNewTarget(P_PROMISE);
                    if (proto.IsEmpty) return JsValue.Empty;
                    JsValue p = NewPromise(rt);
                    if (proto != rt.Proto(P_PROMISE)) rt.ChangeProto(p.Ix, proto.Ix);
                    rt.SetHidden(p, 5, JsValue.True);
                    RunExecutor(rt, p, arg, JsValue.Undefined);
                    return p;
                }
            case 1:
            case 2:
                {
                    uint at = rt.Hidden(rt.Callee(a), 2).Ix;
                    JsValue p = rt.ListGet(at, 0);
                    if (p.IsObject)
                    {
                        rt.ListSet(at, 0, JsValue.Empty);
                        if (id == 1) ResolveValue(rt, p, arg);
                        else Settle(rt, p, arg, true);
                    }
                    return JsValue.Undefined;
                }
            case 3: // then
                {
                    if (rt.ClassOf(thisVal) != CLASS_PROMISE) return rt.TypeErrorVal("Invalid Promise receiver");
                    JsValue ctor = PromiseSpecies(rt, thisVal);
                    if (ctor.IsEmpty) return JsValue.Empty;
                    JsValue err = rt.Arg(a, 1);
                    if (ctor == rt.Proto(F_PROMISE)) return ThenPromise(rt, thisVal, arg, err);
                    JsValue cap = NewCapability(rt, ctor);
                    if (cap.IsEmpty) return JsValue.Empty;
                    React(rt, thisVal, arg, err, cap);
                    return rt.Hidden(cap, 1);
                }
            case 4: // catch
                return rt.Invoke(thisVal, Sym.THEN, [JsValue.Undefined, arg]);
            case 5: // Promise.resolve
                return PromiseResolve(rt, thisVal, arg);
            case 6:
            case 7:
            case 8:
            case 9:
            case 10:
            case 11:
            case 12:
            case 22:
            case 23:
                return PromiseStatic(rt, thisVal, id, a);
            case 13: // @@species
                return thisVal;
            case 14: // finally
                return PromiseFinally(rt, thisVal, arg);
            case 15: // capability executor
                {
                    JsValue cap = rt.Hidden(rt.Callee(a), 2);
                    if (!rt.Hidden(cap, 2).IsUndefined || !rt.Hidden(cap, 3).IsUndefined)
                        return rt.TypeErrorVal("Promise executor already called");
                    rt.SetHidden(cap, 2, arg);
                    rt.SetHidden(cap, 3, rt.Arg(a, 1));
                    return JsValue.Undefined;
                }
            case 16:
            case 17: // finally wrappers
                {
                    JsValue f = rt.Callee(a);
                    JsValue cb = rt.Hidden(f, 2);
                    JsValue ctor = rt.Hidden(f, 3);
                    JsValue value = rt.Call(cb, JsValue.Undefined, ReadOnlySpan<JsValue>.Empty);
                    if (value.IsEmpty) return JsValue.Empty;
                    JsValue p = PromiseResolve(rt, ctor, value);
                    if (p.IsEmpty) return JsValue.Empty;
                    JsValue done = rt.NewNativeWith(rt.PromiseMod, id + 2, "", 0, [arg]);
                    return rt.Invoke(p, Sym.THEN, [done]);
                }
            case 18:
                return rt.Hidden(rt.Callee(a), 2);
            case 19:
                return rt.FailVal(rt.Hidden(rt.Callee(a), 2));
            default:
                return PromiseElement(rt, a, id == 21);
        }
    }

    private static JsValue PromiseSpecies(JsRuntime rt, JsValue promise)
    {
        JsValue c = rt.Get(promise, Sym.CONSTRUCTOR);
        if (c.IsEmpty) return JsValue.Empty;
        if (c.IsUndefined) return rt.Proto(F_PROMISE);
        if (!c.IsObject) return rt.TypeErrorVal("Invalid Promise constructor");
        JsValue species = rt.Get(c, Sym.AT_SPECIES);
        if (species.IsEmpty) return JsValue.Empty;
        if (species.IsNullish) return rt.Proto(F_PROMISE);
        if (!rt.IsConstructor(species)) return rt.TypeErrorVal("Invalid Promise species");
        return species;
    }

    private static JsValue NewCapability(JsRuntime rt, JsValue ctor)
    {
        if (!rt.IsConstructor(ctor)) return rt.TypeErrorVal("Not a constructor");
        JsValue cap = rt.NewStateObject(JsValue.Null, STATE_CAPABILITY, [JsValue.Undefined, JsValue.Undefined, JsValue.Undefined]);
        JsValue executor = rt.NewNativeWith(rt.PromiseMod, 15, "", 2, [cap]);
        JsValue p = rt.Construct(ctor, [executor]);
        if (p.IsEmpty) return JsValue.Empty;
        if (!rt.IsCallable(rt.Hidden(cap, 2)) || !rt.IsCallable(rt.Hidden(cap, 3)))
            return rt.TypeErrorVal("Promise executor did not provide resolving functions");
        rt.SetHidden(cap, 1, p);
        return cap;
    }

    private static JsValue PromiseResolve(JsRuntime rt, JsValue c, JsValue v)
    {
        if (!c.IsObject) return rt.TypeErrorVal("Invalid Promise constructor");
        if (c == rt.Proto(F_PROMISE)) return PromiseOf(rt, v);
        if (rt.ClassOf(v) == CLASS_PROMISE)
        {
            JsValue vc = rt.Get(v, Sym.CONSTRUCTOR);
            if (vc.IsEmpty) return JsValue.Empty;
            if (vc == c) return v;
        }
        JsValue cap = NewCapability(rt, c);
        if (cap.IsEmpty) return JsValue.Empty;
        if (rt.Call(rt.Hidden(cap, 2), JsValue.Undefined, [v]).IsEmpty) return JsValue.Empty;
        return rt.Hidden(cap, 1);
    }

    private static JsValue PromiseFinally(JsRuntime rt, JsValue thisVal, JsValue cb)
    {
        if (!thisVal.IsObject) return rt.TypeErrorVal("Invalid finally receiver");
        JsValue ctor = PromiseSpecies(rt, thisVal);
        if (ctor.IsEmpty) return JsValue.Empty;
        if (!rt.IsCallable(cb)) return rt.Invoke(thisVal, Sym.THEN, [cb, cb]);
        uint m = rt.PromiseMod;
        JsValue yes = rt.NewNativeWith(m, 16, "", 1, [cb, ctor]);
        JsValue no = rt.NewNativeWith(m, 17, "", 1, [cb, ctor]);
        return rt.Invoke(thisVal, Sym.THEN, [yes, no]);
    }

    private static JsValue PromiseStatic(JsRuntime rt, JsValue c, uint id, JsArgs a)
    {
        JsValue x = rt.Arg(a, 0);
        if (id == 12) // Promise.try
        {
            if (!c.IsObject) return rt.TypeErrorVal("Invalid Promise receiver");
            int extra = a.Argc > 1 ? (int)(a.Argc - 1) : 0;
            JsValue[] args = extra > 0 ? new JsValue[extra] : Array.Empty<JsValue>();
            for (int i = 0; i < extra; i++) args[i] = rt.Arg(a, (uint)i + 1);
            JsValue v = rt.Call(x, JsValue.Undefined, args);
            if (v.IsEmpty)
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                JsValue capErr = NewCapability(rt, c);
                if (capErr.IsEmpty) return JsValue.Empty;
                if (rt.Call(rt.Hidden(capErr, 3), JsValue.Undefined, [err]).IsEmpty) return JsValue.Empty;
                return rt.Hidden(capErr, 1);
            }
            return PromiseResolve(rt, c, v);
        }

        JsValue cap = NewCapability(rt, c);
        if (cap.IsEmpty) return JsValue.Empty;
        JsValue p = rt.Hidden(cap, 1);
        JsValue yes = rt.Hidden(cap, 2);
        JsValue no = rt.Hidden(cap, 3);
        if (id == 11) // Promise.withResolvers
        {
            JsValue o = rt.NewObject();
            rt.Define(o, Sym.PROMISE, p);
            rt.Define(o, Sym.RESOLVE, yes);
            rt.Define(o, Sym.REJECT, no);
            return o;
        }
        if (id == 6) // Promise.reject
        {
            if (rt.Call(no, JsValue.Undefined, [x]).IsEmpty) return JsValue.Empty;
        }
        else if (!Combine(rt, c, id, cap, x))
        {
            JsValue err = rt.Exc;
            rt.ClearException();
            if (rt.Call(no, JsValue.Undefined, [err]).IsEmpty) return JsValue.Empty;
        }
        return p;
    }

    private static bool Combine(JsRuntime rt, JsValue ctor, uint id, JsValue cap, JsValue src)
    {
        JsValue resolve = rt.Get(ctor, Sym.RESOLVE);
        if (resolve.IsEmpty) return false;
        if (!rt.IsCallable(resolve)) return rt.TypeError("Promise resolve is not callable");

        bool keyed = id == 22 || id == 23;
        uint shared = rt.NewList(4);
        JsValue values = keyed
            ? rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0)
            : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        rt.ListSet(shared, 0, cap);
        rt.ListSet(shared, 1, values);
        rt.ListSet(shared, 2, JsValue.Raw(1));
        uint mode = id == 22 ? 7u : id == 23 ? 10u : id;
        rt.ListSet(shared, 3, JsValue.Raw(mode));

        if (keyed)
        {
            if (!src.IsObject) return rt.TypeError("Expected promise dictionary");
            if (!rt.OwnKeys(src.Ix, out ArenaVec<JsKey> keys)) return false;
            for (int i = 0; i < keys.Count; i++)
            {
                JsKey k = keys.Items[i];
                if (!rt.GetOwn(src.Ix, k, out Desc? d)) return false;
                if (!d.HasValue || (d.Value.Flags & ENUMERABLE) == 0) continue;
                JsValue v = rt.Get(src, k);
                if (v.IsEmpty) return false;
                if (!CombineOne(rt, shared, resolve, ctor, v, k)) return false;
            }
        }
        else
        {
            if (!rt.Iterate(src, out JsIter it)) return false;
            while (true)
            {
                if (!rt.Step(it, out JsValue x, out bool done)) return false;
                if (done) break;
                uint index = rt.ArrayLen(values.Ix);
                if (!CombineOne(rt, shared, resolve, ctor, x, JsKey.Index(index)))
                {
                    IteratorBuiltins.CloseAfterThrow(rt, it);
                    return false;
                }
            }
        }
        if (id != 8)
            return !ElementDone(rt, shared).IsEmpty;
        return true;
    }

    private static bool CombineOne(JsRuntime rt, uint shared, JsValue resolve, JsValue ctor, JsValue x, JsKey key)
    {
        JsValue cap = rt.ListGet(shared, 0);
        uint id = rt.ListGet(shared, 3).Ix;
        JsValue p = rt.Call(resolve, ctor, [x]);
        if (p.IsEmpty) return false;
        JsValue ok = rt.Hidden(cap, 2);
        JsValue err = rt.Hidden(cap, 3);
        if (id != 8)
        {
            JsValue values = rt.ListGet(shared, 1);
            rt.Define(values, key, JsValue.Undefined);
            uint gate = rt.NewList(1);
            rt.ListSet(gate, 0, JsValue.Cell(shared));
            JsValue keyVal = new JsValue(key.Bits);
            uint m = rt.PromiseMod;
            if (id != 9) ok = rt.NewNativeWith(m, 20, "", 1, [JsValue.Cell(gate), keyVal]);
            if (id != 7) err = rt.NewNativeWith(m, 21, "", 1, [JsValue.Cell(gate), keyVal]);
            rt.ListSet(shared, 2, JsValue.Raw(rt.ListGet(shared, 2).Bits + 1));
        }
        return !rt.Invoke(p, Sym.THEN, [ok, err]).IsEmpty;
    }

    private static JsValue PromiseElement(JsRuntime rt, JsArgs a, bool rejected)
    {
        JsValue f = rt.Callee(a);
        uint gate = rt.Hidden(f, 2).Ix;
        JsValue record = rt.ListGet(gate, 0);
        if (!record.IsCell) return JsValue.Undefined;
        rt.ListSet(gate, 0, JsValue.Empty);
        uint shared = record.Ix;
        var key = new JsKey(rt.Hidden(f, 3).Bits);
        JsValue values = rt.ListGet(shared, 1);
        JsValue item = rt.Arg(a, 0);
        if (rt.ListGet(shared, 3).Ix == 10)
        {
            JsValue o = rt.NewObject();
            JsValue status = rt.Str(rejected ? "rejected" : "fulfilled");
            rt.Define(o, Sym.STATUS, status);
            rt.Define(o, rejected ? Sym.REASON : Sym.VALUE, item);
            item = o;
        }
        rt.Define(values, key, item);
        return ElementDone(rt, shared);
    }

    private static JsValue ElementDone(JsRuntime rt, uint shared)
    {
        ulong remaining = rt.ListGet(shared, 2).Bits - 1;
        rt.ListSet(shared, 2, JsValue.Raw(remaining));
        if (remaining != 0) return JsValue.Undefined;
        JsValue cap = rt.ListGet(shared, 0);
        JsValue values = rt.ListGet(shared, 1);
        if (rt.ListGet(shared, 3).Ix == 9)
        {
            JsValue e = rt.NewError(P_AGGREGATE_ERROR, "All promises were rejected");
            rt.DefineFlags(e, Sym.ERRORS, values, HIDDEN);
            return rt.Call(rt.Hidden(cap, 3), JsValue.Undefined, [e]);
        }
        return rt.Call(rt.Hidden(cap, 2), JsValue.Undefined, [values]);
    }
}
