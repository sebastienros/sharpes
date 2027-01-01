using MicroJit.Ir;
using MicroJit.Runtime;
using SharpES.Ast;
using static SharpES.Constants;
using static SharpES.Opcodes;
using static SharpES.Jit.JitIrHelpers;

namespace SharpES.Jit;

internal sealed class CompiledOsrLoop
{
    public readonly CompiledModule Module;
    public readonly ExecutionHandle Handle;
    public readonly uint LoopStart;
    public readonly uint LoopEnd;
    public readonly uint MaxReg;
    public readonly bool HasUnboxedRegs;
    public readonly bool UsesHeap;
    public readonly bool WritesHeap;
    public readonly bool UsesStrings;
    public readonly bool UsesEpoch;
    public readonly uint CompiledEpoch;
    public readonly uint CompiledRealm;
    public bool LastHadDeadline;

    public CompiledOsrLoop(
        CompiledModule module,
        ExecutionHandle handle,
        uint loopStart,
        uint loopEnd,
        uint maxReg,
        bool hasUnboxedRegs,
        bool usesHeap,
        bool writesHeap,
        bool usesStrings,
        bool usesEpoch,
        uint compiledEpoch,
        uint compiledRealm,
        bool lastHadDeadline)
    {
        Module = module;
        Handle = handle;
        LoopStart = loopStart;
        LoopEnd = loopEnd;
        MaxReg = maxReg;
        HasUnboxedRegs = hasUnboxedRegs;
        UsesHeap = usesHeap;
        WritesHeap = writesHeap;
        UsesStrings = usesStrings;
        UsesEpoch = usesEpoch;
        CompiledEpoch = compiledEpoch;
        CompiledRealm = compiledRealm;
        LastHadDeadline = lastHadDeadline;
    }
}

internal sealed class CompiledJsFunction
{
    public readonly CompiledModule Module;
    public readonly ExecutionHandle Handle;
    public readonly uint FuncIndex;
    public readonly uint ExpectedArgc;
    public readonly bool NeedsEnv;
    public readonly bool NeedsThis;
    public readonly uint ParamCount;
    public readonly bool HasUnboxedRegs;
    public readonly bool UsesHeap;
    public readonly bool WritesHeap;
    public readonly bool UsesObjArg;
    public readonly bool UsesStrings;
    public readonly bool HasBackedge;
    public readonly bool UsesEpoch;
    public readonly uint CompiledEpoch;
    public readonly uint CompiledRealm;
    public bool LastHadDeadline;

    public CompiledJsFunction(
        CompiledModule module,
        ExecutionHandle handle,
        uint funcIndex,
        uint expectedArgc,
        bool needsEnv,
        bool needsThis,
        uint paramCount,
        bool hasUnboxedRegs,
        bool usesHeap,
        bool writesHeap,
        bool usesObjArg,
        bool usesStrings,
        bool hasBackedge,
        bool usesEpoch,
        uint compiledEpoch,
        uint compiledRealm,
        bool lastHadDeadline)
    {
        Module = module;
        Handle = handle;
        FuncIndex = funcIndex;
        ExpectedArgc = expectedArgc;
        NeedsEnv = needsEnv;
        NeedsThis = needsThis;
        ParamCount = paramCount;
        HasUnboxedRegs = hasUnboxedRegs;
        UsesHeap = usesHeap;
        WritesHeap = writesHeap;
        UsesObjArg = usesObjArg;
        UsesStrings = usesStrings;
        HasBackedge = hasBackedge;
        UsesEpoch = usesEpoch;
        CompiledEpoch = compiledEpoch;
        CompiledRealm = compiledRealm;
        LastHadDeadline = lastHadDeadline;
    }
}

/// <summary>
/// Shared MicroJit IR lowering compiler for SharpES register bytecode regions:
/// - Tier 1B: On-Stack Replacement (OSR) hot loop compiler (<see cref="TryCompileOsrLoop"/>)
/// - Tier 1A: General hot function compiler (<see cref="TryCompileFunction"/>)
/// </summary>
internal static class BytecodeJitCompiler
{
    private const uint FROM_FIELD = 0x4000_0000u;
    private const uint FROM_NAME = 0x8000_0000u;
    private const uint UPDATE_NAME = 256u;
    private const uint FROM_SCOPE = 0x4000_0000u;

    private struct SiteSnapshot
    {
        public int Count;
        public uint S0, S1, S2, S3;
        public uint O0, O1, O2, O3;
        public bool W0, W1, W2, W3;
        public bool IsArrayLength;
        public uint InheritedShape;
        public uint InheritedHolder;
        public uint InheritedStringHolder;
        public bool UsesEpoch;

        public readonly uint Shape(int i) => i switch { 0 => S0, 1 => S1, 2 => S2, _ => S3 };
        public readonly uint Offset(int i) => i switch { 0 => O0, 1 => O1, 2 => O2, _ => O3 };
        public readonly bool Watched(int i) => i switch { 0 => W0, 1 => W1, 2 => W2, _ => W3 };
    }

    private struct InlinedCallInfo
    {
        public bool IsInvoke;
        public uint InvokeSite;
        public uint InvokeShape;
        public uint InvokeHolder;
        public uint InvokeParam; // 0 = no arg, else reg = InvokeParam - 1
        public byte QuickNative; // 0 = JS Leaf/InlineExpr, else JsRuntime.Q_*
        public bool QuickHasArg;
        public JsValue ExpectedFunc;
        public uint CalleeFuncIndex;
        public uint Leaf;
        public InlineExpr Expr;
        public uint ExprLeftShape;
        public uint ExprLeftInlineOff;
        public bool ExprLeftArrayLen;
        public uint ExprRightShape;
        public uint ExprRightInlineOff;
        public bool ExprRightArrayLen;
        public uint ExprSecondShape;
        public uint ExprSecondInlineOff;
        public bool ExprSecondArrayLen;
        public bool UsesEpoch;
    }

    // -- Tier 1B: OSR Loop Compiler ---------------------------------------------------------------

    public static CompiledOsrLoop? TryCompileOsrLoop(
        JsRuntime rt,
        Frame frame,
        uint loopStart,
        uint loopEnd,
        int maxRegSlots,
        RuntimeInteropLayout layout,
        Func<bool, int, CompilationOptions> createCompilationOptions,
        bool forceBoxed = false)
    {
        if (loopStart >= loopEnd || loopEnd > (uint)rt.Code.Count)
            return null;

        FuncInfo fnInfo = rt.Funcs.Items[(int)frame.Func];
        uint firstSite = frame.FirstSite;
        uint unit = fnInfo.Unit;

        if (!TryDecodeRegion(rt.Code.Items, loopStart, loopEnd, out List<DecodedInstr> instrs))
            return null;

        if (instrs.Count > 256)
            return null;

        // Reject static short-trip loops (e.g. `for (let i = 0; i < 4; i++)`):
        // OSR entry/exit cost exceeds executing a tiny constant trip count in the interpreter.
        DecodedInstr lastInstr = instrs[instrs.Count - 1];
        if (lastInstr.Op == LOOP_LT)
        {
            int constLimit = -1;
            if (IsRhsImm(lastInstr.C, out int imm))
                constLimit = imm;
            else if (IsRhsConst(lastInstr.C, out uint lci) && lci < (uint)rt.Consts.Count && rt.Consts.Items[(int)lci].IsInt)
                constLimit = rt.Consts.Items[(int)lci].AsInt;

            if (constLimit >= 0 && constLimit < 24)
            {
                uint leftIdx = frame.Base + lastInstr.A;
                JsValue leftCur = leftIdx < (uint)rt.Stack.Count ? rt.Stack.Items[(int)leftIdx] : JsValue.Undefined;
                if (!leftCur.IsInt || leftCur.AsInt >= 0)
                    return null;
            }
        }

        // Pass 1: validate every instruction, collect live registers, branch targets, and IC snapshots
        var regSet = new HashSet<uint>();
        var writtenRegs = new HashSet<uint>();
        var floatWrittenRegs = new HashSet<uint>();
        var nonIntWrittenRegs = new HashSet<uint>();
        var targetPcs = new HashSet<uint>();
        var pcToIdx = new Dictionary<uint, int>(instrs.Count);
        var siteSnapshots = new Dictionary<int, SiteSnapshot>();
        var inlinedCalls = new Dictionary<int, InlinedCallInfo>();
        HashSet<int>? stringIndexInstrs = null;
        Dictionary<uint, JsValue>? stringMethodRegs = null;
        HashSet<uint>? stringConstRegs = null;
        bool usesEpoch = false;
        bool usesHeap = false;
        bool writesHeap = false;
        bool usesStrings = false;

        for (int i = 0; i < instrs.Count; i++)
            pcToIdx[instrs[i].Pc] = i;

        for (int i = 0; i < instrs.Count; i++)
        {
            DecodedInstr d = instrs[i];
            if (!ValidateAndAnalyzeInstr(
                    rt, frame, callBase: 0, paramCount: 0, unit, firstSite, d, isOsr: true,
                    loopStart, loopEnd, pcToIdx,
                    regSet, writtenRegs, floatWrittenRegs, nonIntWrittenRegs, targetPcs,
                    i, siteSnapshots, inlinedCalls, ref stringIndexInstrs,
                    ref stringMethodRegs, ref stringConstRegs,
                    ref usesEpoch, ref usesStrings, out bool instrWritesHeap, out bool instrUsesHeap))
            {
                return null;
            }
            if (instrUsesHeap)
                usesHeap = true;
            if (instrWritesHeap)
                writesHeap = true;
        }

        if (usesStrings)
            usesHeap = true;

        // Propagate Float64 taint through arithmetic (+, -, *) so registers like `t * 33` (where `t` is Float64
        // from `>>> 0`) are inferred as Float64 rather than Int32, avoiding a type-mismatch bailout & boxed recompile.
        if (floatWrittenRegs.Count > 0)
        {
            bool changed = true;
            for (int pass = 0; pass < 4 && changed; pass++)
            {
                changed = false;
                for (int i = 0; i < instrs.Count; i++)
                {
                    DecodedInstr d = instrs[i];
                    if (d.Op >= BIN && d.Op < UN)
                    {
                        uint k = d.Op - BIN;
                        if (k is 0 or 1 or 2)
                        {
                            bool lhsF = floatWrittenRegs.Contains(d.B);
                            bool rhsF = IsRhsReg(d.C, out uint rr) && floatWrittenRegs.Contains(rr);
                            if ((lhsF || rhsF) && !nonIntWrittenRegs.Contains(d.A) && floatWrittenRegs.Add(d.A))
                                changed = true;
                        }
                    }
                    else if (d.Op == MOV && floatWrittenRegs.Contains(d.B) && !nonIntWrittenRegs.Contains(d.A))
                    {
                        if (floatWrittenRegs.Add(d.A))
                            changed = true;
                    }
                }
            }
        }

        if (regSet.Count == 0 || regSet.Count > maxRegSlots)
            return null;

        uint[] liveRegs = regSet.ToArray();
        Array.Sort(liveRegs);

        uint minReg = liveRegs[0];
        uint maxReg = liveRegs[liveRegs.Length - 1];
        ulong spanRegs64 = (ulong)maxReg - minReg + 1UL;
        if (spanRegs64 == 0 || spanRegs64 > 512)
            return null;
        int spanRegs = (int)spanRegs64;

        var regToSlot = new Dictionary<uint, int>(liveRegs.Length);
        var regKinds = new RegKind[liveRegs.Length];
        JsValue[] stack = rt.Stack.Items;
        uint baseReg = frame.Base;
        bool hasUnboxedRegs = false;

        for (int i = 0; i < liveRegs.Length; i++)
        {
            uint r = liveRegs[i];
            regToSlot[r] = i;
            if (forceBoxed || r < 5)
            {
                regKinds[i] = RegKind.Boxed;
                continue;
            }

            JsValue cur = stack[(int)(baseReg + r)];
            if (cur.IsInt && !nonIntWrittenRegs.Contains(r) && !floatWrittenRegs.Contains(r))
            {
                regKinds[i] = RegKind.Int32;
                hasUnboxedRegs = true;
            }
            else if (cur.IsNumber && !nonIntWrittenRegs.Contains(r) && (cur.IsDouble || floatWrittenRegs.Contains(r)))
            {
                regKinds[i] = RegKind.Float64;
                hasUnboxedRegs = true;
            }
            else
            {
                regKinds[i] = RegKind.Boxed;
            }
        }

        // Build MicroJit IR module using cooperative ObjPtr access to Stack.Items (and JsRuntime when reading string arenas)
        try
        {
            var mb = new IrModuleBuilder();
            // Signature: (obj0: ObjPtr [JsRuntime if usesStrings else JsValue[]], baseReg: I64, fuelBudget: I64) -> I64
            var fn = mb.DefineFunction("osr_loop", IrType.I64, IrType.ObjPtr, IrType.I64, IrType.I64);

            ValObj? rtObj = null;
            ValObj? latinObj = null;
            if (usesStrings)
            {
                rtObj = fn.CheckNotNull(fn.ArgObj(0));
                latinObj = fn.CheckNotNull(fn.ObjLoadObj(rtObj.Value, layout.LatinItemsOffset));
            }

            ValI32 baseRegVal = fn.ToI32(fn.ArgI64(1));
            LocalI32 locFuel = fn.DeclareLocalI32();
            fn.StoreLocal(locFuel, fn.ToI32(fn.ArgI64(2)));

            // Allocate typed locals for live registers (unboxed I32/F64 first so they pin to callee-saved regs!)
            var ctx = new EmitContext(
                rt, fn, fnInfo, unit, firstSite,
                isOsr: true, loopStart, loopEnd,
                liveRegs, regToSlot, regKinds,
                siteSnapshots, inlinedCalls, stringIndexInstrs,
                locFuel, layout, rtObj, latinObj);

            // Hoist ONE bounds-checked entry ObjSliceWindow over [baseReg + minReg .. baseReg + maxReg].
            // For tiny low-register-pressure loops (<= 5 live regs, non-string), reuse that single writable
            // window across entry & exit to halve per-entry overhead on high-reentry loops (e.g. bitops-bits-in-byte).
            // For larger loops, scope entryWin to the entry block and materialize exitWin at LblExit so no
            // window base pointer occupies a callee-saved hardware register across the hot loop body.
            bool shareStackWindow = !usesStrings && liveRegs.Length <= 5;
            ValObj entryStackObj = usesStrings
                ? fn.CheckNotNull(fn.ObjLoadObj(rtObj!.Value, layout.StackItemsOffset))
                : fn.CheckNotNull(fn.ArgObj(0));
            ValI32 entrySliceStart = minReg == 0 ? baseRegVal : fn.Add(baseRegVal, fn.ConstI32((int)minReg));
            ValWindow entryWin = fn.ObjSliceWindow(
                entryStackObj,
                entrySliceStart,
                sliceElementCount: spanRegs,
                lengthOffset: layout.JsValueArray.LengthOffset,
                dataOffset: layout.JsValueArray.DataOffset,
                elementSize: layout.JsValueArray.ElementSize,
                writable: shareStackWindow,
                allowObjLoad: false);

            // Emit zero-bounds-check entry load & guard for every live register straight from Stack.Items
            int elemBytes = layout.JsValueArray.ElementSize;
            for (int i = 0; i < liveRegs.Length; i++)
            {
                int byteOff = (int)(liveRegs[i] - minReg) * elemBytes;
                ValI64 bits = fn.WindowLoadI64(entryWin, byteOff);
                switch (regKinds[i])
                {
                    case RegKind.Int32:
                        fn.If(fn.Eq(IsInt(fn, bits), fn.ConstI32(0)),
                            () => fn.Return(fn.ConstI64(OSR_BAIL_NOSPILL | loopStart)));
                        fn.StoreLocal(ctx.LocI32[i], fn.ToI32(bits));
                        break;
                    case RegKind.Float64:
                        fn.If(fn.Eq(IsNumber(fn, bits), fn.ConstI32(0)),
                            () => fn.Return(fn.ConstI64(OSR_BAIL_NOSPILL | loopStart)));
                        fn.StoreLocal(ctx.LocF64[i], UnboxCheckedNumberToF64(fn, bits, ctx.ScratchF64));
                        break;
                    default:
                        fn.StoreLocal(ctx.LocI64[i], bits);
                        break;
                }
            }

            // Emit body instructions
            EmitInstructions(ctx, instrs, targetPcs, pcToIdx);

            // Fall-through at loopEnd = normal exit to loopEnd!
            if (!ctx.Unreachable)
            {
                fn.StoreLocal(ctx.LocRetPc, fn.ConstI64(loopEnd));
                fn.Jump(ctx.LblExit);
            }

            // Shared exit / bailout spill epilogue: write modified live registers directly back into Stack.Items
            fn.MarkLabel(ctx.LblExit);
            if (writtenRegs.Count > 0)
            {
                ValWindow exitWin;
                if (shareStackWindow)
                {
                    exitWin = entryWin;
                }
                else
                {
                    ValObj exitStackObj = usesStrings
                        ? fn.CheckNotNull(fn.ObjLoadObj(rtObj!.Value, layout.StackItemsOffset))
                        : fn.CheckNotNull(fn.ArgObj(0));
                    ValI32 exitBase = fn.ToI32(fn.ArgI64(1));
                    ValI32 exitSliceStart = minReg == 0 ? exitBase : fn.Add(exitBase, fn.ConstI32((int)minReg));
                    exitWin = fn.ObjSliceWindow(
                        exitStackObj,
                        exitSliceStart,
                        sliceElementCount: spanRegs,
                        lengthOffset: layout.JsValueArray.LengthOffset,
                        dataOffset: layout.JsValueArray.DataOffset,
                        elementSize: layout.JsValueArray.ElementSize,
                        writable: true,
                        allowObjLoad: false);
                }

                for (int i = 0; i < liveRegs.Length; i++)
                {
                    if (!writtenRegs.Contains(liveRegs[i])) continue;
                    int byteOff = (int)(liveRegs[i] - minReg) * elemBytes;
                    ValI64 boxed = regKinds[i] switch
                    {
                        RegKind.Int32 => BoxInt(fn, fn.LoadLocal(ctx.LocI32[i])),
                        RegKind.Float64 => BoxNumFromF64(fn, fn.LoadLocal(ctx.LocF64[i]), ctx.ScratchI64),
                        _ => fn.LoadLocal(ctx.LocI64[i])
                    };
                    fn.WindowStoreI64(exitWin, byteOff, boxed);
                }
            }
            // Pack backedge trip count into bits 32..61 on normal exit (ret >= 0)
            // so MicroJitTier can detect and permanently reject short-trip loops (including while-loops).
            ValI64 retVal = fn.LoadLocal(ctx.LocRetPc);
            fn.If(fn.GeS(retVal, fn.ConstI64(0)), () =>
            {
                ValI64 trips = fn.Sub(fn.ArgI64(2), fn.ToI64(fn.LoadLocal(ctx.LocFuel)));
                fn.StoreLocal(ctx.LocRetPc, fn.Or(retVal, fn.Shl(trips, fn.ConstI64(32))));
            });
            fn.Return(fn.LoadLocal(ctx.LocRetPc));

            var irModule = mb.Build(verify: true);
            CompilationOptions compilationOptions = createCompilationOptions(usesStrings, instrs.Count);
            var compiled = JitCompiler.Compile(irModule, compilationOptions);

            bool hasDeadline = rt.DeadlineTicks != 0;
            int fuelLimit = (hasDeadline ? 50_000 : 2_000_000) + 1024;
            ExecutionHandle handle = compiled.CreateHandle("osr_loop", new ExecutionOptions
            {
                Fuel = fuelLimit,
                MaxRecursionDepth = 64
            });

            return new CompiledOsrLoop(
                compiled,
                handle,
                loopStart,
                loopEnd,
                maxReg,
                hasUnboxedRegs,
                usesHeap,
                writesHeap,
                usesStrings,
                usesEpoch,
                rt.Epoch,
                rt.Realm,
                hasDeadline);
        }
        catch
        {
            return null;
        }
    }

