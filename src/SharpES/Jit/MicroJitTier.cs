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
/// native ARM64/x64 <c>CallLocalI64</c> recursion, plus hot leaf/property/closure/string functions
/// using MicroJit 0.4.2 typed span (<c>InvokeWithSpan&lt;ulong&gt;</c>) and cooperative <c>ObjPtr</c> interop.
/// </para>
/// <para>
/// Tier 1B: On-Stack Replacement (OSR) hot loop compiler — compiles hot loop regions directly against
/// SharpES's managed register stack (<c>Stack.Items</c> via cooperative <c>ObjPtr</c> + hoisted
/// <c>ObjSliceWindow</c>), flat arena heap (<c>BufferId(0)</c> only when needed), and string arenas
/// (<c>Latin.Items</c>/<c>Wide.Items</c> via zero-reflection <c>JitField</c> offsets), with unboxed
/// <c>I32</c>/<c>F64</c> locals, monomorphic/4-way polymorphic shape guards, dense array guards,
/// inlined <c>Leaf</c>/<c>InlineExpr</c>/<c>charCodeAt</c>/<c>charAt</c> calls, and exact instruction-level
/// bailout resumption.
/// </para>
/// </summary>
internal sealed class MicroJitTier : IDisposable
{
    internal const int MaxRegSlots = 127;

    internal const byte StateProfiling = 0;
    internal const byte StateCompiled = 1;
    internal const byte StateRejected = 2;

    private const int MinCompileRemainingTrips = 16;
    private const int MinCompiledEntryTrips = 8;
    private const byte MaxShortTripMisses = 4;
    private const uint MinSampleTripsForProfitable = 96; // >= 6 backedges/entry avg across 16 entries
    private const byte ProfitabilitySampleEntries = 16;

    private sealed class ScalarSlot
    {
        public CompiledModule? Module;
        public ExecutionHandle? Handle;
        public int LastMaxRec;
        public bool LastHadDeadline;
        public bool Failed;
        public int Bailouts;
    }

    private sealed class FuncSlot
    {
        public CompiledJsFunction? Compiled;
        public byte Recompiles;
        public byte Bailouts;
    }

    private sealed class LoopSlot
    {
        public CompiledOsrLoop? Compiled;
        public uint SampleTrips;
        public byte SampleEntries;
        public bool Profitable;
        public byte Recompiles;
        public byte Bailouts;
    }

    private readonly JsRuntime _rt;
    private readonly RuntimeInteropLayout _layout;
    private readonly ushort _jitThreshold;
    private CodeArena? _codeArena;
    private readonly List<CompiledModule> _modules = new();
    private readonly List<ExecutionHandle> _handles = new();

    private ScalarSlot?[] _scalars = Array.Empty<ScalarSlot?>();
    private ushort[] _funcHits = Array.Empty<ushort>();
    private FuncSlot?[] _funcs = Array.Empty<FuncSlot?>();

    private byte[] _loopStates = Array.Empty<byte>();
    private ushort[] _loopHits = Array.Empty<ushort>();
    private byte[] _loopShortMisses = Array.Empty<byte>();
    private LoopSlot?[] _loops = Array.Empty<LoopSlot?>();

    private bool _disposed;

    public int JitCompiledFunctions { get; private set; }
    public int JitCompiledLoops { get; private set; }
    public long JitInvocations { get; private set; }
    public long JitBailouts { get; private set; }
    internal IReadOnlyList<CompiledModule> Modules => _modules;

    // MicroJit 0.4.2 optimization and adaptive tiering presets:
    // - BatchSimd is disabled because SharpES never invokes MicroJit's columnar InvokeBatch API.
    // - Self-recursive scalar functions (fib/ack/tak) and long single-entry OSR loops (>= 4096 remaining trips
    //   or unbounded while-loops) compile directly at O2 so their first native invocation runs optimized
    //   (without waiting for 64 re-entries that a single-entry hot loop never hits).
    // - Shorter/nested OSR loops and Tier 1A hot functions start at O1 (avoiding O2 compile latency on cold/medium
    //   scripts such as Dromaeo/SunSpider) and promote asynchronously in the background to O2 once hot.
    private const uint DirectO2MinRemainingTrips = 4096;

    private static readonly OptimizationOptions DefaultO2Optimization =
        OptimizationOptions.O2 with { BatchSimd = BatchSimdMode.Disabled };

