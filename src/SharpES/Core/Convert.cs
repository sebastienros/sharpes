using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using static SharpES.Constants;

namespace SharpES;

public enum Hint : byte
{
    Default = 0,
    Number = 1,
    String = 2
}

/// <summary>
/// ECMAScript numeric conversions, formatting, and parsing (direct port of blood-browser num.blood).
/// </summary>
public static class JsNum
{
    public const double Two53 = 9007199254740992.0;
    private const string DigitChars = "0123456789abcdefghijklmnopqrstuvwxyz";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32(double x)
    {
        int i = (int)x;
        if ((double)i == x) return i;
        return unchecked((int)ToUInt32Slow(x));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToUInt32(double x)
    {
        int i = (int)x;
        if ((double)i == x) return unchecked((uint)i);
        return ToUInt32Slow(x);
    }

    private static uint ToUInt32Slow(double x) => (uint)ToInt64Mod(x);

    public static ulong ToInt64Mod(double x)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        long e = (long)((bits >> 52) & 0x7FFUL) - 1075;
        if (e <= -53 || e >= 64) return 0;
        ulong m = (bits & 0x000F_FFFF_FFFF_FFFFUL) | 0x0010_0000_0000_0000UL;
        ulong v = e >= 0 ? (m << (int)e) : (m >> (int)(-e));
        return (bits >> 63) != 0 ? unchecked(0UL - v) : v;
    }

