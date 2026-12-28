using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Ir;
using MicroJit.Runtime;
using SharpES.Ast;
using static SharpES.Constants;
using static SharpES.Jit.JitIrHelpers;

namespace SharpES.Jit;

/// <summary>
/// Optional, opt-out Tiered MicroJit compiler for SharpES (<see cref="RuntimeOptions.EnableJit"/>).
/// <para>
/// Tier 1A: Hot function compiler — self-recursive integer scalar functions (<c>fib</c>) compiled to
/// native ARM64/x64 <c>CallLocalI64</c> recursion, plus hot leaf/property/closure functions.
/// </para>
/// <para>
/// Tier 1B: On-Stack Replacement (OSR) hot loop compiler — compiles hot loop regions directly against
/// SharpES's flat arena heap (<c>BufferId(0)</c>) using a GC-rooted <c>KIND_RAW</c> register transfer
/// cell, unboxed <c>I32</c>/<c>F64</c> locals, monomorphic/4-way polymorphic shape guards, dense array
/// guards, inlined <c>Leaf</c>/<c>InlineExpr</c> calls, and exact instruction-level bailout resumption.
/// </para>
/// </summary>
internal sealed class MicroJitTier : IDisposable
{
    internal const int MaxRegSlots = 127;

    private sealed class ScalarSlot
    {
        public CompiledModule? Module;
        public CompiledFunction Function;
        public bool Failed;
        public int Bailouts;
    }

    private sealed class FuncSlot
    {
        public int Calls;
        public CompiledJsFunction? Compiled;
        public bool Failed;
        public int Bailouts;
    }

    private sealed class LoopSlot
    {
        public int Hits;
        public CompiledOsrLoop? Compiled;
        public bool Failed;
        public int Recompiles;
        public int Bailouts;
    }

    private readonly JsRuntime _rt;
    private readonly uint _regCell;
    private readonly CodeArena _codeArena;
    private readonly List<CompiledModule> _modules = new();
    private readonly Dictionary<uint, ScalarSlot> _scalarCache = new();
    private readonly Dictionary<uint, FuncSlot> _funcCache = new();
    private readonly Dictionary<ulong, LoopSlot> _loopCache = new();
    private bool _disposed;

    public int JitCompiledFunctions { get; private set; }
    public int JitCompiledLoops { get; private set; }
    public long JitInvocations { get; private set; }
    public long JitBailouts { get; private set; }
    internal IReadOnlyList<CompiledModule> Modules => _modules;

    public MicroJitTier(JsRuntime rt, uint regCell)
    {
        _rt = rt;
        _regCell = regCell;
        _codeArena = new CodeArena(slabSizeBytes: 64 * 1024);
    }

    // -- Tier 1A: Self-Recursive Integer Scalar Functions (e.g., fib) -----------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    public JsValue TryInvokeScalarFunction(JsValue f, uint funcIndex, uint argsBase, uint argc)
    {
        if (_disposed || _rt.Terminated || _rt.Top >= _rt.MaxStack)
            return JsValue.Empty;

        FuncInfo info = _rt.Funcs.Items[(int)funcIndex];
        if (info.Scalar == 0 || argc != info.Prefix || info.Prefix == 0 || info.Prefix > 4)
            return JsValue.Empty;

        // Guard self-binding slot == f (same guard as ScalarCall)
        JsValue env = _rt.Hidden(f, 1);
        uint at = _rt.NameSlot(env, info.Unit, info.SelfName, false);
        if (at == 0 || _rt.Heap.Items[(int)at] != f.Bits)
            return JsValue.Empty;

        // Guard all args are Int32
        JsValue[] stack = _rt.Stack.Items;
        long a0 = 0, a1 = 0, a2 = 0, a3 = 0;
        for (uint i = 0; i < argc; i++)
        {
            JsValue av = stack[(int)(argsBase + i)];
            if (!av.IsInt) return JsValue.Empty;
            switch (i)
            {
                case 0: a0 = av.AsInt; break;
                case 1: a1 = av.AsInt; break;
                case 2: a2 = av.AsInt; break;
                case 3: a3 = av.AsInt; break;
            }
        }

        if (!_scalarCache.TryGetValue(funcIndex, out ScalarSlot? slot))
        {
            slot = new ScalarSlot();
            _scalarCache[funcIndex] = slot;
            CompiledModule? mod = ScalarJitCompiler.TryCompile(_rt, funcIndex, _codeArena);
            if (mod is not null)
            {
                _modules.Add(mod);
                slot.Module = mod;
                slot.Function = mod.GetFunction("scalar");
                JitCompiledFunctions++;
            }
            else
            {
                slot.Failed = true;
            }
        }

        if (slot.Failed || slot.Module is null || slot.Bailouts >= 4)
            return JsValue.Empty;

        int maxFrames = Math.Max(0, 16384 - _rt.Frames.Count);
        int stackFrames = (int)Math.Min((ulong)int.MaxValue, (_rt.MaxStack - _rt.Top) / Math.Max(1u, info.Regs));
        int maxRec = Math.Min(512, Math.Min(maxFrames, stackFrames));
        if (maxRec < 2)
            return JsValue.Empty;

        var execOpts = new ExecutionOptions
        {
            Fuel = _rt.DeadlineTicks != 0 ? 250_000 : 50_000_000,
            MaxRecursionDepth = maxRec
        };

        JitInvocations++;
        try
        {
            long res = slot.Function.InvokeI64(a0, a1, a2, a3, execOpts);
            if (res != SCALAR_BAIL)
                return JsValue.Int((int)res);
        }
        catch (JitTrapException ex)
        {
            JitBailouts++;
            slot.Bailouts++;
            if (ex.Trap == TrapKind.FuelExhausted)
                _rt.Poll();
            return JsValue.Empty;
        }

        JitBailouts++;
        slot.Bailouts++;
        return JsValue.Empty;
    }