    private static readonly TieringOptions DefaultAdaptiveTiering =
        TieringOptions.Default with
        {
            InitialTier = ExecutionTier.O1,
            LoopInitialTier = ExecutionTier.O1,
            TargetOptimization = DefaultO2Optimization,
            HotThreshold = 64
        };

    private CodeArena GetOrCreateCodeArena() => _codeArena ??= new CodeArena(slabSizeBytes: 64 * 1024);

    internal CompilationOptions CreateCompilationOptions(
        bool isScalar = false,
        bool isOsrLoop = false,
        uint remainingTrips = 0,
        bool usesStrings = false,
        int instrCount = 0)
    {
        var opts = _rt.Options;
        if (opts.JitTiering.HasValue)
        {
            return new CompilationOptions
            {
                Backend = PreferredBackend,
                RetainIr = false,
                CodeArena = GetOrCreateCodeArena(),
                Optimization = opts.JitOptimization ?? OptimizationOptions.O1,
                Tiering = opts.JitTiering.Value
            };
        }

        if (opts.JitOptimization.HasValue)
        {
            return new CompilationOptions
            {
                Backend = PreferredBackend,
                RetainIr = false,
                CodeArena = GetOrCreateCodeArena(),
                Optimization = opts.JitOptimization.Value,
                Tiering = TieringOptions.Disabled
            };
        }

        bool directO2Loop = isOsrLoop &&
            remainingTrips >= DirectO2MinRemainingTrips &&
            (remainingTrips != uint.MaxValue || (!usesStrings && instrCount <= 20));
        bool compileDirectlyAtO2 = isScalar || directO2Loop;
        return new CompilationOptions
        {
            Backend = PreferredBackend,
            RetainIr = false,
            CodeArena = GetOrCreateCodeArena(),
            Optimization = compileDirectlyAtO2 ? DefaultO2Optimization : OptimizationOptions.O1,
            Tiering = compileDirectlyAtO2 ? TieringOptions.Disabled : DefaultAdaptiveTiering
        };
    }

