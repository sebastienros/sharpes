using System.Diagnostics;
using System.Runtime.CompilerServices;
using SharpES.Ast;
using SharpES.Builtins;
using SharpES.Parser;
using static SharpES.Constants;

namespace SharpES;

/// <summary>An iterator record: object + cached next method.</summary>
public struct JsIter
{
    public JsValue Object;
    public JsValue Next;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsIter(JsValue obj, JsValue next)
    {
        Object = obj;
        Next = next;
    }
}

public sealed partial class JsRuntime
{
    /// <summary>Per-runtime RegExp cache state owned by RegExpBuiltins (backed by Regine).</summary>
    internal object? RegExpCacheState;

    /// <summary>Per-runtime tiered JIT state owned by MicroJitTier.</summary>
    internal object? JitState;

    // Kept for backwards compatibility with unit tests / optional overrides; hot paths bypass delegates.
    internal Func<JsRuntime, JsValue, JsValue, JsValue[], JsValue, JsValue>? ApplyHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue>? RegexpLiteralHook;
    internal Func<JsRuntime, JsValue, (bool Ok, bool IsRe)>? IsRegExpHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue>? NewRegExpHook;
    internal Func<JsRuntime, JsValue, (bool Ok, JsIter Iter)>? IterateHook;
    internal Func<JsRuntime, JsIter, (bool Ok, JsValue Val, bool Done)>? StepHook;
    internal Func<JsRuntime, JsIter, bool>? CloseIterHook;
    internal Func<JsRuntime, JsValue, (bool Ok, JsIter Iter)>? AsyncIterateHook;
    internal Func<JsRuntime, JsValue, JsIter, bool>? AppendRestHook;
    internal Func<JsRuntime, JsIter, uint>? PlainIteratorHook;
    internal Func<JsRuntime, JsValue>? NewPromiseHook;
    internal Action<JsRuntime, JsValue, JsValue>? ResolvePromiseHook;
    internal Action<JsRuntime, JsValue, JsValue>? RejectPromiseHook;
    internal Action<JsRuntime, JsValue, JsValue, JsValue>? ThenPromiseHook;
    internal Func<JsRuntime, JsValue, JsValue>? PromiseOfHook;
    internal Func<JsRuntime, bool>? DrainJobsHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue>? SuppressDisposalHook;
    internal Func<JsRuntime, uint, uint, JsValue>? TypedGetQuickHook;
    internal Func<JsRuntime, uint, uint, JsValue, bool>? TypedSetQuickHook;
    internal Func<JsRuntime, uint, JsValue, JsValue>? TypedLengthQuickHook;
    internal Func<JsRuntime, byte[], JsValue, JsValue, ParseOptions, FuncKind?, JsValue>? EvaluateStringHook;
    internal Func<JsRuntime, uint, JsArgs, JsValue>? DynamicFunctionHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue>? StackTextHook;
    internal Func<JsRuntime, uint, JsValue>? ClassSourceHook;
    internal Func<JsRuntime, JsValue, (uint Unit, uint ClassIndex)?>? DefaultClassHook;
    internal Func<JsRuntime, uint, uint, JsValue>? UnitNameHook;
    internal Func<JsRuntime, uint, uint, JsKey>? UnitKeyHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue>? IndexFastHook;
    internal Func<JsRuntime, JsValue, JsValue, JsValue, bool>? SetIndexFastHook;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue IterResult(JsValue value, bool done)
    {
        JsValue o = NewObject();
        Define(o, Sym.VALUE, value);
        Define(o, Sym.DONE, JsValue.Bool(done));
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue CallOpen(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args) =>
        VmCallOpen(f, thisVal, args);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue CallRooted(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args) =>
        VmCallRooted(f, thisVal, args);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue ApplyHere(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args, JsValue target) =>
        VmApply(f, thisVal, args, target);

    public bool Poll()
    {
        ulong limit = Asked ? ReadHeap : HeapLimit;
        if ((OutOfMemory && !Asked) || LiveBytes + Debt > limit)
        {
            Terminated = true;
            return RangeError("JavaScript heap limit exceeded");
        }
        if (Terminated || (DeadlineTicks != 0 && Stopwatch.GetTimestamp() >= DeadlineTicks))
        {
            Terminated = true;
            return RangeError("Script execution timed out");
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Tick()
    {
        Fuel -= 4;
        if (Fuel <= 0 || Terminated || OutOfMemory || LiveBytes + Debt > HeapLimit)
        {
            if (!Poll()) return false;
            Refuel();
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue RegexpLiteral(JsValue pattern, JsValue flags) =>
        RegExpBuiltins.CreateLiteral(this, pattern, flags);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsRegExp(JsValue v, out bool result) =>
        RegExpBuiltins.IsRegExp(this, v, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue NewRegExp(JsValue pattern, JsValue flags) =>
        RegExpBuiltins.NewRegExp(this, pattern, flags);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Iterate(JsValue v, out JsIter iter) =>
        IteratorBuiltins.Iterate(this, v, out iter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Step(JsIter iter, out JsValue value, out bool done) =>
        IteratorBuiltins.Step(this, iter, out value, out done);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CloseIter(JsIter iter) =>
        IteratorBuiltins.CloseIter(this, iter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AsyncIterate(JsValue v, out JsIter iter) =>
        IteratorBuiltins.AsyncIterate(this, v, out iter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AppendRest(JsValue arr, JsIter iter) =>
        IteratorBuiltins.AppendRest(this, arr, iter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint PlainIterator(JsIter iter) =>
        IteratorBuiltins.PlainIterator(this, iter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue NewPromise() => PromiseBuiltins.NewPromise(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResolvePromise(JsValue p, JsValue v) => PromiseBuiltins.ResolvePromise(this, p, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RejectPromise(JsValue p, JsValue v) => PromiseBuiltins.RejectPromise(this, p, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThenPromise(JsValue p, JsValue onOk, JsValue onErr) => PromiseBuiltins.ThenPromise(this, p, onOk, onErr);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue PromiseOf(JsValue v) => PromiseBuiltins.PromiseOf(this, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool DrainJobs() => PromiseBuiltins.DrainJobs(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue SuppressDisposal(JsValue err, JsValue previous) =>
        FundamentalsBuiltins.SuppressDisposal(this, err, previous);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue TypedGetQuick(uint o, uint index) =>
        TypedArrayBuiltins.TypedGetQuick(this, o, index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TypedSetQuick(uint o, uint index, JsValue v) =>
        TypedArrayBuiltins.TypedSetQuick(this, o, index, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue TypedLengthQuick(uint site, JsValue o) =>
        TypedArrayBuiltins.TypedLengthQuick(this, site, o);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue EvaluateString(ReadOnlySpan<byte> source, JsValue env, JsValue receiver, ParseOptions options, FuncKind? within = null) =>
        VmEvaluateString(source, env, receiver, options, within);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue DynamicFunction(uint protoKind, JsArgs a) =>
        VmDynamicFunction(protoKind, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue IndexFast(JsValue obj, JsValue key) =>
        VmIndexFast(obj, key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SetIndexFast(JsValue obj, JsValue key, JsValue v) =>
        VmSetIndexFast(obj, key, v);

    public JsValue DefaultPrototype(JsValue target, uint fallback)
    {
        if (!TargetRealm(target, out uint r)) return JsValue.Empty;
        return Intrinsics.Items[(int)(r * INTRINSICS + fallback)];
    }

    public bool TargetRealm(JsValue target, out uint realm)
    {
        JsValue v = target;
        while (ClassOf(v) == CLASS_BOUND || ClassOf(v) == CLASS_PROXY)
        {
            v = Hidden(v, 0);
            if (v.IsNull)
            {
                realm = 0;
                return TypeError("Revoked new.target");
            }
        }
        byte cls = ClassOf(v);
        if (cls == CLASS_NATIVE)
        {
            realm = (uint)(Hidden(v, 0).Bits >> 40);
            return true;
        }
        if (cls == CLASS_FUNCTION)
        {
            realm = Units[(int)Funcs[(int)Hidden(v, 0).Ix].Unit].Realm;
            return true;
        }
        realm = Realm;
        return true;
    }

    public string Describe(JsValue v)
    {
        if (!Terminated)
        {
            JsValue savedExc = Exc;
            Exc = JsValue.Empty;
            if (ToText(v, out string s))
            {
                Exc = savedExc;
                return s;
            }
            Exc = savedExc;
        }
        if (ClassOf(v) == CLASS_ERROR)
        {
            JsValue savedExc = Exc;
            Exc = JsValue.Empty;
            if (GetOwn(v.Ix, Sym.MESSAGE, out Desc? d) && d is { } desc && desc.Value.IsString)
            {
                string msg = ToUtf8(desc.Value);
                Exc = savedExc;
                return $"RangeError: {msg}";
            }
            Exc = savedExc;
        }
        return "<unprintable exception>";
    }

    public string FormatUncaught(JsValue v)
    {
        if (Terminated)
        {
            JsValue saved = ClassOf(v) == CLASS_ERROR ? Hidden(v, 0) : JsValue.Undefined;
            return saved.IsString ? ToUtf8(saved) : Describe(v);
        }
        if (v.IsObject)
        {
            JsValue savedExc = Exc;
            Exc = JsValue.Empty;
            JsValue s = Get(v, Sym.STACK);
            Exc = savedExc;
            if (!s.IsEmpty && s.IsString) return ToUtf8(s);
        }
        return Describe(v);
    }

    public bool SpeciesConstructor(JsValue o, uint defaultCtorIntrinsic, out JsValue ctor)
    {
        JsValue c = Get(o, Sym.CONSTRUCTOR);
        if (c.IsEmpty) { ctor = JsValue.Empty; return false; }
        if (c.IsUndefined) { ctor = Proto(defaultCtorIntrinsic); return true; }
        if (!c.IsObject) { ctor = JsValue.Empty; return TypeError("Constructor is not an object"); }
        JsValue s = Get(c, Sym.AT_SPECIES);
        if (s.IsEmpty) { ctor = JsValue.Empty; return false; }
        if (s.IsNullish) { ctor = Proto(defaultCtorIntrinsic); return true; }
        if (!IsConstructor(s)) { ctor = JsValue.Empty; return TypeError("Species is not a constructor"); }
        ctor = s;
        return true;
    }

    /// <summary>Shed syntax hook wired directly to JsParser.Shed.</summary>
    internal ulong ShedSyntaxViaParser(AstProgram tree) => JsParser.Shed(tree);
}
