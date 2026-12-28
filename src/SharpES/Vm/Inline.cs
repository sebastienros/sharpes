using System.Runtime.CompilerServices;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Zero-frame summary and execution for small straight-line getter, field, closure, and index
/// projection functions (direct port of blood-browser inline.blood).
/// </summary>
public sealed partial class JsRuntime
{
    private const uint FROM_FIELD = 0x4000_0000u;
    private const uint FROM_NAME = 0x8000_0000u;
    private const uint UPDATE_NAME = 256u;
    private const uint FROM_SCOPE = 0x4000_0000u;

    internal static uint NameCode(uint op, uint b, uint c)
    {
        if (op == TOP || op == SET_TOP)
            return (c < 64 && b < 0x100_0000u) ? (FROM_NAME | (c << 24) | b) : NIL;
        uint levels = op == SET_SCOPED ? (b >> 1) : b;
        return (levels < 64 && c < 65536 && !(op == SET_SCOPED && (b & 1) != 0))
            ? (FROM_NAME | FROM_SCOPE | (levels << 16) | c)
            : NIL;
    }

    internal uint NameSlot(JsValue env, uint unit, uint code, bool write)
    {
        if ((code & FROM_SCOPE) != 0)
            return EnvSlot(ScopeOut(env, (code >> 16) & 63u), code & 0xFFFFu);
        uint name = code & 0xFF_FFFFu;
        NameIC hit = Units[(int)unit].Bindings.Items[(int)name];
        if (hit.Accessor || (write && !hit.Writable)) return 0;
        return TopSlot(unit, env, name, (code >> 24) & 63u);
    }