    internal async Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        for (int i = 0; i < _modules.Count; i++)
            await _modules[i].WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
    }

    public MicroJitTier(JsRuntime rt)
    {
        _rt = rt;
        _layout = RuntimeInteropLayout.GetOrInit(rt);
        _jitThreshold = (ushort)Math.Clamp(rt.Options.JitThreshold, 1, ushort.MaxValue);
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

        if (funcIndex >= (uint)_scalars.Length)
            EnsureScalarCapacity(funcIndex);

        ScalarSlot? slot = _scalars[funcIndex];
        if (slot is null)
        {
            slot = new ScalarSlot();
            _scalars[funcIndex] = slot;
            CompiledModule? mod = ScalarJitCompiler.TryCompile(_rt, funcIndex, CreateCompilationOptions(isScalar: true));
            if (mod is not null)
            {
                _modules.Add(mod);
                slot.Module = mod;
                bool hasDeadline = _rt.DeadlineTicks != 0;
                int initRec = ComputeMaxRec(info.Regs);
                ExecutionHandle handle = mod.CreateHandle("scalar", new ExecutionOptions
                {
                    Fuel = hasDeadline ? 250_000 : 50_000_000,
                    MaxRecursionDepth = Math.Max(2, initRec)
                });
                _handles.Add(handle);
                slot.Handle = handle;
                slot.LastMaxRec = Math.Max(2, initRec);
                slot.LastHadDeadline = hasDeadline;
                JitCompiledFunctions++;
            }
            else
            {
                slot.Failed = true;
            }
        }

        if (slot.Failed || slot.Handle is null || slot.Bailouts >= 4)
            return JsValue.Empty;

        int maxRec = ComputeMaxRec(info.Regs);
        if (maxRec < 2)
            return JsValue.Empty;

        bool deadline = _rt.DeadlineTicks != 0;
        if (maxRec != slot.LastMaxRec || deadline != slot.LastHadDeadline)
        {
            slot.Handle.SetOptions(new ExecutionOptions
            {
                Fuel = deadline ? 250_000 : 50_000_000,
                MaxRecursionDepth = maxRec
            });
            slot.LastMaxRec = maxRec;
            slot.LastHadDeadline = deadline;
        }

        JitInvocations++;
        try
        {
            long res = slot.Handle.InvokeI64(a0, a1, a2, a3);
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

    private int ComputeMaxRec(uint regs)
    {
        int maxFrames = Math.Max(0, 16384 - _rt.Frames.Count);
        int stackFrames = (int)Math.Min((ulong)int.MaxValue, (_rt.MaxStack - _rt.Top) / Math.Max(1u, regs));
        return Math.Min(512, Math.Min(maxFrames, stackFrames));
    }

    // -- Tier 1A: General Hot Functions -----------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue TryInvokeFunctionFast(JsValue f, uint funcIndex, byte jitState, uint callBase, uint argc)
    {
        if (jitState == StateProfiling && funcIndex < (uint)_funcHits.Length)
        {
            if (++_funcHits[funcIndex] < _jitThreshold)
                return JsValue.Empty;
        }
        return TryInvokeFunctionSlow(f, funcIndex, callBase, argc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue TryInvokeFunctionSlow(JsValue f, uint funcIndex, uint callBase, uint argc)
    {
        if (_disposed || _rt.Terminated)
            return JsValue.Empty;

        ref FuncInfo fnInfo = ref _rt.Funcs.Items[(int)funcIndex];
        if (fnInfo.JitState == StateRejected)
            return JsValue.Empty;

        if (funcIndex >= (uint)_funcHits.Length)
        {
            EnsureFuncCapacity(funcIndex);
            if (fnInfo.JitState == StateProfiling && ++_funcHits[funcIndex] < _jitThreshold)
                return JsValue.Empty;
        }

        FuncSlot? slot = _funcs[funcIndex];
        if (slot is null || slot.Compiled is null)
        {
            bool forceBoxed = slot is not null && slot.Recompiles >= 1;
            CompiledJsFunction? compiled = BytecodeJitCompiler.TryCompileFunction(_rt, funcIndex, callBase, argc, _layout, CreateCompilationOptions(), forceBoxed);
            if (compiled is not null)
            {
                _modules.Add(compiled.Module);
                _handles.Add(compiled.Handle);
                slot ??= new FuncSlot();
                slot.Compiled = compiled;
                _funcs[funcIndex] = slot;
                fnInfo.JitState = StateCompiled;
                JitCompiledFunctions++;
            }
            else
            {
                fnInfo.JitState = StateRejected;
                return JsValue.Empty;
            }
        }

        CompiledJsFunction cf = slot.Compiled;
        if (argc < cf.ExpectedArgc ||
            (cf.UsesEpoch && _rt.Epoch != cf.CompiledEpoch) ||
            _rt.Realm != cf.CompiledRealm ||
            (cf.UsesHeap && (ulong)_rt.Heap.Count * 8UL > int.MaxValue))
        {
            return JsValue.Empty;
        }

        JsValue[] stack = _rt.Stack.Items;
        if (cf.UsesObjArg && cf.ParamCount > 0 && (ulong)callBase + 2UL + cf.ParamCount > (ulong)stack.Length)
            return JsValue.Empty;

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

        bool hasDeadline = _rt.DeadlineTicks != 0;
        if (hasDeadline != cf.LastHadDeadline)
        {
            cf.Handle.SetOptions(new ExecutionOptions
            {
                Fuel = hasDeadline ? 50_000 : (cf.UsesObjArg ? 250_000 : 10_000_000),
                MaxRecursionDepth = 64,
                SuppressGcTransition = !cf.HasBackedge
            });
            cf.LastHadDeadline = hasDeadline;
        }

        JitInvocations++;
        try
        {
            long res;
            if (cf.UsesObjArg)
            {
                long envBits = cf.NeedsEnv ? unchecked((long)_rt.Heap.Items[(int)(f.Ix + 3)]) : 0L;
                long thisBits = cf.NeedsThis ? unchecked((long)thisVal.Bits) : 0L;
                object obj0 = cf.UsesStrings ? (object)_rt : stack;
                if (!cf.UsesHeap)
                {
                    res = cf.Handle.InvokeWithObject(obj0, callBase, envBits, thisBits);
                }
                else if (cf.WritesHeap)
                {
                    res = cf.Handle.InvokeWithBytesAndObject(MemoryMarshal.AsBytes(_rt.Heap.AsSpan()), obj0, callBase, envBits, thisBits);
                }
                else
                {
                    res = cf.Handle.InvokeWithReadOnlyBytesAndObject(MemoryMarshal.AsBytes(_rt.Heap.AsSpan()), obj0, callBase, envBits, thisBits);
                }
            }
            else
            {
                long a0 = 0, a1 = 0, a2 = 0, a3 = 0;
                int idx = 0;
                if (cf.NeedsEnv) SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)_rt.Heap.Items[(int)(f.Ix + 3)]));
                if (cf.NeedsThis) SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)thisVal.Bits));
                for (uint p = 0; p < cf.ParamCount; p++)
                    SetArg(ref a0, ref a1, ref a2, ref a3, idx++, unchecked((long)stack[(int)(callBase + 2 + p)].Bits));

                if (!cf.UsesHeap)
                {
                    res = cf.Handle.InvokeI64(a0, a1, a2, a3);
                }
                else if (cf.WritesHeap)
                {
                    res = cf.Handle.InvokeWithSpan(_rt.Heap.AsSpan(), a0, a1, a2, a3);
                }
                else
                {
                    res = cf.Handle.InvokeWithReadOnlySpan((ReadOnlySpan<ulong>)_rt.Heap.AsSpan(), a0, a1, a2, a3);
                }
            }

            if (res != EMPTY_BITS_I64)
                return new JsValue(unchecked((ulong)res));
        }
        catch (JitTrapException ex)
        {
            JitBailouts++;
            slot.Bailouts++;
            if (ex.Trap == TrapKind.FuelExhausted)
                _rt.Poll();
            if (slot.Bailouts >= 2)
                RejectFunction(funcIndex, slot);
            return JsValue.Empty;
        }

        JitBailouts++;
        slot.Bailouts++;
        if (cf.HasUnboxedRegs && slot.Recompiles < 1)
        {
            if (!cf.Handle.IsDisposed) cf.Handle.Dispose();
            slot.Compiled = null;
            slot.Recompiles++;
            fnInfo.JitState = StateProfiling;
            _funcHits[funcIndex] = (ushort)Math.Max(0, _jitThreshold - 1);
        }
        else if (slot.Bailouts >= 2)
        {
            RejectFunction(funcIndex, slot);
        }
        return JsValue.Empty;
    }

    private void RejectFunction(uint funcIndex, FuncSlot slot)
    {
        if (slot.Compiled is not null && !slot.Compiled.Handle.IsDisposed)
            slot.Compiled.Handle.Dispose();
        slot.Compiled = null;
        _funcs[funcIndex] = null;
        _rt.Funcs.Items[(int)funcIndex].JitState = StateRejected;
    }

    // -- Tier 1B: On-Stack Replacement (OSR) Hot Loop Execution -----------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryOsrLoopFast(in Frame frame, uint loopStart, uint loopEnd, uint remainingTrips, out uint nextPc)
    {
        byte[] states = _loopStates;
        if (loopEnd < (uint)states.Length)
        {
            byte state = states[loopEnd];
            if (state == StateRejected)
            {
                nextPc = loopStart;
                return false;
            }
            if (state == StateProfiling)
            {
                if (++_loopHits[loopEnd] < _jitThreshold)
                {
                    nextPc = loopStart;
                    return false;
                }
            }
            else if (remainingTrips < MinCompiledEntryTrips)
            {
                nextPc = loopStart;
                return false;
            }
        }
        return TryOsrLoopSlow(frame, loopStart, loopEnd, remainingTrips, out nextPc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryOsrLoopSlow(Frame frame, uint loopStart, uint loopEnd, uint remainingTrips, out uint nextPc)
    {
        nextPc = loopStart;
        if (_disposed || _rt.Terminated)
            return false;

        if (loopEnd >= (uint)_loopStates.Length)
        {
            EnsureLoopCapacity(loopEnd);
            if (++_loopHits[loopEnd] < _jitThreshold)
                return false;
        }

        byte state = _loopStates[loopEnd];
        if (state == StateRejected)
            return false;

        LoopSlot? slot = _loops[loopEnd];
        if (state == StateProfiling)
        {
            // Avoid compiling dynamic short-trip loops (e.g. `for (i = 0; i < n; i++)` with n = 4)
            // whose OSR entry/exit cost outweighs executing a few iterations in the interpreter.
            if (remainingTrips < MinCompileRemainingTrips)
            {
                byte misses = ++_loopShortMisses[loopEnd];
                if (misses >= MaxShortTripMisses)
                    _loopStates[loopEnd] = StateRejected;
                else
                    _loopHits[loopEnd] = 0;
                return false;
            }

            bool forceBoxed = slot is not null && slot.Recompiles >= 1;
            CompiledOsrLoop? compiled = BytecodeJitCompiler.TryCompileOsrLoop(
                _rt, frame, loopStart, loopEnd, MaxRegSlots, _layout,
                (usesStr, instrCount) => CreateCompilationOptions(
                    isOsrLoop: true, remainingTrips: remainingTrips, usesStrings: usesStr, instrCount: instrCount),
                forceBoxed);
            if (compiled is not null)
            {
                _modules.Add(compiled.Module);
                _handles.Add(compiled.Handle);
                slot ??= new LoopSlot();
                slot.Compiled = compiled;
                _loops[loopEnd] = slot;
                _loopStates[loopEnd] = StateCompiled;
                JitCompiledLoops++;
            }
            else
            {
                RejectLoop(loopEnd, slot);
                return false;
            }
        }

        if (slot is null || slot.Compiled is null)
        {
            RejectLoop(loopEnd, slot);
            return false;
        }

        CompiledOsrLoop loop = slot.Compiled;
        if ((loop.UsesEpoch && _rt.Epoch != loop.CompiledEpoch) || _rt.Realm != loop.CompiledRealm)
        {
            if (slot.Recompiles < 1)
            {
                if (!loop.Handle.IsDisposed) loop.Handle.Dispose();
                slot.Compiled = null;
                slot.Recompiles++;
                _loopStates[loopEnd] = StateProfiling;
                _loopHits[loopEnd] = (ushort)Math.Max(0, _jitThreshold - 1);
            }
            else
            {
                RejectLoop(loopEnd, slot);
            }
            return false;
        }

        bool hasDeadline = _rt.DeadlineTicks != 0;
        long fuelSlice = hasDeadline ? 50_000L : 2_000_000L;
        if (hasDeadline != loop.LastHadDeadline)
        {
            loop.Handle.SetOptions(new ExecutionOptions
            {
                Fuel = (int)fuelSlice + 1024,
                MaxRecursionDepth = 64
            });
            loop.LastHadDeadline = hasDeadline;
        }

        uint baseReg = frame.Base;

        while (true)
        {
            JsValue[] stack = _rt.Stack.Items;
            if ((ulong)baseReg + loop.MaxReg >= (ulong)stack.Length)
                return false;
            if (loop.UsesHeap && (ulong)_rt.Heap.Count * 8UL > int.MaxValue)
                return false;

            JitInvocations++;
            long ret;
            try
            {
                if (!loop.UsesHeap)
                {
                    ret = loop.Handle.InvokeWithObject(stack, baseReg, fuelSlice);
                }
                else if (loop.WritesHeap)
                {
                    Span<byte> heapBytes = MemoryMarshal.AsBytes(_rt.Heap.AsSpan());
                    object obj0 = loop.UsesStrings ? (object)_rt : stack;
                    ret = loop.Handle.InvokeWithBytesAndObject(heapBytes, obj0, baseReg, fuelSlice);
                }
                else
                {
                    ReadOnlySpan<byte> heapBytes = MemoryMarshal.AsBytes(_rt.Heap.AsSpan());
                    object obj0 = loop.UsesStrings ? (object)_rt : stack;
                    ret = loop.Handle.InvokeWithReadOnlyBytesAndObject(heapBytes, obj0, baseReg, fuelSlice);
                }
            }
            catch (JitTrapException ex)
            {
                JitBailouts++;
                slot.Bailouts++;
                if (ex.Trap == TrapKind.FuelExhausted)
                    _rt.Poll();
                if (slot.Bailouts >= 2)
                    RejectLoop(loopEnd, slot);
                nextPc = loopStart;
                return true;
            }

            if (ret >= 0)
            {
                // Normal loop exit: low 32 bits = nextPc, upper bits = backedge trip count.
                // Modified registers were written directly back into Stack.Items via ObjSliceWindow.
                if (!slot.Profitable)
                {
                    uint trips = (uint)((ulong)ret >> 32);
                    slot.SampleTrips += trips;
                    slot.SampleEntries++;
                    if (slot.SampleTrips >= MinSampleTripsForProfitable)
                    {
                        slot.Profitable = true;
                    }
                    else if (slot.SampleEntries >= ProfitabilitySampleEntries)
                    {
                        // Average < 6 backedges per OSR entry -> entry overhead outweighs native execution.
                        RejectLoop(loopEnd, slot);
                    }
                }
                nextPc = (uint)ret;
                return true;
            }

            long tag = ret & OSR_TAG_MASK;
            uint resumePc = (uint)ret;

            if (tag == OSR_FUEL_PAUSE)
            {
                // Clean safepoint pause: modified registers are already spilled to Stack.Items!
                slot.Profitable = true;
                _rt.Safepoint();
                if (!_rt.Poll())
                {
                    nextPc = resumePc;
                    return true;
                }
                if ((loop.UsesEpoch && _rt.Epoch != loop.CompiledEpoch) ||
                    (loop.UsesHeap && (ulong)_rt.Heap.Count * 8UL > int.MaxValue))
                {
                    nextPc = resumePc;
                    return true;
                }
                if (resumePc == loopStart)
                    continue;
                nextPc = resumePc;
                return true;
            }

            // OSR_BAIL_SPILL / OSR_BAIL_NOREOPT already spilled directly to Stack.Items;
            // OSR_BAIL_NOSPILL failed an entry guard before mutating any register.
            JitBailouts++;
            slot.Bailouts++;

            if (tag == OSR_BAIL_NOREOPT)
            {
                // Structural bailout (non-array, frozen array, OOB, EMPTY hole): recompiling boxed cannot help.
                RejectLoop(loopEnd, slot);
            }
            else if (slot.Recompiles < 1)
            {
                if (!loop.Handle.IsDisposed) loop.Handle.Dispose();
                slot.Compiled = null;
                slot.Recompiles++;
                _loopStates[loopEnd] = StateProfiling;
                _loopHits[loopEnd] = (ushort)Math.Max(0, _jitThreshold - 2);
            }
            else if (slot.Bailouts >= 2)
            {
                RejectLoop(loopEnd, slot);
            }

            nextPc = resumePc;
            return true;
        }
    }

    private void RejectLoop(uint loopEnd, LoopSlot? slot)
    {
        if (slot?.Compiled is not null && !slot.Compiled.Handle.IsDisposed)
            slot.Compiled.Handle.Dispose();
        if (slot is not null)
            slot.Compiled = null;
        _loops[loopEnd] = null;
        _loopStates[loopEnd] = StateRejected;
    }

    private void EnsureScalarCapacity(uint funcIndex)
    {
        int newLen = Math.Max(32, _scalars.Length * 2);
        while (newLen <= (int)funcIndex) newLen *= 2;
        Array.Resize(ref _scalars, newLen);
    }

    private void EnsureFuncCapacity(uint funcIndex)
    {
        int newLen = Math.Max(64, _funcHits.Length * 2);
        while (newLen <= (int)funcIndex) newLen *= 2;
        Array.Resize(ref _funcHits, newLen);
        Array.Resize(ref _funcs, newLen);
    }

    private void EnsureLoopCapacity(uint loopEnd)
    {
        int newLen = Math.Max(256, _loopStates.Length * 2);
        while (newLen <= (int)loopEnd) newLen *= 2;
        Array.Resize(ref _loopStates, newLen);
        Array.Resize(ref _loopHits, newLen);
        Array.Resize(ref _loopShortMisses, newLen);
        Array.Resize(ref _loops, newLen);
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
        // Dispose all ExecutionHandles BEFORE disposing their parent CompiledModules
        for (int i = 0; i < _handles.Count; i++)
        {
            if (!_handles[i].IsDisposed)
                _handles[i].Dispose();
        }
        _handles.Clear();
        for (int i = 0; i < _modules.Count; i++)
            _modules[i].Dispose();
        _modules.Clear();
        _scalars = Array.Empty<ScalarSlot?>();
        _funcHits = Array.Empty<ushort>();
        _funcs = Array.Empty<FuncSlot?>();
        _loopStates = Array.Empty<byte>();
        _loopHits = Array.Empty<ushort>();
        _loopShortMisses = Array.Empty<byte>();
        _loops = Array.Empty<LoopSlot?>();
        _codeArena?.Dispose();
        _codeArena = null;
    }
}