    public static byte ToUInt8Clamp(double x)
    {
        if (!(x > 0.0)) return 0;
        if (x >= 255.0) return 255;
        double f = Math.Floor(x);
        double d = x - f;
        byte i = (byte)f;
        if (d < 0.5) return i;
        if (d > 0.5) return (byte)(i + 1);
        return (i & 1) == 0 ? i : (byte)(i + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToInteger(double x)
    {
        if (double.IsNaN(x)) return 0.0;
        return Math.Truncate(x) + 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ToLength(double x)
    {
        if (!(x > 0.0)) return 0;
        if (x >= 9007199254740991.0) return 9007199254740991UL;
        return (ulong)x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong RelativeIndex(double rel, ulong len)
    {
        if (rel < 0.0)
        {
            double k = rel + len;
            return k > 0.0 ? (ulong)k : 0;
        }
        return rel >= len ? len : (ulong)rel;
    }

    /// <summary>ECMAScript Number::toString in base 10.</summary>
    public static string ToText(double x)
    {
        int i = (int)x;
        if ((double)i == x) return i.ToString(CultureInfo.InvariantCulture);
        if (double.IsNaN(x)) return "NaN";
        if (double.IsPositiveInfinity(x)) return "Infinity";
        if (double.IsNegativeInfinity(x)) return "-Infinity";

        var sb = new StringBuilder(24);
        if (x < 0.0) sb.Append('-');
        double a = Math.Abs(x);
        (string digits, long point) = Shortest(a);
        PushLayout(sb, digits, point);
        return sb.ToString();
    }

    public static (string Digits, long Point) Shortest(double a)
    {
        Span<char> buf = stackalloc char[32];
        a.TryFormat(buf, out int len, "G", CultureInfo.InvariantCulture);
        Span<char> digits = stackalloc char[24];
        int dlen = 0;
        long point = 0;
        long exp = 0;
        bool seenDot = false;
        bool expNeg = false;
        bool inExp = false;

        for (int i = 0; i < len; i++)
        {
            char c = buf[i];
            if (inExp)
            {
                if (c == '-') expNeg = true;
                else if (c != '+') exp = exp * 10 + (c - '0');
            }
            else if (c == '.')
            {
                seenDot = true;
            }
            else if (c == 'e' || c == 'E')
            {
                inExp = true;
            }
            else if (dlen == 0 && c == '0')
            {
                if (seenDot) point--;
            }
            else
            {
                digits[dlen++] = c;
                if (!seenDot) point++;
            }
        }
        while (dlen > 1 && digits[dlen - 1] == '0') dlen--;
        return (new string(digits[..dlen]), point + (expNeg ? -exp : exp));
    }

    private static void PushLayout(StringBuilder sb, string digits, long point)
    {
        long k = digits.Length;
        long n = point;
        if (k <= n && n <= 21)
        {
            sb.Append(digits);
            sb.Append('0', (int)(n - k));
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(digits, 0, (int)n);
            sb.Append('.');
            sb.Append(digits, (int)n, (int)(k - n));
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.");
            sb.Append('0', (int)(-n));
            sb.Append(digits);
        }
        else
        {
            sb.Append(digits[0]);
            if (digits.Length > 1)
            {
                sb.Append('.');
                sb.Append(digits, 1, digits.Length - 1);
            }
            long e = n - 1;
            sb.Append(e < 0 ? "e-" : "e+");
            sb.Append((e < 0 ? -e : e).ToString(CultureInfo.InvariantCulture));
        }
    }

    public static string ToRadix(double x, uint radix)
    {
        if (radix == 10 || !double.IsFinite(x)) return ToText(x);
        if (x == 0.0) return "0";
        double r = radix;
        ulong ru = radix;
        double a = Math.Abs(x);
        double whole = Math.Floor(a);
        double frac = a - whole;
        double next = BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(a) + 1);
        double delta = double.IsPositiveInfinity(next)
            ? 0.5 * (a - BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(a) - 1))
            : 0.5 * (next - a);
        if (delta < 5e-324) delta = 5e-324;

        var tail = new List<byte>();
        if (frac >= delta)
        {
            while (true)
            {
                frac *= r;
                delta *= r;
                ulong digit = (ulong)frac;
                tail.Add((byte)digit);
                frac -= digit;
                if ((frac > 0.5 || (frac == 0.5 && (digit & 1) == 1)) && frac + delta > 1.0)
                {
                    while (true)
                    {
                        if (tail.Count == 0)
                        {
                            whole += 1.0;
                            break;
                        }
                        byte d = tail[^1];
                        tail.RemoveAt(tail.Count - 1);
                        if ((ulong)(d + 1) < ru)
                        {
                            tail.Add((byte)(d + 1));
                            break;
                        }
                    }
                    break;
                }
                if (frac < delta) break;
            }
        }

        var rev = new List<char>(32);
        while (true)
        {
            double less = whole / r;
            if (less < Two53) break;
            whole = less;
            rev.Add('0');
        }
        if (whole < Two53)
        {
            ulong w = (ulong)whole;
            if (whole - w == 0.0)
            {
                do
                {
                    rev.Add(DigitChars[(int)(w % ru)]);
                    w /= ru;
                } while (w != 0);
            }
            else
            {
                PushInexact(rev, whole, r);
            }
        }
        else
        {
            PushInexact(rev, whole, r);
        }

        var sb = new StringBuilder(rev.Count + tail.Count + 2);
        if (x < 0.0) sb.Append('-');
        for (int i = rev.Count - 1; i >= 0; i--) sb.Append(rev[i]);
        if (tail.Count > 0)
        {
            sb.Append('.');
            for (int i = 0; i < tail.Count; i++) sb.Append(DigitChars[tail[i]]);
        }
        return sb.ToString();
    }

    private static void PushInexact(List<char> rev, double start, double r)
    {
        double whole = start;
        while (true)
        {
            double rem = Fmod(whole, r);
            rev.Add(DigitChars[(int)((ulong)rem % 36)]);
            whole = (whole - rem) / r;
            if (!(whole > 0.0)) break;
        }
    }

    public static double Fmod(double x, double y) => x % y;

    /// <summary>ECMAScript exponentiation (<c>**</c> and <c>Math.pow</c>) with exact spec edge cases.</summary>
    public static double Pow(double x, double y)
    {
        if (y == 0.0) return 1.0;
        if (double.IsNaN(x) || double.IsNaN(y)) return double.NaN;
        if (double.IsInfinity(y))
        {
            double ax = Math.Abs(x);
            if (ax == 1.0) return double.NaN;
            return (ax > 1.0) == (y > 0.0) ? double.PositiveInfinity : 0.0;
        }
        return Math.Pow(x, y);
    }

    /// <summary>ECMAScript WhiteSpace and LineTerminator check.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSpace(uint c)
    {
        if (c < 128) return c == 32 || (c >= 9 && c <= 13);
        return c == 0xA0 || c == 0xFEFF || c == 0x1680 || (c >= 0x2000 && c <= 0x200A)
            || c == 0x2028 || c == 0x2029 || c == 0x202F || c == 0x205F || c == 0x3000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SpaceByte(byte c) => c == 32 || (c >= 9 && c <= 13) || c == 0xA0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DigitOf(byte c)
    {
        if (c >= '0' && c <= '9') return (uint)(c - '0');
        byte l = (byte)(c | 32);
        if (l >= 'a' && l <= 'z') return (uint)(l - 'a') + 10;
        return 99;
    }

    /// <summary>ECMAScript StringToNumber over Latin-1 bytes.</summary>
    public static double FromText(ReadOnlySpan<byte> t)
    {
        int a = 0;
        int b = t.Length;
        while (a < b && SpaceByte(t[a])) a++;
        while (b > a && SpaceByte(t[b - 1])) b--;
        if (a == b) return 0.0;
        byte c0 = t[a];
        if (b - a <= 9)
        {
            uint v = 0;
            int i = a;
            while (i < b)
            {
                uint d = unchecked((uint)(byte)(t[i] - '0'));
                if (d > 9) break;
                v = v * 10 + d;
                i++;
            }
            if (i == b) return v;
        }
        if (c0 == '0' && b - a > 2)
        {
            byte k = (byte)(t[a + 1] | 32);
            uint radix = k == 'x' ? 16u : k == 'o' ? 8u : k == 'b' ? 2u : 0u;
            if (radix != 0)
            {
                for (int i = a + 2; i < b; i++)
                    if (DigitOf(t[i]) >= radix) return double.NaN;
                return PowerOfTwoDigits(t[(a + 2)..b], radix);
            }
        }
        int end = ScanDecimal(t, a, b);
        if (end != b) return double.NaN;
        return DecimalValue(t, a, b);
    }

    public static int ScanDecimal(ReadOnlySpan<byte> t, int a, int b)
    {
        int i = a;
        if (i < b && (t[i] == '+' || t[i] == '-')) i++;
        if (i < b && t[i] == 'I')
        {
            ReadOnlySpan<byte> word = "Infinity"u8;
            if (b - i < 8) return a;
            if (!t.Slice(i, 8).SequenceEqual(word)) return a;
            return i + 8;
        }
        int digits = 0;
        while (i < b && t[i] >= '0' && t[i] <= '9')
        {
            i++;
            digits++;
        }
        if (i < b && t[i] == '.')
        {
            int j = i + 1;
            while (j < b && t[j] >= '0' && t[j] <= '9')
            {
                j++;
                digits++;
            }
            if (digits == 0) return a;
            i = j;
        }
        if (digits == 0) return a;
        if (i < b && (t[i] | 32) == 'e')
        {
            int j = i + 1;
            if (j < b && (t[j] == '+' || t[j] == '-')) j++;
            if (j < b && t[j] >= '0' && t[j] <= '9')
            {
                while (j < b && t[j] >= '0' && t[j] <= '9') j++;
                i = j;
            }
        }
        return i;
    }

    public static double DecimalValue(ReadOnlySpan<byte> t, int a, int b)
    {
        bool neg = t[a] == '-';
        int i = (neg || t[a] == '+') ? a + 1 : a;
        if (t[i] == 'I') return neg ? double.NegativeInfinity : double.PositiveInfinity;
        ReadOnlySpan<byte> slice = t[i..b];
        if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            // Underflow or overflow beyond double range: check magnitude
            v = slice.Length > 0 ? double.PositiveInfinity : double.NaN;
        }
        return neg ? -v : v;
    }

    private static double Exp2I(long e)
    {
        if (e > 1023) return double.PositiveInfinity;
        if (e >= -1022) return BitConverter.UInt64BitsToDouble((ulong)(e + 1023) << 52);
        if (e < -1074) return 0.0;
        return BitConverter.UInt64BitsToDouble(1UL << (int)(e + 1074));
    }

    private static double PowerOfTwoDigits(ReadOnlySpan<byte> t, uint radix)
    {
        int shift = BitOperations.TrailingZeroCount(radix);
        int i = 0;
        while (i < t.Length && t[i] == '0') i++;
        ulong m = 0;
        while (i < t.Length && (m >> 58) == 0)
        {
            m = (m << shift) | DigitOf(t[i]);
            i++;
        }
        if (i == t.Length && m < 9007199254740992UL) return m;
        bool sticky = false;
        long rest = 0;
        while (i < t.Length)
        {
            if (t[i] != '0') sticky = true;
            rest += shift;
            i++;
        }
        if (sticky) m |= 1;
        if (rest > 1100) return double.PositiveInfinity;
        double v = m;
        if (rest > 1000) return v * Exp2I(1000) * Exp2I(rest - 1000);
        return v * Exp2I(rest);
    }

    public static double ParseFloat(ReadOnlySpan<byte> t)
    {
        int a = 0;
        while (a < t.Length && SpaceByte(t[a])) a++;
        int end = ScanDecimal(t, a, t.Length);
        if (end == a) return double.NaN;
        return DecimalValue(t, a, end);
    }

    public static double ParseInt(ReadOnlySpan<byte> t, int radixArg)
    {
        uint radix = 10;
        int i = 0;
        int n = t.Length;
        while (i < n && SpaceByte(t[i])) i++;
        bool neg = false;
        if (i < n && (t[i] == '-' || t[i] == '+'))
        {
            neg = t[i] == '-';
            i++;
        }
        bool strip = radixArg == 0 || radixArg == 16;
        if (radixArg != 0)
        {
            if (radixArg < 2 || radixArg > 36) return double.NaN;
            radix = (uint)radixArg;
        }
        if (strip && i + 1 < n && t[i] == '0' && (t[i + 1] | 32) == 'x')
        {
            i += 2;
            radix = 16;
        }
        int end = i;
        while (end < n && DigitOf(t[end]) < radix) end++;
        if (end == i) return double.NaN;
        double v = DigitsValue(t[i..end], radix);
        return neg ? -v : v;
    }

    private static double DigitsValue(ReadOnlySpan<byte> digits, uint radix)
    {
        int i = 0;
        while (i < digits.Length && digits[i] == '0') i++;
        ReadOnlySpan<byte> t = digits[i..];
        int n = t.Length;
        if (n <= 6)
        {
            uint v = 0;
            for (int k = 0; k < n; k++) v = v * radix + DigitOf(t[k]);
            return v;
        }
        if (radix == 10)
            return double.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out double d) ? d : double.PositiveInfinity;
        if ((radix & (radix - 1)) == 0) return PowerOfTwoDigits(t, radix);
        double res = 0.0;
        int p = 0;
        while (p < n)
        {
            uint part = 0;
            uint mul = 1;
            while (p < n)
            {
                uint m = mul * radix;
                if (m > 119304647u) break;
                part = part * radix + DigitOf(t[p++]);
                mul = m;
            }
            res = res * mul + part;
        }
        return res;
    }
}

/// <summary>
/// BigInt arithmetic over <see cref="BigInteger"/> matching blood-browser's <c>js.big</c>.
/// </summary>
public static class JsBig
{
    public const long MaxBits = 16_777_216;
    private const string DigitChars = "0123456789abcdefghijklmnopqrstuvwxyz";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MagBitLength(BigInteger x) => x.IsZero ? 0 : BigInteger.Abs(x).GetBitLength();

