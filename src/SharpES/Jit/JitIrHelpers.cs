using MicroJit.Ir;
using MicroJit.Runtime;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES.Jit;

internal enum RegKind : byte
{
    Boxed = 0,
    Int32 = 1,
    Float64 = 2
}

internal readonly struct DecodedInstr
{
    public readonly uint Pc;
    public readonly uint NextPc;
    public readonly uint Ins;
    public readonly uint Op;
    public readonly uint A;
    public readonly uint B;
    public readonly uint C;

    public DecodedInstr(uint pc, uint nextPc, uint ins, uint op, uint a, uint b, uint c)
    {
        Pc = pc;
        NextPc = nextPc;
        Ins = ins;
        Op = op;
        A = a;
        B = b;
        C = c;
    }

    public uint BranchCmpKind => Ins >> 24;
}

/// <summary>
/// Reusable MicroJit IR emission helpers for SharpES NaN-boxed JsValue operations,
/// flat arena heap reads/writes on BufferId(0), and register bytecode decoding.
/// </summary>
internal static class JitIrHelpers
{
    public static readonly BufferId HeapBuf = new(0);

    /// <summary>
    /// Selects the MicroJit compilation backend.
    /// Uses <see cref="JitBackendKind.Auto"/> on all hosts; MicroJit 0.3.2+ supports native x64/ARM64
    /// execution across Linux, Windows, and macOS (including Apple Silicon CoreCLR via <c>mach_vm_remap</c>
    /// dual-mapping) and reports capability via <see cref="JitCompiler.IsNativeJitSupported"/>.
    /// </summary>
    public static JitBackendKind PreferredBackend => JitBackendKind.Auto;

    public const long TAG_INT_I32 = (long)JsValue.TAG_INT;
    public const long TAG_OBJECT_I32 = (long)JsValue.TAG_OBJECT;
    public const long TAG_STRING_I32 = (long)JsValue.TAG_STRING;

    public const long INT_BITS_I64 = unchecked((long)JsValue.INT_BITS);
    public const long STRING_BITS_I64 = unchecked((long)JsValue.STRING_BITS);
    public const long EMPTY_STRING_BITS_I64 = unchecked((long)(JsValue.STRING_BITS | 2UL));
    public const long UNDEFINED_BITS_I64 = unchecked((long)JsValue.SPECIAL_BITS);
    public const long NULL_BITS_I64 = unchecked((long)0xFFFA_0000_0000_0001UL);
    public const long FALSE_BITS_I64 = unchecked((long)0xFFFA_0000_0000_0002UL);
    public const long TRUE_BITS_I64 = unchecked((long)0xFFFA_0000_0000_0003UL);
    public const long EMPTY_BITS_I64 = unchecked((long)0xFFFA_0000_0000_0004UL);
    public const long CANONICAL_NAN_BITS_I64 = 0x7FF8_0000_0000_0000L;
    public const long NEG_ZERO_BITS_I64 = unchecked((long)0x8000_0000_0000_0000UL);

    public const int HF_WIDE_HI32 = (int)(HF_WIDE >> 32);
    public const int HF_ROPE_HI32 = (int)(HF_ROPE >> 32);

    // Return value encoding for OSR loops (top 3 bits):
    // >= 0: normal exit to targetPc
    // 0x8000_0000_0000_0000 | pc : bailout WITH spill (may recompile once), resume at pc
    // 0xA000_0000_0000_0000 | pc : structural bailout WITH spill (do not recompile), resume at pc
    // 0xC000_0000_0000_0000 | pc : bailout WITHOUT spill (entry guard miss), resume at pc
    // 0xE000_0000_0000_0000 | pc : fuel slice pause WITH spill, resume at pc
    public const long OSR_TAG_MASK = unchecked((long)0xE000_0000_0000_0000UL);
    public const long OSR_BAIL_SPILL = unchecked((long)0x8000_0000_0000_0000UL);
    public const long OSR_BAIL_NOREOPT = unchecked((long)0xA000_0000_0000_0000UL);
    public const long OSR_BAIL_NOSPILL = unchecked((long)0xC000_0000_0000_0000UL);
    public const long OSR_FUEL_PAUSE = unchecked((long)0xE000_0000_0000_0000UL);

    // Bailout sentinel for unboxed I64 scalar recursive functions (outside int32 range)
    public const long SCALAR_BAIL = long.MinValue;

    // -- Bytecode decoding ------------------------------------------------------------------------

