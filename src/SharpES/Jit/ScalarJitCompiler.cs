using MicroJit.Ir;
using MicroJit.Runtime;
using static SharpES.Opcodes;
using static SharpES.Jit.JitIrHelpers;

namespace SharpES.Jit;

/// <summary>
/// Compiles self-recursive integer scalar functions (those recognized by SharpES's <c>FuncInfo.Scalar</c>,
/// such as <c>fib(n)</c>) directly into native ARM64/x64 machine code using MicroJit <c>IrType.I64</c>
/// locals and native <c>CallLocalI64</c> recursion.
/// </summary>
internal static class ScalarJitCompiler
{
    private const uint SCALAR_CMP = 64u;
    private const uint SCALAR_STOP = 127u;
    private const long SCALAR_FUNCTION = 0x1_0000_0000L;

    public static CompiledModule? TryCompile(JsRuntime rt, uint funcIndex, CodeArena codeArena)
    {
        FuncInfo info = rt.Funcs.Items[(int)funcIndex];
        if (info.Scalar == 0 || info.Prefix == 0 || info.Prefix > 4 || info.Regs > 32)
            return null;

        int len = (int)(info.End - info.Scalar);
        if (len <= 0 || len > 128)
            return null;

        ReadOnlySpan<uint> code = rt.Code.Items.AsSpan((int)info.Scalar, len);

        // Pass 1: find jump targets and which registers are ever assigned SCALAR_FUNCTION
        var usedRegs = new bool[info.Regs];
        var maybeFuncReg = new bool[info.Regs];
        var isTarget = new bool[len];

        for (uint p = 0; p < info.Prefix; p++)
            usedRegs[5 + p] = true;

        for (int pc = 0; pc < len; pc++)
        {
            uint ins = code[pc];
            uint op = ins & 255u;
            uint a = (ins >> 8) & 255u;
            uint b = (ins >> 16) & 255u;
            uint c = ins >> 24;

            if (a >= info.Regs) return null;
            usedRegs[a] = true;

            if (op == JMP || (op >= SCALAR_CMP + 12 && op <= SCALAR_CMP + 19))
            {
                if (b >= (uint)len) return null;
                isTarget[b] = true;
                if (op != JMP && c < 128)
                {
                    if (c >= info.Regs) return null;
                    usedRegs[c] = true;
                }
            }
            else if (op == TOP)
            {
                maybeFuncReg[a] = true;
            }
            else if (op == MOV)
            {
                if (b >= info.Regs) return null;
                usedRegs[b] = true;
                if (maybeFuncReg[b]) maybeFuncReg[a] = true;
            }
            else if (op == BARE_CALL)
            {
                if (c != info.Prefix || b + 2 + c > info.Regs) return null;
                usedRegs[b] = true;
                for (uint k = 0; k < c; k++) usedRegs[b + 2 + k] = true;
            }
            else if (op >= BIN && op <= BIN + 11)
            {
                if (b >= info.Regs) return null;
                usedRegs[b] = true;
                if (c < 128)
                {
                    if (c >= info.Regs) return null;
                    usedRegs[c] = true;
                }
            }
            else if (op != LOAD && op != RET && op != SCALAR_STOP)
            {
                return null;
            }
        }

        // Propagate maybeFuncReg to fixed point across MOVs (in case MOV precedes TOP in code order)
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int pc = 0; pc < len; pc++)
            {
                uint ins = code[pc];
                if ((ins & 255u) == MOV)
                {
                    uint a = (ins >> 8) & 255u;
                    uint b = (ins >> 16) & 255u;
                    if (maybeFuncReg[b] && !maybeFuncReg[a])
                    {
                        maybeFuncReg[a] = true;
                        changed = true;
                    }
                }
            }
        }

        try
        {
            var mb = new IrModuleBuilder();
            var paramTypes = new IrType[info.Prefix];
            for (int i = 0; i < paramTypes.Length; i++) paramTypes[i] = IrType.I64;

            var fn = mb.DefineFunction("scalar", IrType.I64, paramTypes);
            FuncId selfId = fn.FuncId;

            // Charge 1 fuel unit per recursive invocation so runaway recursion traps cleanly
            fn.CheckFuel(1);

            // Allocate MicroJit locals for used SharpES registers (params first for callee-saved pinning!)
            var regLocals = new LocalI64[info.Regs];
            var hasLocal = new bool[info.Regs];
            for (uint p = 0; p < info.Prefix; p++)
            {
                uint r = 5 + p;
                regLocals[r] = fn.DeclareLocalI64();
                hasLocal[r] = true;
                fn.StoreLocal(regLocals[r], fn.ArgI64((int)p));
            }
            for (uint r = 0; r < info.Regs; r++)
            {
                if (usedRegs[r] && !hasLocal[r])
                {
                    regLocals[r] = fn.DeclareLocalI64();
                    hasLocal[r] = true;
                }
            }

            // Pre-create labels for jump targets
            var labels = new IrLabel[len];
            for (int pc = 0; pc < len; pc++)
            {
                if (isTarget[pc]) labels[pc] = fn.DefineLabel();
            }

            ValI64 bailConst = fn.ConstI64(SCALAR_BAIL);
            ValI64 funcConst = fn.ConstI64(SCALAR_FUNCTION);

            bool unreachable = false;
            for (int pc = 0; pc < len; pc++)
            {
                if (isTarget[pc])
                {
                    fn.MarkLabel(labels[pc]);
                    unreachable = false;
                }
                if (unreachable) continue;

                uint ins = code[pc];
                uint op = ins & 255u;
                uint a = (ins >> 8) & 255u;
                uint b = (ins >> 16) & 255u;
                uint c = ins >> 24;

                if (op >= BIN && op <= BIN + 11)
                {
                    ValI64 x = fn.LoadLocal(regLocals[b]);
                    if (maybeFuncReg[b])
                        fn.If(fn.Eq(x, funcConst), () => fn.Return(bailConst));

                    ValI64 y;
                    if (c >= 128)
                    {
                        y = fn.ConstI64((long)(c - 128));
                    }
                    else
                    {
                        y = fn.LoadLocal(regLocals[c]);
                        if (maybeFuncReg[c])
                            fn.If(fn.Eq(y, funcConst), () => fn.Return(bailConst));
                    }

                    ValI64 res;
                    switch (op)
                    {
                        case 2: // Add
                            res = fn.Add(x, y);
                            fn.If(fn.Ne(fn.ToI64(fn.ToI32(res)), res), () => fn.Return(bailConst));
                            break;
                        case 3: // Sub
                            res = fn.Sub(x, y);
                            fn.If(fn.Ne(fn.ToI64(fn.ToI32(res)), res), () => fn.Return(bailConst));
                            break;
                        case 4: // Mul
                            res = fn.Mul(x, y);
                            fn.If(fn.And(fn.Eq(res, fn.ConstI64(0)), fn.LtS(fn.Or(x, y), fn.ConstI64(0))),
                                () => fn.Return(bailConst));
                            fn.If(fn.Ne(fn.ToI64(fn.ToI32(res)), res), () => fn.Return(bailConst));
                            break;
                        case 6: // Mod
                            fn.If(fn.Eq(y, fn.ConstI64(0)), () => fn.Return(bailConst));
                            res = fn.RemS(x, y);
                            fn.If(fn.And(fn.LtS(x, fn.ConstI64(0)), fn.Eq(res, fn.ConstI64(0))),
                                () => fn.Return(bailConst));
                            break;
                        case 8: // Shl
                            res = fn.ToI64(fn.Shl(fn.ToI32(x), fn.ToI32(y)));
                            break;
                        case 9: // Shr
                            res = fn.ToI64(fn.ShrS(fn.ToI32(x), fn.ToI32(y)));
                            break;
                        case 11: // BitAnd
                            res = fn.ToI64(fn.And(fn.ToI32(x), fn.ToI32(y)));
                            break;
                        case 12: // BitOr
                            res = fn.ToI64(fn.Or(fn.ToI32(x), fn.ToI32(y)));
                            break;
                        default: // BitXor (13)
                            res = fn.ToI64(fn.Xor(fn.ToI32(x), fn.ToI32(y)));
                            break;
                    }
                    fn.StoreLocal(regLocals[a], res);
                }
                else if (op >= SCALAR_CMP + 12 && op <= SCALAR_CMP + 19)
                {
                    ValI64 x = fn.LoadLocal(regLocals[a]);
                    if (maybeFuncReg[a])
                        fn.If(fn.Eq(x, funcConst), () => fn.Return(bailConst));

                    ValI64 y;
                    if (c >= 128)
                    {
                        y = fn.ConstI64((long)(c - 128));
                    }
                    else
                    {
                        y = fn.LoadLocal(regLocals[c]);
                        if (maybeFuncReg[c])
                            fn.If(fn.Eq(y, funcConst), () => fn.Return(bailConst));
                    }

                    ValI32 cond = op switch
                    {
                        76 or 78 => fn.Eq(x, y),
                        77 or 79 => fn.Ne(x, y),
                        80 => fn.LtS(x, y),
                        81 => fn.LeS(x, y),
                        82 => fn.GtS(x, y),
                        _ => fn.GeS(x, y)
                    };
                    fn.BranchIfFalse(cond, labels[b]);
                }
                else
                {
                    switch (op)
                    {
                        case TOP:
                            fn.StoreLocal(regLocals[a], funcConst);
                            break;
                        case MOV:
                            fn.StoreLocal(regLocals[a], fn.LoadLocal(regLocals[b]));
                            break;
                        case LOAD:
                            fn.StoreLocal(regLocals[a], fn.ConstI64((long)b));
                            break;
                        case JMP:
                            fn.Jump(labels[b]);
                            unreachable = true;
                            break;
                        case BARE_CALL:
                            {
                                ValI64 callee = fn.LoadLocal(regLocals[b]);
                                fn.If(fn.Ne(callee, funcConst), () => fn.Return(bailConst));
                                var callArgs = new IrValue[c];
                                for (uint k = 0; k < c; k++)
                                {
                                    ValI64 argVal = fn.LoadLocal(regLocals[b + 2 + k]);
                                    if (maybeFuncReg[b + 2 + k])
                                        fn.If(fn.Eq(argVal, funcConst), () => fn.Return(bailConst));
                                    callArgs[k] = argVal.AsValue();
                                }
                                ValI64 callRes = fn.CallLocalI64(selfId, callArgs);
                                fn.If(fn.Eq(callRes, bailConst), () => fn.Return(bailConst));
                                fn.StoreLocal(regLocals[a], callRes);
                                break;
                            }
                        case RET:
                            {
                                ValI64 retVal = fn.LoadLocal(regLocals[a]);
                                if (maybeFuncReg[a])
                                    fn.If(fn.Eq(retVal, funcConst), () => fn.Return(bailConst));
                                fn.Return(retVal);
                                unreachable = true;
                                break;
                            }
                        case SCALAR_STOP:
                            fn.Return(bailConst);
                            unreachable = true;
                            break;
                        default:
                            return null;
                    }
                }
            }

            if (!unreachable)
                fn.Return(bailConst);

            var irModule = mb.Build(verify: true);
            return JitCompiler.Compile(irModule, new CompilationOptions
            {
                Backend = PreferredBackend,
                RetainIr = false,
                CodeArena = codeArena
            });
        }
        catch
        {
            return null;
        }
    }
}