    public static bool TryFromF64(double x, out BigInteger result)
    {
        if (!double.IsFinite(x) || Math.Truncate(x) != x)
        {
            result = default;
            return false;
        }
        result = new BigInteger(x);
        return true;
    }

    public static bool TryFromText(ReadOnlySpan<char> t, out BigInteger result)
    {
        int a = 0;
        int b = t.Length;
        while (a < b && JsNum.IsSpace(t[a])) a++;
        while (b > a && JsNum.IsSpace(t[b - 1])) b--;
        if (a == b)
        {
            result = BigInteger.Zero;
            return true;
        }
        uint radix = 10;
        bool neg = false;
        if (b - a > 2 && t[a] == '0')
        {
            char k = (char)(t[a + 1] | 32);
            radix = k == 'x' ? 16u : k == 'o' ? 8u : k == 'b' ? 2u : 10u;
            if (radix != 10) a += 2;
        }
        if (radix == 10 && (t[a] == '-' || t[a] == '+'))
        {
            neg = t[a] == '-';
            a++;
        }
        if (a == b)
        {
            result = default;
            return false;
        }
        return ParseDigits(t[a..b], radix, neg, out result);
    }

    public static bool TryFromLiteral(ReadOnlySpan<byte> t, out BigInteger result)
    {
        var sb = new StringBuilder(t.Length);
        for (int i = 0; i < t.Length; i++)
        {
            byte c = t[i];
            if (c != '_' && c != 'n') sb.Append((char)c);
        }
        return TryFromText(sb.ToString().AsSpan(), out result);
    }

