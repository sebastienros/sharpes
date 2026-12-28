using System.Runtime.CompilerServices;
using SharpES.Ast;
using SharpES.Builtins;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Direct zero-overhead integration layer connecting Core, Parser, VM, and Built-ins
/// on <see cref="JsRuntime"/>.
/// </summary>
public sealed partial class JsRuntime
{
    #region Built-ins & Realm Initialization

    internal bool CoreDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        if (id == 0)
        {
            rt.Ret = JsValue.Undefined;
            return true;
        }
        JsValue res = FundamentalsBuiltins.ErrorBuiltin(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    internal void InitCoreIntrinsics(uint coreMod)
    {
        WireVmHooks();
        InstallClass();
        FundamentalsBuiltins.Install(this);
        NumbersBuiltins.Install(this);
        StringsBuiltins.Install(this);
        RegExpBuiltins.Install(this);
        IteratorBuiltins.Install(this);
        InstallGenerators();
        ArrayBuiltins.Install(this);
        TypedArrayBuiltins.Install(this);

        JsValue arrayToString = Get(Proto(P_ARRAY), Sym.TO_STRING);
        if (!arrayToString.IsEmpty)
            DefineFlags(Proto(P_TYPED_ARRAY), Sym.TO_STRING, arrayToString, HIDDEN);

        PromiseBuiltins.Install(this);
        PromiseBuiltins.ResumeAsyncHook = static (rt, g, x, rejected) => rt.ResumeAsync(g, x, rejected);
        CollectionsBuiltins.Install(this);
        ProxyBuiltins.Install(this);
        JsonBuiltins.Install(this);
        DateBuiltins.Install(this);
    }

    internal void FindQuick() => VmFindQuick();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte QuickNumber(JsValue f)
    {
        ulong raw = Heap.Items[(int)(f.Ix + 2)];
        uint m = (uint)(raw & 4095UL);
        uint id = (uint)((raw >> 12) & 65535UL);
        if (m < 32 && id < 128 && Quick.Length >= 4096)
            return Quick[(m << 7) | id];
        return 0;
    }

    #endregion

    #region VM Call & Closure Direct Dispatch

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Call(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args) =>
        VmCall(f, thisVal, args);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Construct(JsValue ctor, ReadOnlySpan<JsValue> args, JsValue newTarget = default)
    {
        if (!IsConstructor(ctor))
            return TypeErrorVal("Not a constructor");
        if (newTarget.Bits == 0) newTarget = ctor;
        return VmApply(ctor, JsValue.Undefined, args, newTarget);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue ProtoFromNewTarget(uint fallback) => VmProtoFromNewTarget(fallback);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UnlazyClosure(JsValue f) => VmUnlazyClosure(f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CaptureStack(JsValue errorObj) => VmCaptureStack(errorObj);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue SloppyCaller(JsValue receiver) => VmSloppyCaller(receiver);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue SloppyArguments(JsValue receiver) => VmSloppyArguments(receiver);

    #endregion

    #region Proxy Direct Dispatch

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyVisible(JsKey key) => !key.IsSymbol || (Heap.Items[(int)key.Ix] & HF_PRIVATE) == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyOwn(uint o, JsKey key, out Desc? result) =>
        ProxyBuiltins.ProxyOwn(this, o, key, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue ProxyAccess(uint o, JsKey key, JsValue receiver, JsValue setVal) =>
        ProxyBuiltins.ProxyAccess(this, o, key, receiver, setVal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyHasDelete(uint o, JsKey key, bool isDelete, out bool result) =>
        ProxyBuiltins.ProxyHasDelete(this, o, key, isDelete, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyDefine(uint o, JsKey key, Desc d, out bool ok) =>
        ProxyBuiltins.ProxyDefine(this, o, key, d, out ok);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyKeys(uint o, out ArenaVec<JsKey> keys) =>
        ProxyBuiltins.ProxyKeys(this, o, out keys);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue ProxyProto(uint o, JsValue setProto) =>
        ProxyBuiltins.ProxyProto(this, o, setProto);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ProxyExtensible(uint o, bool prevent, out bool result) =>
        ProxyBuiltins.ProxyExtensible(this, o, prevent, out result);

    #endregion

    #region TypedArray Direct Dispatch

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TypedIndex(JsKey key, out ulong index) =>
        TypedArrayBuiltins.TypedIndex(this, key, out index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue TypedRead(JsValue o, ulong index) =>
        TypedArrayBuiltins.TypedRead(this, o, index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TypedWrite(JsValue o, ulong index, JsValue v) =>
        TypedArrayBuiltins.TypedWrite(this, o, index, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TypedDefine(JsValue o, ulong index, Desc d, out bool ok) =>
        TypedArrayBuiltins.TypedDefine(this, o, index, d, out ok);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong TypedLength(JsValue o) =>
        TypedArrayBuiltins.TypedLength(this, o);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ImmutableView(JsValue o) =>
        TypedArrayBuiltins.ImmutableView(this, o);

    #endregion

    #region Module Stubs

    internal bool ModuleGet(uint o, JsKey key, out Desc? result)
    {
        result = null;
        return true;
    }

    internal bool ModuleHas(uint o, JsKey key, out bool result)
    {
        result = false;
        return true;
    }

    internal bool ModuleKeys(uint o, out ArenaVec<JsKey> keys)
    {
        keys = ArenaVec<JsKey>.Empty;
        return true;
    }

    #endregion

    #region GC Finalizer & Syntax Shedding Direct Dispatch

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ClearWeakRef(uint o) => CollectionsBuiltins.ClearWeakRef(this, o);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong ShedSyntaxProgram(AstProgram tree) => ShedSyntaxViaParser(tree);

    #endregion
}