    public static bool TryDecodeRegion(uint[] code, uint startPc, uint endPc, out List<DecodedInstr> instrs)
    {
        instrs = new List<DecodedInstr>(32);
        uint pc = startPc;
        while (pc < endPc)
        {
            uint instrPc = pc;
            uint ins = code[(int)pc++];
            uint op = ins & 127u;
            uint a = (ins >> 8) & 255u;
            uint b = (ins >> 16) & 255u;
            uint c = ins >> 24;
            if ((ins & 128u) != 0)
            {
                if (pc + 3 > endPc) return false;
                a = code[(int)pc];
                b = code[(int)(pc + 1)];
                c = code[(int)(pc + 2)];
                pc += 3;
            }
            // Reject RARE opcodes (SWITCH has variable-length jump table)
            if (op == RARE) return false;
            instrs.Add(new DecodedInstr(instrPc, pc, ins, op, a, b, c));
        }
        return pc == endPc && instrs.Count > 0;
    }

    public static bool IsRhsReg(uint c, out uint reg)
    {
        if (c < 128u) { reg = c; return true; }
        if (c >= 0x8000_0000u) { reg = c & 0x7FFF_FFFFu; return true; }
        reg = 0;
        return false;
    }

    public static bool IsRhsImm(uint c, out int imm)
    {
        if (c >= 128u && c < RHS_CONST) { imm = (int)(c - 128u); return true; }
        imm = 0;
        return false;
    }

    public static bool IsRhsConst(uint c, out uint constIdx)
    {
        if (c >= RHS_CONST && c < 0x8000_0000u) { constIdx = c & ~RHS_CONST; return true; }
        constIdx = 0;
        return false;
    }

    // -- Tag checks on NaN-boxed JsValue (ValI64) -------------------------------------------------

    public static ValI32 ExtractTag(IrFunctionBuilder fn, ValI64 bits) =>
        fn.ToI32(fn.ShrU(bits, fn.ConstI64(48)));