    private static bool ParseDigits(ReadOnlySpan<char> t, uint radix, bool neg, out BigInteger result)
    {
        long per = radix == 10 ? 3 : BitOperations.TrailingZeroCount(radix);
        if (t.Length > MaxBits / per)
        {
            result = default;
            return false;
        }
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            uint d = (c >= '0' && c <= '9') ? (uint)(c - '0')
                : ((c | 32) >= 'a' && (c | 32) <= 'f') ? (uint)((c | 32) - 'a') + 10
                : 99u;
            if (d >= radix)
            {
                result = default;
                return false;
            }
        }
        if (radix == 10)
        {
            if (!BigInteger.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger r))
            {
                result = default;
                return false;
            }
            if (r.GetBitLength() > MaxBits)
            {
                result = default;
                return false;
            }
            result = neg ? -r : r;
            return true;
        }
        // Power-of-two bases: 2, 8, 16
        int shift = BitOperations.TrailingZeroCount(radix);
        BigInteger acc = BigInteger.Zero;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            uint d = (c >= '0' && c <= '9') ? (uint)(c - '0') : (uint)((c | 32) - 'a') + 10;
            acc = (acc << shift) | d;
        }
        if (acc.GetBitLength() > MaxBits)
        {
            result = default;
            return false;
        }
        result = neg ? -acc : acc;
        return true;
    }

    public static string ToText(BigInteger x, uint radix)
    {
        if (radix == 10) return x.ToString(CultureInfo.InvariantCulture);
        if (x.IsZero) return "0";
        bool neg = x.Sign < 0;
        BigInteger mag = neg ? -x : x;
        var chars = new List<char>(64);
        BigInteger r = radix;
        while (!mag.IsZero)
        {
            mag = BigInteger.DivRem(mag, r, out BigInteger rem);
            chars.Add(DigitChars[(int)rem]);
        }
        if (neg) chars.Add('-');
        chars.Reverse();
        return new string(CollectionsMarshal.AsSpan(chars));
    }

    private static bool Sized(BigInteger x, out BigInteger result)
    {
        if (MagBitLength(x) > MaxBits)
        {
            result = default;
            return false;
        }
        result = x;
        return true;
    }

    public static bool TryAdd(BigInteger a, BigInteger b, out BigInteger r) => Sized(a + b, out r);
    public static bool TrySub(BigInteger a, BigInteger b, out BigInteger r) => Sized(a - b, out r);

    public static bool TryMul(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (MagBitLength(a) + MagBitLength(b) > MaxBits + 1)
        {
            r = default;
            return false;
        }
        return Sized(a * b, out r);
    }

    public static bool TryDiv(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (b.IsZero) { r = default; return false; }
        r = a / b;
        return true;
    }

    public static bool TryRem(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (b.IsZero) { r = default; return false; }
        r = a % b;
        return true;
    }

    public static bool TryPow(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (b.IsZero) { r = BigInteger.One; return true; }
        long bits = MagBitLength(a);
        if (bits <= 1)
        {
            if (a.Sign < 0 && b.IsEven) { r = BigInteger.One; return true; }
            r = a;
            return true;
        }
        if (MagBitLength(b) > 31) { r = default; return false; }
        int e = (int)b;
        if ((bits - 1) * e > MaxBits) { r = default; return false; }
        return Sized(BigInteger.Pow(a, e), out r);
    }

    public static bool TryShl(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (b.Sign < 0) { r = ShiftRight(a, -b); return true; }
        if (a.IsZero || b.IsZero) { r = a; return true; }
        if (MagBitLength(b) > 31) { r = default; return false; }
        int n = (int)b;
        if (MagBitLength(a) + n > MaxBits) { r = default; return false; }
        r = a << n;
        return true;
    }

    public static bool TryShr(BigInteger a, BigInteger b, out BigInteger r)
    {
        if (b.Sign < 0) return TryShl(a, -b, out r);
        r = ShiftRight(a, b);
        return true;
    }

    private static BigInteger ShiftRight(BigInteger a, BigInteger b)
    {
        if (MagBitLength(b) > 31 || (long)b > MaxBits)
            return a.Sign < 0 ? BigInteger.MinusOne : BigInteger.Zero;
        return a >> (int)b;
    }

    public static bool TryAsUintN(ulong n, BigInteger x, out BigInteger r)
    {
        if (n == 0) { r = BigInteger.Zero; return true; }
        if (x.Sign >= 0 && MagBitLength(x) <= (long)n) { r = x; return true; }
        if (n > (ulong)MaxBits) { r = default; return false; }
        BigInteger mask = (BigInteger.One << (int)n) - BigInteger.One;
        r = x & mask;
        return true;
    }

    public static bool TryAsIntN(ulong n, BigInteger x, out BigInteger r)
    {
        if (n == 0) { r = BigInteger.Zero; return true; }
        if (!TryAsUintN(n, x, out BigInteger u)) { r = default; return false; }
        if (u.GetBitLength() < (long)n) { r = u; return true; }
        r = u - (BigInteger.One << (int)n);
        return true;
    }

    public static int? CmpF64(BigInteger a, double x)
    {
        if (double.IsNaN(x)) return null;
        if (double.IsPositiveInfinity(x)) return -1;
        if (double.IsNegativeInfinity(x)) return 1;
        if (MagBitLength(a) <= 53)
        {
            double v = (double)a;
            return v < x ? -1 : v > x ? 1 : 0;
        }
        double whole = Math.Truncate(x);
        if (!TryFromF64(whole, out BigInteger b)) return null;
        int cmp = a.CompareTo(b);
        if (cmp != 0) return cmp;
        double frac = x - whole;
        if (frac > 0.0) return -1;
        if (frac < 0.0) return 1;
        return 0;
    }

    public static bool EqF64(BigInteger a, double x) => CmpF64(a, x) == 0;
    public static double ToF64(BigInteger a) => (double)a;
}

