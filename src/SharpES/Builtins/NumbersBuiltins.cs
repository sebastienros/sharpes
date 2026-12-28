using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ECMAScript Number, Math, BigInt, and global numeric functions (isNaN, isFinite, parseInt, parseFloat)
/// (direct port of blood-browser num_native.blood, math.blood, num_sum.blood, num.blood, bigint_native.blood).
/// </summary>
public static class NumbersBuiltins
{
    private static readonly ulong[] Pow10Int =
    [
        1UL, 10UL, 100UL, 1000UL, 10000UL, 100000UL, 1000000UL, 10000000UL, 100000000UL, 1000000000UL
    ];

    public static void Install(JsRuntime rt)
    {
        InstallNumberAndBigInt(rt);
        InstallMath(rt);
    }

    private static void InstallNumberAndBigInt(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(NumericDispatch));

        // Number.prototype (is itself a Number object with [[NumberData]] = +0)
        JsValue p = rt.NewObjectWith(rt.Proto(P_OBJECT), CLASS_NUMBER, 1);
        rt.SetHidden(p, 0, JsValue.Int(0));
        rt.SetIntrinsic(P_NUMBER, p);

        JsValue ctor = rt.NewCtor(m, 0, "Number", 1, p);
        rt.DefineGlobal("Number", ctor);

        rt.Install(p, m, [
            new Def("valueOf", 1, 0),
            new Def("toString", 2, 1),
            new Def("toFixed", 3, 1),
            new Def("toPrecision", 4, 1),
            new Def("toExponential", 5, 1),
            new Def("toLocaleString", 6, 0)
        ]);

        rt.Install(ctor, m, [
            new Def("isNaN", 7, 1),
            new Def("isFinite", 8, 1),
            new Def("isInteger", 9, 1),
            new Def("isSafeInteger", 10, 1)
        ]);

        rt.Install(rt.Global(), m, [
            new Def("isNaN", 11, 1),
            new Def("isFinite", 12, 1)
        ]);

        for (uint i = 0; i < 2; i++)
        {
            string name = i == 0 ? "parseInt" : "parseFloat";
            JsValue f = rt.NewNative(m, 13 + i, name, 2 - i);
            JsKey k = rt.Key(name);
            rt.DefineFlags(ctor, k, f, HIDDEN);
            rt.DefineGlobal(name, f);
        }

        string[] constNames =
        [
            "EPSILON", "MAX_SAFE_INTEGER", "MIN_SAFE_INTEGER", "MAX_VALUE",
            "MIN_VALUE", "NaN", "POSITIVE_INFINITY", "NEGATIVE_INFINITY"
        ];
        double[] constVals =
        [
            2.220446049250313e-16, 9007199254740991.0, -9007199254740991.0, 1.7976931348623157e308,
            5e-324, double.NaN, double.PositiveInfinity, double.NegativeInfinity
        ];
        for (int i = 0; i < constNames.Length; i++)
            rt.DefineFlags(ctor, rt.Key(constNames[i]), JsValue.Num(constVals[i]), 0);