    // -- Tier 1A: General Hot Function Compiler ---------------------------------------------------

    public static CompiledJsFunction? TryCompileFunction(
        JsRuntime rt,
        uint funcIndex,
        uint callBase,
        uint argc,
        RuntimeInteropLayout layout,
        CompilationOptions compilationOptions,
        bool forceBoxed = false)
    {
        FuncInfo fnInfo = rt.Funcs.Items[(int)funcIndex];
        if (fnInfo.Start == NIL || fnInfo.Generator || fnInfo.AsyncFn ||
            fnInfo.Kind is not (FuncKind.Normal or FuncKind.Method or FuncKind.Arrow) ||
            fnInfo.Prefix > 16 || fnInfo.Regs > 64)
            return null;

        // Only compile when argc matches Prefix (so ARG instructions are already satisfied)
        if (argc < fnInfo.Prefix)
            return null;

        uint startPc = fnInfo.Start + fnInfo.Prefix;
        uint endPc = fnInfo.Scalar != 0 ? fnInfo.Scalar : fnInfo.End;
        if (startPc >= endPc || endPc > (uint)rt.Code.Count)
            return null;

        if (!TryDecodeRegion(rt.Code.Items, startPc, endPc, out List<DecodedInstr> instrs))
            return null;

        if (instrs.Count > 128)
            return null;

        uint unit = fnInfo.Unit;
        uint firstSite = fnInfo.FirstSite;

        var regSet = new HashSet<uint>();
        var writtenRegs = new HashSet<uint>();
        var floatWrittenRegs = new HashSet<uint>();
        var nonIntWrittenRegs = new HashSet<uint>();
        var targetPcs = new HashSet<uint>();
        var pcToIdx = new Dictionary<uint, int>(instrs.Count);
        var siteSnapshots = new Dictionary<int, SiteSnapshot>();
        var inlinedCalls = new Dictionary<int, InlinedCallInfo>();
        HashSet<int>? stringIndexInstrs = null;
        Dictionary<uint, JsValue>? stringMethodRegs = null;
        HashSet<uint>? stringConstRegs = null;
        for (uint p = 0; p < fnInfo.Prefix; p++)
        {
            uint argIdxStack = callBase + 2 + p;
            if (argIdxStack < (uint)rt.Stack.Count && rt.Stack.Items[(int)argIdxStack].IsString)
                (stringConstRegs ??= new HashSet<uint>()).Add(5 + p);
        }
        bool usesEpoch = false;
        bool usesStrings = false;

        for (int i = 0; i < instrs.Count; i++)
            pcToIdx[instrs[i].Pc] = i;

        bool seenHeapWrite = false;
        bool usesHeap = false;
        bool hasBackedge = false;
        Frame dummyFrame = default;

        for (int i = 0; i < instrs.Count; i++)
        {
            DecodedInstr d = instrs[i];
            if (!ValidateAndAnalyzeInstr(
                    rt, dummyFrame, callBase, fnInfo.Prefix, unit, firstSite, d, isOsr: false,
                    startPc, endPc, pcToIdx,
                    regSet, writtenRegs, floatWrittenRegs, nonIntWrittenRegs, targetPcs,
                    i, siteSnapshots, inlinedCalls, ref stringIndexInstrs,
                    ref stringMethodRegs, ref stringConstRegs,
                    ref usesEpoch, ref usesStrings, out bool writesHeap, out bool instrUsesHeap))
            {
                return null;
            }

            if (instrUsesHeap)
                usesHeap = true;

            // Detect backward jumps (if a loop exists AND heap writes exist, let OSR handle it cleanly!)
            if ((d.Op == LOOP_LT) ||
                ((d.Op is JMP or JF or JT or JNULL or JDEF or JEMPTY or JFCMP) && d.B < d.NextPc))
            {
                hasBackedge = true;
            }

            if (writesHeap)
            {
                if (hasBackedge) return null; // let OSR handle loops with heap writes
                seenHeapWrite = true;
            }
            else if (seenHeapWrite)
            {
                // After a heap write in a Tier 1A function, ONLY allow non-bailing MOV/LOAD/RET!
                // Otherwise a bailout would re-execute the function in interpreter and double-apply the write.
                if (d.Op is not (RET or MOV or LOAD))
                    return null;
            }
        }

        if (usesStrings)
            usesHeap = true;

        // Check how many inputs (env, this, params) are actually read.
        // Functions with <= 4 scalar inputs and no string arena access stay on the scalar ABI so
        // heap-free functions qualify for MicroJit's DirectAbiKind.Scalar64; functions with > 4 inputs
        // or string arena access read parameters directly from Stack.Items via cooperative ObjPtr.
        bool needsEnv = regSet.Contains(1);
        bool needsThis = regSet.Contains(2);
        if (regSet.Contains(3) || regSet.Contains(4)) return null; // callee / new.target not passed
        uint paramCount = fnInfo.Prefix;
        int argSlots = (needsEnv ? 1 : 0) + (needsThis ? 1 : 0) + (int)paramCount;
        bool usesObjArg = usesStrings || argSlots > 4;

        // Ensure all input registers are in regSet
        for (uint p = 0; p < paramCount; p++) regSet.Add(5 + p);

        uint[] liveRegs = regSet.ToArray();
        Array.Sort(liveRegs);
        var regToSlot = new Dictionary<uint, int>(liveRegs.Length);
        var regKinds = new RegKind[liveRegs.Length];
        for (int i = 0; i < liveRegs.Length; i++)
        {
            regToSlot[liveRegs[i]] = i;
            regKinds[i] = RegKind.Boxed;
        }

        bool hasUnboxedRegs = false;
        if (!forceBoxed)
        {
            // Specialize read-only numeric parameters from live call-site argument types
            JsValue[] stack = rt.Stack.Items;
            for (uint p = 0; p < paramCount; p++)
            {
                uint r = 5 + p;
                if (writtenRegs.Contains(r)) continue;
                uint argIdxStack = callBase + 2 + p;
                if (argIdxStack >= (uint)rt.Stack.Count) continue;
                JsValue arg = stack[(int)argIdxStack];
                int slot = regToSlot[r];
                if (arg.IsInt)
                {
                    regKinds[slot] = RegKind.Int32;
                    hasUnboxedRegs = true;
                }
                else if (arg.IsDouble)
                {
                    regKinds[slot] = RegKind.Float64;
                    hasUnboxedRegs = true;
                }
            }

            // In pure straight-line basic-block functions (no branches/loops), also specialize numeric
            // intermediate registers using a sound monotone lattice (Unset -> Int32 -> Float64 -> Boxed).
            if (!hasBackedge && targetPcs.Count == 0)
            {
                hasUnboxedRegs |= InferStraightLineRegKinds(rt, instrs, paramCount, inlinedCalls, regToSlot, regKinds);
            }
        }

        try
        {
            var mb = new IrModuleBuilder();
            IrFunctionBuilder fn;
            ValObj? rtObj = null;
            ValObj? latinObj = null;
            ValObj? stackObj = null;

            if (usesObjArg)
            {
                // Signature: (obj0: ObjPtr [JsRuntime if usesStrings else JsValue[]], callBase: I64, envBits: I64, thisBits: I64) -> I64
                fn = mb.DefineFunction("js_fn", IrType.I64, IrType.ObjPtr, IrType.I64, IrType.I64, IrType.I64);
                if (usesStrings)
                {
                    rtObj = fn.CheckNotNull(fn.ArgObj(0));
                    if (paramCount > 0)
                        stackObj = fn.CheckNotNull(fn.ObjLoadObj(rtObj.Value, layout.StackItemsOffset));
                    latinObj = fn.CheckNotNull(fn.ObjLoadObj(rtObj.Value, layout.LatinItemsOffset));
                }
                else
                {
                    stackObj = fn.CheckNotNull(fn.ArgObj(0));
                }
            }
            else
            {
                var paramTypes = new IrType[Math.Max(1, argSlots)];
                for (int i = 0; i < paramTypes.Length; i++) paramTypes[i] = IrType.I64;
                fn = mb.DefineFunction("js_fn", IrType.I64, paramTypes);
            }

            LocalI32 dummyFuel = fn.DeclareLocalI32();

            var ctx = new EmitContext(
                rt, fn, fnInfo, unit, firstSite,
                isOsr: false, startPc, endPc,
                liveRegs, regToSlot, regKinds,
                siteSnapshots, inlinedCalls, stringIndexInstrs,
                dummyFuel, layout, rtObj, latinObj);

            // Initialize all locals to safe defaults, then load & guard passed args
            for (int i = 0; i < liveRegs.Length; i++)
            {
                switch (regKinds[i])
                {
                    case RegKind.Int32: fn.StoreLocal(ctx.LocI32[i], fn.ConstI32(0)); break;
                    case RegKind.Float64: fn.StoreLocal(ctx.LocF64[i], fn.ConstF64(0.0)); break;
                    default: fn.StoreLocal(ctx.LocI64[i], fn.ConstI64(UNDEFINED_BITS_I64)); break;
                }
            }

            void StoreIncomingParam(uint p, ValI64 argBits)
            {
                int slot = regToSlot[5 + p];
                switch (regKinds[slot])
                {
                    case RegKind.Int32:
                        fn.If(fn.Eq(IsInt(fn, argBits), fn.ConstI32(0)), () => fn.Jump(ctx.LblExit));
                        fn.StoreLocal(ctx.LocI32[slot], fn.ToI32(argBits));
                        break;
                    case RegKind.Float64:
                        fn.If(fn.Eq(IsNumber(fn, argBits), fn.ConstI32(0)), () => fn.Jump(ctx.LblExit));
                        fn.StoreLocal(ctx.LocF64[slot], UnboxCheckedNumberToF64(fn, argBits, ctx.ScratchF64));
                        break;
                    default:
                        fn.StoreLocal(ctx.LocI64[slot], argBits);
                        break;
                }
            }

            if (usesObjArg)
            {
                if (needsEnv)
                    fn.StoreLocal(ctx.LocI64[regToSlot[1]], fn.ArgI64(2));
                if (needsThis)
                    fn.StoreLocal(ctx.LocI64[regToSlot[2]], fn.ArgI64(3));
                if (paramCount > 0)
                {
                    ValI32 argStart = fn.Add(fn.ToI32(fn.ArgI64(1)), fn.ConstI32(2));
                    ValWindow argsWin = fn.ObjSliceWindow(
                        stackObj!.Value,
                        argStart,
                        sliceElementCount: (int)paramCount,
                        lengthOffset: layout.JsValueArray.LengthOffset,
                        dataOffset: layout.JsValueArray.DataOffset,
                        elementSize: layout.JsValueArray.ElementSize,
                        writable: false,
                        allowObjLoad: false);
                    int elemBytes = layout.JsValueArray.ElementSize;
                    for (uint p = 0; p < paramCount; p++)
                        StoreIncomingParam(p, fn.WindowLoadI64(argsWin, (int)p * elemBytes));
                }
            }
            else
            {
                int argIdx = 0;
                if (needsEnv)
                    fn.StoreLocal(ctx.LocI64[regToSlot[1]], fn.ArgI64(argIdx++));
                if (needsThis)
                    fn.StoreLocal(ctx.LocI64[regToSlot[2]], fn.ArgI64(argIdx++));
                for (uint p = 0; p < paramCount; p++)
                    StoreIncomingParam(p, fn.ArgI64(argIdx++));
            }

            EmitInstructions(ctx, instrs, targetPcs, pcToIdx);

            if (!ctx.Unreachable)
                fn.Return(fn.ConstI64(UNDEFINED_BITS_I64));

            // Bailout label returns Empty
            fn.MarkLabel(ctx.LblExit);
            fn.Return(fn.ConstI64(EMPTY_BITS_I64));

            var irModule = mb.Build(verify: true);
            var compiled = JitCompiler.Compile(irModule, compilationOptions);

            bool hasDeadline = rt.DeadlineTicks != 0;
            ExecutionHandle handle = compiled.CreateHandle("js_fn", new ExecutionOptions
            {
                Fuel = hasDeadline ? 50_000 : (usesObjArg ? 250_000 : 10_000_000),
                MaxRecursionDepth = 64,
                SuppressGcTransition = !hasBackedge
            });

            return new CompiledJsFunction(
                compiled,
                handle,
                funcIndex,
                paramCount,
                needsEnv,
                needsThis,
                paramCount,
                hasUnboxedRegs,
                usesHeap,
                seenHeapWrite,
                usesObjArg,
                usesStrings,
                hasBackedge,
                usesEpoch,
                rt.Epoch,
                rt.Realm,
                hasDeadline);
        }
        catch
        {
            return null;
        }
    }