    // -- Tier 1A: General Hot Functions -----------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    public JsValue TryInvokeFunction(JsValue f, uint funcIndex, uint callBase, uint argc)
    {
        if (_disposed || _rt.Terminated)
            return JsValue.Empty;

        if (!_funcCache.TryGetValue(funcIndex, out FuncSlot? slot))
        {
            slot = new FuncSlot();
            _funcCache[funcIndex] = slot;
        }

        if (slot.Failed)
            return JsValue.Empty;

        slot.Calls++;
        if (slot.Compiled is null)
        {
            if (slot.Calls < _rt.Options.JitThreshold)
                return JsValue.Empty;

            CompiledJsFunction? compiled = BytecodeJitCompiler.TryCompileFunction(_rt, funcIndex, argc, _codeArena);
            if (compiled is not null)
            {
                _modules.Add(compiled.Module);
                slot.Compiled = compiled;
                JitCompiledFunctions++;
            }
            else
            {
                slot.Failed = true;
                return JsValue.Empty;
            }
        }

        CompiledJsFunction cf = slot.Compiled;
        if (argc < cf.ExpectedArgc ||
            (cf.UsesEpoch && _rt.Epoch != cf.CompiledEpoch) ||
            _rt.Realm != cf.CompiledRealm ||
            (ulong)_rt.Heap.Count * 8UL > int.MaxValue)
        {
            return JsValue.Empty;
        }

        JsValue[] stack = _rt.Stack.Items;
        FuncInfo fnInfo = _rt.Funcs.Items[(int)funcIndex];
        JsValue thisVal = stack[(int)(callBase + 1)];
        if (cf.NeedsThis)
        {
            if (fnInfo.Kind == FuncKind.Arrow)
            {
                thisVal = _rt.Units[(int)fnInfo.Unit].Tree.IsModule ? JsValue.Undefined : _rt.Global();
            }
            else if (!fnInfo.Strict && fnInfo.Index != 0)
            {
                if (thisVal.IsNullish)
                    thisVal = _rt.Intrinsics.Items[(int)(_rt.Realm * INTRINSICS + P_GLOBAL)];
                else if (!thisVal.IsObject)
                    return JsValue.Empty; // fall back to interpreter to box primitive `this`
            }
        }

        long a0 = 0, a1 = 0, a2 = 0, a3 = 0;
        int idx = 0;
        if (cf.NeedsEnv) SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)_rt.Heap.Items[(int)(f.Ix + 3)]));
        if (cf.NeedsThis) SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)thisVal.Bits));
        for (uint p = 0; p < cf.ParamCount; p++)
            SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)stack[(int)(callBase + 2 + p)].Bits));

        var execOpts = new ExecutionOptions
        {
            Fuel = _rt.DeadlineTicks != 0 ? 100_000 : 10_000_000,
            MaxRecursionDepth = 64
        };

        JitInvocations++;
        try
        {
            Span<byte> heapBytes = MemoryMarshal.AsBytes(_rt.Heap.AsSpan());
            long res = cf.Function.InvokeWithBytes(heapBytes, a0, a1, a2, a3, execOpts);
            if (res != EMPTY_BITS_I64)
                return new JsValue(unchecked((ulong)res));
        }
        catch (JitTrapException ex)
        {
            JitBailouts++;
            slot.Bailouts++;
            if (ex.Trap == TrapKind.FuelExhausted)
                _rt.Poll();
            if (slot.Bailouts >= 4)
                slot.Failed = true;
            return JsValue.Empty;
        }

        JitBailouts++;
        slot.Bailouts++;
        if (slot.Bailouts >= 4)
            slot.Failed = true;
        return JsValue.Empty;
    }

    // -- Tier 1B: On-Stack Replacement (OSR) Hot Loop Execution -----------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool TryOsrLoop(Frame frame, uint loopStart, uint loopEnd, out uint nextPc)
    {
        nextPc = loopStart;
        if (_disposed || _rt.Terminated)
            return false;

        ulong key = ((ulong)frame.Func << 32) | loopStart;
        if (!_loopCache.TryGetValue(key, out LoopSlot? slot))
        {
            slot = new LoopSlot();
            _loopCache[key] = slot;
        }

        if (slot.Failed)
            return false;

        slot.Hits++;
        if (slot.Compiled is null)
        {
            if (slot.Hits < _rt.Options.JitThreshold)
                return false;

            bool forceBoxed = slot.Recompiles >= 2;
            CompiledOsrLoop? compiled = BytecodeJitCompiler.TryCompileOsrLoop(
                _rt, frame, loopStart, loopEnd, MaxRegSlots, _codeArena, forceBoxed);
            if (compiled is not null)
            {
                _modules.Add(compiled.Module);
                slot.Compiled = compiled;
                JitCompiledLoops++;
            }
            else
            {
                slot.Failed = true;
                return false;
            }
        }

        CompiledOsrLoop loop = slot.Compiled;
        if ((loop.UsesEpoch && _rt.Epoch != loop.CompiledEpoch) || _rt.Realm != loop.CompiledRealm)
        {
            if (slot.Recompiles < 2)
            {
                slot.Compiled = null;
                slot.Recompiles++;
                slot.Hits = Math.Max(0, _rt.Options.JitThreshold - 1);
            }
            else
            {
                slot.Failed = true;
            }
            return false;
        }

        if ((ulong)_rt.Heap.Count * 8UL > int.MaxValue)
            return false;

        long regCellByteOff = ((long)_regCell + 1L) << 3;
        long fuelSlice = _rt.DeadlineTicks != 0 ? 50_000L : 10_000_000L;
        var execOpts = new ExecutionOptions
        {
            Fuel = (int)fuelSlice + 1024,
            MaxRecursionDepth = 64
        };

        uint baseReg = frame.Base;
        int cellBase = (int)_regCell + 1;
        uint[] liveRegs = loop.LiveRegs;

        while (true)
        {
            ulong[] heap = _rt.Heap.Items;
            JsValue[] stack = _rt.Stack.Items;
            for (int i = 0; i < liveRegs.Length; i++)
                heap[cellBase + i] = stack[(int)(baseReg + liveRegs[i])].Bits;

            JitInvocations++;
            long ret;
            try
            {
                Span<byte> heapBytes = MemoryMarshal.AsBytes(_rt.Heap.AsSpan());
                ret = loop.Function.InvokeWithBytes(heapBytes, regCellByteOff, fuelSlice, 0, 0, execOpts);
            }
            catch (JitTrapException ex)
            {
                JitBailouts++;
                slot.Bailouts++;
                if (ex.Trap == TrapKind.FuelExhausted)
                    _rt.Poll();
                if (slot.Bailouts >= 4)
                    slot.Failed = true;
                nextPc = loopStart;
                return true;
            }

            if (ret >= 0)
            {
                // Normal loop exit
                CopyBack(heap, stack, baseReg, cellBase, liveRegs);
                nextPc = (uint)ret;
                return true;
            }

            long tag = ret & OSR_TAG_MASK;
            uint resumePc = (uint)ret;

            if (tag == OSR_FUEL_PAUSE)
            {
                // Clean safepoint pause: copy back to Stack BEFORE Safepoint/GC!
                CopyBack(heap, stack, baseReg, cellBase, liveRegs);
                _rt.Safepoint();
                if (!_rt.Poll())
                {
                    nextPc = resumePc;
                    return true;
                }
                if ((loop.UsesEpoch && _rt.Epoch != loop.CompiledEpoch) ||
                    (ulong)_rt.Heap.Count * 8UL > int.MaxValue)
                {
                    nextPc = resumePc;
                    return true;
                }
                if (resumePc == loopStart)
                    continue;
                nextPc = resumePc;
                return true;
            }

            if (tag == OSR_BAIL_SPILL)
            {
                CopyBack(heap, stack, baseReg, cellBase, liveRegs);
            }
            // else OSR_BAIL_NOSPILL: entry guard failed before mutating anything

            JitBailouts++;
            slot.Bailouts++;

            if (slot.Recompiles < 2)
            {
                slot.Compiled = null;
                slot.Recompiles++;
                slot.Hits = Math.Max(0, _rt.Options.JitThreshold - 2);
            }
            else if (slot.Bailouts >= 4)
            {
                slot.Failed = true;
            }

            nextPc = resumePc;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBack(ulong[] heap, JsValue[] stack, uint baseReg, int cellBase, uint[] liveRegs)
    {
        for (int i = 0; i < liveRegs.Length; i++)
            stack[(int)(baseReg + liveRegs[i])] = new JsValue(heap[cellBase + i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetArg(ref long a0, ref long a1, ref long a2, ref long a3, int idx, long val)
    {
        switch (idx)
        {
            case 0: a0 = val; break;
            case 1: a1 = val; break;
            case 2: a2 = val; break;
            case 3: a3 = val; break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _modules.Count; i++)
            _modules[i].Dispose();
        _modules.Clear();
        _scalarCache.Clear();
        _funcCache.Clear();
        _loopCache.Clear();
        _codeArena.Dispose();
    }
}
