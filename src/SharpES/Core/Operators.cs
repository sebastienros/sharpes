using System.Numerics;
using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

public sealed partial class JsRuntime
{
    internal const byte Q_HAS_INSTANCE = 15;

    /// <summary>
    /// Binary operators indexed by <see cref="Ast.BinaryOp"/> ordinals (0..21):
    /// 0:Add, 1:Sub, 2:Mul, 3:Div, 4:Mod, 5:Exp, 6:Shl, 7:Shr, 8:UShr, 9:BitAnd, 10:BitOr, 11:BitXor,
    /// 12:Eq, 13:Ne, 14:StrictEq, 15:StrictNe, 16:Lt, 17:Le, 18:Gt, 19:Ge, 20:In, 21:InstanceOf.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Binary(uint op, JsValue a, JsValue b)
    {
        if (a.IsNumber && b.IsNumber && op < 20)
        {
            if (a.IsInt && b.IsInt && op < 2)
            {
                long x = a.AsInt;
                long y = b.AsInt;
                long n = op == 0 ? x + y : x - y;
                if ((int)n == n) return JsValue.Int((int)n);
                return JsValue.Double((double)n);
            }
            return Numeric(op, a.AsNum, b.AsNum);
        }
        return BinarySlow(op, a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Numeric(uint op, double x, double y) => op switch
    {
        0 => JsValue.Num(x + y),
        1 => JsValue.Num(x - y),
        2 => JsValue.Num(x * y),
        3 => JsValue.Num(x / y),
        4 => JsValue.Num(JsNum.Fmod(x, y)),
        5 => JsValue.Num(JsNum.Pow(x, y)),
        6 => JsValue.Int(unchecked((int)(JsNum.ToUInt32(x) << (int)(JsNum.ToUInt32(y) & 31u)))),
        7 => JsValue.Int(JsNum.ToInt32(x) >> (JsNum.ToInt32(y) & 31)),
        8 => JsValue.UInt(JsNum.ToUInt32(x) >> (int)(JsNum.ToUInt32(y) & 31u)),
        9 => JsValue.Int(JsNum.ToInt32(x) & JsNum.ToInt32(y)),
        10 => JsValue.Int(JsNum.ToInt32(x) | JsNum.ToInt32(y)),
        11 => JsValue.Int(JsNum.ToInt32(x) ^ JsNum.ToInt32(y)),
        12 or 14 => JsValue.Bool(x == y),
        13 or 15 => JsValue.Bool(x != y),
        16 => JsValue.Bool(x < y),
        17 => JsValue.Bool(x <= y),
        18 => JsValue.Bool(x > y),
        _ => JsValue.Bool(x >= y)
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue BinarySlow(uint op, JsValue a, JsValue b)
    {
        if (op == 12 || op == 13)
        {
            if (!LooseEq(a, b, out bool eq)) return JsValue.Empty;
            return JsValue.Bool(eq == (op == 12));
        }
        if (op == 14 || op == 15)
        {
            return JsValue.Bool(StrictEq(a, b) == (op == 14));
        }
        if (op == 20) return InOp(a, b);
        if (op == 21) return InstanceOf(a, b);

        if (op > 0 && op < 12)
        {
            JsValue left = ToNumeric(a);
            if (left.IsEmpty) return JsValue.Empty;
            JsValue right = ToNumeric(b);
            if (right.IsEmpty) return JsValue.Empty;
            if (left.IsBigInt || right.IsBigInt) return BigOp(op, left, right);
            return Numeric(op, left.AsNum, right.AsNum);
        }

        Hint hint = op == 0 ? Hint.Default : Hint.Number;
        JsValue x = ToPrimitive(a, hint);
        if (x.IsEmpty) return JsValue.Empty;
        JsValue y = ToPrimitive(b, hint);
        if (y.IsEmpty) return JsValue.Empty;

        if (op == 0 && (x.IsString || y.IsString))
        {
            JsValue l = ToString(x);
            if (l.IsEmpty) return JsValue.Empty;
            JsValue r = ToString(y);
            if (r.IsEmpty) return JsValue.Empty;
            return Concat(l, r);
        }
        if (op >= 16 && x.IsString && y.IsString)
        {
            return OrderResult(op, StrCmp(x, y));
        }
        if (x.IsBigInt || y.IsBigInt) return BigOp(op, x, y);

        if (!ToNumber(x, out double lhs)) return JsValue.Empty;
        if (!ToNumber(y, out double rhs)) return JsValue.Empty;
        return Numeric(op, lhs, rhs);
    }

    public JsValue InOp(JsValue a, JsValue b)
    {
        if (!b.IsObject) return TypeErrorVal("Right-hand side of in is not an object");
        if (!ToKey(a, out JsKey k)) return JsValue.Empty;
        if (!Has(b, k, out bool has)) return JsValue.Empty;
        return JsValue.Bool(has);
    }

    public JsValue InstanceOf(JsValue a, JsValue b)
    {
        if (!b.IsObject) return TypeErrorVal("Right-hand side of instanceof is not an object");
        JsValue f = GetMethod(b, Sym.AT_HAS_INSTANCE);
        if (f.IsEmpty) return JsValue.Empty;
        if (ClassOf(f) == CLASS_NATIVE && QuickNumber(f) == Q_HAS_INSTANCE)
            return OrdinaryInstance(b, a);
        if (!f.IsUndefined)
        {
            JsValue v = Call(f, b, [a]);
            if (v.IsEmpty) return JsValue.Empty;
            return JsValue.Bool(Truthy(v));
        }
        if (!IsCallable(b)) return TypeErrorVal("Not callable");
        return OrdinaryInstance(b, a);
    }

    public JsValue OrdinaryInstance(JsValue ctor, JsValue x)
    {
        if (!IsCallable(ctor) || !x.IsObject) return JsValue.False;
        if (ClassOf(ctor) == CLASS_BOUND)
        {
            JsValue target = Hidden(ctor, 0);
            return InstanceOf(x, target);
        }
        JsValue p = Get(ctor, Sym.PROTOTYPE);
        if (p.IsEmpty) return JsValue.Empty;
        if (!p.IsObject) return TypeErrorVal("Non-object prototype in instanceof");
        JsValue at = x;
        while (at.IsObject)
        {
            at = ProtoOf(at.Ix);
            if (at.IsEmpty) return JsValue.Empty;
            if (at == p) return JsValue.True;
        }
        return JsValue.False;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static JsValue OrderResult(uint op, int cmp) => JsValue.Bool(op switch
    {
        16 => cmp < 0,
        17 => cmp <= 0,
        18 => cmp > 0,
        _ => cmp >= 0
    });

    /// <summary>
    /// Unary operators indexed by <see cref="Ast.UnaryOp"/> ordinals (0..6):
    /// 0:Neg, 1:Plus, 2:Not, 3:BitNot, 4:Typeof, 5:Void, 6:Delete.
    /// </summary>
    public JsValue Unary(uint op, JsValue x)
    {
        switch (op)
        {
            case 1:
                return ToNumber(x, out double num) ? JsValue.Num(num) : JsValue.Empty;
            case 2:
                return JsValue.Bool(!Truthy(x));
            case 4:
                return TypeOf(x);
            case 5:
                return JsValue.Undefined;
            case 6:
                return JsValue.True;
            default:
                {
                    JsValue n = ToNumeric(x);
                    if (n.IsEmpty) return JsValue.Empty;
                    if (n.IsBigInt)
                    {
                        BigInteger v = RuntimeBig(n);
                        return StoreBig(op == 0 ? -v : ~v);
                    }
                    return op == 0 ? JsValue.Num(-n.AsNum) : JsValue.Int(~JsNum.ToInt32(n.AsNum));
                }
        }
    }

    /// <summary>Fast-path equality for VM hot loops when operands are not both numbers; returns Empty on fallback.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public JsValue QuickEqual(uint op, JsValue x, JsValue y)
    {
        bool same = (op & 1) == 0;
        if (x.Bits == y.Bits) return x.IsNumber ? JsValue.Empty : JsValue.Bool(same);
        if (x.IsString && y.IsString)
        {
            ulong a = Heap.Items[(int)x.Ix];
            ulong b = Heap.Items[(int)y.Ix];
            return ((uint)a != (uint)b || (a & b & HF_ATOM) != 0) ? JsValue.Bool(!same) : JsValue.Empty;
        }
        if (x.IsBigInt || y.IsBigInt) return JsValue.Empty;
        if (op >= 14) return (x.IsNumber && y.IsNumber) ? JsValue.Empty : JsValue.Bool(!same);
        if (x.IsNullish && y.IsNullish) return JsValue.Bool(same);
        if (x.IsObject && y.IsObject) return JsValue.Bool(!same);
        return JsValue.Empty;
    }

    /// <summary>Fast-path unary ops requiring no conversion; returns Empty on fallback.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public JsValue QuickUnary(uint op, JsValue x) => op switch
    {
        2 => x.IsBool ? JsValue.Bool(x == JsValue.False) : JsValue.Bool(!Truthy(x)),
        4 => TypeOf(x),
        5 => JsValue.Undefined,
        1 => x.IsNumber ? x : JsValue.Empty,
        0 => (x.IsInt && (x.Ix & 0x7FFF_FFFFu) != 0) ? JsValue.Int(-x.AsInt)
            : x.IsNumber ? JsValue.Num(-x.AsNum)
            : JsValue.Empty,
        3 => x.IsInt ? JsValue.Int(~x.AsInt) : JsValue.Empty,
        _ => JsValue.Empty
    };

    private JsValue BigOp(uint op, JsValue x, JsValue y)
    {
        if (!x.IsBigInt || !y.IsBigInt)
        {
            if (op < 16) return TypeErrorVal("Cannot mix BigInt and other types");
            BigInteger a = RuntimeBig(x.IsBigInt ? x : y);
            JsValue b = x.IsBigInt ? y : x;
            int cmp;
            if (b.IsString)
            {
                string t = ToUtf8(b);
                if (!JsBig.TryFromText(t.AsSpan(), out BigInteger parsed)) return JsValue.False;
                cmp = a.CompareTo(parsed);
            }
            else
            {
                if (!ToNumber(b, out double num)) return JsValue.Empty;
                int? c = JsBig.CmpF64(a, num);
                if (!c.HasValue) return JsValue.False;
                cmp = c.Value;
            }
            return OrderResult(x.IsBigInt ? op : (op ^ 2u), cmp);
        }

        BigInteger lhs = RuntimeBig(x);
        BigInteger rhs = RuntimeBig(y);
        if (op >= 16) return OrderResult(op, lhs.CompareTo(rhs));
        if (op == 5 && rhs.Sign < 0) return RangeErrorVal("Negative exponent");

        bool ok;
        BigInteger res;
        switch (op)
        {
            case 0: ok = JsBig.TryAdd(lhs, rhs, out res); break;
            case 1: ok = JsBig.TrySub(lhs, rhs, out res); break;
            case 2: ok = JsBig.TryMul(lhs, rhs, out res); break;
            case 3: ok = JsBig.TryDiv(lhs, rhs, out res); break;
            case 4: ok = JsBig.TryRem(lhs, rhs, out res); break;
            case 5: ok = JsBig.TryPow(lhs, rhs, out res); break;
            case 6: ok = JsBig.TryShl(lhs, rhs, out res); break;
            case 7: ok = JsBig.TryShr(lhs, rhs, out res); break;
            case 9: res = lhs & rhs; ok = true; break;
            case 10: res = lhs | rhs; ok = true; break;
            case 11: res = lhs ^ rhs; ok = true; break;
            default:
                return TypeErrorVal("BigInt has no unsigned shift");
        }
        if (!ok) return RangeErrorVal("Invalid BigInt operation");
        return StoreBig(res);
    }
}