public sealed partial class JsRuntime
{
    // -- BigInt <-> Arena conversion --------------------------------------------------------------

    public BigInteger RuntimeBig(JsValue v)
    {
        ReadOnlySpan<ulong> limbs = BigIntDigits(v);
        if (limbs.Length == 0) return BigInteger.Zero;
        BigInteger mag = limbs.Length == 1
            ? new BigInteger(limbs[0])
            : new BigInteger(MemoryMarshal.AsBytes(limbs), isUnsigned: true, isBigEndian: false);
        return BigIntNegative(v) ? -mag : mag;
    }

    public JsValue StoreBig(BigInteger n)
    {
        if (n.IsZero) return NewBigInt(false, ReadOnlySpan<ulong>.Empty);
        bool neg = n.Sign < 0;
        BigInteger mag = neg ? -n : n;
        int byteCount = mag.GetByteCount(isUnsigned: true);
        int limbCount = (byteCount + 7) >> 3;
        if (limbCount <= 32)
        {
            Span<ulong> limbs = stackalloc ulong[limbCount];
            limbs.Clear();
            mag.TryWriteBytes(MemoryMarshal.AsBytes(limbs), out _, isUnsigned: true, isBigEndian: false);
            while (limbCount > 0 && limbs[limbCount - 1] == 0) limbCount--;
            return NewBigInt(neg, limbs[..limbCount]);
        }
        ulong[] buf = new ulong[limbCount];
        mag.TryWriteBytes(MemoryMarshal.AsBytes(buf.AsSpan()), out _, isUnsigned: true, isBigEndian: false);
        while (limbCount > 0 && buf[limbCount - 1] == 0) limbCount--;
        return NewBigInt(neg, buf.AsSpan(0, limbCount));
    }

