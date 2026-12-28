using System.Diagnostics;
using System.Runtime.CompilerServices;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Compact integer side-stream VM for small, effect-free self-recursive integer functions
/// such as Fibonacci (direct port of blood-browser scalar.blood).
/// </summary>
public sealed partial class JsRuntime
{
    private const uint SCALAR_CMP = 64u;
    private const uint SCALAR_STOP = 127u;
    private const long SCALAR_FUNCTION = 0x1_0000_0000L;
    private const uint SCALAR_SPACE = 1024u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ScalarReg(uint r, uint limit) => r == 0 || (r >= 5 && r < limit);

    internal static uint ScalarCopy(BytecodeBuilder b, uint prefix)
    {
        if (prefix == 0 || prefix > 4 || b.High > 32 || b.Code.Count > 128) return NIL;
        int i = (int)prefix;
        uint size = 0;
        uint name = NIL;
        bool calls = false;
        Span<uint> words = stackalloc uint[128];
        Span<byte> map = stackalloc byte[128];
        map.Fill(255);
        while (i < b.Code.Count)
        {
            map[i] = (byte)size;
            uint ins = b.Code.Items[i++];
            uint op = ins & 127u;
            uint a = (ins >> 8) & 255u;
            uint y = (ins >> 16) & 255u;
            uint z = ins >> 24;
            if ((ins & 128) != 0)
            {
                if (i + 3 > b.Code.Count) return NIL;
                a = b.Code.Items[i];
                y = b.Code.Items[i + 1];
                z = b.Code.Items[i + 2];
                i += 3;
            }
            uint k = op;
            if (op == JFCMP) k = SCALAR_CMP + (ins >> 24);
            if (!ScalarReg(a, b.High)) return NIL;
            if (op == JFCMP || op == JMP)
            {
                if (y < b.Origin + (uint)i || y >= b.Origin + (uint)b.Code.Count) return NIL;
                y -= b.Origin;
                if (op == JFCMP && (z > 255 || (z < 128 && !ScalarReg(z, b.High)))) return NIL;
            }
            else if (op == TOP || op == SCOPED)
            {
                uint code = NameCode(op, y, z);
                if (code == NIL || (name != NIL && code != name)) return NIL;
                name = code;
                k = TOP;
                y = 0;
                z = 0;
            }
            else if (op == BARE_CALL)
            {
                if (z != prefix || y >= b.High || y + 2 + z > b.High || !ScalarReg(y, b.High)) return NIL;
                calls = true;
            }
            else if (op == LOAD)
            {
                y |= z << 8;
                z = 0;
                if (y < b.ConstBase || y - b.ConstBase >= (uint)b.Values.Count) return NIL;
                JsValue v = b.Values.Items[(int)(y - b.ConstBase)];
                if (v.IsUndefined) { k = SCALAR_STOP; y = 0; }
                else if (v.IsInt && v.Ix < 256) y = v.Ix;
                else return NIL;
            }
            else if (op == MOV)
            {
                if (!ScalarReg(y, b.High)) return NIL;
            }
            else if (op >= BIN && op <= BIN + 11)
            {
                if (op == BIN + 3 || op == BIN + 5 || op == BIN + 8) return NIL;
                if (!ScalarReg(y, b.High) || z > 255 || (z < 128 && !ScalarReg(z, b.High))) return NIL;
            }
            else if (op != RET)
            {
                return NIL;
            }
            words[(int)size] = k | (a << 8) | (y << 16) | (z << 24);
            size++;
        }
        if (!calls || name == NIL) return NIL;
        for (int j = 0; j < (int)size; j++)
        {
            uint w = words[j];
            uint op = w & 255u;
            if (op == JMP || (op >= SCALAR_CMP + 12 && op <= SCALAR_CMP + 19))
            {
                byte dest = map[(int)((w >> 16) & 255u)];
                if (dest == 255) return NIL;
                words[j] = (w & 0xFF00_FFFFu) | ((uint)dest << 16);
            }
        }
        for (int j = 0; j < (int)size; j++) b.Code.Push(words[j]);
        return name;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue ScalarCall(JsValue f, uint number, uint args, uint argc)
    {
        FuncInfo info = Funcs.Items[(int)number];
        if (Top >= MaxStack || argc != info.Prefix || Terminated) return JsValue.Empty;
        JsValue env = Hidden(f, 1);
        uint at = NameSlot(env, info.Unit, info.SelfName, false);
        if (at == 0 || Heap.Items[(int)at] != f.Bits) return JsValue.Empty;
        for (uint i = 0; i < argc; i++)
        {
            if (!Stack.Items[(int)(args + i)].IsInt) return JsValue.Empty;
        }
        ulong room = Math.Min((ulong)(MaxStack - Top), (ulong)SCALAR_SPACE);
        ulong frames = (ulong)Math.Max(0, 16384 - Frames.Count);
        uint limit = (uint)Math.Min(room, frames * info.Regs);
        if (limit < info.Regs) return JsValue.Empty;
        JsValue result = ScalarRun(
            Code.Items.AsSpan((int)info.Scalar, (int)(info.End - info.Scalar)),
            Stack.Items.AsSpan((int)args, (int)argc),
            info.Regs,
            limit,
            DeadlineTicks,
            ref Fuel);
        if (result.IsEmpty)
        {
            Funcs.Items[(int)number].Scalar = 0;
            if (!Poll()) return JsValue.Empty;
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static JsValue ScalarRun(ReadOnlySpan<uint> code, ReadOnlySpan<JsValue> args, uint stride, uint limit, long deadlineTicks, ref int fuel)
    {
        Span<long> slots = stackalloc long[(int)SCALAR_SPACE];
        slots.Clear();
        for (int i = 0; i < args.Length; i++) slots[5 + i] = args[i].AsInt;
        uint baseReg = 0;
        uint pc = 0;
        uint codeLen = (uint)code.Length;
        while (pc < codeLen)
        {
            uint ins = code[(int)pc++];
            uint op = ins & 255u;
            uint a = baseReg + ((ins >> 8) & 255u);
            uint b = (ins >> 16) & 255u;
            uint c = ins >> 24;
            if (op >= BIN && op <= BIN + 11)
            {
                long x = slots[(int)(baseReg + b)];
                long y = c >= 128 ? (long)(c - 128) : slots[(int)(baseReg + c)];
                if (x == SCALAR_FUNCTION || y == SCALAR_FUNCTION) return JsValue.Empty;
                long v;
                switch (op)
                {
                    case 2: v = x + y; break;
                    case 3: v = x - y; break;
                    case 4:
                        v = x * y;
                        if (v == 0 && (x | y) < 0) return JsValue.Empty;
                        break;
                    case 6:
                        if (y == 0) return JsValue.Empty;
                        v = x % y;
                        if (x < 0 && v == 0) return JsValue.Empty;
                        break;
                    case 8: v = unchecked((int)((uint)x << (int)((uint)y & 31u))); break;
                    case 9: v = x >> (int)(y & 31); break;
                    case 11: v = x & y; break;
                    case 12: v = x | y; break;
                    default: v = x ^ y; break;
                }
                if ((int)v != v) return JsValue.Empty;
                slots[(int)a] = v;
            }
            else if (op >= SCALAR_CMP + 12 && op <= SCALAR_CMP + 19)
            {
                long x = slots[(int)a];
                long y = c >= 128 ? (long)(c - 128) : slots[(int)(baseReg + c)];
                if (x == SCALAR_FUNCTION || y == SCALAR_FUNCTION) return JsValue.Empty;
                bool take = op switch
                {
                    76 or 78 => x == y,
                    77 or 79 => x != y,
                    80 => x < y,
                    81 => x <= y,
                    82 => x > y,
                    _ => x >= y
                };
                if (!take) pc = b;
            }
            else
            {
                switch (op)
                {
                    case TOP:
                        slots[(int)a] = SCALAR_FUNCTION;
                        break;
                    case MOV:
                        slots[(int)a] = slots[(int)(baseReg + b)];
                        break;
                    case LOAD:
                        slots[(int)a] = b;
                        break;
                    case JMP:
                        pc = b;
                        break;
                    case BARE_CALL:
                        if (slots[(int)(baseReg + b)] != SCALAR_FUNCTION || baseReg + 2 * stride > limit)
                            return JsValue.Empty;
                        fuel--;
                        if (fuel <= 0)
                        {
                            if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                                return JsValue.Empty;
                            fuel = 256;
                        }
                        uint child = baseReg + stride;
                        slots[(int)(child + 1)] = pc;
                        for (uint i = 0; i < c; i++)
                            slots[(int)(child + 5 + i)] = slots[(int)(baseReg + b + 2 + i)];
                        baseReg = child;
                        pc = 0;
                        break;
                    case RET:
                        {
                            long v = slots[(int)a];
                            if (baseReg == 0)
                            {
                                if (v == SCALAR_FUNCTION) return JsValue.Empty;
                                return JsValue.Int((int)v);
                            }
                            pc = (uint)slots[(int)(baseReg + 1)];
                            baseReg -= stride;
                            uint dest = (code[(int)(pc - 1)] >> 8) & 255u;
                            slots[(int)(baseReg + dest)] = v;
                            break;
                        }
                    default:
                        return JsValue.Empty;
                }
            }
        }
        return JsValue.Empty;
    }
}