        // BigInt constructor & BigInt.prototype
        JsValue bp = rt.Proto(P_BIGINT);
        JsValue bf = rt.NewCtor(m, 20, "BigInt", 1, bp);
        rt.DefineGlobal("BigInt", bf);
        rt.SetTag(bp, "BigInt");
        rt.Install(bf, m, [
            new Def("asIntN", 21, 2),
            new Def("asUintN", 22, 2)
        ]);
        rt.Install(bp, m, [
            new Def("valueOf", 23, 0),
            new Def("toString", 24, 0),
            new Def("toLocaleString", 25, 0)
        ]);
    }

    private static void InstallMath(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(MathDispatch));
        JsValue obj = rt.NewObject();
        rt.SetTag(obj, "Math");
        rt.DefineGlobal("Math", obj);

        string[] names = ["E", "LN10", "LN2", "LOG10E", "LOG2E", "PI", "SQRT1_2", "SQRT2"];
        double[] vals =
        [
            2.718281828459045, 2.302585092994046, 0.6931471805599453, 0.4342944819032518,
            1.4426950408889634, 3.141592653589793, 0.7071067811865476, 1.4142135623730951
        ];
        for (int i = 0; i < names.Length; i++)
            rt.DefineFlags(obj, rt.Key(names[i]), JsValue.Num(vals[i]), 0);

        rt.Install(obj, m, [
            new Def("abs", 0, 1),
            new Def("acos", 1, 1),
            new Def("acosh", 2, 1),
            new Def("asin", 3, 1),
            new Def("asinh", 4, 1),
            new Def("atan", 5, 1),
            new Def("atanh", 6, 1),
            new Def("cbrt", 7, 1),
            new Def("ceil", 8, 1),
            new Def("clz32", 9, 1),
            new Def("cos", 10, 1),
            new Def("cosh", 11, 1),
            new Def("exp", 12, 1),
            new Def("expm1", 13, 1),
            new Def("f16round", 14, 1),
            new Def("floor", 15, 1),
            new Def("fround", 16, 1),
            new Def("log", 17, 1),
            new Def("log1p", 18, 1),
            new Def("log2", 19, 1),
            new Def("log10", 20, 1),
            new Def("round", 21, 1),
            new Def("sign", 22, 1),
            new Def("sin", 23, 1),
            new Def("sinh", 24, 1),
            new Def("sqrt", 25, 1),
            new Def("tan", 26, 1),
            new Def("tanh", 27, 1),
            new Def("trunc", 28, 1),
            new Def("atan2", 29, 2),
            new Def("imul", 30, 2),
            new Def("pow", 31, 2),
            new Def("hypot", 32, 2),
            new Def("max", 33, 2),
            new Def("min", 34, 2),
            new Def("random", 35, 0),
            new Def("sumPrecise", 36, 1)
        ]);
    }

    // -- Number & BigInt Dispatch -----------------------------------------------------------------

    private static bool NumericDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = NumericCall(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static bool RadixArg(JsRuntime rt, JsValue v, out uint radix)
    {
        if (v.IsUndefined) { radix = 10; return true; }
        if (!rt.ToInteger(v, out double n)) { radix = 10; return false; }
        if (n < 2.0 || n > 36.0)
        {
            radix = 10;
            return rt.RangeError("Radix must be between 2 and 36");
        }
        radix = (uint)n;
        return true;
    }

    internal static byte[] NumericBytes(JsRuntime rt, JsValue s)
    {
        Chars c = rt.CharsOf(s);
        byte[] b = new byte[c.Len];
        if (!c.Wide)
        {
            rt.Narrow(c).CopyTo(b);
            return b;
        }
        for (uint i = 0; i < c.Len; i++)
        {
            uint u = rt.UnitAt(c, i);
            b[i] = u <= 255 ? (byte)u : (JsNum.IsSpace(u) ? (byte)32 : (byte)255);
        }
        return b;
    }

    private static JsValue NumericCall(JsRuntime rt, uint id, JsArgs a)
    {
        if (id >= 20) return BigIntCall(rt, id, a);

        JsValue arg = rt.Arg(a, 0);
        if (id == 0) // Number constructor / conversion
        {
            JsValue v;
            if (a.Argc == 0)
            {
                v = JsValue.Int(0);
            }
            else
            {
                v = rt.ToNumeric(arg);
                if (v.IsEmpty) return JsValue.Empty;
            }
            JsValue n = v.IsBigInt ? JsValue.Num(JsBig.ToF64(rt.RuntimeBig(v))) : v;
            if (rt.NewTarget.IsUndefined) return n;
            JsValue proto = rt.ProtoFromNewTarget(P_NUMBER);
            if (proto.IsEmpty) return JsValue.Empty;
            JsValue o = rt.NewObjectWith(proto, CLASS_NUMBER, 1);
            rt.SetHidden(o, 0, n);
            return o;
        }

        if (id >= 13) // parseInt / parseFloat
        {
            JsValue s = rt.ToString(arg);
            if (s.IsEmpty) return JsValue.Empty;
            int radix = 0;
            if (id == 13 && !rt.ToInt32(rt.Arg(a, 1), out radix)) return JsValue.Empty;
            Chars c = rt.CharsOf(s);
            if (c.Wide)
            {
                byte[] b = NumericBytes(rt, s);
                return JsValue.Num(id == 13 ? JsNum.ParseInt(b, radix) : JsNum.ParseFloat(b));
            }
            ReadOnlySpan<byte> narrow = rt.Narrow(c);
            return JsValue.Num(id == 13 ? JsNum.ParseInt(narrow, radix) : JsNum.ParseFloat(narrow));
        }

        if (id >= 7) // Number.isNaN, isFinite, isInteger, isSafeInteger, global isNaN, isFinite
        {
            if (id <= 10 && !arg.IsNumber) return JsValue.False;
            if (!rt.ToNumber(arg, out double x)) return JsValue.Empty;
            return JsValue.Bool(id switch
            {
                7 or 11 => double.IsNaN(x),
                8 or 12 => double.IsFinite(x),
                9 => double.IsFinite(x) && Math.Truncate(x) == x,
                _ => double.IsFinite(x) && Math.Abs(x) <= 9007199254740991.0 && Math.Truncate(x) == x
            });
        }

        // Number.prototype methods
        JsValue receiver = rt.This(a);
        JsValue val = rt.ClassOf(receiver) == CLASS_NUMBER ? rt.Hidden(receiver, 0) : receiver;
        if (!val.IsNumber) return rt.TypeErrorVal("Number method requires a number");
        if (id == 1) return val; // valueOf

        double num = val.AsNum;
        if (id == 2) // toString
        {
            if (!RadixArg(rt, arg, out uint r)) return JsValue.Empty;
            if (r == 10) return rt.NumberToString(val);
            return rt.Str(JsNum.ToRadix(num, r));
        }

        if (id == 6 || (id == 4 && arg.IsUndefined)) // toLocaleString or toPrecision(undefined)
            return rt.NumberToString(val);

        if (!rt.ToInteger(arg, out double digits)) return JsValue.Empty;
        if (id != 3 && !double.IsFinite(num)) return rt.NumberToString(val);
        if (digits < 0.0 || digits > 100.0 || (id == 4 && digits == 0.0))
            return rt.RangeErrorVal("Invalid digit count");

        int d = (int)digits;
        string text = id switch
        {
            3 => ToFixed(num, d),
            4 => ToPrecision(num, d),
            _ => ToExponential(num, arg.IsUndefined ? null : d)
        };
        return rt.Str(text);
    }

    private static JsValue ToBig(JsRuntime rt, JsValue v, bool allowNumber)
    {
        JsValue x = rt.ToPrimitive(v, Hint.Number);
        if (x.IsEmpty) return JsValue.Empty;
        if (x.IsBigInt) return x;
        if (x.IsBool) return x == JsValue.True ? rt.NewBigInt(false, [1UL]) : rt.NewBigInt(false, ReadOnlySpan<ulong>.Empty);
        if (x.IsString)
        {
            string str = rt.ToClrString(x);
            if (!JsBig.TryFromText(str.AsSpan(), out BigInteger parsed))
                return rt.SyntaxErrorVal("Invalid BigInt");
            return rt.StoreBig(parsed);
        }
        if (x.IsNumber && allowNumber)
        {
            if (!JsBig.TryFromF64(x.AsNum, out BigInteger bi))
                return rt.RangeErrorVal("BigInt requires an integer");
            return rt.StoreBig(bi);
        }
        return rt.TypeErrorVal("Cannot convert to BigInt");
    }

    private static JsValue BigIntCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue arg = rt.Arg(a, 0);
        JsValue receiver = rt.This(a);
        if (id == 20)
        {
            if (!rt.NewTarget.IsUndefined) return rt.TypeErrorVal("BigInt is not a constructor");
            return ToBig(rt, arg, allowNumber: true);
        }
        if (id == 21 || id == 22) // asIntN / asUintN
        {
            if (!rt.ToIndex(arg, out ulong bits)) return JsValue.Empty;
            JsValue bv = ToBig(rt, rt.Arg(a, 1), allowNumber: false);
            if (bv.IsEmpty) return JsValue.Empty;
            BigInteger n = rt.RuntimeBig(bv);
            bool ok = id == 21
                ? JsBig.TryAsIntN(bits, n, out BigInteger res)
                : JsBig.TryAsUintN(bits, n, out res);
            if (!ok) return rt.RangeErrorVal("BigInt too large");
            return rt.StoreBig(res);
        }

        JsValue v = rt.ClassOf(receiver) == CLASS_BIGINT ? rt.Hidden(receiver, 0) : receiver;
        if (!v.IsBigInt) return rt.TypeErrorVal("BigInt method requires a BigInt");
        if (id == 23) return v; // valueOf
        uint r = 10;
        if (id == 24 && !RadixArg(rt, arg, out r)) return JsValue.Empty;
        return rt.Str(JsBig.ToText(rt.RuntimeBig(v), r));
    }

    // -- Exact Decimal Formatting (toFixed, toExponential, toPrecision from num.blood) ------------

    private readonly struct ExactDecimal
    {
        public readonly string Digits;
        public readonly long Point;
        public ExactDecimal(string digits, long point) { Digits = digits; Point = point; }
    }

    private static void AppendZeros(StringBuilder sb, long count)
    {
        if (count > 0) sb.Append('0', (int)count);
    }

    private static void Append9(StringBuilder sb, uint x)
    {
        Span<char> buf = stackalloc char[9];
        buf.Fill('0');
        uint v = x;
        int i = 9;
        while (v != 0)
        {
            buf[--i] = (char)('0' + (v % 10));
            v /= 10;
        }
        sb.Append(buf);
    }

    private static void AppendExponentForm(StringBuilder sb, ReadOnlySpan<char> digits, long e)
    {
        sb.Append(digits[0]);
        if (digits.Length > 1)
        {
            sb.Append('.');
            sb.Append(digits[1..]);
        }
        sb.Append(e < 0 ? "e-" : "e+");
        sb.Append((e < 0 ? -e : e).ToString(CultureInfo.InvariantCulture));
    }

    private static ExactDecimal ExactDigits(double a, bool isFraction, long wantCount)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(a);
        ulong be = (bits >> 52) & 0x7FFUL;
        ulong m = (bits & 0x000F_FFFF_FFFF_FFFFUL) | (be == 0 ? 0UL : 0x0010_0000_0000_0000UL);
        long e = (long)(be == 0 ? 1UL : be) - 1075;
        var sb = new StringBuilder(64);
        Span<uint> w = stackalloc uint[36];
        w.Clear();

        if (e >= 0)
        {
            int sh = (int)e;
            int at = sh >> 5;
            int r = sh & 31;
            w[at] = (uint)(m << r);
            w[at + 1] = (uint)((m >> 1) >> (31 - r));
            w[at + 2] = r == 0 ? 0u : (uint)((m >> 32) >> (32 - r));
            int top = at + 3;
            Span<uint> parts = stackalloc uint[36];
            int np = 0;
            while (top > 0)
            {
                ulong rem = 0;
                for (int i = top - 1; i >= 0; i--)
                {
                    ulong cur = (rem << 32) | w[i];
                    w[i] = (uint)(cur / 1_000_000_000UL);
                    rem = cur % 1_000_000_000UL;
                }
                parts[np++] = (uint)rem;
                while (top > 0 && w[top - 1] == 0) top--;
            }
            sb.Append(parts[np - 1].ToString(CultureInfo.InvariantCulture));
            for (int i = np - 2; i >= 0; i--) Append9(sb, parts[i]);
            long pt = sb.Length;
            long need = isFraction ? pt + wantCount + 1 : wantCount + 1;
            if (need > pt) AppendZeros(sb, need - pt);
            return new ExactDecimal(sb.ToString(), pt);
        }

        int negSh = (int)(-e);
        ulong whole = negSh < 53 ? (m >> negSh) : 0UL;
        ulong frac = negSh < 53 ? (m & ((1UL << negSh) - 1UL)) : m;
        long point = 0;
        if (whole != 0)
        {
            sb.Append(whole.ToString(CultureInfo.InvariantCulture));
            point = sb.Length;
        }
        int n = (negSh + 31) >> 5;
        int up = n * 32 - negSh;
        w[0] = (uint)(frac << up);
        if (n > 1) w[1] = (uint)((frac << up) >> 32);
        if (n > 2 && up != 0) w[2] = (uint)(frac >> (64 - up));

        int low = 0;
        long places = 0;
        while (true)
        {
            bool enough = isFraction ? places > wantCount : sb.Length > wantCount;
            if (enough) break;
            ulong carry = 0;
            for (int i = low; i < n; i++)
            {
                ulong cur = (ulong)w[i] * 1_000_000_000UL + carry;
                w[i] = (uint)cur;
                carry = cur >> 32;
            }
            while (low < n && w[low] == 0) low++;
            places += 9;
            if (sb.Length == 0)
            {
                if (carry == 0)
                {
                    point -= 9;
                    continue;
                }
                sb.Append(carry.ToString(CultureInfo.InvariantCulture));
                point -= 9 - sb.Length;
            }
            else
            {
                Append9(sb, (uint)carry);
            }
        }
        return new ExactDecimal(sb.ToString(), point);
    }

    private static ExactDecimal RoundTo(ExactDecimal d, long keep)
    {
        if (keep < 0) return new ExactDecimal("", d.Point);
        int n = (int)keep;
        bool up = n < d.Digits.Length && d.Digits[n] >= '5';
        if (!up) return new ExactDecimal(d.Digits[..n], d.Point);

        int i = n;
        while (i > 0 && d.Digits[i - 1] == '9') i--;
        var sb = new StringBuilder(n + 1);
        if (i == 0)
        {
            sb.Append('1');
            sb.Append('0', n);
            return new ExactDecimal(sb.ToString(), d.Point + 1);
        }
        sb.Append(d.Digits, 0, i - 1);
        sb.Append((char)(d.Digits[i - 1] + 1));
        sb.Append('0', n - i);
        return new ExactDecimal(sb.ToString(), d.Point);
    }

    public static string ToFixed(double x, int f)
    {
        if (!double.IsFinite(x) || Math.Abs(x) >= 1e21) return JsNum.ToText(x);
        var sb = new StringBuilder(32);
        double a = Math.Abs(x);
        if (f <= 9 && a < 4194304.0)
        {
            ulong whole = (ulong)a;
            ulong bits = BitConverter.DoubleToUInt64Bits(a - whole);
            int e = 1075 - (int)((bits >> 52) & 0x7FFUL);
            ulong units = 0;
            if (bits != 0 && e < 1075)
            {
                ulong m = (bits & 0x000F_FFFF_FFFF_FFFFUL) | 0x0010_0000_0000_0000UL;
                ulong hi = Math.BigMul(m, Pow10Int[f], out ulong lo);
                if (e <= 64)
                {
                    ulong add = 1UL << (e - 1);
                    ulong newLo = unchecked(lo + add);
                    ulong carry = newLo < lo ? 1UL : 0UL;
                    ulong newHi = hi + carry;
                    units = e == 64 ? newHi : ((newHi << (64 - e)) | (newLo >> e));
                }
                else if (e < 128)
                {
                    units = (hi + (1UL << (e - 65))) >> (e - 64);
                }
            }
            if (units == Pow10Int[f])
            {
                units = 0;
                whole++;
            }
            if (x < 0.0) sb.Append('-');
            sb.Append(whole.ToString(CultureInfo.InvariantCulture));
            if (f > 0)
            {
                sb.Append('.');
                string us = units.ToString(CultureInfo.InvariantCulture);
                if (f > us.Length) sb.Append('0', f - us.Length);
                sb.Append(us);
            }
            return sb.ToString();
        }

        if (x < 0.0) sb.Append('-');
        if (a == 0.0)
        {
            sb.Append('0');
            if (f > 0)
            {
                sb.Append('.');
                sb.Append('0', f);
            }
            return sb.ToString();
        }

        ExactDecimal d0 = ExactDigits(a, isFraction: true, f);
        long keep = d0.Point + f;
        ExactDecimal d = RoundTo(d0, keep);
        long n = d.Digits.Length;
        if (d.Point <= 0)
        {
            sb.Append('0');
            if (f > 0)
            {
                sb.Append('.');
                AppendZeros(sb, f - n);
                sb.Append(d.Digits);
            }
            return sb.ToString();
        }
        int pt = (int)d.Point;
        sb.Append(d.Digits, 0, pt);
        if (f > 0)
        {
            sb.Append('.');
            sb.Append(d.Digits, pt, d.Digits.Length - pt);
        }
        return sb.ToString();
    }

    public static string ToExponential(double x, int? f)
    {
        if (!double.IsFinite(x)) return JsNum.ToText(x);
        var sb = new StringBuilder(32);
        if (x < 0.0) sb.Append('-');
        double a = Math.Abs(x);
        if (a == 0.0)
        {
            sb.Append('0');
            int z = f ?? 0;
            if (z > 0)
            {
                sb.Append('.');
                sb.Append('0', z);
            }
            sb.Append("e+0");
            return sb.ToString();
        }
        ExactDecimal d;
        int len;
        if (f.HasValue)
        {
            d = RoundTo(ExactDigits(a, isFraction: false, f.Value + 1), f.Value + 1);
            len = f.Value + 1;
        }
        else
        {
            (string digits, long point) = JsNum.Shortest(a);
            d = new ExactDecimal(digits, point);
            len = digits.Length;
        }
        AppendExponentForm(sb, d.Digits.AsSpan(0, len), d.Point - 1);
        return sb.ToString();
    }

    public static string ToPrecision(double x, int p)
    {
        if (!double.IsFinite(x)) return JsNum.ToText(x);
        var sb = new StringBuilder(32);
        if (x < 0.0) sb.Append('-');
        double a = Math.Abs(x);
        if (a == 0.0)
        {
            sb.Append('0');
            if (p > 1)
            {
                sb.Append('.');
                sb.Append('0', p - 1);
            }
            return sb.ToString();
        }
        ExactDecimal d = RoundTo(ExactDigits(a, isFraction: false, p), p);
        ReadOnlySpan<char> digits = d.Digits.AsSpan(0, p);
        long e = d.Point - 1;
        if (e < -6 || e >= p)
        {
            AppendExponentForm(sb, digits, e);
            return sb.ToString();
        }
        if (e == p - 1)
        {
            sb.Append(digits);
        }
        else if (e >= 0)
        {
            sb.Append(digits[..(int)(e + 1)]);
            sb.Append('.');
            sb.Append(digits[(int)(e + 1)..]);
        }
        else
        {
            sb.Append("0.");
            AppendZeros(sb, -(e + 1));
            sb.Append(digits);
        }
        return sb.ToString();
    }

    // -- Math Dispatch & Algorithms (math.blood, num_sum.blood) -----------------------------------

    private static bool MathDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        if (!MathCall(rt, id, new JsArgs(baseReg, argc), out double n)) return false;
        rt.Ret = JsValue.Num(n);
        return true;
    }

    private static bool MathCall(JsRuntime rt, uint id, JsArgs a, out double result)
    {
        if (id == 36) return PreciseSum(rt, rt.Arg(a, 0), out result);

        if (id == 35) // Math.random
        {
            ulong n = rt.RandomState;
            if (n == 0) n = (ulong)Random.Shared.NextInt64() | 1UL;
            n ^= n << 13;
            n ^= n >> 7;
            n ^= n << 17;
            rt.RandomState = n;
            result = (n >> 11) / 9007199254740992.0;
            return true;
        }

        if (id == 32) // Math.hypot
        {
            double[] values = a.Argc == 0 ? Array.Empty<double>() : new double[a.Argc];
            for (uint i = 0; i < a.Argc; i++)
            {
                if (!rt.ToNumber(rt.Arg(a, i), out values[i])) { result = 0; return false; }
            }
            result = Hypot(values);
            return true;
        }

        if (id == 33 || id == 34) // Math.max / Math.min
        {
            bool isMax = id == 33;
            double v = isMax ? double.NegativeInfinity : double.PositiveInfinity;
            for (uint i = 0; i < a.Argc; i++)
            {
                if (!rt.ToNumber(rt.Arg(a, i), out double n)) { result = 0; return false; }
                if (double.IsNaN(n)
                    || (isMax ? n > v : n < v)
                    || (n == 0.0 && v == 0.0 && (BitConverter.DoubleToUInt64Bits(n) == 0UL) == isMax))
                {
                    v = n;
                }
            }
            result = v;
            return true;
        }

        if (!rt.ToNumber(rt.Arg(a, 0), out double x)) { result = 0; return false; }

        switch (id)
        {
            case 0: result = Math.Abs(x); return true;
            case 1: result = Math.Acos(x); return true;
            case 2: result = Math.Acosh(x); return true;
            case 3: result = Math.Asin(x); return true;
            case 4: result = Math.Asinh(x); return true;
            case 5: result = Math.Atan(x); return true;
            case 6: result = Math.Atanh(x); return true;
            case 7: result = Math.Cbrt(x); return true;
            case 8: result = Math.Ceiling(x); return true;
            case 9: result = BitOperations.LeadingZeroCount(JsNum.ToUInt32(x)); return true;
            case 10: result = Math.Cos(x); return true;
            case 11: result = Math.Cosh(x); return true;
            case 12: result = Math.Exp(x); return true;
            case 13: result = ExpM1(x); return true;
            case 14: result = F16Round(x); return true;
            case 15: result = Math.Floor(x); return true;
            case 16: result = FRound(x); return true;
            case 17: result = Math.Log(x); return true;
            case 18: result = Log1P(x); return true;
            case 19: result = Math.Log2(x); return true;
            case 20: result = Math.Log10(x); return true;
            case 21: result = JsRound(x); return true;
            case 22: result = JsSign(x); return true;
            case 23: result = Math.Sin(x); return true;
            case 24: result = Math.Sinh(x); return true;
            case 25: result = Math.Sqrt(x); return true;
            case 26: result = Math.Tan(x); return true;
            case 27: result = Math.Tanh(x); return true;
            case 28: result = Math.Truncate(x); return true;
            case 29:
                if (!rt.ToNumber(rt.Arg(a, 1), out double y29)) { result = 0; return false; }
                result = Math.Atan2(x, y29);
                return true;
            case 30:
                if (!rt.ToInt32(rt.Arg(a, 1), out int b30)) { result = 0; return false; }
                result = unchecked(JsNum.ToInt32(x) * b30);
                return true;
            default:
                if (!rt.ToNumber(rt.Arg(a, 1), out double y31)) { result = 0; return false; }
                result = JsNum.Pow(x, y31);
                return true;
        }
    }

    private static double ExpM1(double x0)
    {
        const double Ln2Hi = 6.93147180369123816490e-01;
        const double Ln2Lo = 1.90821492927058770002e-10;
        double x = x0;
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        uint hi = (uint)(bits >> 32);
        uint hx = hi & 0x7FFF_FFFFu;
        bool neg = (hi >> 31) != 0;
        if (hx >= 0x4043687Au)
        {
            if (hx >= 0x40862E42u)
            {
                if (hx >= 0x7FF00000u)
                {
                    if (double.IsNaN(x)) return double.NaN;
                    return neg ? -1.0 : x;
                }
                if (x > 7.09782712893383973096e+02) return double.PositiveInfinity;
            }
            if (neg) return -1.0;
        }
        int k = 0;
        double c = 0.0;
        if (hx > 0x3FD62E42u)
        {
            double h, l;
            if (hx < 0x3FF0A2B2u)
            {
                if (neg)
                {
                    h = x + Ln2Hi;
                    l = -Ln2Lo;
                    k = -1;
                }
                else
                {
                    h = x - Ln2Hi;
                    l = Ln2Lo;
                    k = 1;
                }
            }
            else
            {
                k = (int)(1.44269504088896338700e+00 * x + (neg ? -0.5 : 0.5));
                double t0 = k;
                h = x - t0 * Ln2Hi;
                l = t0 * Ln2Lo;
            }
            x = h - l;
            c = (h - x) - l;
        }
        else if (hx < 0x3C900000u)
        {
            return x;
        }
        double hfx = 0.5 * x;
        double hxs = x * hfx;
        double r1 = 1.0 + hxs * (-3.33333333333331316428e-02 + hxs * (1.58730158725481460165e-03
            + hxs * (-7.93650757867487942473e-05 + hxs * (4.00821782732936239552e-06 + hxs * -2.01099218183624371326e-07))));
        double t = 3.0 - r1 * hfx;
        double e = hxs * ((r1 - t) / (6.0 - x * t));
        if (k == 0) return x - (x * e - hxs);
        double twopk = k == 1024 ? double.PositiveInfinity : BitConverter.UInt64BitsToDouble((ulong)(long)(k + 1023) << 52);
        e = (x * (e - c) - c) - hxs;
        if (k == -1) return 0.5 * (x - e) - 0.5;
        if (k == 1)
        {
            if (x < -0.25) return -2.0 * (e - (x + 0.5));
            return 1.0 + 2.0 * (x - e);
        }
        if (k <= -2 || k > 56)
        {
            double y = 1.0 - (e - x);
            y = k == 1024 ? y * 2.0 * 8.98846567431158e307 : y * twopk;
            return y - 1.0;
        }
        if (k < 20)
        {
            double t2 = 1.0 - BitConverter.UInt64BitsToDouble((ulong)(long)(1023 - k) << 52);
            return (t2 - (e - x)) * twopk;
        }
        double t3 = BitConverter.UInt64BitsToDouble((ulong)(long)(1023 - k) << 52);
        return ((x - (e + t3)) + 1.0) * twopk;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Log1P(double x)
    {
        if (x == 0.0 || double.IsNaN(x)) return x;
        if (x < -1.0) return double.NaN;
        if (x == -1.0) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return double.PositiveInfinity;
        double u = 1.0 + x;
        if (u == 1.0) return x;
        return Math.Log(u) * (x / (u - 1.0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JsRound(double x)
    {
        double f = Math.Floor(x);
        double r = (x - f >= 0.5) ? f + 1.0 : f;
        return r == 0.0 ? Math.CopySign(0.0, x) : r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JsSign(double x) => x > 0.0 ? 1.0 : (x < 0.0 ? -1.0 : x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FRound(double x)
    {
        double r = (float)x;
        return double.IsNaN(r) ? double.NaN : r;
    }

    public static ushort ToF16Bits(double x)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        ushort sign = (ushort)((bits >> 48) & 0x8000UL);
        double a = Math.Abs(x);
        if (double.IsNaN(a)) return 0x7E00;
        if (a >= 65520.0) return (ushort)(sign | 0x7C00);
        if (a < 6.103515625e-05)
        {
            double v = a * 16777216.0;
            double f = Math.Floor(v);
            uint i = (uint)f;
            double d = v - f;
            if (d > 0.5 || (d == 0.5 && (i & 1) == 1)) i++;
            return (ushort)(sign | i);
        }
        ulong m = bits & 0x7FFF_FFFF_FFFF_FFFFUL;
        ulong q = m >> 42;
        ulong rest = m & 0x3FF_FFFF_FFFFUL;
        if (rest > 0x200_0000_0000UL || (rest == 0x200_0000_0000UL && (q & 1) == 1)) q++;
        return (ushort)(sign | (ushort)(q - (1008UL << 10)));
    }

    public static double FromF16Bits(ushort h)
    {
        int e = (h >> 10) & 31;
        ulong m = (ulong)(h & 1023);
        double a;
        if (e == 0)
        {
            a = m * 5.9604644775390625e-08;
        }
        else if (e == 31)
        {
            if (m != 0) return double.NaN;
            a = double.PositiveInfinity;
        }
        else
        {
            a = BitConverter.UInt64BitsToDouble(((ulong)(e + 1008) << 52) | (m << 42));
        }
        return (h & 0x8000) != 0 ? -a : a;
    }

    public static double F16Round(double x) => FromF16Bits(ToF16Bits(x));

    public static double Hypot(ReadOnlySpan<double> xs)
    {
        double max = 0.0;
        bool nan = false;
        for (int i = 0; i < xs.Length; i++)
        {
            double a = Math.Abs(xs[i]);
            if (double.IsPositiveInfinity(a)) return double.PositiveInfinity;
            if (double.IsNaN(a)) nan = true;
            if (a > max) max = a;
        }
        if (nan) return double.NaN;
        if (max == 0.0) return 0.0;
        double sum = 0.0;
        double comp = 0.0;
        for (int i = 0; i < xs.Length; i++)
        {
            double n = Math.Abs(xs[i]) / max;
            double summand = n * n - comp;
            double prelim = sum + summand;
            comp = (prelim - sum) - summand;
            sum = prelim;
        }
        return Math.Sqrt(sum) * max;
    }

    // -- ExactSum for Math.sumPrecise (num_sum.blood) ---------------------------------------------

    private struct ExactSum
    {
        private const int SumDigits = 70;
        private readonly long[] _digits;
        private uint _pending;
        private bool _any;
        private bool _plusInf;
        private bool _minusInf;
        private bool _nan;

        public ExactSum()
        {
            _digits = new long[SumDigits];
        }

        public void Add(double x)
        {
            ulong bits = BitConverter.DoubleToUInt64Bits(x);
            ulong be = (bits >> 52) & 0x7FFUL;
            if (be == 0x7FFUL)
            {
                if (double.IsNaN(x)) _nan = true;
                else if (x > 0.0) _plusInf = true;
                else _minusInf = true;
                return;
            }
            if (bits != 0x8000_0000_0000_0000UL) _any = true;
            ulong m = (bits & 0x000F_FFFF_FFFF_FFFFUL) | (be == 0 ? 0UL : 0x0010_0000_0000_0000UL);
            int at = (int)(be == 0 ? 1UL : be) + 13;
            int i = at >> 5;
            int sh = at & 31;
            ulong lo = m << sh;
            long d0 = (long)(lo & 0xFFFF_FFFFUL);
            long d1 = (long)(lo >> 32);
            long d2 = sh == 0 ? 0L : (long)(m >> (64 - sh));
            if ((bits >> 63) != 0)
            {
                _digits[i] -= d0;
                _digits[i + 1] -= d1;
                _digits[i + 2] -= d2;
            }
            else
            {
                _digits[i] += d0;
                _digits[i + 1] += d1;
                _digits[i + 2] += d2;
            }
            _pending++;
            if (_pending == 1_000_000_000u) Carry();
        }

        private void Carry()
        {
            long c = 0;
            for (int i = 0; i < SumDigits - 1; i++)
            {
                long v = _digits[i] + c;
                c = v >> 32;
                _digits[i] = v & 0xFFFF_FFFFL;
            }
            _digits[SumDigits - 1] += c;
            _pending = 0;
        }

        public double Value()
        {
            if (_nan || (_plusInf && _minusInf)) return double.NaN;
            if (_plusInf) return double.PositiveInfinity;
            if (_minusInf) return double.NegativeInfinity;
            if (!_any) return -0.0;
            Carry();
            bool neg = _digits[SumDigits - 1] < 0;
            if (neg)
            {
                for (int i = 0; i < SumDigits; i++) _digits[i] = -_digits[i];
                Carry();
            }
            int top = SumDigits;
            while (top > 0 && _digits[top - 1] == 0) top--;
            if (top == 0) return 0.0;

            ulong hi = (ulong)_digits[top - 1];
            ulong d1 = top > 1 ? (ulong)_digits[top - 2] : 0UL;
            ulong d2 = top > 2 ? (ulong)_digits[top - 3] : 0UL;
            int z = BitOperations.LeadingZeroCount(hi); // hi <= 32 bits, so z >= 32
            ulong m = (hi << z) | ((d1 << 32) >> (64 - z)) | (z > 32 ? (d2 >> (64 - z)) : 0UL);
            ulong lost = z > 32 ? ((d2 << (z - 32)) & 0xFFFF_FFFFUL) : d2;
            bool sticky = lost != 0;
            for (int i = 0; !sticky && i + 3 < top; i++)
            {
                if (_digits[i] != 0) sticky = true;
            }
            long e = (long)(top - 1) * 32 - 1088 - z;
            double r = RoundScaled(m, e, sticky);
            if (neg)
            {
                for (int j = 0; j < SumDigits; j++) _digits[j] = -_digits[j];
                Carry();
                return -r;
            }
            return r;
        }

        private static double RoundScaled(ulong m, long e, bool sticky)
        {
            long be = e + 63 + 1023;
            if (be >= 2047) return double.PositiveInfinity;
            long drop = be > 0 ? 11 : 12 - be;
            if (drop > 64) return 0.0;
            int d = (int)drop;
            ulong q = d == 64 ? 0UL : (m >> d);
            ulong half = 1UL << (d - 1);
            ulong rest = m & (half | (half - 1));
            bool up = rest > half || (rest == half && (sticky || (q & 1) == 1));
            if (up) q++;
            return be > 0
                ? BitConverter.UInt64BitsToDouble(((ulong)(be - 1) << 52) + q)
                : BitConverter.UInt64BitsToDouble(q);
        }
    }

    private static bool PreciseSum(JsRuntime rt, JsValue items, out double result)
    {
        var sum = new ExactSum();
        if (rt.IterateHook is not null)
        {
            if (!rt.Iterate(items, out JsIter it)) { result = 0; return false; }
            while (true)
            {
                if (!rt.Step(it, out JsValue v, out bool done)) { result = 0; return false; }
                if (done) break;
                if (!v.IsNumber)
                {
                    rt.CloseIter(it);
                    result = 0;
                    return rt.TypeError("Expected a number");
                }
                sum.Add(v.AsNum);
            }
            result = sum.Value();
            return true;
        }

        // Fallback when IteratorBuiltins hook is not yet installed (e.g. standalone BuiltinsA tests)
        if (!items.IsObject && !items.IsString)
        {
            result = 0;
            return rt.TypeError("Value is not iterable");
        }
        JsValue iterMethod = rt.GetMethod(items, Sym.AT_ITERATOR);
        if (iterMethod.IsEmpty) { result = 0; return false; }
        if (!iterMethod.IsUndefined)
        {
            JsValue iterObj = rt.Call(iterMethod, items, ReadOnlySpan<JsValue>.Empty);
            if (iterObj.IsEmpty) { result = 0; return false; }
            if (!iterObj.IsObject) { result = 0; return rt.TypeError("Iterator result is not an object"); }
            JsValue nextFn = rt.Get(iterObj, Sym.NEXT);
            if (nextFn.IsEmpty) { result = 0; return false; }
            while (true)
            {
                JsValue step = rt.Call(nextFn, iterObj, ReadOnlySpan<JsValue>.Empty);
                if (step.IsEmpty) { result = 0; return false; }
                if (!step.IsObject) { result = 0; return rt.TypeError("Iterator result is not an object"); }
                JsValue doneVal = rt.Get(step, Sym.DONE);
                if (doneVal.IsEmpty) { result = 0; return false; }
                if (rt.Truthy(doneVal)) break;
                JsValue v = rt.Get(step, Sym.VALUE);
                if (v.IsEmpty) { result = 0; return false; }
                if (!v.IsNumber)
                {
                    result = 0;
                    return rt.TypeError("Expected a number");
                }
                sum.Add(v.AsNum);
            }
            result = sum.Value();
            return true;
        }
        if (rt.ClassOf(items) == CLASS_ARRAY)
        {
            uint len = rt.ArrayLen(items.Ix);
            for (uint i = 0; i < len; i++)
            {
                JsValue v = rt.Get(items, JsKey.Index(i));
                if (v.IsEmpty) { result = 0; return false; }
                if (!v.IsNumber)
                {
                    result = 0;
                    return rt.TypeError("Expected a number");
                }
                sum.Add(v.AsNum);
            }
            result = sum.Value();
            return true;
        }
        result = 0;
        return rt.TypeError("Value is not iterable");
    }
}