    // -- Type Conversions -------------------------------------------------------------------------

    /// <summary>ECMAScript ToBoolean.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Truthy(JsValue v)
    {
        if (v.IsInt) return v.AsInt != 0;
        if (v.Bits < JsValue.SPECIAL_BITS) return v.AsNum != 0.0 && v.Bits != JsValue.NaN.Bits;
        if (v.Bits < JsValue.OBJECT_BITS) return v.Bits == JsValue.True.Bits;
        if (v.IsObject) return KindOf(v.Ix) != CLASS_HOST_ALL;
        if (v.IsString || v.IsBigInt) return (uint)Heap.Items[(int)v.Ix] != 0;
        return true;
    }

    public JsValue ToPrimitive(JsValue v, Hint hint)
    {
        if (!v.IsObject) return v;
        JsValue f = GetMethod(v, Sym.AT_TO_PRIMITIVE);
        if (f.IsEmpty) return JsValue.Empty;
        if (!f.IsUndefined)
        {
            JsKey name = hint switch
            {
                Hint.Default => Sym.DEFAULT,
                Hint.Number => Sym.NUMBER,
                _ => Sym.STRING
            };
            JsValue r = Call(f, v, [new JsValue(name.Bits)]);
            if (r.IsEmpty) return JsValue.Empty;
            if (r.IsObject) return TypeErrorVal("Cannot convert object to primitive value");
            return r;
        }
        return OrdinaryToPrimitive(v, hint);
    }