    private static bool InferStraightLineRegKinds(
        JsRuntime rt,
        List<DecodedInstr> instrs,
        uint paramCount,
        Dictionary<int, InlinedCallInfo> inlinedCalls,
        Dictionary<uint, int> regToSlot,
        RegKind[] regKinds)
    {
        // Lattice values per live slot: 0 = Unset, 1 = Int32, 2 = Float64, 3 = Boxed
        int n = regKinds.Length;
        var lat = new byte[n];
        var defined = new bool[n];

        for (int i = 0; i < n; i++)
        {
            if (regKinds[i] == RegKind.Int32) { lat[i] = 1; defined[i] = true; }
            else if (regKinds[i] == RegKind.Float64) { lat[i] = 2; defined[i] = true; }
        }
        foreach (var kv in regToSlot)
        {
            if (kv.Key < 5 + paramCount)
            {
                defined[kv.Value] = true;
                if (lat[kv.Value] == 0) lat[kv.Value] = 3;
            }
        }

        // First scan: any register read before its first write must stay Boxed (holds Undefined).
        for (int i = 0; i < instrs.Count; i++)
        {
            DecodedInstr d = instrs[i];
            uint op = d.Op;
            void CheckRead(uint reg)
            {
                if (regToSlot.TryGetValue(reg, out int s) && !defined[s])
                    lat[s] = 3;
            }
            if (op >= BIN && op < UN)
            {
                CheckRead(d.B);
                if (IsRhsReg(d.C, out uint rr)) CheckRead(rr);
                defined[regToSlot[d.A]] = true;
            }
            else if (op == MOV || op == UN || op == AS_NUM || op == UPDATE)
            {
                CheckRead(d.B);
                defined[regToSlot[d.A]] = true;
            }
            else if (op == LOAD)
            {
                defined[regToSlot[d.A]] = true;
            }
            else if (op == STEP_LOCAL)
            {
                CheckRead(d.A);
                defined[regToSlot[d.A]] = true;
            }
            else if (op == GET)
            {
                CheckRead(d.B);
                defined[regToSlot[d.A]] = true;
            }
            else if (op == INDEX)
            {
                CheckRead(d.B);
                CheckRead(d.C);
                defined[regToSlot[d.A]] = true;
            }
            else if (op is INVOKE or CALL && inlinedCalls.TryGetValue(i, out InlinedCallInfo ic))
            {
                CheckRead(d.B);
                if (op == INVOKE)
                {
                    if (ic.InvokeParam != 0) CheckRead(ic.InvokeParam - 1);
                }
                else
                {
                    CheckRead(d.B + 1);
                    if (ic.QuickHasArg) CheckRead(d.B + 2);
                }
                defined[regToSlot[d.A]] = true;
            }
            else if (op == SCOPED || op == TOP)
            {
                defined[regToSlot[d.A]] = true;
            }
            else if (op == CLEAR)
            {
                for (uint k = 0; k < d.B; k++)
                {
                    int s = regToSlot[d.A + k];
                    lat[s] = 3;
                    defined[s] = true;
                }
            }
            else if (op == RET || op == CHECK)
            {
                CheckRead(d.A);
            }
            else if (op == PUT)
            {
                CheckRead(d.A);
                CheckRead(d.B);
            }
            else if (op == SETINDEX)
            {
                CheckRead(d.A);
                CheckRead(d.B);
                CheckRead(d.C);
            }
            else if (op == SET_SCOPED || op == SET_TOP)
            {
                CheckRead(d.A);
            }
        }

        static byte Join(byte cur, byte incoming)
        {
            if (cur == 0) return incoming;
            if (cur == 3 || incoming == 3) return 3;
            return cur > incoming ? cur : incoming;
        }

        byte RhsKind(uint c)
        {
            if (IsRhsReg(c, out uint rr)) return lat[regToSlot[rr]];
            if (IsRhsImm(c, out _)) return 1;
            if (IsRhsConst(c, out uint ci) && ci < (uint)rt.Consts.Count)
            {
                JsValue cv = rt.Consts.Items[(int)ci];
                if (cv.IsInt) return 1;
                if (cv.IsDouble) return 2;
            }
            return 3;
        }

        // Fixed-point propagation (converges in <= 3 passes for straight-line code)
        bool changed = true;
        for (int pass = 0; pass < 8 && changed; pass++)
        {
            changed = false;
            for (int i = 0; i < instrs.Count; i++)
            {
                DecodedInstr d = instrs[i];
                uint op = d.Op;
                if (op == RET || op == CHECK || op == PUT || op == SETINDEX || op == SET_SCOPED || op == SET_TOP || op == CLEAR)
                    continue;
                if (!regToSlot.TryGetValue(d.A, out int dstSlot))
                    continue;

                byte prod = 3;
                if (op >= BIN && op < UN)
                {
                    uint k = op - BIN;
                    if (k == 3)
                    {
                        prod = 2; // division always produces F64
                    }
                    else if (k is 6 or 7 or 9 or 10 or 11)
                    {
                        prod = 1; // bitwise ops always produce I32
                    }
                    else if (k is 0 or 1 or 2 or 4)
                    {
                        byte lk = lat[regToSlot[d.B]];
                        byte rk = RhsKind(d.C);
                        if (lk == 1 && rk == 1) prod = 1;
                        else if ((lk is 1 or 2) && (rk is 1 or 2)) prod = 2;
                        else prod = 3;
                    }
                    else
                    {
                        prod = 3; // comparisons produce Bool, >>> can exceed I32
                    }
                }
                else if (op == LOAD)
                {
                    uint ci = d.B | (d.C << 8);
                    JsValue cv = rt.Consts.Items[(int)ci];
                    prod = cv.IsInt ? (byte)1 : cv.IsDouble ? (byte)2 : (byte)3;
                }
                else if (op == MOV || op == AS_NUM)
                {
                    byte sk = lat[regToSlot[d.B]];
                    prod = sk == 0 ? (byte)3 : sk;
                }
                else if (op == UN)
                {
                    if (d.C == 3) prod = 1;
                    else if (d.C is 0 or 1)
                    {
                        byte sk = lat[regToSlot[d.B]];
                        prod = sk == 2 ? (byte)2 : sk == 1 ? (byte)2 : (byte)3;
                    }
                    else prod = 3;
                }
                else if (op == STEP_LOCAL)
                {
                    byte sk = lat[dstSlot];
                    prod = sk is 1 or 2 ? sk : (byte)3;
                }

                byte next = Join(lat[dstSlot], prod);
                if (next != lat[dstSlot])
                {
                    lat[dstSlot] = next;
                    changed = true;
                }
            }
        }

        bool anyUnboxed = false;
        for (int i = 0; i < n; i++)
        {
            if (lat[i] == 1) { regKinds[i] = RegKind.Int32; anyUnboxed = true; }
            else if (lat[i] == 2) { regKinds[i] = RegKind.Float64; anyUnboxed = true; }
            else regKinds[i] = RegKind.Boxed;
        }
        return anyUnboxed;
    }

    // -- Pass 1: Validation, Live Register Collection & IC Snapshotting ---------------------------

    private static bool ValidateAndAnalyzeInstr(
        JsRuntime rt,
        Frame frame,
        uint callBase,
        uint paramCount,
        uint unit,
        uint firstSite,
        DecodedInstr d,
        bool isOsr,
        uint regionStart,
        uint regionEnd,
        Dictionary<uint, int> pcToIdx,
        HashSet<uint> regSet,
        HashSet<uint> writtenRegs,
        HashSet<uint> floatWrittenRegs,
        HashSet<uint> nonIntWrittenRegs,
        HashSet<uint> targetPcs,
        int instrIndex,
        Dictionary<int, SiteSnapshot> siteSnapshots,
        Dictionary<int, InlinedCallInfo> inlinedCalls,
        ref HashSet<int>? stringIndexInstrs,
        ref Dictionary<uint, JsValue>? stringMethodRegs,
        ref HashSet<uint>? stringConstRegs,
        ref bool usesEpoch,
        ref bool usesStrings,
        out bool writesHeap,
        out bool usesHeap)
    {
        writesHeap = false;
        usesHeap = false;
        uint op = d.Op;

        bool IsTier1ParamString(uint reg)
        {
            if (isOsr || reg < 5 || reg >= 5 + paramCount) return false;
            uint idx = callBase + 2 + (reg - 5);
            return idx < (uint)rt.Stack.Count && rt.Stack.Items[(int)idx].IsString;
        }

        static bool IsSingleLatinCharConst(JsValue v) =>
            v.IsString && v.Ix >= CHAR_CELLS && v.Ix < CHAR_CELLS + 512u;

        if ((op >= BIN && op < UN) || op == JFCMP)
        {
            bool branch = op == JFCMP;
            uint k = branch ? d.BranchCmpKind : (op - BIN);
            if (k == 5 || k >= 20) return false; // skip Exp (5), In (20), InstanceOf (21)

            if (branch)
            {
                stringMethodRegs?.Clear();
                regSet.Add(d.A);
                if (d.C != NIL)
                {
                    if (IsRhsReg(d.C, out uint rhsReg)) regSet.Add(rhsReg);
                    else if (IsRhsConst(d.C, out uint ci))
                    {
                        if (ci >= (uint)rt.Consts.Count) return false;
                        JsValue cv = rt.Consts.Items[(int)ci];
                        if (!cv.IsNumber && !(k is 14 or 15 && IsSingleLatinCharConst(cv)))
                            return false;
                    }
                }
                if (d.B >= regionStart && d.B < regionEnd)
                {
                    if (!pcToIdx.ContainsKey(d.B)) return false;
                    targetPcs.Add(d.B);
                }
                else if (!isOsr) return false;
            }
            else
            {
                // Avoid compiling Tier 1A string concatenation (`"a" + x`) which always bails out.
                if (!isOsr && k == 0)
                {
                    if ((stringConstRegs is not null && stringConstRegs.Contains(d.B)) || IsTier1ParamString(d.B))
                        return false;
                    if (IsRhsReg(d.C, out uint addRhs) &&
                        ((stringConstRegs is not null && stringConstRegs.Contains(addRhs)) || IsTier1ParamString(addRhs)))
                        return false;
                }

                regSet.Add(d.A);
                regSet.Add(d.B);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                bool rhsIsDoubleConst = false;
                if (IsRhsReg(d.C, out uint rhsReg))
                {
                    regSet.Add(rhsReg);
                }
                else if (IsRhsConst(d.C, out uint ci))
                {
                    if (ci >= (uint)rt.Consts.Count) return false;
                    JsValue cv = rt.Consts.Items[(int)ci];
                    if (k == 4)
                    {
                        if (!cv.IsInt) return false;
                    }
                    else if (!cv.IsNumber && !(k is 14 or 15 && IsSingleLatinCharConst(cv)))
                    {
                        return false;
                    }
                    if (cv.IsDouble) rhsIsDoubleConst = true;
                }

                if (k >= 12) nonIntWrittenRegs.Add(d.A); // produces Bool
                else if (k == 3 || k == 8 || rhsIsDoubleConst) floatWrittenRegs.Add(d.A); // /, >>> (uint32), or double const
            }
            return true;
        }

        switch (op)
        {
            case MOV:
                regSet.Add(d.A);
                regSet.Add(d.B);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                if (stringConstRegs is not null)
                {
                    if (stringConstRegs.Contains(d.B)) stringConstRegs.Add(d.A);
                    else stringConstRegs.Remove(d.A);
                }
                return true;

            case LOAD:
                {
                    uint ci = d.B | (d.C << 8);
                    if (ci >= (uint)rt.Consts.Count) return false;
                    regSet.Add(d.A);
                    writtenRegs.Add(d.A);
                    stringMethodRegs?.Remove(d.A);
                    JsValue cv = rt.Consts.Items[(int)ci];
                    if (cv.IsDouble)
                    {
                        floatWrittenRegs.Add(d.A);
                        stringConstRegs?.Remove(d.A);
                    }
                    else if (!cv.IsInt)
                    {
                        nonIntWrittenRegs.Add(d.A);
                        if (cv.IsString) (stringConstRegs ??= new HashSet<uint>()).Add(d.A);
                        else stringConstRegs?.Remove(d.A);
                    }
                    else
                    {
                        stringConstRegs?.Remove(d.A);
                    }
                    return true;
                }

            case UN:
                if (d.C is not (0 or 1 or 2 or 3 or 5)) return false;
                regSet.Add(d.A);
                regSet.Add(d.B);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                if (d.C is 2 or 5) nonIntWrittenRegs.Add(d.A);
                return true;

            case AS_NUM:
                regSet.Add(d.A);
                regSet.Add(d.B);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                return true;

            case UPDATE:
                regSet.Add(d.A);
                regSet.Add(d.B);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                return true;

            case STEP_LOCAL:
                regSet.Add(d.A);
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                return true;

            case LOOP_LT:
                stringMethodRegs?.Clear();
                regSet.Add(d.A);
                writtenRegs.Add(d.A);
                stringConstRegs?.Remove(d.A);
                if (IsRhsReg(d.C, out uint lrhs)) regSet.Add(lrhs);
                else if (IsRhsConst(d.C, out uint lci))
                {
                    if (lci >= (uint)rt.Consts.Count || !rt.Consts.Items[(int)lci].IsNumber)
                        return false;
                }
                if (d.B >= regionStart && d.B < regionEnd)
                {
                    if (!pcToIdx.ContainsKey(d.B)) return false;
                    targetPcs.Add(d.B);
                }
                else if (!isOsr) return false;
                return true;

            case JMP:
            case JF:
            case JT:
            case JNULL:
            case JDEF:
            case JEMPTY:
                stringMethodRegs?.Clear();
                if (op != JMP) regSet.Add(d.A);
                if (d.B >= regionStart && d.B < regionEnd)
                {
                    if (!pcToIdx.ContainsKey(d.B)) return false;
                    targetPcs.Add(d.B);
                }
                else if (!isOsr) return false;
                return true;

            case GET:
            case PUT:
                {
                    uint site = d.C + firstSite;
                    if (site >= (uint)rt.Sites.Count) return false;
                    regSet.Add(d.A);
                    regSet.Add(d.B);
                    usesHeap = true;
                    if (op == GET)
                    {
                        writtenRegs.Add(d.A);
                        stringMethodRegs?.Remove(d.A);
                        stringConstRegs?.Remove(d.A);
                    }
                    else
                    {
                        writesHeap = true;
                    }

                    SiteSnapshot snap = SnapshotSite(rt, site, isGet: op == GET);
                    if (snap.Count == 0 && !snap.IsArrayLength && snap.InheritedShape == 0 && snap.InheritedStringHolder == 0)
                        return false; // unpopulated IC -> wait until warmed or let interpreter handle
                    if (snap.InheritedStringHolder != 0)
                    {
                        nonIntWrittenRegs.Add(d.A);
                        (stringMethodRegs ??= new Dictionary<uint, JsValue>())[d.A] =
                            new JsValue(rt.Heap.Items[(int)snap.InheritedStringHolder]);
                    }
                    if (snap.UsesEpoch) usesEpoch = true;
                    siteSnapshots[instrIndex] = snap;
                    return true;
                }

            case INDEX:
            case SETINDEX:
                if (isOsr)
                {
                    // Pre-check live operands before compiling:
                    // - For INDEX on flat Latin-1 strings, specialize to direct cooperative ObjPtr Latin.Items reads.
                    // - For INDEX/SETINDEX on dense arrays, reject non-array targets, frozen arrays on write,
                    //   out-of-bounds indices, and EMPTY slots (array-fill/append loops) so we never compile a
                    //   loop guaranteed to bail out immediately on EmitIndex.
                    uint objSlot = frame.Base + d.B;
                    uint keySlot = frame.Base + d.C;
                    if (objSlot >= (uint)rt.Stack.Count || keySlot >= (uint)rt.Stack.Count)
                        return false;

                    JsValue obj = rt.Stack.Items[(int)objSlot];
                    JsValue key = rt.Stack.Items[(int)keySlot];
                    if (!key.IsInt)
                        return false;

                    int k = key.AsInt;
                    if (op == INDEX && obj.IsString)
                    {
                        ulong hdr = rt.Heap.Items[(int)obj.Ix];
                        if ((hdr & (HF_ROPE | HF_WIDE)) != 0 || (uint)k >= (uint)hdr)
                            return false;
                        (stringIndexInstrs ??= new HashSet<int>()).Add(instrIndex);
                        usesStrings = true;
                        nonIntWrittenRegs.Add(d.A);
                    }
                    else
                    {
                        if (!obj.IsObject)
                            return false;

                        uint hi32 = (uint)(rt.Heap.Items[(int)obj.Ix] >> 32);
                        uint mask = op == INDEX ? 0xFFu : 0x08FFu;
                        if ((hi32 & mask) != CLASS_ARRAY)
                            return false;

                        uint listIx = (uint)rt.Heap.Items[(int)(obj.Ix + 1)];
                        uint cap = (uint)rt.Heap.Items[(int)listIx];
                        if ((uint)k >= cap || rt.Heap.Items[(int)(listIx + 1 + (uint)k)] == JsValue.Empty.Bits)
                            return false;
                    }
                }
                else
                {
                    // Pre-check Tier 1A parameter/string arguments to avoid compiling string-keyed object indexing (`obj[key]`).
                    if (stringConstRegs is not null && stringConstRegs.Contains(d.C))
                        return false;
                    if (d.C >= 5 && d.C < 5 + paramCount)
                    {
                        uint keyIdx = callBase + 2 + (d.C - 5);
                        if (keyIdx < (uint)rt.Stack.Count && !rt.Stack.Items[(int)keyIdx].IsInt)
                            return false;
                    }
                    if (d.B >= 5 && d.B < 5 + paramCount)
                    {
                        uint objIdx = callBase + 2 + (d.B - 5);
                        if (objIdx < (uint)rt.Stack.Count)
                        {
                            JsValue obj = rt.Stack.Items[(int)objIdx];
                            if (!obj.IsObject || rt.KindOf(obj.Ix) != CLASS_ARRAY)
                                return false;
                        }
                    }
                }
                regSet.Add(d.A);
                regSet.Add(d.B);
                regSet.Add(d.C);
                usesHeap = true;
                if (op == INDEX)
                {
                    writtenRegs.Add(d.A);
                    stringMethodRegs?.Remove(d.A);
                    stringConstRegs?.Remove(d.A);
                }
                else
                {
                    writesHeap = true;
                }
                return true;

            case SCOPED:
                regSet.Add(1);
                regSet.Add(d.A);
                usesHeap = true;
                writtenRegs.Add(d.A);
                stringMethodRegs?.Remove(d.A);
                stringConstRegs?.Remove(d.A);
                return true;

            case SET_SCOPED:
                regSet.Add(1);
                regSet.Add(d.A);
                usesHeap = true;
                writesHeap = true;
                return true;

            case TOP:
            case SET_TOP:
                {
                    Unit u = rt.Units[(int)unit];
                    if (d.B >= (uint)u.Bindings.Count) return false;
                    NameIC hit = u.Bindings.Items[(int)d.B];
                    if (hit.Scope == 0) return false;
                    if (op == TOP ? hit.Accessor : !hit.Writable) return false;
                    if ((d.C & 127u) != 0) regSet.Add(1);
                    regSet.Add(d.A);
                    usesHeap = true;
                    if (op == TOP)
                    {
                        writtenRegs.Add(d.A);
                        stringMethodRegs?.Remove(d.A);
                        stringConstRegs?.Remove(d.A);
                    }
                    else
                    {
                        writesHeap = true;
                    }
                    return true;
                }

            case INVOKE:
            case BARE_CALL:
            case CALL:
                {
                    if (!isOsr && op != INVOKE && !(op == CALL && stringMethodRegs is not null && stringMethodRegs.ContainsKey(d.B)))
                        return false;
                    if (!TryAnalyzeInlinedCall(
                            rt, frame, firstSite, d, isOsr, stringMethodRegs, regSet, writtenRegs, nonIntWrittenRegs,
                            out InlinedCallInfo info, out bool callWritesHeap, out bool callUsesStrings))
                        return false;
                    usesHeap = true;
                    if (info.UsesEpoch) usesEpoch = true;
                    if (callWritesHeap) writesHeap = true;
                    if (callUsesStrings) usesStrings = true;
                    stringMethodRegs?.Remove(d.A);
                    stringConstRegs?.Remove(d.A);
                    inlinedCalls[instrIndex] = info;
                    return true;
                }

            case RET:
                regSet.Add(d.A);
                return true;

            case EXIT:
                if (!isOsr) return false;
                regSet.Add(d.A);
                return true;

            case CLEAR:
                for (uint k = 0; k < d.B; k++)
                {
                    regSet.Add(d.A + k);
                    writtenRegs.Add(d.A + k);
                    nonIntWrittenRegs.Add(d.A + k);
                    stringMethodRegs?.Remove(d.A + k);
                    stringConstRegs?.Remove(d.A + k);
                }
                return true;

            case CHECK:
                regSet.Add(d.A);
                return true;

            default:
                return false;
        }
    }