    public static ValI32 IsInt(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(ExtractTag(fn, bits), fn.ConstI32((int)JsValue.TAG_INT));

    public static ValI32 IsDouble(IrFunctionBuilder fn, ValI64 bits) =>
        fn.LtS(ExtractTag(fn, bits), fn.ConstI32((int)JsValue.TAG_INT));

    public static ValI32 IsNumber(IrFunctionBuilder fn, ValI64 bits) =>
        fn.LtS(ExtractTag(fn, bits), fn.ConstI32((int)JsValue.TAG_SPECIAL));

    public static ValI32 IsObject(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(ExtractTag(fn, bits), fn.ConstI32((int)JsValue.TAG_OBJECT));

    public static ValI32 IsString(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(ExtractTag(fn, bits), fn.ConstI32((int)JsValue.TAG_STRING));

    public static ValI32 IsBool(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(fn.Or(bits, fn.ConstI64(1)), fn.ConstI64(TRUE_BITS_I64));

    public static ValI32 IsNullish(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(fn.Or(bits, fn.ConstI64(1)), fn.ConstI64(NULL_BITS_I64));

    public static ValI32 IsEmpty(IrFunctionBuilder fn, ValI64 bits) =>
        fn.Eq(bits, fn.ConstI64(EMPTY_BITS_I64));

    // -- Boxing / Unboxing ------------------------------------------------------------------------

    public static ValI64 BoxInt(IrFunctionBuilder fn, ValI32 v) =>
        fn.Or(fn.ConstI64(INT_BITS_I64), fn.ToI64Unsigned(v));

    public static ValI64 BoxBool(IrFunctionBuilder fn, ValI32 cond01) =>
        fn.Or(fn.ConstI64(FALSE_BITS_I64), fn.ToI64Unsigned(cond01));

    /// <summary>Returns the pre-allocated single-character Latin-1 string JsValue for code unit <paramref name="ch"/> (0..255).</summary>
    public static ValI64 BoxSingleLatinChar(IrFunctionBuilder fn, ValI32 ch) =>
        fn.Or(
            fn.ConstI64(STRING_BITS_I64),
            fn.ToI64Unsigned(fn.Add(fn.ConstI32((int)CHAR_CELLS), fn.Shl(ch, fn.ConstI32(1)))));

    /// <summary>
    /// Converts a NaN-boxed number (caller MUST have verified IsNumber(bits)) into ValF64.
    /// </summary>
    public static ValF64 UnboxCheckedNumberToF64(IrFunctionBuilder fn, ValI64 bits, LocalF64 scratchF64)
    {
        fn.IfElse(
            IsInt(fn, bits),
            () => fn.StoreLocal(scratchF64, fn.ToF64(fn.ToI32(bits))),
            () => fn.StoreLocal(scratchF64, fn.BitCastToF64(bits)));
        return fn.LoadLocal(scratchF64);
    }

    /// <summary>
    /// Exact JsValue.Num(double) canonicalization:
    /// - If NaN -> canonical NaN (0x7FF8_0000_0000_0000)
    /// - If exact int32 (and NOT -0.0!) -> JsValue.Int(i)
    /// - Otherwise -> raw double bit pattern.
    /// </summary>
    public static ValI64 BoxNumFromF64(IrFunctionBuilder fn, ValF64 d, LocalI64 scratchI64)
    {
        ValI64 dBits = fn.BitCastToI64(d);
        fn.IfElse(
            fn.Ne(d, d), // NaN
            () => fn.StoreLocal(scratchI64, fn.ConstI64(CANONICAL_NAN_BITS_I64)),
            () =>
            {
                ValI32 asInt = fn.ToI32(d);
                ValI64 roundtripBits = fn.BitCastToI64(fn.ToF64(asInt));
                fn.IfElse(
                    fn.Eq(roundtripBits, dBits),
                    () => fn.StoreLocal(scratchI64, BoxInt(fn, asInt)),
                    () => fn.StoreLocal(scratchI64, dBits));
            });
        return fn.LoadLocal(scratchI64);
    }

    // -- Heap BufferId(0) helpers -----------------------------------------------------------------

    public static ValI32 WordToByteOff(IrFunctionBuilder fn, ValI32 wordIx) =>
        fn.Shl(wordIx, fn.ConstI32(3));

    public static ValI64 HeapLoadWord(IrFunctionBuilder fn, ValI32 wordIx) =>
        fn.BufLoadI64(HeapBuf, WordToByteOff(fn, wordIx));

    public static ValI32 HeapLoadLow32(IrFunctionBuilder fn, ValI32 wordIx) =>
        fn.BufLoadI32(HeapBuf, WordToByteOff(fn, wordIx));

    public static void HeapStoreWord(IrFunctionBuilder fn, ValI32 wordIx, ValI64 bits) =>
        fn.BufStoreI64(HeapBuf, WordToByteOff(fn, wordIx), bits);

    /// <summary>Creates a hoisted, bounds-checked <see cref="ValWindow"/> over <paramref name="wordCount"/> contiguous 64-bit heap words.</summary>
    public static ValWindow HeapWindow(IrFunctionBuilder fn, ValI32 wordIx, int wordCount, bool writable = false) =>
        fn.CheckBufWindow(HeapBuf, WordToByteOff(fn, wordIx), wordCount * 8, writable);

    /// <summary>Walks <paramref name="levels"/> parent links starting from lexical env cell <paramref name="envIx"/>.</summary>
    public static ValI32 EmitScopeOut(IrFunctionBuilder fn, ValI32 envIx, uint levels)
    {
        ValI32 cur = envIx;
        for (uint i = 0; i < levels; i++)
        {
            cur = HeapLoadLow32(fn, fn.Add(cur, fn.ConstI32(2)));
        }
        return cur;
    }

    /// <summary>Computes the heap word index of lexical scope slot <paramref name="slot"/> in <paramref name="envIx"/>.</summary>
    public static ValI32 EmitEnvSlot(IrFunctionBuilder fn, ValI32 envIx, uint slot)
    {
        if (slot < ENV_INLINE)
            return fn.Add(envIx, fn.ConstI32((int)(ENV_FIRST + slot)));
        ValI64 w1 = HeapLoadWord(fn, fn.Add(envIx, fn.ConstI32(1)));
        ValI32 ovList = fn.ToI32(fn.ShrU(w1, fn.ConstI64(32)));
        return fn.Add(ovList, fn.ConstI32((int)(1u + slot - ENV_INLINE)));
    }

    /// <summary>Computes the heap word index of an object own property offset (inline or overflow).</summary>
    public static ValI32 EmitOwnSlotWord(IrFunctionBuilder fn, ValI32 objIx, uint encodedOffset)
    {
        if ((encodedOffset & OVERFLOW_OFFSET) == 0)
            return fn.Add(objIx, fn.ConstI32((int)encodedOffset));
        ValI64 w1 = HeapLoadWord(fn, fn.Add(objIx, fn.ConstI32(1)));
        ValI32 ovList = fn.ToI32(fn.ShrU(w1, fn.ConstI64(32)));
        return fn.Add(ovList, fn.ConstI32((int)(encodedOffset & ~OVERFLOW_OFFSET)));
    }

    /// <summary>Computes the heap word index of an object own property offset using a 2-word header window.</summary>
    public static ValI32 EmitOwnSlotWord(IrFunctionBuilder fn, ValI32 objIx, ValWindow objHeaderWin, uint encodedOffset)
    {
        if ((encodedOffset & OVERFLOW_OFFSET) == 0)
            return fn.Add(objIx, fn.ConstI32((int)encodedOffset));
        ValI32 ovList = fn.WindowLoadI32(objHeaderWin, 12);
        return fn.Add(ovList, fn.ConstI32((int)(encodedOffset & ~OVERFLOW_OFFSET)));
    }
}
