using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Async functions (`async`/`await`) and async generators (`async function*`, `for await`)
/// (direct port of blood-browser async.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal JsValue StartAsync()
    {
        JsValue g = NewObjectWith(JsValue.Null, CLASS_GENERATOR, 8);
        JsValue p = VmNewPromise();
        SetHidden(g, GEN_STATE, JsValue.Raw(GEN_S_RUNNING));
        SetHidden(g, GEN_PROMISE, p);
        return g;
    }

    internal bool AwaitInput(JsValue g, JsValue x)
    {
        if (!x.IsObject)
        {
            VmEnqueueReaction(g, JsValue.Undefined, x, false);
            return true;
        }
        NoGc++;
        try
        {
            JsValue p = VmPromiseOf(x);
            if (p.IsEmpty) return false;
            VmReactPromise(p, JsValue.Undefined, JsValue.Undefined, g);
            return true;
        }
        finally
        {
            NoGc--;
        }
    }

    internal bool ResumeAsync(JsValue g, JsValue x, bool rejected)
    {
        JsValue mode = rejected ? JsValue.False : JsValue.Undefined;
        if (Hidden(g, GEN_ASYNC).IsUndefined)
        {
            JsValue r = ResumeFrame(g, mode, x);
            return !r.IsEmpty;
        }
        if (Hidden(g, GEN_RETURNING) == JsValue.True)
        {
            SetHidden(g, GEN_RETURNING, JsValue.False);
            if (!rejected) mode = JsValue.True;
        }
        NoGc++;
        try
        {
            return DrainGenerator(g, true, mode, x);
        }
        finally
        {
            NoGc--;
        }
    }

    internal JsValue EnqueueGenerator(JsValue g, uint id, JsValue x)
    {
        JsValue p = VmNewPromise();
        if (ClassOf(g) != CLASS_GENERATOR || Hidden(g, GEN_ASYNC) != JsValue.True)
        {
            JsValue err = NewError(P_TYPE_ERROR, "Not an AsyncGenerator");
            VmRejectPromise(p, err);
            return p;
        }
        JsValue mode = id == 0 ? JsValue.Undefined : JsValue.Bool(id == 1);
        uint request = NewList(4);
        ListSet(request, 0, p);
        ListSet(request, 1, mode);
        ListSet(request, 2, x);
        JsValue tail = Hidden(g, GEN_TAIL);
        SetHidden(g, GEN_TAIL, JsValue.Cell(request));
        if (tail.IsCell)
        {
            ListSet(tail.Ix, 3, JsValue.Cell(request));
        }
        else
        {
            SetHidden(g, GEN_HEAD, JsValue.Cell(request));
            if (!DrainGenerator(g, false, JsValue.Undefined, JsValue.Undefined)) return JsValue.Empty;
        }
        return p;
    }

    internal bool DrainGenerator(JsValue g, bool resumed, JsValue mode, JsValue x)
    {
        JsValue sent = x;
        JsValue kind = mode;
        bool ready = resumed;
        while (Hidden(g, GEN_HEAD).IsCell)
        {
            if (!Poll()) return false;
            uint head = Hidden(g, GEN_HEAD).Ix;
            JsValue p = ListGet(head, 0);
            uint state = Hidden(g, GEN_STATE).Ix;
            if (!ready)
            {
                kind = ListGet(head, 1);
                sent = ListGet(head, 2);
                if (kind == JsValue.True)
                {
                    SetHidden(g, GEN_RETURNING, JsValue.True);
                    if (AwaitInput(g, sent)) return true;
                    JsValue err = Exc;
                    ClearException();
                    SetHidden(g, GEN_RETURNING, JsValue.False);
                    kind = JsValue.False;
                    sent = err;
                }
            }
            ready = false;
            JsValue result = JsValue.Undefined;
            bool error = false;
            if (state == GEN_S_DONE || (state == GEN_S_START && !kind.IsUndefined))
            {
                FinishGenerator(g);
                if (!kind.IsUndefined) result = sent;
                error = kind == JsValue.False;
            }
            else
            {
                result = ResumeFrame(g, kind, sent);
                if (result.IsEmpty)
                {
                    result = Exc;
                    ClearException();
                    error = true;
                }
                if (Hidden(g, GEN_STATE).Ix == GEN_S_AWAIT) return true;
            }
            if (error)
            {
                VmRejectPromise(p, result);
            }
            else
            {
                JsValue item = IterResult(result, Hidden(g, GEN_STATE).Ix == GEN_S_DONE);
                VmResolvePromise(p, item);
            }
            JsValue next = ListGet(head, 3);
            SetHidden(g, GEN_HEAD, next);
            if (!next.IsCell) SetHidden(g, GEN_TAIL, JsValue.Undefined);
        }
        return true;
    }

    internal JsValue AsyncDelegate(JsValue state, JsValue input, uint reg)
    {
        JsValue obj = Hidden(state, 1);
        JsValue mode = Stack.Items[(int)reg];
        Stack.Items[(int)(reg + 1)] = JsValue.Undefined;
        if (mode.IsUndefined) return VmCall(Hidden(state, 2), obj, [input]);
        JsValue f = VmGetMethod(obj, mode == JsValue.True ? Sym.RETURN : Sym.THROW);
        if (f.IsEmpty) return JsValue.Empty;
        if (!f.IsUndefined) return VmCall(f, obj, [input]);
        Stack.Items[(int)(reg + 1)] = mode;
        if (mode == JsValue.True) return input;
        JsValue close = VmGetMethod(obj, Sym.RETURN);
        if (close.IsEmpty) return JsValue.Empty;
        if (close.IsUndefined) return TypeErrorVal("Missing throw method");
        return VmCall(close, obj, ReadOnlySpan<JsValue>.Empty);
    }

    // -- Promise reaction & job-queue helpers (binary-compatible with promise.blood) --------------

    internal void VmEnqueueReaction(JsValue child, JsValue f, JsValue x, bool rejected)
    {
        Jobs.Push(new Job
        {
            Kind = JOB_THEN,
            A = child,
            B = f,
            C = x,
            D = JsValue.Bool(rejected),
            Realm = Realm
        });
    }

    /// <summary>
    /// Attach a continuation (either a Promise or a suspended async generator) to a Promise cell,
    /// matching promise.blood's exact 6-slot Promise layout.
    /// </summary>
    internal void VmReactPromise(JsValue p, JsValue ok, JsValue err, JsValue child)
    {
        ulong state = Hidden(p, 0).Bits;
        SetHidden(p, 4, JsValue.True); // mark handled
        if (state != 0)
        {
            JsValue x = Hidden(p, 1);
            VmEnqueueReaction(child, state == 1 ? ok : err, x, state == 2);
            return;
        }
        uint r = NewList(4);
        ListSet(r, 0, child);
        ListSet(r, 1, ok);
        ListSet(r, 2, err);
        JsValue tail = Hidden(p, 3);
        if (tail.IsCell) ListSet(tail.Ix, 3, JsValue.Cell(r));
        else SetHidden(p, 2, JsValue.Cell(r));
        SetHidden(p, 3, JsValue.Cell(r));
    }

    internal JsValue VmNewPromise()
    {
        if (NewPromiseHook is not null) return NewPromiseHook(this);
        JsValue v = NewObjectWith(Proto(P_PROMISE), CLASS_PROMISE, 6);
        SetHidden(v, 0, JsValue.Raw(0));
        return v;
    }

    internal JsValue VmPromiseOf(JsValue v)
    {
        if (PromiseOfHook is not null) return PromiseOfHook(this, v);
        if (ClassOf(v) == CLASS_PROMISE) return v;
        JsValue p = VmNewPromise();
        VmResolvePromise(p, v);
        return p;
    }

    internal void VmResolvePromise(JsValue p, JsValue v)
    {
        if (ResolvePromiseHook is not null)
        {
            ResolvePromiseHook(this, p, v);
            return;
        }
        if (ClassOf(p) != CLASS_PROMISE || Hidden(p, 5) == JsValue.True) return;
        SetHidden(p, 5, JsValue.True);
        if (p == v)
        {
            VmSettlePromise(p, NewError(P_TYPE_ERROR, "Chaining cycle detected for promise"), true);
            return;
        }
        if (v.IsObject)
        {
            JsValue then = VmGet(v, Sym.THEN);
            if (then.IsEmpty)
            {
                JsValue err = Exc;
                ClearException();
                VmSettlePromise(p, err, true);
                return;
            }
            if (IsCallable(then))
            {
                Jobs.Push(new Job { Kind = JOB_ASSIMILATE, A = p, B = v, C = then, D = JsValue.Undefined, Realm = Realm });
                return;
            }
        }
        VmSettlePromise(p, v, false);
    }

    internal void VmRejectPromise(JsValue p, JsValue v)
    {
        if (RejectPromiseHook is not null)
        {
            RejectPromiseHook(this, p, v);
            return;
        }
        if (ClassOf(p) != CLASS_PROMISE || Hidden(p, 5) == JsValue.True) return;
        SetHidden(p, 5, JsValue.True);
        VmSettlePromise(p, v, true);
    }

    private void VmSettlePromise(JsValue p, JsValue v, bool rejected)
    {
        if (Hidden(p, 0).Bits != 0) return;
        SetHidden(p, 0, JsValue.Raw(rejected ? 2UL : 1UL));
        SetHidden(p, 1, v);
        JsValue r = Hidden(p, 2);
        while (r.IsCell)
        {
            uint at = r.Ix;
            JsValue child = ListGet(at, 0);
            JsValue handler = ListGet(at, rejected ? 2u : 1u);
            VmEnqueueReaction(child, handler, v, rejected);
            r = ListGet(at, 3);
        }
        SetHidden(p, 2, JsValue.Undefined);
        SetHidden(p, 3, JsValue.Undefined);
    }

    internal bool VmDrainJobs()
    {
        if (DrainJobsHook is not null) return DrainJobsHook(this);
        while (NextJob < (ulong)Jobs.Count)
        {
            Safepoint();
            if (!Poll()) return false;
            int i = (int)NextJob;
            Job j = Jobs.Items[i];
            NextJob++;
            uint oldRealm = Realm;
            Realm = j.Realm;
            bool ok = VmRunJob(j);
            Realm = oldRealm;
            Jobs.Items[i] = new Job { Kind = 0, A = JsValue.Undefined, B = JsValue.Undefined, C = JsValue.Undefined, D = JsValue.Undefined, Realm = 0 };
            if (!ok) return false;
            if (NextJob >= 128 && NextJob >= (ulong)Jobs.Count - NextJob)
            {
                int count = Jobs.Count - (int)NextJob;
                for (int k = 0; k < count; k++) Jobs.Items[k] = Jobs.Items[(int)NextJob + k];
                Jobs.Truncate(count);
                NextJob = 0;
            }
        }
        NextJob = 0;
        Jobs.Clear();
        KeptClear();
        return Poll();
    }

    private bool VmRunJob(Job j)
    {
        if (j.Kind == JOB_CALL)
        {
            JsValue r = VmCallOpen(j.A, JsValue.Undefined, ReadOnlySpan<JsValue>.Empty);
            return !r.IsEmpty;
        }
        if (j.Kind == JOB_ASSIMILATE)
        {
            // Minimal fallback assimilation for standalone VM mode
            JsValue r = VmCall(j.C, j.B, ReadOnlySpan<JsValue>.Empty);
            if (r.IsEmpty)
            {
                JsValue err = Exc;
                ClearException();
                VmSettlePromise(j.A, err, true);
            }
            return true;
        }
        if (ClassOf(j.A) == CLASS_GENERATOR)
            return ResumeAsync(j.A, j.C, j.D == JsValue.True);
        if (!IsCallable(j.B))
        {
            if (j.D == JsValue.True) VmRejectPromise(j.A, j.C);
            else VmResolvePromise(j.A, j.C);
            return true;
        }
        JsValue res = VmCallOpen(j.B, JsValue.Undefined, [j.C]);
        if (res.IsEmpty)
        {
            JsValue err = Exc;
            ClearException();
            VmRejectPromise(j.A, err);
            return true;
        }
        VmResolvePromise(j.A, res);
        return true;
    }
}