    private static SiteSnapshot SnapshotSite(JsRuntime rt, uint site, bool isGet)
    {
        ref Site st = ref rt.Sites.Items[(int)site];
        var snap = new SiteSnapshot();
        if (isGet && st.Key.Bits == Sym.LENGTH.Bits)
            snap.IsArrayLength = true;

        int cnt = 0;
        for (int i = 0; i < 4; i++)
        {
            uint sh = st.Shapes[i];
            if (sh == 0) continue;
            bool watched = (st.Watched & (1 << i)) != 0;
            if (watched && (!isGet || st.Epoch != rt.Epoch)) continue;
            uint off = st.Slots[i];
            switch (cnt)
            {
                case 0: snap.S0 = sh; snap.O0 = off; snap.W0 = watched; break;
                case 1: snap.S1 = sh; snap.O1 = off; snap.W1 = watched; break;
                case 2: snap.S2 = sh; snap.O2 = off; snap.W2 = watched; break;
                case 3: snap.S3 = sh; snap.O3 = off; snap.W3 = watched; break;
            }
            if (watched) snap.UsesEpoch = true;
            cnt++;
        }
        snap.Count = cnt;

        if (isGet && st.Inherited != 0 && st.Holder != 0 &&
            st.Slot == DATA_SLOT && st.Epoch == rt.Epoch)
        {
            if (st.Inherited == OF_STRING)
            {
                snap.InheritedStringHolder = st.Holder;
                snap.UsesEpoch = true;
            }
            else
            {
                snap.InheritedShape = st.Inherited;
                snap.InheritedHolder = st.Holder;
                snap.UsesEpoch = true;
            }
        }

        return snap;
    }

    private static bool TryAnalyzeInlinedCall(
        JsRuntime rt,
        Frame frame,
        uint firstSite,
        DecodedInstr d,
        bool isOsr,
        Dictionary<uint, JsValue>? stringMethodRegs,
        HashSet<uint> regSet,
        HashSet<uint> writtenRegs,
        HashSet<uint> nonIntWrittenRegs,
        out InlinedCallInfo info,
        out bool writesHeap,
        out bool usesStrings)
    {
        info = default;
        writesHeap = false;
        usesStrings = false;

        JsValue expectedFunc = default;
        uint argc;

        if (d.Op == INVOKE)
        {
            uint site = d.C + firstSite;
            if (site >= (uint)rt.Sites.Count) return false;
            ref Site st = ref rt.Sites.Items[(int)site];
            if (st.Slot != DATA_SLOT || st.Holder == 0 || st.Inherited == 0 || st.Epoch != rt.Epoch)
                return false;

            expectedFunc = new JsValue(rt.Heap.Items[(int)st.Holder]);
            info.IsInvoke = true;
            info.InvokeSite = site;
            info.InvokeShape = st.Inherited;
            info.InvokeHolder = st.Holder;
            info.InvokeParam = st.Parameter;
            info.UsesEpoch = true;
            argc = st.Parameter == 0 ? 0u : 1u;

            if (st.Inherited == OF_STRING)
            {
                if (!expectedFunc.IsObject || rt.KindOf(expectedFunc.Ix) != CLASS_NATIVE)
                    return false;
                byte quick = rt.QuickNumber(expectedFunc);
                if (quick is not (JsRuntime.Q_CHAR_CODE_AT or JsRuntime.Q_CHAR_AT))
                    return false;

                info.QuickNative = quick;
                info.QuickHasArg = st.Parameter != 0;
                info.ExpectedFunc = expectedFunc;
                regSet.Add(d.B);
                if (st.Parameter != 0) regSet.Add((uint)(st.Parameter - 1));
                regSet.Add(d.A);
                writtenRegs.Add(d.A);
                if (quick == JsRuntime.Q_CHAR_AT)
                    nonIntWrittenRegs.Add(d.A);
                usesStrings = true;
                return true;
            }

            if (!isOsr)
                return false;

            regSet.Add(d.B);
            if (st.Parameter != 0) regSet.Add((uint)(st.Parameter - 1));
        }
        else
        {
            argc = d.C;
            if (argc > 4) return false;

            bool fromStringMethodGet = d.Op == CALL && stringMethodRegs is not null && stringMethodRegs.TryGetValue(d.B, out expectedFunc);
            if (!fromStringMethodGet)
            {
                if (!isOsr) return false;
                expectedFunc = rt.Stack.Items[(int)(frame.Base + d.B)];
            }

            if (d.Op == CALL && argc <= 1 && expectedFunc.IsObject && rt.KindOf(expectedFunc.Ix) == CLASS_NATIVE)
            {
                byte quick = rt.QuickNumber(expectedFunc);
                if (quick is JsRuntime.Q_CHAR_CODE_AT or JsRuntime.Q_CHAR_AT)
                {
                    info.QuickNative = quick;
                    info.QuickHasArg = argc == 1;
                    info.ExpectedFunc = expectedFunc;
                    regSet.Add(d.B);
                    regSet.Add(d.B + 1);
                    if (argc == 1) regSet.Add(d.B + 2);
                    regSet.Add(d.A);
                    writtenRegs.Add(d.A);
                    if (quick == JsRuntime.Q_CHAR_AT)
                        nonIntWrittenRegs.Add(d.A);
                    usesStrings = true;
                    return true;
                }
            }

            if (!isOsr) return false;

            regSet.Add(d.B);
            if (d.Op == CALL) regSet.Add(d.B + 1);
            for (uint k = 0; k < argc; k++) regSet.Add(d.B + 2 + k);
        }

        if (!expectedFunc.IsObject || rt.KindOf(expectedFunc.Ix) != CLASS_FUNCTION)
            return false;

        uint calleeIdx = (uint)rt.Heap.Items[(int)(expectedFunc.Ix + 2)];
        FuncInfo callee = rt.Funcs.Items[(int)calleeIdx];
        if (rt.Units[(int)callee.Unit].Realm != rt.Realm)
            return false;

        info.ExpectedFunc = expectedFunc;
        info.CalleeFuncIndex = calleeIdx;

        if (callee.Leaf != 0)
        {
            uint leafOp = (callee.Leaf & 255u) - BIN;
            if (leafOp == 5 || leafOp >= 20) return false;
            uint la = (callee.Leaf >> 8) & 255u;
            uint lb = callee.Leaf >> 16;
            if (la < 128 && la >= argc) return false;
            if (lb < 128 && lb >= argc) return false;
            info.Leaf = callee.Leaf;
            regSet.Add(d.A);
            writtenRegs.Add(d.A);
            return true;
        }

        if (callee.Expression.Op != 0)
        {
            InlineExpr e = callee.Expression;
            // Validate Left
            if (e.Left >= FROM_NAME)
            {
                // Only support FROM_SCOPE (captured closure slot like `counter`)
                if ((e.Left & FROM_SCOPE) == 0) return false;
            }
            else
            {
                uint fieldSite = e.Left ^ FROM_FIELD;
                if (!SnapshotFieldSite(rt, fieldSite, out info.ExprLeftShape, out info.ExprLeftInlineOff, out info.ExprLeftArrayLen))
                    return false;
            }

            if (e.Op == GET)
            {
                if (e.Right != NIL)
                {
                    if (!SnapshotFieldSite(rt, e.Right, out info.ExprSecondShape, out info.ExprSecondInlineOff, out info.ExprSecondArrayLen))
                        return false;
                }
            }
            else if (e.Op == INDEX)
            {
                if (e.Right >= argc) return false;
            }
            else
            {
                uint binOp = (e.Op & 255u) - BIN;
                if (binOp == 5 || binOp >= 20) return false;
                if (e.Op >= UPDATE_NAME)
                {
                    if (e.Left < FROM_NAME || (e.Left & FROM_SCOPE) == 0) return false;
                    writesHeap = true;
                }
                if (e.Right < 128)
                {
                    if (e.Right >= argc) return false;
                }
                else if (e.Right >= 256)
                {
                    if (e.Right >= FROM_NAME)
                    {
                        if ((e.Right & FROM_SCOPE) == 0) return false;
                    }
                    else
                    {
                        uint rSite = e.Right ^ FROM_FIELD;
                        if (!SnapshotFieldSite(rt, rSite, out info.ExprRightShape, out info.ExprRightInlineOff, out info.ExprRightArrayLen))
                            return false;
                    }
                }
            }

            info.Expr = e;
            regSet.Add(d.A);
            writtenRegs.Add(d.A);
            return true;
        }

        return false;
    }

    private static bool SnapshotFieldSite(JsRuntime rt, uint site, out uint shape, out uint inlineOff, out bool isArrayLen)
    {
        shape = 0;
        inlineOff = 0;
        isArrayLen = false;
        if (site >= (uint)rt.Sites.Count) return false;
        ref Site st = ref rt.Sites.Items[(int)site];
        isArrayLen = st.Key.Bits == Sym.LENGTH.Bits;
        if (st.Shapes[0] != 0 && st.InlineOffset != 0 && (st.Watched & 1) == 0)
        {
            shape = st.Shapes[0];
            inlineOff = st.InlineOffset;
            return true;
        }
        return isArrayLen;
    }

    // -- Pass 2: IR Emission Context & Instruction Lowering ---------------------------------------

    private sealed class EmitContext
    {
        public readonly JsRuntime Rt;
        public readonly IrFunctionBuilder Fn;
        public readonly FuncInfo FnInfo;
        public readonly uint Unit;
        public readonly uint FirstSite;
        public readonly bool IsOsr;
        public readonly uint RegionStart;
        public readonly uint RegionEnd;
        public readonly uint[] LiveRegs;
        public readonly Dictionary<uint, int> RegToSlot;
        public readonly RegKind[] RegKinds;
        public readonly LocalI32[] LocI32;
        public readonly LocalF64[] LocF64;
        public readonly LocalI64[] LocI64;
        public readonly Dictionary<int, SiteSnapshot> SiteSnapshots;
        public readonly Dictionary<int, InlinedCallInfo> InlinedCalls;
        public readonly HashSet<int>? StringIndexInstrs;
        public readonly LocalI32 LocFuel;
        public readonly RuntimeInteropLayout Layout;
        public readonly ValObj? RtObj;
        public readonly ValObj? LatinObj;
        public readonly LocalI64 LocRetPc;
        public readonly LocalI64 ScratchI64;
        public readonly LocalF64 ScratchF64;
        public readonly LocalI32 ScratchI32;
        public readonly IrLabel LblExit;
        public bool Unreachable;