    internal static InlineExpr Summarize(ReadOnlySpan<uint> code, uint prefix, bool arrow, uint firstSite)
    {
        int i = (int)prefix;
        uint inp0 = NIL, inp1 = NIL;
        uint reg0 = NIL, reg1 = NIL;
        uint count = 0;
        uint result = NIL;
        uint op = 0;
        uint lhs = NIL;
        uint rhs = NIL;
        while (i < code.Length)
        {
            uint ins = code[i++];
            uint inst = ins & 127u;
            uint a = (ins >> 8) & 255u;
            uint b = (ins >> 16) & 255u;
            uint c = ins >> 24;
            if ((ins & 128) != 0)
            {
                if (i + 3 > code.Length) break;
                a = code[i];
                b = code[i + 1];
                c = code[i + 2];
                i += 3;
            }
            if (count == 1 && op == 0)
            {
                if (inst == RET && a == reg0)
                    return new InlineExpr { Op = GET, Left = inp0, Right = NIL };
                if (inst == GET && b == reg0 && c < FROM_FIELD && firstSite < FROM_FIELD - c &&
                    a < 256 && i < code.Length && code[i] == (RET | (a << 8)))
                    return new InlineExpr { Op = GET, Left = inp0, Right = firstSite + c };
                if (inst == MOV && a != reg0 && a < 256 && b >= 5 && b < 5 + prefix && i + 2 <= code.Length)
                {
                    uint read = code[i];
                    if ((read & 0xFFFF_00FFu) == (INDEX | (reg0 << 16) | (a << 24)) && code[i + 1] == (RET | (read & 0xFF00u)))
                        return new InlineExpr { Op = INDEX, Left = inp0, Right = b - 5 };
                }
            }
            if (inst == RET)
            {
                if (a == result && op != 0) return new InlineExpr { Op = op, Left = lhs, Right = rhs };
                break;
            }
            if ((inst == SET_TOP || inst == SET_SCOPED) && a == result && op != 0 && op < UPDATE_NAME && lhs == NameCode(inst, b, c))
            {
                op |= UPDATE_NAME;
                continue;
            }
            if (op != 0) break;
            if (inst == GET || inst == TOP || inst == SCOPED)
            {
                if (count == 2 || a == reg0 || a >= 128 || (a >= 5 && a < 5 + prefix)) break;
                if (inst == GET) c += firstSite;
                if (inst == GET && (arrow || b != 2 || c >= FROM_FIELD)) break;
                uint encoded = inst == GET ? (FROM_FIELD | c) : NameCode(inst, b, c);
                if (encoded == NIL) break;
                if (count == 0) { inp0 = encoded; reg0 = a; }
                else { inp1 = encoded; reg1 = a; }
                count++;
                continue;
            }
            if (count == 0 || inst < BIN || inst >= BIN + 20 || c > 255) break;
            if (b != reg0 || (count == 2 && c != reg1)) break;
            lhs = inp0;
            if (count == 2) rhs = inp1;
            else if (c >= 128) rhs = c;
            else if (c >= 5 && c < 5 + prefix) rhs = c - 5;
            else break;
            op = inst;
            result = a;
        }
        return default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint FieldSlot(JsValue receiver, uint site)
    {
        if (!receiver.IsObject) return 0;
        ulong h = Heap.Items[(int)receiver.Ix];
        ref Site st = ref Sites.Items[(int)site];
        if (st.Shapes[0] != (uint)h)
        {
            if ((byte)(h >> 32) == CLASS_ARRAY && st.Key.Bits == Sym.LENGTH.Bits) return receiver.Ix + 2;
            return 0;
        }
        uint off = st.InlineOffset;
        return off == 0 ? 0u : receiver.Ix + off;
    }

    internal JsValue InlineExprEval(uint n, JsValue f, uint baseReg, uint argc)
    {
        ref FuncInfo fi = ref Funcs.Items[(int)n];
        InlineExpr e = fi.Expression;
        JsValue receiver = Stack.Items[(int)(baseReg + 1)];
        JsValue env = new(Heap.Items[(int)(f.Ix + 3)]);
        uint unit = fi.Unit;
        uint at = e.Left >= FROM_NAME
            ? NameSlot(env, unit, e.Left, e.Op >= UPDATE_NAME)
            : FieldSlot(receiver, e.Left ^ FROM_FIELD);
        if (at == 0) return JsValue.Empty;
        JsValue x = new(Heap.Items[(int)at]);
        uint r = e.Right;
        if (e.Op == GET)
        {
            if (r == NIL) return x;
            uint second = FieldSlot(x, r);
            if (second == 0) return JsValue.Empty;
            return new JsValue(Heap.Items[(int)second]);
        }
        if (e.Op == INDEX)
        {
            if (r >= argc || !x.IsObject || (byte)(Heap.Items[(int)x.Ix] >> 32) != CLASS_ARRAY) return JsValue.Empty;
            JsValue key = Stack.Items[(int)(baseReg + 2 + r)];
            uint list = (uint)Heap.Items[(int)(x.Ix + 1)];
            if (!key.IsInt || key.Ix >= (uint)Heap.Items[(int)list]) return JsValue.Empty;
            return new JsValue(Heap.Items[(int)(list + 1 + key.Ix)]);
        }
        if (!x.IsNumber) return JsValue.Empty;
        JsValue y;
        if (r < 128)
        {
            if (r >= argc) return JsValue.Empty;
            y = Stack.Items[(int)(baseReg + 2 + r)];
        }
        else if (r < 256)
        {
            y = JsValue.Int((int)(r - 128));
        }
        else
        {
            uint pos = r >= FROM_NAME ? NameSlot(env, unit, r, false) : FieldSlot(receiver, r ^ FROM_FIELD);
            if (pos == 0) return JsValue.Empty;
            y = new JsValue(Heap.Items[(int)pos]);
        }
        if (!y.IsNumber) return JsValue.Empty;
        uint op = (e.Op & 255u) - BIN;
        JsValue v;
        if (op <= 1 && x.IsInt && y.IsInt)
        {
            long l = x.AsInt;
            long right = y.AsInt;
            long sum = op == 0 ? l + right : l - right;
            v = (int)sum == sum ? JsValue.Int((int)sum) : JsValue.Double((double)sum);
        }
        else
        {
            v = Numeric(op, x.AsNum, y.AsNum);
        }
        if (e.Op >= UPDATE_NAME) Heap.Items[(int)at] = v.Bits;
        return v;
    }
}