    public JsValue OrdinaryToPrimitive(JsValue v, Hint hint)
    {
        JsKey first = hint == Hint.String ? Sym.TO_STRING : Sym.VALUE_OF;
        JsKey second = hint == Hint.String ? Sym.VALUE_OF : Sym.TO_STRING;
        JsValue f = Get(v, first);
        if (f.IsEmpty) return JsValue.Empty;
        if (IsCallable(f))
        {
            JsValue r = Call(f, v, ReadOnlySpan<JsValue>.Empty);
            if (r.IsEmpty) return JsValue.Empty;
            if (!r.IsObject) return r;
        }
        JsValue g = Get(v, second);
        if (g.IsEmpty) return JsValue.Empty;
        if (IsCallable(g))
        {
            JsValue r = Call(g, v, ReadOnlySpan<JsValue>.Empty);
            if (r.IsEmpty) return JsValue.Empty;
            if (!r.IsObject) return r;
        }
        return TypeErrorVal("Cannot convert object to primitive value");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToNumber(JsValue v, out double result)
    {
        if (v.IsNumber)
        {
            result = v.AsNum;
            return true;
        }
        return ToNumberSlow(v, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ToNumberSlow(JsValue v, out double result)
    {
        if (v.IsUndefined) { result = double.NaN; return true; }
        if (v.IsNull || v.Bits == JsValue.False.Bits) { result = 0.0; return true; }
        if (v.Bits == JsValue.True.Bits) { result = 1.0; return true; }
        if (v.IsString) { result = StringToNumber(v); return true; }
        if (v.IsSymbol) { result = 0; return TypeError("Cannot convert a Symbol value to a number"); }
        if (v.IsBigInt) { result = 0; return TypeError("Cannot convert a BigInt value to a number"); }
        JsValue p = ToPrimitive(v, Hint.Number);
        if (p.IsEmpty) { result = 0; return false; }
        if (p.IsObject) { result = double.NaN; return true; }
        return ToNumber(p, out result);
    }

    public double StringToNumber(JsValue v)
    {
        Chars c = CharsOf(v);
        if (!c.Wide) return JsNum.FromText(Narrow(c));
        uint from = 0;
        uint to = c.Len;
        while (from < to && JsNum.IsSpace(UnitAt(c, from))) from++;
        while (to > from && JsNum.IsSpace(UnitAt(c, to - 1))) to--;
        int len = (int)(to - from);
        if (len == 0) return 0.0;
        Span<byte> b = len <= 128 ? stackalloc byte[len] : new byte[len];
        for (int i = 0; i < len; i++)
        {
            uint u = UnitAt(c, from + (uint)i);
            if (u > 127) return double.NaN;
            b[i] = (byte)u;
        }
        return JsNum.FromText(b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue ToNumeric(JsValue v)
    {
        if (v.IsNumber) return v;
        JsValue p = ToPrimitive(v, Hint.Number);
        if (p.IsEmpty) return JsValue.Empty;
        if (p.IsBigInt) return p;
        if (!ToNumber(p, out double d)) return JsValue.Empty;
        return JsValue.Num(d);
    }

    public bool ToInteger(JsValue v, out double result)
    {
        if (v.IsInt) { result = v.AsNum; return true; }
        if (!ToNumber(v, out double n)) { result = 0; return false; }
        result = JsNum.ToInteger(n);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToInt32(JsValue v, out int result)
    {
        if (v.IsInt) { result = v.AsInt; return true; }
        if (!ToNumber(v, out double n)) { result = 0; return false; }
        result = JsNum.ToInt32(n);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToUInt32(JsValue v, out uint result)
    {
        if (v.IsInt) { result = unchecked((uint)v.AsInt); return true; }
        if (!ToNumber(v, out double n)) { result = 0; return false; }
        result = JsNum.ToUInt32(n);
        return true;
    }

    public bool ToLength(JsValue v, out ulong result)
    {
        if (v.IsInt)
        {
            int i = v.AsInt;
            result = i < 0 ? 0UL : (ulong)i;
            return true;
        }
        if (!ToNumber(v, out double n)) { result = 0; return false; }
        result = JsNum.ToLength(n);
        return true;
    }

    public bool ToIndex(JsValue v, out ulong result)
    {
        if (v.IsUndefined) { result = 0; return true; }
        if (!ToInteger(v, out double n)) { result = 0; return false; }
        if (n < 0.0 || n > 9007199254740991.0)
        {
            result = 0;
            return RangeError("Invalid index");
        }
        result = (ulong)n;
        return true;
    }

    public bool ToPosition(JsValue v, ulong len, ulong missing, out ulong result)
    {
        if (v.IsUndefined) { result = missing; return true; }
        if (!ToInteger(v, out double n)) { result = 0; return false; }
        result = JsNum.RelativeIndex(n, len);
        return true;
    }

    public bool LengthOf(JsValue o, out ulong result)
    {
        if (o.IsObject && KindOf(o.Ix) == CLASS_ARRAY)
        {
            result = ArrayLen(o.Ix);
            return true;
        }
        JsValue lv = Get(o, Sym.LENGTH);
        if (lv.IsEmpty) { result = 0; return false; }
        return ToLength(lv, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsKey KeyAt(ulong i)
    {
        if (i < 0xFFFF_FFFFUL) return JsKey.Index((uint)i);
        JsValue s = StrUInt(i);
        return KeyOf(s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue ToString(JsValue v)
    {
        if (v.IsString) return v;
        return ToStringSlow(v);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue ToStringSlow(JsValue v)
    {
        if (v.IsNumber) return NumberToString(v);
        if (v.IsUndefined) return new JsValue(Sym.UNDEFINED.Bits);
        if (v.IsNull) return new JsValue(Sym.NULL.Bits);
        if (v.IsBool) return new JsValue(v.Bits == JsValue.True.Bits ? Sym.TRUE.Bits : Sym.FALSE.Bits);
        if (v.IsSymbol) return TypeErrorVal("Cannot convert a Symbol value to a string");
        if (v.IsBigInt) return BigIntToString(v, 10);
        JsValue p = ToPrimitive(v, Hint.String);
        if (p.IsEmpty) return JsValue.Empty;
        if (p.IsObject) return TypeErrorVal("Cannot convert object to primitive value");
        return ToString(p);
    }

    public JsValue NumberToString(JsValue v)
    {
        if (v.IsInt)
        {
            int i = v.AsInt;
            if (i >= 0) return StrUInt((ulong)i);
            Span<byte> b = stackalloc byte[12];
            int at = 12;
            long n = -(long)i;
            while (n > 0)
            {
                b[--at] = (byte)('0' + (n % 10));
                n /= 10;
            }
            b[--at] = (byte)'-';
            return StrLatin1(b[at..]);
        }
        string t = JsNum.ToText(v.AsNum);
        return Str(t);
    }

    public bool ToText(JsValue v, out string result)
    {
        if (v.IsInt)
        {
            result = v.AsInt.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        JsValue s = v.IsString ? v : ToString(v);
        if (s.IsEmpty)
        {
            result = "";
            return false;
        }
        result = ToUtf8(s);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ToKey(JsValue v, out JsKey result)
    {
        if (v.IsInt && v.AsInt >= 0)
        {
            result = new JsKey(v.Bits);
            return true;
        }
        if (v.IsString)
        {
            result = KeyOf(v);
            return true;
        }
        return ToKeySlow(v, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ToKeySlow(JsValue v, out JsKey result)
    {
        if (v.IsSymbol)
        {
            result = new JsKey(v.Bits);
            return true;
        }
        if (v.IsDouble)
        {
            double n = v.AsNum;
            uint i = (uint)n;
            if ((double)i == n && i != 0xFFFF_FFFFu)
            {
                result = JsKey.Index(i);
                return true;
            }
        }
        if (v.IsObject)
        {
            JsValue p = ToPrimitive(v, Hint.String);
            if (p.IsEmpty) { result = default; return false; }
            if (p.IsObject) { result = default; return TypeError("Cannot convert object to primitive value"); }
            return ToKey(p, out result);
        }
        JsValue s = ToString(v);
        if (s.IsEmpty) { result = default; return false; }
        result = KeyOf(s);
        return true;
    }

    public JsValue ToObject(JsValue v)
    {
        if (v.IsObject) return v;
        if (v.IsNullish) return TypeErrorVal("Cannot convert undefined or null to object");
        byte cls = v.IsString ? CLASS_STRING
            : v.IsNumber ? CLASS_NUMBER
            : v.IsBool ? CLASS_BOOLEAN
            : v.IsSymbol ? CLASS_SYMBOL
            : CLASS_BIGINT;
        JsValue o = NewObjectWith(ProtoOfPrimitive(v), cls, 1);
        SetHidden(o, 0, v);
        return o;
    }

    // -- Testing & Comparison ---------------------------------------------------------------------

    public bool SameValue(JsValue a, JsValue b)
    {
        if (a.IsNumber && b.IsNumber) return JsValue.Num(a.AsNum).Bits == JsValue.Num(b.AsNum).Bits;
        return StrictEq(a, b);
    }

    public bool SameValueZero(JsValue a, JsValue b)
    {
        if (a.IsNumber && b.IsNumber)
            return a.AsNum == b.AsNum || (a.Bits == JsValue.NaN.Bits && b.Bits == JsValue.NaN.Bits);
        return StrictEq(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool StrictEq(JsValue a, JsValue b)
    {
        if (a.Bits == b.Bits) return a.Bits != JsValue.NaN.Bits;
        if (a.IsNumber && b.IsNumber) return a.AsNum == b.AsNum;
        if (a.IsString && b.IsString) return StrEq(a, b);
        if (a.IsBigInt && b.IsBigInt) return BigIntEq(a, b);
        return false;
    }

    private bool BigIntEq(JsValue a, JsValue b) =>
        BigIntNegative(a) == BigIntNegative(b) && BigIntDigits(a).SequenceEqual(BigIntDigits(b));

    public bool LooseEq(JsValue a, JsValue b, out bool result)
    {
        JsValue x = a;
        JsValue y = b;
        while (true)
        {
            if (x.IsObject && y.IsObject)
            {
                result = x.Bits == y.Bits;
                return true;
            }
            if (x.IsNullish || y.IsNullish)
            {
                result = (x.IsNullish || ClassOf(x) == CLASS_HOST_ALL)
                    && (y.IsNullish || ClassOf(y) == CLASS_HOST_ALL);
                return true;
            }
            if (x.Tag == y.Tag || (x.IsNumber && y.IsNumber))
            {
                result = StrictEq(x, y);
                return true;
            }
            if (x.IsObject)
            {
                x = ToPrimitive(x, Hint.Default);
                if (x.IsEmpty) { result = false; return false; }
            }
            else if (y.IsObject)
            {
                y = ToPrimitive(y, Hint.Default);
                if (y.IsEmpty) { result = false; return false; }
            }
            else if (x.IsBool)
            {
                x = JsValue.Int(x.Bits == JsValue.True.Bits ? 1 : 0);
            }
            else if (y.IsBool)
            {
                y = JsValue.Int(y.Bits == JsValue.True.Bits ? 1 : 0);
            }
            else if (x.IsSymbol || y.IsSymbol)
            {
                result = false;
                return true;
            }
            else if (x.IsBigInt || y.IsBigInt)
            {
                result = BigIntLooseEq(x, y);
                return true;
            }
            else
            {
                if (!ToNumber(x, out double nx)) { result = false; return false; }
                if (!ToNumber(y, out double ny)) { result = false; return false; }
                result = nx == ny;
                return true;
            }
        }
    }

    public JsValue TypeOf(JsValue v)
    {
        JsKey k = v.IsNumber ? Sym.NUMBER
            : v.IsString ? Sym.STRING
            : v.IsUndefined ? Sym.UNDEFINED
            : v.IsNull ? Sym.OBJECT
            : v.IsBool ? Sym.BOOLEAN
            : v.IsSymbol ? Sym.SYMBOL
            : v.IsBigInt ? Sym.BIGINT
            : ClassOf(v) == CLASS_HOST_ALL ? Sym.UNDEFINED
            : IsCallable(v) ? Sym.FUNCTION
            : Sym.OBJECT;
        return new JsValue(k.Bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue TypeofStr(JsValue v) => TypeOf(v);

    public bool IsArray(JsValue v, out bool result)
    {
        JsValue o = v;
        while (ClassOf(o) == CLASS_PROXY)
        {
            if (Hidden(o, 0).IsNull)
            {
                result = false;
                return TypeError("Cannot perform 'IsArray' on a proxy that has been revoked");
            }
            o = Hidden(o, 0);
        }
        result = ClassOf(o) == CLASS_ARRAY;
        return true;
    }

    public JsValue BigIntToString(JsValue v, uint radix)
    {
        BigInteger n = RuntimeBig(v);
        return Str(JsBig.ToText(n, radix));
    }

    public bool BigIntLooseEq(JsValue x, JsValue y)
    {
        BigInteger a = RuntimeBig(x.IsBigInt ? x : y);
        JsValue b = x.IsBigInt ? y : x;
        if (b.IsNumber) return JsBig.EqF64(a, b.AsNum);
        if (!b.IsString) return false;
        string s = ToUtf8(b);
        return JsBig.TryFromText(s.AsSpan(), out BigInteger n) && a == n;
    }
}