        public EmitContext(
            JsRuntime rt,
            IrFunctionBuilder fn,
            FuncInfo fnInfo,
            uint unit,
            uint firstSite,
            bool isOsr,
            uint regionStart,
            uint regionEnd,
            uint[] liveRegs,
            Dictionary<uint, int> regToSlot,
            RegKind[] regKinds,
            Dictionary<int, SiteSnapshot> siteSnapshots,
            Dictionary<int, InlinedCallInfo> inlinedCalls,
            HashSet<int>? stringIndexInstrs,
            LocalI32 locFuel,
            RuntimeInteropLayout layout,
            ValObj? rtObj,
            ValObj? latinObj)
        {
            Rt = rt;
            Fn = fn;
            FnInfo = fnInfo;
            Unit = unit;
            FirstSite = firstSite;
            IsOsr = isOsr;
            RegionStart = regionStart;
            RegionEnd = regionEnd;
            LiveRegs = liveRegs;
            RegToSlot = regToSlot;
            RegKinds = regKinds;
            SiteSnapshots = siteSnapshots;
            InlinedCalls = inlinedCalls;
            StringIndexInstrs = stringIndexInstrs;
            LocFuel = locFuel;
            Layout = layout;
            RtObj = rtObj;
            LatinObj = latinObj;

            LocI32 = new LocalI32[liveRegs.Length];
            LocF64 = new LocalF64[liveRegs.Length];
            LocI64 = new LocalI64[liveRegs.Length];

            // Declare hot unboxed I32/F64 locals FIRST for optimal hardware register pinning!
            for (int i = 0; i < liveRegs.Length; i++)
            {
                if (regKinds[i] == RegKind.Int32) LocI32[i] = fn.DeclareLocalI32();
            }
            for (int i = 0; i < liveRegs.Length; i++)
            {
                if (regKinds[i] == RegKind.Float64) LocF64[i] = fn.DeclareLocalF64();
            }
            for (int i = 0; i < liveRegs.Length; i++)
            {
                if (regKinds[i] == RegKind.Boxed) LocI64[i] = fn.DeclareLocalI64();
            }

            LocRetPc = fn.DeclareLocalI64();
            ScratchI64 = fn.DeclareLocalI64();
            ScratchF64 = fn.DeclareLocalF64();
            ScratchI32 = fn.DeclareLocalI32();
            LblExit = fn.DefineLabel();
        }

        public RegKind KindOfReg(uint reg) => RegKinds[RegToSlot[reg]];

        public void EmitBailout(uint bailPc)
        {
            if (IsOsr)
            {
                Fn.StoreLocal(LocRetPc, Fn.ConstI64(OSR_BAIL_SPILL | bailPc));
                Fn.Jump(LblExit);
            }
            else
            {
                Fn.Jump(LblExit);
            }
        }

        public void EmitStructuralBailout(uint bailPc)
        {
            if (IsOsr)
            {
                Fn.StoreLocal(LocRetPc, Fn.ConstI64(OSR_BAIL_NOREOPT | bailPc));
                Fn.Jump(LblExit);
            }
            else
            {
                Fn.Jump(LblExit);
            }
        }

        public void EmitBranchToTarget(uint targetPc, uint curNextPc, Dictionary<uint, IrLabel> labels)
        {
            if (targetPc >= RegionStart && targetPc < RegionEnd)
            {
                if (targetPc < curNextPc)
                {
                    // Backedge: fuel check!
                    if (IsOsr)
                    {
                        ValI32 rem = Fn.Sub(Fn.LoadLocal(LocFuel), Fn.ConstI32(1));
                        Fn.StoreLocal(LocFuel, rem);
                        Fn.If(Fn.LeS(rem, Fn.ConstI32(0)), () =>
                        {
                            Fn.StoreLocal(LocRetPc, Fn.ConstI64(OSR_FUEL_PAUSE | targetPc));
                            Fn.Jump(LblExit);
                        });
                    }
                    Fn.CheckFuel(1);
                }
                Fn.Jump(labels[targetPc]);
            }
            else
            {
                // Normal OSR exit to targetPc outside loop region
                Fn.StoreLocal(LocRetPc, Fn.ConstI64(targetPc));
                Fn.Jump(LblExit);
            }
        }

        public ValI64 ReadRegBoxed(uint reg)
        {
            int slot = RegToSlot[reg];
            return RegKinds[slot] switch
            {
                RegKind.Int32 => BoxInt(Fn, Fn.LoadLocal(LocI32[slot])),
                RegKind.Float64 => BoxNumFromF64(Fn, Fn.LoadLocal(LocF64[slot]), ScratchI64),
                _ => Fn.LoadLocal(LocI64[slot])
            };
        }

        public ValI32 ReadRegAsI32(uint reg, uint bailPc)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Int32:
                    return Fn.LoadLocal(LocI32[slot]);
                case RegKind.Float64:
                    {
                        ValF64 d = Fn.LoadLocal(LocF64[slot]);
                        ValI32 i = Fn.ToI32(d);
                        ValI64 dBits = Fn.BitCastToI64(d);
                        ValI64 rtBits = Fn.BitCastToI64(Fn.ToF64(i));
                        Fn.If(Fn.Ne(rtBits, dBits), () => EmitBailout(bailPc));
                        return i;
                    }
                default:
                    {
                        ValI64 bits = Fn.LoadLocal(LocI64[slot]);
                        Fn.If(Fn.Eq(IsInt(Fn, bits), Fn.ConstI32(0)), () => EmitBailout(bailPc));
                        return Fn.ToI32(bits);
                    }
            }
        }

        private ValI32 EmitCheckedDoubleToInt32(ValF64 d, uint bailPc)
        {
            // For finite doubles in [-2^53, 2^53], (int)(long)trunc(d) matches ECMAScript ToInt32(d) exactly
            // (and NaN/Inf fail the ordered range checks and bail out safely to the interpreter).
            ValI32 inRange = Fn.And(
                Fn.Ge(d, Fn.ConstF64(-9007199254740992.0)),
                Fn.Le(d, Fn.ConstF64(9007199254740992.0)));
            Fn.If(Fn.Eq(inRange, Fn.ConstI32(0)), () => EmitBailout(bailPc));
            return Fn.ToI32(Fn.ToI64(d));
        }

        public ValI32 ReadRegAsToInt32(uint reg, uint bailPc)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Int32:
                    return Fn.LoadLocal(LocI32[slot]);
                case RegKind.Float64:
                    return EmitCheckedDoubleToInt32(Fn.LoadLocal(LocF64[slot]), bailPc);
                default:
                    {
                        ValI64 bits = Fn.LoadLocal(LocI64[slot]);
                        Fn.IfElse(
                            IsInt(Fn, bits),
                            () => Fn.StoreLocal(ScratchI32, Fn.ToI32(bits)),
                            () =>
                            {
                                Fn.If(Fn.Eq(IsDouble(Fn, bits), Fn.ConstI32(0)), () => EmitBailout(bailPc));
                                Fn.StoreLocal(ScratchI32, EmitCheckedDoubleToInt32(Fn.BitCastToF64(bits), bailPc));
                            });
                        return Fn.LoadLocal(ScratchI32);
                    }
            }
        }

        public ValF64 ReadRegAsF64(uint reg, uint bailPc)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Int32:
                    return Fn.ToF64(Fn.LoadLocal(LocI32[slot]));
                case RegKind.Float64:
                    return Fn.LoadLocal(LocF64[slot]);
                default:
                    {
                        ValI64 bits = Fn.LoadLocal(LocI64[slot]);
                        Fn.If(Fn.Eq(IsNumber(Fn, bits), Fn.ConstI32(0)), () => EmitBailout(bailPc));
                        return UnboxCheckedNumberToF64(Fn, bits, ScratchF64);
                    }
            }
        }

        public bool IsOperandStaticInt32(uint c, bool isRegDirect)
        {
            if (isRegDirect) return KindOfReg(c) == RegKind.Int32;
            if (IsRhsReg(c, out uint r)) return KindOfReg(r) == RegKind.Int32;
            if (IsRhsImm(c, out _)) return true;
            if (IsRhsConst(c, out uint ci)) return Rt.Consts.Items[(int)ci].IsInt;
            return false;
        }

        public bool IsOperandStaticFloat64(uint c, bool isRegDirect)
        {
            if (isRegDirect) return KindOfReg(c) == RegKind.Float64;
            if (IsRhsReg(c, out uint r)) return KindOfReg(r) == RegKind.Float64;
            if (IsRhsConst(c, out uint ci)) return Rt.Consts.Items[(int)ci].IsDouble;
            return false;
        }

        public ValI32 ReadRhsAsI32(uint c, uint bailPc)
        {
            if (IsRhsReg(c, out uint r)) return ReadRegAsI32(r, bailPc);
            if (IsRhsImm(c, out int imm)) return Fn.ConstI32(imm);
            if (IsRhsConst(c, out uint ci))
            {
                JsValue cv = Rt.Consts.Items[(int)ci];
                if (cv.IsInt) return Fn.ConstI32(cv.AsInt);
                EmitBailout(bailPc);
                return Fn.ConstI32(0);
            }
            EmitBailout(bailPc);
            return Fn.ConstI32(0);
        }

        public ValI32 ReadRhsAsToInt32(uint c, uint bailPc)
        {
            if (IsRhsReg(c, out uint r)) return ReadRegAsToInt32(r, bailPc);
            if (IsRhsImm(c, out int imm)) return Fn.ConstI32(imm);
            if (IsRhsConst(c, out uint ci))
            {
                JsValue cv = Rt.Consts.Items[(int)ci];
                if (cv.IsInt) return Fn.ConstI32(cv.AsInt);
                if (cv.IsDouble)
                {
                    double dv = cv.AsNum;
                    if (dv >= -9007199254740992.0 && dv <= 9007199254740992.0)
                        return Fn.ConstI32(unchecked((int)(long)Math.Truncate(dv)));
                }
                EmitBailout(bailPc);
                return Fn.ConstI32(0);
            }
            EmitBailout(bailPc);
            return Fn.ConstI32(0);
        }

        public ValF64 ReadRhsAsF64(uint c, uint bailPc)
        {
            if (IsRhsReg(c, out uint r)) return ReadRegAsF64(r, bailPc);
            if (IsRhsImm(c, out int imm)) return Fn.ConstF64((double)imm);
            if (IsRhsConst(c, out uint ci))
            {
                JsValue cv = Rt.Consts.Items[(int)ci];
                if (cv.IsNumber) return Fn.ConstF64(cv.AsNum);
                EmitBailout(bailPc);
                return Fn.ConstF64(0.0);
            }
            EmitBailout(bailPc);
            return Fn.ConstF64(0.0);
        }

        public ValI64 ReadRhsBoxed(uint c)
        {
            if (IsRhsReg(c, out uint r)) return ReadRegBoxed(r);
            if (IsRhsImm(c, out int imm)) return Fn.ConstI64(unchecked((long)JsValue.Int(imm).Bits));
            if (IsRhsConst(c, out uint ci)) return Fn.ConstI64(unchecked((long)Rt.Consts.Items[(int)ci].Bits));
            return Fn.ConstI64(UNDEFINED_BITS_I64);
        }

        public void WriteRegI32(uint reg, ValI32 v)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Int32: Fn.StoreLocal(LocI32[slot], v); break;
                case RegKind.Float64: Fn.StoreLocal(LocF64[slot], Fn.ToF64(v)); break;
                default: Fn.StoreLocal(LocI64[slot], BoxInt(Fn, v)); break;
            }
        }

        public void WriteRegF64(uint reg, ValF64 d, uint bailPc)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Float64: Fn.StoreLocal(LocF64[slot], d); break;
                case RegKind.Boxed: Fn.StoreLocal(LocI64[slot], BoxNumFromF64(Fn, d, ScratchI64)); break;
                default: // Int32
                    {
                        ValI32 i = Fn.ToI32(d);
                        ValI64 dBits = Fn.BitCastToI64(d);
                        ValI64 rtBits = Fn.BitCastToI64(Fn.ToF64(i));
                        Fn.If(Fn.Ne(rtBits, dBits), () => EmitBailout(bailPc));
                        Fn.StoreLocal(LocI32[slot], i);
                        break;
                    }
            }
        }

        public void WriteRegBoxed(uint reg, ValI64 bits, uint bailPc)
        {
            int slot = RegToSlot[reg];
            switch (RegKinds[slot])
            {
                case RegKind.Boxed:
                    Fn.StoreLocal(LocI64[slot], bits);
                    break;
                case RegKind.Int32:
                    Fn.If(Fn.Eq(IsInt(Fn, bits), Fn.ConstI32(0)), () => EmitBailout(bailPc));
                    Fn.StoreLocal(LocI32[slot], Fn.ToI32(bits));
                    break;
                case RegKind.Float64:
                    Fn.If(Fn.Eq(IsNumber(Fn, bits), Fn.ConstI32(0)), () => EmitBailout(bailPc));
                    Fn.StoreLocal(LocF64[slot], UnboxCheckedNumberToF64(Fn, bits, ScratchF64));
                    break;
            }
        }
    }

    private static void EmitInstructions(
        EmitContext ctx,
        List<DecodedInstr> instrs,
        HashSet<uint> targetPcs,
        Dictionary<uint, int> pcToIdx)
    {
        var fn = ctx.Fn;
        var labels = new Dictionary<uint, IrLabel>(targetPcs.Count);
        foreach (uint tpc in targetPcs)
            labels[tpc] = fn.DefineLabel();

        for (int i = 0; i < instrs.Count; i++)
        {
            DecodedInstr d = instrs[i];
            if (labels.TryGetValue(d.Pc, out IrLabel lbl))
            {
                fn.MarkLabel(lbl);
                ctx.Unreachable = false;
            }
            if (ctx.Unreachable) continue;

            uint op = d.Op;
            if ((op >= BIN && op < UN) || op == JFCMP)
            {
                EmitBinOrJfcmp(ctx, d, labels);
                continue;
            }

            switch (op)
            {
                case MOV:
                    EmitMov(ctx, d);
                    break;
                case LOAD:
                    EmitLoad(ctx, d);
                    break;
                case UN:
                    EmitUnary(ctx, d);
                    break;
                case AS_NUM:
                    {
                        ValF64 v = ctx.ReadRegAsF64(d.B, d.Pc);
                        ctx.WriteRegF64(d.A, v, d.Pc);
                        break;
                    }
                case UPDATE:
                case STEP_LOCAL:
                    EmitStep(ctx, d);
                    break;
                case LOOP_LT:
                    EmitLoopLt(ctx, d, labels);
                    break;
                case JMP:
                    ctx.EmitBranchToTarget(d.B, d.NextPc, labels);
                    ctx.Unreachable = true;
                    break;
                case JF:
                case JT:
                case JNULL:
                case JDEF:
                case JEMPTY:
                    EmitCondJump(ctx, d, labels);
                    break;
                case GET:
                case PUT:
                    EmitGetPut(ctx, d, ctx.SiteSnapshots[i]);
                    break;
                case INDEX:
                case SETINDEX:
                    EmitIndex(ctx, d, i);
                    break;
                case SCOPED:
                case SET_SCOPED:
                    EmitScoped(ctx, d);
                    break;
                case TOP:
                case SET_TOP:
                    EmitTop(ctx, d);
                    break;
                case INVOKE:
                case BARE_CALL:
                case CALL:
                    EmitInlinedCall(ctx, d, ctx.InlinedCalls[i]);
                    break;
                case RET:
                    if (ctx.IsOsr)
                    {
                        ctx.EmitBailout(d.Pc);
                    }
                    else
                    {
                        fn.Return(ctx.ReadRegBoxed(d.A));
                    }
                    ctx.Unreachable = true;
                    break;
                case EXIT:
                    ctx.EmitBailout(d.Pc);
                    ctx.Unreachable = true;
                    break;
                case CLEAR:
                    {
                        ValI64 fill = fn.ConstI64(d.C == 0 ? UNDEFINED_BITS_I64 : EMPTY_BITS_I64);
                        for (uint k = 0; k < d.B; k++)
                            ctx.WriteRegBoxed(d.A + k, fill, d.Pc);
                        break;
                    }
                case CHECK:
                    fn.If(IsEmpty(fn, ctx.ReadRegBoxed(d.A)), () => ctx.EmitBailout(d.Pc));
                    break;
            }
        }
    }

    private static void EmitMov(EmitContext ctx, DecodedInstr d)
    {
        RegKind dstK = ctx.KindOfReg(d.A);
        RegKind srcK = ctx.KindOfReg(d.B);
        if (dstK == RegKind.Int32 && srcK == RegKind.Int32)
            ctx.WriteRegI32(d.A, ctx.Fn.LoadLocal(ctx.LocI32[ctx.RegToSlot[d.B]]));
        else if (dstK == RegKind.Float64 && srcK == RegKind.Float64)
            ctx.Fn.StoreLocal(ctx.LocF64[ctx.RegToSlot[d.A]], ctx.Fn.LoadLocal(ctx.LocF64[ctx.RegToSlot[d.B]]));
        else if (dstK == RegKind.Float64 && srcK == RegKind.Int32)
            ctx.Fn.StoreLocal(ctx.LocF64[ctx.RegToSlot[d.A]], ctx.Fn.ToF64(ctx.Fn.LoadLocal(ctx.LocI32[ctx.RegToSlot[d.B]])));
        else
            ctx.WriteRegBoxed(d.A, ctx.ReadRegBoxed(d.B), d.Pc);
    }

    private static void EmitLoad(EmitContext ctx, DecodedInstr d)
    {
        JsValue cv = ctx.Rt.Consts.Items[(int)(d.B | (d.C << 8))];
        if (cv.IsInt) ctx.WriteRegI32(d.A, ctx.Fn.ConstI32(cv.AsInt));
        else if (cv.IsDouble) ctx.WriteRegF64(d.A, ctx.Fn.ConstF64(cv.AsNum), d.Pc);
        else ctx.WriteRegBoxed(d.A, ctx.Fn.ConstI64(unchecked((long)cv.Bits)), d.Pc);
    }

    private static void EmitBinOrJfcmp(EmitContext ctx, DecodedInstr d, Dictionary<uint, IrLabel> labels)
    {
        var fn = ctx.Fn;
        bool branch = d.Op == JFCMP;
        uint k = branch ? d.BranchCmpKind : (d.Op - BIN);
        uint lhsReg = branch ? d.A : d.B;

        // Special JFCMP nullish check (c == NIL)
        if (branch && d.C == NIL)
        {
            ValI64 x = ctx.ReadRegBoxed(lhsReg);
            ValI32 eq;
            if (k >= 14)
            {
                eq = fn.Eq(x, fn.ConstI64(NULL_BITS_I64));
            }
            else
            {
                fn.If(IsObject(fn, x), () => ctx.EmitBailout(d.Pc));
                eq = IsNullish(fn, x);
            }
            ValI32 take = (k & 1) != 0 ? eq : fn.Eq(eq, fn.ConstI32(0));
            fn.If(take, () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
            return;
        }

        // Modulo (%) — integer-only fast path
        if (k == 4)
        {
            ValI32 l = ctx.ReadRegAsI32(lhsReg, d.Pc);
            ValI32 r = ctx.ReadRhsAsI32(d.C, d.Pc);
            fn.If(fn.Eq(r, fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI64 l64 = fn.ToI64(l);
            ValI64 r64 = fn.ToI64(r);
            ValI64 rem = fn.RemS(l64, r64);
            fn.If(fn.And(fn.LtS(l64, fn.ConstI64(0)), fn.Eq(rem, fn.ConstI64(0))),
                () => ctx.EmitBailout(d.Pc));
            ctx.WriteRegI32(d.A, fn.ToI32(rem));
            return;
        }

        // Bitwise ops: 6 (<<), 7 (>>), 8 (>>>), 9 (&), 10 (|), 11 (^) — ECMAScript ToInt32 semantics
        if (k is 6 or 7 or 8 or 9 or 10 or 11)
        {
            ValI32 l = ctx.ReadRegAsToInt32(lhsReg, d.Pc);
            ValI32 r = ctx.ReadRhsAsToInt32(d.C, d.Pc);
            if (k == 8) // >>>
            {
                ValI32 u = fn.ShrU(l, r);
                if (ctx.KindOfReg(d.A) == RegKind.Int32)
                {
                    fn.If(fn.LtS(u, fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
                    ctx.WriteRegI32(d.A, u);
                }
                else
                {
                    ValF64 uf = fn.ToF64(fn.ToI64Unsigned(u));
                    ctx.WriteRegF64(d.A, uf, d.Pc);
                }
                return;
            }
            ValI32 res = k switch
            {
                6 => fn.Shl(l, r),
                7 => fn.ShrS(l, r),
                9 => fn.And(l, r),
                10 => fn.Or(l, r),
                _ => fn.Xor(l, r)
            };
            ctx.WriteRegI32(d.A, res);
            return;
        }

        // Comparisons: 12..19
        if (k >= 12)
        {
            // Fast path for strict equality (`===` / `!==`) against a preallocated single-char Latin-1 string constant
            // (e.g. `s[i] === 'A'` or `s.charAt(i) === 'Z'`): identical bits => true; non-string or distinct CHAR_CELLS => false; else bail.
            if (k is 14 or 15 && IsRhsConst(d.C, out uint scCi))
            {
                JsValue sc = ctx.Rt.Consts.Items[(int)scCi];
                if (sc.IsString && sc.Ix >= CHAR_CELLS && sc.Ix < CHAR_CELLS + 512u)
                {
                    ValI64 x = ctx.ReadRegBoxed(lhsReg);
                    ValI32 isEq = fn.Eq(x, fn.ConstI64(unchecked((long)sc.Bits)));
                    fn.If(fn.Eq(isEq, fn.ConstI32(0)), () =>
                    {
                        fn.If(IsString(fn, x), () =>
                        {
                            ValI32 offFromChars = fn.Sub(fn.ToI32(x), fn.ConstI32((int)CHAR_CELLS));
                            fn.If(fn.GeU(offFromChars, fn.ConstI32(512)), () => ctx.EmitBailout(d.Pc));
                        });
                    });
                    ValI32 cmpStr = k == 14 ? isEq : fn.Eq(isEq, fn.ConstI32(0));
                    if (branch)
                        fn.If(fn.Eq(cmpStr, fn.ConstI32(0)), () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
                    else
                        ctx.WriteRegBoxed(d.A, BoxBool(fn, cmpStr), d.Pc);
                    return;
                }
            }

            ValI32 cmp;
            if (ctx.IsOperandStaticInt32(lhsReg, isRegDirect: true) &&
                ctx.IsOperandStaticInt32(d.C, isRegDirect: false))
            {
                ValI32 l = ctx.ReadRegAsI32(lhsReg, d.Pc);
                ValI32 r = ctx.ReadRhsAsI32(d.C, d.Pc);
                cmp = k switch
                {
                    12 or 14 => fn.Eq(l, r),
                    13 or 15 => fn.Ne(l, r),
                    16 => fn.LtS(l, r),
                    17 => fn.LeS(l, r),
                    18 => fn.GtS(l, r),
                    _ => fn.GeS(l, r)
                };
            }
            else
            {
                ValF64 l = ctx.ReadRegAsF64(lhsReg, d.Pc);
                ValF64 r = ctx.ReadRhsAsF64(d.C, d.Pc);
                cmp = k switch
                {
                    12 or 14 => fn.Eq(l, r),
                    13 or 15 => fn.Ne(l, r),
                    16 => fn.Lt(l, r),
                    17 => fn.Le(l, r),
                    18 => fn.Gt(l, r),
                    _ => fn.Ge(l, r)
                };
            }

            if (branch)
            {
                fn.If(fn.Eq(cmp, fn.ConstI32(0)), () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
            }
            else
            {
                ctx.WriteRegBoxed(d.A, BoxBool(fn, cmp), d.Pc);
            }
            return;
        }

        // Division (k == 3) -> always F64
        if (k == 3)
        {
            ValF64 l = ctx.ReadRegAsF64(lhsReg, d.Pc);
            ValF64 r = ctx.ReadRhsAsF64(d.C, d.Pc);
            ctx.WriteRegF64(d.A, fn.Div(l, r), d.Pc);
            return;
        }

        // Arithmetic +, -, * (k = 0, 1, 2)
        bool preferInt = ctx.KindOfReg(d.A) == RegKind.Int32 ||
                         (ctx.IsOperandStaticInt32(lhsReg, isRegDirect: true) &&
                          ctx.IsOperandStaticInt32(d.C, isRegDirect: false) &&
                          ctx.KindOfReg(d.A) != RegKind.Float64);

        if (preferInt)
        {
            ValI32 l32 = ctx.ReadRegAsI32(lhsReg, d.Pc);
            ValI32 r32 = ctx.ReadRhsAsI32(d.C, d.Pc);
            ValI64 l64 = fn.ToI64(l32);
            ValI64 r64 = fn.ToI64(r32);
            ValI64 res64 = k switch
            {
                0 => fn.Add(l64, r64),
                1 => fn.Sub(l64, r64),
                _ => fn.Mul(l64, r64)
            };
            if (ctx.KindOfReg(d.A) == RegKind.Int32)
            {
                if (k == 2)
                {
                    fn.If(fn.And(fn.Eq(res64, fn.ConstI64(0)), fn.LtS(fn.Or(l64, r64), fn.ConstI64(0))),
                        () => ctx.EmitBailout(d.Pc));
                }
                fn.If(fn.Ne(fn.ToI64(fn.ToI32(res64)), res64), () => ctx.EmitBailout(d.Pc));
                ctx.WriteRegI32(d.A, fn.ToI32(res64));
            }
            else
            {
                // Boxed destination: promote seamlessly to double on overflow or -0.0!
                ValI32 isNegZero = k == 2
                    ? fn.And(fn.Eq(res64, fn.ConstI64(0)), fn.LtS(fn.Or(l64, r64), fn.ConstI64(0)))
                    : fn.ConstI32(0);
                fn.IfElse(
                    isNegZero,
                    () => fn.StoreLocal(ctx.ScratchI64, fn.ConstI64(NEG_ZERO_BITS_I64)),
                    () => fn.IfElse(
                        fn.Eq(fn.ToI64(fn.ToI32(res64)), res64),
                        () => fn.StoreLocal(ctx.ScratchI64, BoxInt(fn, fn.ToI32(res64))),
                        () => fn.StoreLocal(ctx.ScratchI64, fn.BitCastToI64(fn.ToF64(res64)))));
                ctx.WriteRegBoxed(d.A, fn.LoadLocal(ctx.ScratchI64), d.Pc);
            }
        }
        else
        {
            ValF64 l = ctx.ReadRegAsF64(lhsReg, d.Pc);
            ValF64 r = ctx.ReadRhsAsF64(d.C, d.Pc);
            ValF64 res = k switch
            {
                0 => fn.Add(l, r),
                1 => fn.Sub(l, r),
                _ => fn.Mul(l, r)
            };
            ctx.WriteRegF64(d.A, res, d.Pc);
        }
    }

    private static void EmitUnary(EmitContext ctx, DecodedInstr d)
    {
        var fn = ctx.Fn;
        switch (d.C)
        {
            case 0: // Neg
                if (ctx.KindOfReg(d.A) == RegKind.Int32 && ctx.KindOfReg(d.B) == RegKind.Int32)
                {
                    ValI32 v = ctx.ReadRegAsI32(d.B, d.Pc);
                    // Bail on 0 (must produce -0.0) or int.MinValue (must produce +2147483648.0)
                    fn.If(fn.Eq(fn.And(v, fn.ConstI32(0x7FFF_FFFF)), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
                    ctx.WriteRegI32(d.A, fn.Neg(v));
                }
                else
                {
                    ValF64 v = ctx.ReadRegAsF64(d.B, d.Pc);
                    ctx.WriteRegF64(d.A, fn.Neg(v), d.Pc);
                }
                break;

            case 1: // Plus
                {
                    ValF64 v = ctx.ReadRegAsF64(d.B, d.Pc);
                    ctx.WriteRegF64(d.A, v, d.Pc);
                    break;
                }

            case 2: // Not
                {
                    ValI32 t = EmitTruthy(ctx, d.B, d.Pc);
                    ctx.WriteRegBoxed(d.A, BoxBool(fn, fn.Eq(t, fn.ConstI32(0))), d.Pc);
                    break;
                }

            case 3: // BitNot
                {
                    ValI32 v = ctx.ReadRegAsToInt32(d.B, d.Pc);
                    ctx.WriteRegI32(d.A, fn.Xor(v, fn.ConstI32(-1)));
                    break;
                }

            case 5: // Void
                ctx.WriteRegBoxed(d.A, fn.ConstI64(UNDEFINED_BITS_I64), d.Pc);
                break;
        }
    }

    private static void EmitStep(EmitContext ctx, DecodedInstr d)
    {
        var fn = ctx.Fn;
        uint srcReg = d.Op == UPDATE ? d.B : d.A;
        bool inc = d.C == 0;
        if (ctx.KindOfReg(d.A) == RegKind.Int32 && ctx.KindOfReg(srcReg) == RegKind.Int32)
        {
            ValI32 v = ctx.ReadRegAsI32(srcReg, d.Pc);
            fn.If(fn.Eq(v, fn.ConstI32(inc ? int.MaxValue : int.MinValue)), () => ctx.EmitBailout(d.Pc));
            ctx.WriteRegI32(d.A, fn.Add(v, fn.ConstI32(inc ? 1 : -1)));
        }
        else
        {
            ValF64 v = ctx.ReadRegAsF64(srcReg, d.Pc);
            ctx.WriteRegF64(d.A, fn.Add(v, fn.ConstF64(inc ? 1.0 : -1.0)), d.Pc);
        }
    }

    private static void EmitLoopLt(EmitContext ctx, DecodedInstr d, Dictionary<uint, IrLabel> labels)
    {
        var fn = ctx.Fn;
        // CRITICAL: Check BOTH counter AND rhs limit BEFORE mutating counter!
        if (ctx.KindOfReg(d.A) == RegKind.Int32 && ctx.IsOperandStaticInt32(d.C, isRegDirect: false))
        {
            ValI32 cur = ctx.ReadRegAsI32(d.A, d.Pc);
            ValI32 limit = ctx.ReadRhsAsI32(d.C, d.Pc);
            fn.If(fn.Eq(cur, fn.ConstI32(int.MaxValue)), () => ctx.EmitBailout(d.Pc));
            ValI32 next = fn.Add(cur, fn.ConstI32(1));
            ctx.WriteRegI32(d.A, next);
            fn.If(fn.LtS(next, limit), () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
        }
        else
        {
            ValF64 cur = ctx.ReadRegAsF64(d.A, d.Pc);
            ValF64 limit = ctx.ReadRhsAsF64(d.C, d.Pc);
            ValF64 next = fn.Add(cur, fn.ConstF64(1.0));
            ctx.WriteRegF64(d.A, next, d.Pc);
            fn.If(fn.Lt(next, limit), () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
        }
    }

    private static ValI32 EmitTruthy(EmitContext ctx, uint reg, uint bailPc)
    {
        var fn = ctx.Fn;
        RegKind k = ctx.KindOfReg(reg);
        if (k == RegKind.Int32)
            return fn.Ne(ctx.ReadRegAsI32(reg, bailPc), fn.ConstI32(0));
        if (k == RegKind.Float64)
        {
            ValF64 d = ctx.ReadRegAsF64(reg, bailPc);
            return fn.And(fn.Ne(d, fn.ConstF64(0.0)), fn.Eq(d, d));
        }
        ValI64 bits = ctx.ReadRegBoxed(reg);
        fn.IfElse(
            IsBool(fn, bits),
            () => fn.StoreLocal(ctx.ScratchI32, fn.Eq(bits, fn.ConstI64(TRUE_BITS_I64))),
            () => fn.IfElse(
                IsInt(fn, bits),
                () => fn.StoreLocal(ctx.ScratchI32, fn.Ne(fn.ToI32(bits), fn.ConstI32(0))),
                () => fn.IfElse(
                    IsDouble(fn, bits),
                    () =>
                    {
                        ValF64 dv = fn.BitCastToF64(bits);
                        fn.StoreLocal(ctx.ScratchI32, fn.And(fn.Ne(dv, fn.ConstF64(0.0)), fn.Eq(dv, dv)));
                    },
                    () => fn.IfElse(
                        IsNullish(fn, bits),
                        () => fn.StoreLocal(ctx.ScratchI32, fn.ConstI32(0)),
                        () => ctx.EmitBailout(bailPc)))));
        return fn.LoadLocal(ctx.ScratchI32);
    }

    private static void EmitCondJump(EmitContext ctx, DecodedInstr d, Dictionary<uint, IrLabel> labels)
    {
        var fn = ctx.Fn;
        ValI32 take = d.Op switch
        {
            JF => fn.Eq(EmitTruthy(ctx, d.A, d.Pc), fn.ConstI32(0)),
            JT => EmitTruthy(ctx, d.A, d.Pc),
            JNULL => IsNullish(fn, ctx.ReadRegBoxed(d.A)),
            JEMPTY => IsEmpty(fn, ctx.ReadRegBoxed(d.A)),
            _ => fn.Ne(ctx.ReadRegBoxed(d.A), fn.ConstI64(UNDEFINED_BITS_I64)) // JDEF
        };
        fn.If(take, () => ctx.EmitBranchToTarget(d.B, d.NextPc, labels));
    }

    private static void EmitGetPut(EmitContext ctx, DecodedInstr d, SiteSnapshot snap)
    {
        var fn = ctx.Fn;
        bool isGet = d.Op == GET;
        ValI64 objBits = ctx.ReadRegBoxed(d.B);
        IrLabel lblDone = fn.DefineLabel();

        // String.length fast path (MAX_STRING < Int32.MaxValue so length always fits in Int32)
        if (isGet && snap.IsArrayLength)
        {
            fn.If(IsString(fn, objBits), () =>
            {
                ValI32 strLen = HeapLoadLow32(fn, fn.ToI32(objBits));
                ctx.WriteRegI32(d.A, strLen);
                fn.Jump(lblDone);
            });
        }

        // String.prototype inherited method/property fast path (epoch-guarded, e.g. str.charCodeAt / str.charAt)
        if (isGet && snap.InheritedStringHolder != 0)
        {
            fn.If(IsString(fn, objBits), () =>
            {
                ValI64 val = HeapLoadWord(fn, fn.ConstI32((int)snap.InheritedStringHolder));
                ctx.WriteRegBoxed(d.A, val, d.Pc);
                fn.Jump(lblDone);
            });
        }

        fn.If(fn.Eq(IsObject(fn, objBits), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));

        bool hasOverflow = false;
        for (int i = 0; i < snap.Count; i++)
        {
            if (!snap.Watched(i) && (snap.Offset(i) & OVERFLOW_OFFSET) != 0)
            {
                hasOverflow = true;
                break;
            }
        }

        ValI32 objIx = fn.ToI32(objBits);
        ValWindow? objHeaderWin = hasOverflow ? HeapWindow(fn, objIx, 2) : null;
        ValI64 hdr = objHeaderWin.HasValue ? fn.WindowLoadI64(objHeaderWin.Value, 0) : HeapLoadWord(fn, objIx);
        ValI32 shape = fn.ToI32(hdr);

        ValI64 putVal = isGet ? fn.ConstI64(0) : ctx.ReadRegBoxed(d.A);

        // Emit monomorphic / up-to-4-way polymorphic shape guard chain
        for (int i = 0; i < snap.Count; i++)
        {
            uint sh = snap.Shape(i);
            uint off = snap.Offset(i);
            bool watched = snap.Watched(i);
            fn.If(fn.Eq(shape, fn.ConstI32((int)sh)), () =>
            {
                if (watched)
                {
                    // Watched inherited data slot at fixed heap word index `off`
                    ValI64 val = HeapLoadWord(fn, fn.ConstI32((int)off));
                    ctx.WriteRegBoxed(d.A, val, d.Pc);
                }
                else
                {
                    ValI32 slotWord = objHeaderWin.HasValue
                        ? EmitOwnSlotWord(fn, objIx, objHeaderWin.Value, off)
                        : EmitOwnSlotWord(fn, objIx, off);
                    if (isGet)
                    {
                        ValI64 val = HeapLoadWord(fn, slotWord);
                        ctx.WriteRegBoxed(d.A, val, d.Pc);
                    }
                    else
                    {
                        HeapStoreWord(fn, slotWord, putVal);
                    }
                }
                fn.Jump(lblDone);
            });
        }

        // Array.length fast path
        if (isGet && snap.IsArrayLength)
        {
            ValI32 cls = fn.And(fn.ToI32(fn.ShrU(hdr, fn.ConstI64(32))), fn.ConstI32(0xFF));
            fn.If(fn.Eq(cls, fn.ConstI32(CLASS_ARRAY)), () =>
            {
                ValI64 lenVal = HeapLoadWord(fn, fn.Add(objIx, fn.ConstI32(2)));
                ctx.WriteRegBoxed(d.A, lenVal, d.Pc);
                fn.Jump(lblDone);
            });
        }

        // Inherited data property fast path (epoch-guarded)
        if (isGet && snap.InheritedShape != 0)
        {
            fn.If(fn.Eq(shape, fn.ConstI32((int)snap.InheritedShape)), () =>
            {
                ValI64 val = HeapLoadWord(fn, fn.ConstI32((int)snap.InheritedHolder));
                ctx.WriteRegBoxed(d.A, val, d.Pc);
                fn.Jump(lblDone);
            });
        }

        // Guard miss -> bailout cleanly at this GET/PUT instruction!
        ctx.EmitBailout(d.Pc);
        fn.MarkLabel(lblDone);
    }

    private static void EmitIndex(EmitContext ctx, DecodedInstr d, int instrIndex)
    {
        var fn = ctx.Fn;
        bool isGet = d.Op == INDEX;

        if (isGet && ctx.StringIndexInstrs is not null && ctx.StringIndexInstrs.Contains(instrIndex))
        {
            ValI64 strBits = ctx.ReadRegBoxed(d.B);
            fn.If(fn.Eq(IsString(fn, strBits), fn.ConstI32(0)), () => ctx.EmitStructuralBailout(d.Pc));
            ValI32 idxI32 = ctx.ReadRegAsI32(d.C, d.Pc);

            ValI32 strIx = fn.ToI32(strBits);
            ValWindow strWin = HeapWindow(fn, strIx, 2);
            ValI64 strHdr = fn.WindowLoadI64(strWin, 0);
            ValI32 strHi32 = fn.ToI32(fn.ShrU(strHdr, fn.ConstI64(32)));
            fn.If(fn.Ne(fn.And(strHi32, fn.ConstI32(HF_ROPE_HI32 | HF_WIDE_HI32)), fn.ConstI32(0)),
                () => ctx.EmitBailout(d.Pc));

            ValI32 strLen = fn.ToI32(strHdr);
            fn.If(fn.Eq(fn.LtU(idxI32, strLen), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));

            ValI32 strOff = fn.WindowLoadI32(strWin, 8);
            ValWindow chWin = fn.ObjSliceWindow(
                ctx.LatinObj!.Value,
                fn.Add(strOff, idxI32),
                sliceElementCount: 1,
                lengthOffset: ctx.Layout.ByteArray.LengthOffset,
                dataOffset: ctx.Layout.ByteArray.DataOffset,
                elementSize: ctx.Layout.ByteArray.ElementSize,
                writable: false,
                allowObjLoad: false);
            ValI32 ch = fn.WindowLoadU8(chWin, 0);
            ctx.WriteRegBoxed(d.A, BoxSingleLatinChar(fn, ch), d.Pc);
            return;
        }

        ValI64 objBits = ctx.ReadRegBoxed(d.B);
        fn.If(fn.Eq(IsObject(fn, objBits), fn.ConstI32(0)), () => ctx.EmitStructuralBailout(d.Pc));
        ValI32 keyI32 = ctx.ReadRegAsI32(d.C, d.Pc);

        ValI32 objIx = fn.ToI32(objBits);
        // Single hoisted 2-word CheckBufWindow covers both header word (+0) and elems list index (+8)
        ValWindow objWin = HeapWindow(fn, objIx, 2);
        ValI64 hdr = fn.WindowLoadI64(objWin, 0);
        ValI32 hi32 = fn.ToI32(fn.ShrU(hdr, fn.ConstI64(32)));

        // For INDEX: check class == CLASS_ARRAY.
        // For SETINDEX: check class == CLASS_ARRAY AND (hdr & HF_FROZEN_ELEMS) == 0 (bit 11 in hi32 = 0x0800)!
        ValI32 mask = fn.ConstI32(isGet ? 0xFF : 0x08FF);
        fn.If(fn.Ne(fn.And(hi32, mask), fn.ConstI32(CLASS_ARRAY)), () => ctx.EmitStructuralBailout(d.Pc));

        ValI32 listIx = fn.WindowLoadI32(objWin, 8);
        ValI32 cap = HeapLoadLow32(fn, listIx);
        // Unsigned bounds check: catches negative indices AND >= cap in 1 compare!
        fn.If(fn.Eq(fn.LtU(keyI32, cap), fn.ConstI32(0)), () => ctx.EmitStructuralBailout(d.Pc));

        ValI32 elemWord = fn.Add(fn.Add(listIx, fn.ConstI32(1)), keyI32);
        if (isGet)
        {
            ValI64 cur = HeapLoadWord(fn, elemWord);
            // Hole check: bail if element is EMPTY
            fn.If(IsEmpty(fn, cur), () => ctx.EmitStructuralBailout(d.Pc));
            ctx.WriteRegBoxed(d.A, cur, d.Pc);
        }
        else
        {
            // Single hoisted writable CheckBufWindow covers both hole check and write
            ValWindow elemWin = HeapWindow(fn, elemWord, 1, writable: true);
            ValI64 cur = fn.WindowLoadI64(elemWin, 0);
            fn.If(IsEmpty(fn, cur), () => ctx.EmitStructuralBailout(d.Pc));
            fn.WindowStoreI64(elemWin, 0, ctx.ReadRegBoxed(d.A));
        }
    }

    private static void EmitScoped(EmitContext ctx, DecodedInstr d)
    {
        var fn = ctx.Fn;
        ValI32 envIx = fn.ToI32(ctx.ReadRegBoxed(1));
        uint levels = d.Op == SET_SCOPED ? (d.B >> 1) : d.B;
        ValI32 targetEnv = EmitScopeOut(fn, envIx, levels);
        ValI32 slotWord = EmitEnvSlot(fn, targetEnv, d.C);

        if (d.Op == SCOPED)
        {
            ValI64 val = HeapLoadWord(fn, slotWord);
            fn.If(IsEmpty(fn, val), () => ctx.EmitBailout(d.Pc));
            ctx.WriteRegBoxed(d.A, val, d.Pc);
        }
        else if ((d.B & 1) == 0)
        {
            ValWindow slotWin = HeapWindow(fn, slotWord, 1, writable: true);
            ValI64 cur = fn.WindowLoadI64(slotWin, 0);
            fn.If(IsEmpty(fn, cur), () => ctx.EmitBailout(d.Pc));
            fn.WindowStoreI64(slotWin, 0, ctx.ReadRegBoxed(d.A));
        }
        else
        {
            HeapStoreWord(fn, slotWord, ctx.ReadRegBoxed(d.A));
        }
    }

    private static void EmitTop(EmitContext ctx, DecodedInstr d)
    {
        var fn = ctx.Fn;
        NameIC hit = ctx.Rt.Units[(int)ctx.Unit].Bindings.Items[(int)d.B];
        uint level = d.C & 127u;
        ValI32 topScopeIx = level == 0
            ? fn.ConstI32((int)ctx.Rt.Realms.Items[(int)ctx.Rt.Realm].Lexical.Ix)
            : EmitScopeOut(fn, fn.ToI32(ctx.ReadRegBoxed(1)), level - 1);

        // Guard scope shape matches NameIC
        fn.If(fn.Ne(HeapLoadLow32(fn, topScopeIx), fn.ConstI32((int)hit.Scope)), () => ctx.EmitBailout(d.Pc));

        ValI32 ownerIx;
        uint ownerShape;
        if (hit.Owner == 0)
        {
            ownerIx = topScopeIx;
            ownerShape = hit.Scope;
        }
        else
        {
            uint target = hit.Module != 0 ? hit.Module : ctx.Rt.Global().Ix;
            ownerIx = fn.ConstI32((int)target);
            ownerShape = hit.Owner;
            fn.If(fn.Ne(HeapLoadLow32(fn, ownerIx), fn.ConstI32((int)ownerShape)), () => ctx.EmitBailout(d.Pc));
        }

        Shape s = ctx.Rt.Shapes.Items[(int)ownerShape];
        uint encodedOff = hit.Slot < s.InlineSlots
            ? 2u + s.Hidden + hit.Slot
            : OVERFLOW_OFFSET | (hit.Slot - s.InlineSlots + 1u);
        ValI32 slotWord = EmitOwnSlotWord(fn, ownerIx, encodedOff);

        if (d.Op == TOP)
        {
            ValI64 cur = HeapLoadWord(fn, slotWord);
            fn.If(IsEmpty(fn, cur), () => ctx.EmitBailout(d.Pc));
            ctx.WriteRegBoxed(d.A, cur, d.Pc);
        }
        else
        {
            ValWindow slotWin = HeapWindow(fn, slotWord, 1, writable: true);
            ValI64 cur = fn.WindowLoadI64(slotWin, 0);
            fn.If(IsEmpty(fn, cur), () => ctx.EmitBailout(d.Pc));
            fn.WindowStoreI64(slotWin, 0, ctx.ReadRegBoxed(d.A));
        }
    }

    private static void EmitStringCharMethod(EmitContext ctx, DecodedInstr d, InlinedCallInfo info)
    {
        var fn = ctx.Fn;
        ValI64 expectedBits = fn.ConstI64(unchecked((long)info.ExpectedFunc.Bits));
        ValI64 receiverBits;

        if (info.IsInvoke)
        {
            receiverBits = ctx.ReadRegBoxed(d.B);
            fn.If(fn.Eq(IsString(fn, receiverBits), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI64 holderVal = HeapLoadWord(fn, fn.ConstI32((int)info.InvokeHolder));
            fn.If(fn.Ne(holderVal, expectedBits), () => ctx.EmitBailout(d.Pc));
        }
        else
        {
            ValI64 calleeBits = ctx.ReadRegBoxed(d.B);
            fn.If(fn.Ne(calleeBits, expectedBits), () => ctx.EmitBailout(d.Pc));
            receiverBits = ctx.ReadRegBoxed(d.B + 1);
            fn.If(fn.Eq(IsString(fn, receiverBits), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
        }

        ValI32 idx = info.QuickHasArg
            ? ctx.ReadRegAsI32(info.IsInvoke ? (info.InvokeParam - 1u) : (d.B + 2u), d.Pc)
            : fn.ConstI32(0);

        ValI32 strIx = fn.ToI32(receiverBits);
        ValWindow strWin = HeapWindow(fn, strIx, 2);
        ValI64 hdr = fn.WindowLoadI64(strWin, 0);
        ValI32 hi32 = fn.ToI32(fn.ShrU(hdr, fn.ConstI64(32)));
        fn.If(fn.Ne(fn.And(hi32, fn.ConstI32(HF_ROPE_HI32)), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));

        ValI32 len = fn.ToI32(hdr);
        ValI32 off = fn.WindowLoadI32(strWin, 8);
        bool isCharCodeAt = info.QuickNative == JsRuntime.Q_CHAR_CODE_AT;

        fn.IfElse(
            fn.LtU(idx, len),
            () =>
            {
                ValI32 isWide = fn.Ne(fn.And(hi32, fn.ConstI32(HF_WIDE_HI32)), fn.ConstI32(0));
                fn.IfElse(
                    fn.Eq(isWide, fn.ConstI32(0)),
                    () =>
                    {
                        ValWindow chWin = fn.ObjSliceWindow(
                            ctx.LatinObj!.Value,
                            fn.Add(off, idx),
                            sliceElementCount: 1,
                            lengthOffset: ctx.Layout.ByteArray.LengthOffset,
                            dataOffset: ctx.Layout.ByteArray.DataOffset,
                            elementSize: ctx.Layout.ByteArray.ElementSize,
                            writable: false,
                            allowObjLoad: false);
                        ValI32 u = fn.WindowLoadU8(chWin, 0);
                        if (isCharCodeAt)
                            ctx.WriteRegI32(d.A, u);
                        else
                            ctx.WriteRegBoxed(d.A, BoxSingleLatinChar(fn, u), d.Pc);
                    },
                    () =>
                    {
                        ValObj wideArr = fn.CheckNotNull(fn.ObjLoadObj(ctx.RtObj!.Value, ctx.Layout.WideItemsOffset));
                        ValWindow chWin = fn.ObjSliceWindow(
                            wideArr,
                            fn.Add(off, idx),
                            sliceElementCount: 1,
                            lengthOffset: ctx.Layout.UShortArray.LengthOffset,
                            dataOffset: ctx.Layout.UShortArray.DataOffset,
                            elementSize: ctx.Layout.UShortArray.ElementSize,
                            writable: false,
                            allowObjLoad: false);
                        ValI32 u = fn.WindowLoadU16(chWin, 0);
                        if (isCharCodeAt)
                        {
                            ctx.WriteRegI32(d.A, u);
                        }
                        else
                        {
                            fn.If(fn.GeU(u, fn.ConstI32(256)), () => ctx.EmitBailout(d.Pc));
                            ctx.WriteRegBoxed(d.A, BoxSingleLatinChar(fn, u), d.Pc);
                        }
                    });
            },
            () =>
            {
                ctx.WriteRegBoxed(d.A, fn.ConstI64(isCharCodeAt ? CANONICAL_NAN_BITS_I64 : EMPTY_STRING_BITS_I64), d.Pc);
            });
    }

    private static void EmitInlinedCall(EmitContext ctx, DecodedInstr d, InlinedCallInfo info)
    {
        if (info.QuickNative != 0)
        {
            EmitStringCharMethod(ctx, d, info);
            return;
        }

        var fn = ctx.Fn;
        ValI64 expectedBits = fn.ConstI64(unchecked((long)info.ExpectedFunc.Bits));
        ValI64 receiverBits;

        if (info.IsInvoke)
        {
            receiverBits = ctx.ReadRegBoxed(d.B);
            fn.If(fn.Eq(IsObject(fn, receiverBits), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI32 recvIx = fn.ToI32(receiverBits);
            fn.If(fn.Ne(HeapLoadLow32(fn, recvIx), fn.ConstI32((int)info.InvokeShape)), () => ctx.EmitBailout(d.Pc));
            ValI64 holderVal = HeapLoadWord(fn, fn.ConstI32((int)info.InvokeHolder));
            fn.If(fn.Ne(holderVal, expectedBits), () => ctx.EmitBailout(d.Pc));
        }
        else
        {
            ValI64 calleeBits = ctx.ReadRegBoxed(d.B);
            fn.If(fn.Ne(calleeBits, expectedBits), () => ctx.EmitBailout(d.Pc));
            receiverBits = d.Op == CALL ? ctx.ReadRegBoxed(d.B + 1) : fn.ConstI64(UNDEFINED_BITS_I64);
        }

        uint ArgReg(uint argIndex) => info.IsInvoke ? (info.InvokeParam - 1u) : (d.B + 2u + argIndex);

        if (info.Leaf != 0)
        {
            uint leafOp = (info.Leaf & 255u) - BIN;
            uint la = (info.Leaf >> 8) & 255u;
            uint lb = info.Leaf >> 16;

            ValI64 xBox = la >= 128
                ? fn.ConstI64(unchecked((long)JsValue.Int((int)(la - 128)).Bits))
                : ctx.ReadRegBoxed(ArgReg(la));
            ValI64 yBox = lb >= 128
                ? fn.ConstI64(unchecked((long)JsValue.Int((int)(lb - 128)).Bits))
                : ctx.ReadRegBoxed(ArgReg(lb));

            EmitInlinedBinaryResult(ctx, d, leafOp, xBox, yBox, updateSlotWord: null);
            return;
        }

        // InlineExpr
        InlineExpr e = info.Expr;
        ValI32 leftSlotWord = EmitInlineInputSlot(
            ctx, d.Pc, e.Left, info.ExpectedFunc.Ix, receiverBits,
            info.ExprLeftShape, info.ExprLeftInlineOff, info.ExprLeftArrayLen);
        ValI64 xVal = HeapLoadWord(fn, leftSlotWord);

        if (e.Op == GET)
        {
            if (e.Right == NIL)
            {
                ctx.WriteRegBoxed(d.A, xVal, d.Pc);
                return;
            }
            ValI32 secondSlot = EmitFieldSlotChecked(
                ctx, d.Pc, xVal, info.ExprSecondShape, info.ExprSecondInlineOff, info.ExprSecondArrayLen);
            ctx.WriteRegBoxed(d.A, HeapLoadWord(fn, secondSlot), d.Pc);
            return;
        }

        if (e.Op == INDEX)
        {
            fn.If(fn.Eq(IsObject(fn, xVal), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI32 arrIx = fn.ToI32(xVal);
            ValWindow arrWin = HeapWindow(fn, arrIx, 2);
            ValI32 cls = fn.And(fn.ToI32(fn.ShrU(fn.WindowLoadI64(arrWin, 0), fn.ConstI64(32))), fn.ConstI32(0xFF));
            fn.If(fn.Ne(cls, fn.ConstI32(CLASS_ARRAY)), () => ctx.EmitBailout(d.Pc));
            ValI32 keyI32 = ctx.ReadRegAsI32(ArgReg(e.Right), d.Pc);
            ValI32 listIx = fn.WindowLoadI32(arrWin, 8);
            ValI32 cap = HeapLoadLow32(fn, listIx);
            fn.If(fn.Eq(fn.LtU(keyI32, cap), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI64 elem = HeapLoadWord(fn, fn.Add(fn.Add(listIx, fn.ConstI32(1)), keyI32));
            fn.If(IsEmpty(fn, elem), () => ctx.EmitBailout(d.Pc));
            ctx.WriteRegBoxed(d.A, elem, d.Pc);
            return;
        }

        // InlineExpr binary op (with optional UPDATE_NAME)
        ValI64 yVal;
        if (e.Right < 128)
            yVal = ctx.ReadRegBoxed(ArgReg(e.Right));
        else if (e.Right < 256)
            yVal = fn.ConstI64(unchecked((long)JsValue.Int((int)(e.Right - 128)).Bits));
        else
        {
            ValI32 rightSlot = EmitInlineInputSlot(
                ctx, d.Pc, e.Right, info.ExpectedFunc.Ix, receiverBits,
                info.ExprRightShape, info.ExprRightInlineOff, info.ExprRightArrayLen);
            yVal = HeapLoadWord(fn, rightSlot);
        }

        uint binOp = (e.Op & 255u) - BIN;
        EmitInlinedBinaryResult(
            ctx, d, binOp, xVal, yVal,
            updateSlotWord: e.Op >= UPDATE_NAME ? leftSlotWord : null);
    }

    private static ValI32 EmitInlineInputSlot(
        EmitContext ctx,
        uint bailPc,
        uint encoded,
        uint funcObjIx,
        ValI64 receiverBits,
        uint cachedShape,
        uint cachedInlineOff,
        bool isArrayLen)
    {
        var fn = ctx.Fn;
        if (encoded >= FROM_NAME)
        {
            // FROM_SCOPE: load closure env from funcObjIx + 3
            ValI32 envIx = HeapLoadLow32(fn, fn.ConstI32((int)(funcObjIx + 3)));
            uint levels = (encoded >> 16) & 63u;
            uint slot = encoded & 0xFFFFu;
            ValI32 targetEnv = EmitScopeOut(fn, envIx, levels);
            return EmitEnvSlot(fn, targetEnv, slot);
        }
        return EmitFieldSlotChecked(ctx, bailPc, receiverBits, cachedShape, cachedInlineOff, isArrayLen);
    }

    private static ValI32 EmitFieldSlotChecked(
        EmitContext ctx,
        uint bailPc,
        ValI64 receiverBits,
        uint cachedShape,
        uint cachedInlineOff,
        bool isArrayLen)
    {
        var fn = ctx.Fn;
        fn.If(fn.Eq(IsObject(fn, receiverBits), fn.ConstI32(0)), () => ctx.EmitBailout(bailPc));
        ValI32 recvIx = fn.ToI32(receiverBits);
        ValI64 hdr = HeapLoadWord(fn, recvIx);
        ValI32 shape = fn.ToI32(hdr);

        if (cachedShape != 0 && cachedInlineOff != 0)
        {
            if (isArrayLen)
            {
                fn.IfElse(
                    fn.Eq(shape, fn.ConstI32((int)cachedShape)),
                    () => fn.StoreLocal(ctx.ScratchI32, fn.Add(recvIx, fn.ConstI32((int)cachedInlineOff))),
                    () =>
                    {
                        ValI32 cls = fn.And(fn.ToI32(fn.ShrU(hdr, fn.ConstI64(32))), fn.ConstI32(0xFF));
                        fn.If(fn.Ne(cls, fn.ConstI32(CLASS_ARRAY)), () => ctx.EmitBailout(bailPc));
                        fn.StoreLocal(ctx.ScratchI32, fn.Add(recvIx, fn.ConstI32(2)));
                    });
                return fn.LoadLocal(ctx.ScratchI32);
            }
            fn.If(fn.Ne(shape, fn.ConstI32((int)cachedShape)), () => ctx.EmitBailout(bailPc));
            return fn.Add(recvIx, fn.ConstI32((int)cachedInlineOff));
        }
        else
        {
            // Array length only
            ValI32 cls = fn.And(fn.ToI32(fn.ShrU(hdr, fn.ConstI64(32))), fn.ConstI32(0xFF));
            fn.If(fn.Ne(cls, fn.ConstI32(CLASS_ARRAY)), () => ctx.EmitBailout(bailPc));
            return fn.Add(recvIx, fn.ConstI32(2));
        }
    }

    private static void EmitInlinedBinaryResult(
        EmitContext ctx,
        DecodedInstr d,
        uint k,
        ValI64 xBox,
        ValI64 yBox,
        ValI32? updateSlotWord)
    {
        var fn = ctx.Fn;
        fn.If(fn.Eq(IsNumber(fn, xBox), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
        fn.If(fn.Eq(IsNumber(fn, yBox), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));

        ValI64 resultBox;
        if (k is 0 or 1 or 2)
        {
            fn.IfElse(
                fn.And(IsInt(fn, xBox), IsInt(fn, yBox)),
                () =>
                {
                    ValI64 l64 = fn.ToI64(fn.ToI32(xBox));
                    ValI64 r64 = fn.ToI64(fn.ToI32(yBox));
                    ValI64 n = k == 0 ? fn.Add(l64, r64) : k == 1 ? fn.Sub(l64, r64) : fn.Mul(l64, r64);
                    ValI32 isNegZero = k == 2
                        ? fn.And(fn.Eq(n, fn.ConstI64(0)), fn.LtS(fn.Or(l64, r64), fn.ConstI64(0)))
                        : fn.ConstI32(0);
                    fn.IfElse(
                        isNegZero,
                        () => fn.StoreLocal(ctx.ScratchI64, fn.ConstI64(NEG_ZERO_BITS_I64)),
                        () => fn.IfElse(
                            fn.Eq(fn.ToI64(fn.ToI32(n)), n),
                            () => fn.StoreLocal(ctx.ScratchI64, BoxInt(fn, fn.ToI32(n))),
                            () => fn.StoreLocal(ctx.ScratchI64, fn.BitCastToI64(fn.ToF64(n)))));
                },
                () =>
                {
                    ValF64 lf = UnboxCheckedNumberToF64(fn, xBox, ctx.ScratchF64);
                    ValF64 rf = UnboxCheckedNumberToF64(fn, yBox, ctx.ScratchF64);
                    ValF64 rf2 = k == 0 ? fn.Add(lf, rf) : k == 1 ? fn.Sub(lf, rf) : fn.Mul(lf, rf);
                    fn.StoreLocal(ctx.ScratchI64, BoxNumFromF64(fn, rf2, ctx.ScratchI64));
                });
            resultBox = fn.LoadLocal(ctx.ScratchI64);
        }
        else if (k == 3)
        {
            ValF64 lf = UnboxCheckedNumberToF64(fn, xBox, ctx.ScratchF64);
            ValF64 rf = UnboxCheckedNumberToF64(fn, yBox, ctx.ScratchF64);
            resultBox = BoxNumFromF64(fn, fn.Div(lf, rf), ctx.ScratchI64);
        }
        else if (k is 4 or 6 or 7 or 8 or 9 or 10 or 11)
        {
            fn.If(fn.Eq(fn.And(IsInt(fn, xBox), IsInt(fn, yBox)), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            ValI32 l = fn.ToI32(xBox);
            ValI32 r = fn.ToI32(yBox);
            if (k == 4)
            {
                fn.If(fn.Eq(r, fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
                ValI64 l64 = fn.ToI64(l);
                ValI64 rem = fn.RemS(l64, fn.ToI64(r));
                fn.If(fn.And(fn.LtS(l64, fn.ConstI64(0)), fn.Eq(rem, fn.ConstI64(0))), () => ctx.EmitBailout(d.Pc));
                resultBox = BoxInt(fn, fn.ToI32(rem));
            }
            else if (k == 8)
            {
                ValI32 u = fn.ShrU(l, r);
                resultBox = BoxNumFromF64(fn, fn.ToF64(fn.ToI64Unsigned(u)), ctx.ScratchI64);
            }
            else
            {
                ValI32 iv = k switch
                {
                    6 => fn.Shl(l, r),
                    7 => fn.ShrS(l, r),
                    9 => fn.And(l, r),
                    10 => fn.Or(l, r),
                    _ => fn.Xor(l, r)
                };
                resultBox = BoxInt(fn, iv);
            }
        }
        else
        {
            ValF64 lf = UnboxCheckedNumberToF64(fn, xBox, ctx.ScratchF64);
            ValF64 rf = UnboxCheckedNumberToF64(fn, yBox, ctx.ScratchF64);
            ValI32 cmp = k switch
            {
                12 or 14 => fn.Eq(lf, rf),
                13 or 15 => fn.Ne(lf, rf),
                16 => fn.Lt(lf, rf),
                17 => fn.Le(lf, rf),
                18 => fn.Gt(lf, rf),
                _ => fn.Ge(lf, rf)
            };
            resultBox = BoxBool(fn, cmp);
        }

        // CRITICAL ATOMICITY: If destination reg[d.A] is specialized (e.g. Int32), check compatibility
        // BEFORE mutating updateSlotWord so a bailout never double-applies the closure update!
        if (updateSlotWord.HasValue)
        {
            if (ctx.KindOfReg(d.A) == RegKind.Int32)
                fn.If(fn.Eq(IsInt(fn, resultBox), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));
            else if (ctx.KindOfReg(d.A) == RegKind.Float64)
                fn.If(fn.Eq(IsNumber(fn, resultBox), fn.ConstI32(0)), () => ctx.EmitBailout(d.Pc));

            HeapStoreWord(fn, updateSlotWord.Value, resultBox);
        }

        ctx.WriteRegBoxed(d.A, resultBox, d.Pc);
    }
}
