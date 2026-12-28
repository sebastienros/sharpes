using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ECMAScript Date built-in (Date, Date.now, Date.parse, Date.UTC, Date.prototype.*)
/// (port of blood-browser date.blood, date_native.blood, date_parse.blood using .NET TimeZoneInfo.Local).
/// </summary>
public static class DateBuiltins
{
    public const double Limit = 8_640_000_000_000_000.0;
    private const long DayMs = 86_400_000L;

    private static readonly string[] Weekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private readonly struct DateParts
    {
        public readonly int Year;
        public readonly int Month;   // 0..11
        public readonly int Day;     // 1..31
        public readonly int Weekday; // 0..6 (Sun = 0)
        public readonly int Hour;
        public readonly int Minute;
        public readonly int Second;
        public readonly int Ms;

        public DateParts(int year, int month, int day, int weekday, int hour, int minute, int second, int ms)
        {
            Year = year;
            Month = month;
            Day = day;
            Weekday = weekday;
            Hour = hour;
            Minute = minute;
            Second = second;
            Ms = ms;
        }
    }

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(Dispatch));
        JsValue p = rt.Proto(P_DATE);
        JsValue ctor = rt.NewCtor(m, 0, "Date", 7, p);
        rt.DefineGlobal("Date", ctor);

        rt.Install(ctor, m, [
            new Def("now", 1, 0),
            new Def("parse", 2, 1),
            new Def("UTC", 3, 7)
        ]);

        rt.Install(p, m, [
            new Def("toString", 4, 0),
            new Def("toDateString", 5, 0),
            new Def("toTimeString", 6, 0),
            new Def("toUTCString", 7, 0),
            new Def("toISOString", 8, 0),
            new Def("toLocaleString", 9, 0),
            new Def("toLocaleDateString", 10, 0),
            new Def("toLocaleTimeString", 11, 0),
            new Def("valueOf", 12, 0),
            new Def("getTime", 13, 0),
            new Def("getTimezoneOffset", 14, 0),
            new Def("getYear", 15, 0),
            new Def("toJSON", 16, 1),
            new Def("setTime", 17, 1),
            new Def("setYear", 18, 1),
            new Def("getFullYear", 20, 0),
            new Def("setFullYear", 40, 3),
            new Def("getMonth", 21, 0),
            new Def("setMonth", 41, 2),
            new Def("getDate", 22, 0),
            new Def("setDate", 42, 1),
            new Def("getHours", 23, 0),
            new Def("setHours", 43, 4),
            new Def("getMinutes", 24, 0),
            new Def("setMinutes", 44, 3),
            new Def("getSeconds", 25, 0),
            new Def("setSeconds", 45, 2),
            new Def("getMilliseconds", 26, 0),
            new Def("setMilliseconds", 46, 1),
            new Def("getDay", 27, 0),
            new Def("getUTCFullYear", 30, 0),
            new Def("setUTCFullYear", 50, 3),
            new Def("getUTCMonth", 31, 0),
            new Def("setUTCMonth", 51, 2),
            new Def("getUTCDate", 32, 0),
            new Def("setUTCDate", 52, 1),
            new Def("getUTCHours", 33, 0),
            new Def("setUTCHours", 53, 4),
            new Def("getUTCMinutes", 34, 0),
            new Def("setUTCMinutes", 54, 3),
            new Def("getUTCSeconds", 35, 0),
            new Def("setUTCSeconds", 55, 2),
            new Def("getUTCMilliseconds", 36, 0),
            new Def("setUTCMilliseconds", 56, 1),
            new Def("getUTCDay", 37, 0),
            new Def("@@toPrimitive", 19, 1, flags: CONFIGURABLE)
        ]);

        JsValue utc = rt.GetStr(p, "toUTCString");
        rt.DefineFlags(p, rt.Key("toGMTString"), utc, HIDDEN);
    }

    private static bool Dispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = Call(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    // -- Civil Calendar Math (Howard Hinnant, full ECMAScript [-271821..+275760] range) -----------

    private static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = (y >= 0 ? y : y - 399) / 400;
        long yoe = y - era * 400;
        long doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    private static (int Year, int Month, int Day) CivilFromDays(long z)
    {
        z += 719468;
        long era = (z >= 0 ? z : z - 146096) / 146097;
        long doe = z - era * 146097;
        long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        int d = (int)(doy - (153 * mp + 2) / 5 + 1);
        int m = (int)(mp + (mp < 10 ? 3 : -9));
        y += m <= 2 ? 1 : 0;
        return ((int)y, m, d);
    }

    private static bool IsLeapYear(long y) => (y % 4 == 0) && (y % 100 != 0 || y % 400 == 0);

    // -- TimeZoneInfo.Local offset & label --------------------------------------------------------

    private static DateTime ToClampedUtcDateTime(long unixSeconds)
    {
        // Min DateTime is 0001-01-01 (-62135596800), Max is 9999-12-31 (253402300799)
        if (unixSeconds >= -62_135_596_800L && unixSeconds <= 253_402_300_799L)
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;

        // Project distant proleptic years into an equivalent-calendar year in 1970..2037 per ECMA-262
        long days = unixSeconds >= 0 ? unixSeconds / 86400L : (unixSeconds - 86399L) / 86400L;
        long secOfDay = unixSeconds - days * 86400L;
        (int y, int m, int d) = CivilFromDays(days);
        bool leap = IsLeapYear(y);
        int jan1Dow = (int)(((DaysFromCivil(y, 1, 1) % 7) + 11) % 7);
        int equivYear = 2000;
        for (int cy = 2000; cy <= 2037; cy++)
        {
            if (IsLeapYear(cy) == leap && (int)(((DaysFromCivil(cy, 1, 1) % 7) + 11) % 7) == jan1Dow)
            {
                equivYear = cy;
                break;
            }
        }
        return new DateTime(equivYear, m, d, (int)(secOfDay / 3600), (int)(secOfDay / 60 % 60), (int)(secOfDay % 60), DateTimeKind.Utc);
    }

    private static long LocalOffsetSecondsAt(long unixSeconds)
    {
        DateTime dt = ToClampedUtcDateTime(unixSeconds);
        return (long)TimeZoneInfo.Local.GetUtcOffset(dt).TotalSeconds;
    }

    private static string LocalZoneLabelAt(long unixSeconds)
    {
        DateTime dt = ToClampedUtcDateTime(unixSeconds);
        TimeZoneInfo tz = TimeZoneInfo.Local;
        return tz.IsDaylightSavingTime(dt) ? tz.DaylightName : tz.StandardName;
    }

    // -- ECMAScript Date Arithmetic ---------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Clip(double t) => Math.Abs(t) <= Limit ? Math.Truncate(t) + 0.0 : double.NaN;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FullYear(double y)
    {
        double n = Math.Truncate(y);
        return (n >= 0.0 && n <= 99.0) ? n + 1900.0 : y;
    }

    private static double MakeDay(double y, double m, double d)
    {
        if (!(Math.Abs(y) <= 1_000_000.0 && Math.Abs(m) <= 10_000_000.0 && double.IsFinite(d)))
            return double.NaN;
        long month = (long)m;
        long mm = (month % 12 + 12) % 12;
        long year = (long)y + (month - mm) / 12;
        return (DaysFromCivil(year, (int)mm + 1, 1) - 1) + Math.Truncate(d);
    }

    private static double MakeTime(double h, double m, double s, double ms) =>
        Math.Truncate(h) * 3_600_000.0 + Math.Truncate(m) * 60_000.0 + Math.Truncate(s) * 1_000.0 + Math.Truncate(ms);

    private static double MakeDate(double days, double time)
    {
        double result = days * 86_400_000.0 + time;
        return double.IsFinite(result) ? result : double.NaN;
    }

    private static DateParts Parts(long t)
    {
        long clock = (t % DayMs + DayMs) % DayMs;
        long days = t / DayMs - (t % DayMs < 0 ? 1 : 0);
        (int y, int m, int d) = CivilFromDays(days);
        int weekday = (int)((days % 7 + 11) % 7);
        return new DateParts(
            y, m - 1, d, weekday,
            (int)(clock / 3_600_000L),
            (int)(clock / 60_000L % 60),
            (int)(clock / 1_000L % 60),
            (int)(clock % 1_000L));
    }

    private static double LocalTime(double t)
    {
        if (!(Math.Abs(t) <= Limit)) return double.NaN;
        long sec = (long)Math.Floor(t / 1000.0);
        return t + LocalOffsetSecondsAt(sec) * 1000.0;
    }

    private static double UtcFromLocal(double local)
    {
        if (!(Math.Abs(local) <= Limit + 86_400_000.0)) return double.NaN;
        long s = (long)Math.Floor(local / 1000.0);
        long early = LocalOffsetSecondsAt(s - 86400);
        long late = LocalOffsetSecondsAt(s + 86400);
        if (early == late || LocalOffsetSecondsAt(s - early) == early || LocalOffsetSecondsAt(s - late) != late)
            return local - early * 1000.0;
        return local - late * 1000.0;
    }

    // -- Formatting -------------------------------------------------------------------------------

    private static string Pad(long n, int width) => n.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

    private static string YearText(int y, bool iso)
    {
        long v = y;
        if (iso && (v < 0 || v > 9999))
            return v < 0 ? $"-{Pad(-v, 6)}" : $"+{Pad(v, 6)}";
        return v < 0 ? $"-{Pad(-v, 4)}" : Pad(v, 4);
    }

    private static string ClockText(DateParts p) => $"{Pad(p.Hour, 2)}:{Pad(p.Minute, 2)}:{Pad(p.Second, 2)}";

    private static string? IsoString(double t)
    {
        if (!(Math.Abs(t) <= Limit)) return null;
        DateParts p = Parts((long)t);
        return $"{YearText(p.Year, iso: true)}-{Pad(p.Month + 1, 2)}-{Pad(p.Day, 2)}T{ClockText(p)}.{Pad(p.Ms, 3)}Z";
    }

    private static string UtcString(double t)
    {
        if (!(Math.Abs(t) <= Limit)) return "Invalid Date";
        DateParts p = Parts((long)t);
        return $"{Weekdays[p.Weekday]}, {Pad(p.Day, 2)} {Months[p.Month]} {YearText(p.Year, iso: false)} {ClockText(p)} GMT";
    }

    private static string DateString(double t)
    {
        if (!(Math.Abs(t) <= Limit)) return "Invalid Date";
        DateParts p = Parts((long)LocalTime(t));
        return $"{Weekdays[p.Weekday]} {Months[p.Month]} {Pad(p.Day, 2)} {YearText(p.Year, iso: false)}";
    }

    private static string TimeString(double t)
    {
        if (!(Math.Abs(t) <= Limit)) return "Invalid Date";
        long sec = (long)Math.Floor(t / 1000.0);
        long offset = LocalOffsetSecondsAt(sec);
        DateParts p = Parts((long)t + offset * 1000L);
        string sign = offset < 0 ? "-" : "+";
        long minutes = Math.Abs(offset) / 60;
        string label = LocalZoneLabelAt(sec);
        return $"{ClockText(p)} GMT{sign}{Pad(minutes / 60, 2)}{Pad(minutes % 60, 2)} ({label})";
    }

    private static string FullToString(double t) =>
        !(Math.Abs(t) <= Limit) ? "Invalid Date" : $"{DateString(t)} {TimeString(t)}";

    // -- Constructor & Method Dispatch ------------------------------------------------------------

    private static void FillDateFields(double t, Span<double> v)
    {
        DateParts p = Parts(double.IsFinite(t) ? (long)t : 0L);
        v[0] = p.Year;
        v[1] = p.Month;
        v[2] = p.Day;
        v[3] = p.Hour;
        v[4] = p.Minute;
        v[5] = p.Second;
        v[6] = p.Ms;
        v[7] = p.Weekday;
    }

    private static double ComposeDate(ReadOnlySpan<double> v, bool local)
    {
        double t = MakeDate(MakeDay(v[0], v[1], v[2]), MakeTime(v[3], v[4], v[5], v[6]));
        return Clip(local ? UtcFromLocal(t) : t);
    }

    private static double NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static bool DateInput(JsRuntime rt, JsArgs a, bool local, out double result)
    {
        JsValue arg = rt.Arg(a, 0);
        if (local)
        {
            if (a.Argc == 0) { result = NowMs(); return true; }
            if (a.Argc == 1)
            {
                if (rt.ClassOf(arg) == CLASS_DATE)
                {
                    result = rt.Hidden(arg, 0).AsNum;
                    return true;
                }
                JsValue v = rt.ToPrimitive(arg, Hint.Default);
                if (v.IsEmpty) { result = 0; return false; }
                if (!v.IsString)
                {
                    if (!rt.ToNumber(v, out double num)) { result = 0; return false; }
                    result = Clip(num);
                    return true;
                }
                byte[] text = NumbersBuiltins.NumericBytes(rt, v);
                result = ParseDate(text);
                return true;
            }
        }
        Span<double> fields = stackalloc double[8];
        FillDateFields(0.0, fields);
        uint count = Math.Clamp(a.Argc, 1u, 7u);
        for (uint i = 0; i < count; i++)
        {
            if (!rt.ToNumber(rt.Arg(a, i), out fields[(int)i])) { result = 0; return false; }
        }
        fields[0] = FullYear(fields[0]);
        result = ComposeDate(fields, local);
        return true;
    }

    private static JsValue Call(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue arg = rt.Arg(a, 0);
        JsValue o = rt.This(a);

        if (id == 0) // Date constructor / function
        {
            if (rt.NewTarget.IsUndefined) return rt.Str(FullToString(NowMs()));
            if (!DateInput(rt, a, local: true, out double t)) return JsValue.Empty;
            JsValue p = rt.ProtoFromNewTarget(P_DATE);
            if (p.IsEmpty) return JsValue.Empty;
            JsValue date = rt.NewObjectWith(p, CLASS_DATE, 1);
            rt.SetHidden(date, 0, JsValue.Num(t));
            return date;
        }
        if (id == 1) return JsValue.Num(NowMs());
        if (id == 2) // Date.parse
        {
            JsValue s = rt.ToString(arg);
            if (s.IsEmpty) return JsValue.Empty;
            return JsValue.Num(ParseDate(NumbersBuiltins.NumericBytes(rt, s)));
        }
        if (id == 3) // Date.UTC
        {
            if (!DateInput(rt, a, local: false, out double t)) return JsValue.Empty;
            return JsValue.Num(t);
        }
        if (id == 16) // toJSON
        {
            JsValue obj = rt.ToObject(o);
            if (obj.IsEmpty) return JsValue.Empty;
            JsValue prim = rt.ToPrimitive(obj, Hint.Number);
            if (prim.IsEmpty) return JsValue.Empty;
            if (prim.IsNumber && !double.IsFinite(prim.AsNum)) return JsValue.Null;
            return rt.Invoke(obj, rt.Key("toISOString"), ReadOnlySpan<JsValue>.Empty);
        }
        if (id == 19) // @@toPrimitive
        {
            if (!o.IsObject || !arg.IsString) return rt.TypeErrorVal("Invalid Date conversion");
            string hint = rt.ToUtf8(arg);
            if (hint == "number") return rt.OrdinaryToPrimitive(o, Hint.Number);
            if (hint != "string" && hint != "default") return rt.TypeErrorVal("Invalid Date hint");
            return rt.OrdinaryToPrimitive(o, Hint.String);
        }

        if (rt.ClassOf(o) != CLASS_DATE) return rt.TypeErrorVal("Date method requires a Date");
        double timeVal = rt.Hidden(o, 0).AsNum;

        if (id <= 11)
        {
            string? text = id switch
            {
                4 or 9 => FullToString(timeVal),
                5 or 10 => DateString(timeVal),
                6 or 11 => TimeString(timeVal),
                7 => UtcString(timeVal),
                _ => IsoString(timeVal)
            };
            if (text is null) return rt.RangeErrorVal("Invalid time value");
            return rt.Str(text);
        }
        if (id == 12 || id == 13) return JsValue.Num(timeVal); // valueOf / getTime
        if (id == 17) // setTime
        {
            if (!rt.ToNumber(arg, out double nt)) return JsValue.Empty;
            JsValue value = JsValue.Num(Clip(nt));
            rt.SetHidden(o, 0, value);
            return value;
        }

        bool isLocal = id < 30 || (id >= 40 && id < 50);
        double wall = isLocal ? LocalTime(timeVal) : timeVal;

        if (id == 14) // getTimezoneOffset
        {
            if (double.IsNaN(timeVal)) return JsValue.NaN;
            return JsValue.Num(Math.Truncate((timeVal - wall) / 60_000.0) + 0.0);
        }

        if (id != 18 && id < 40) // getters
        {
            if (double.IsNaN(timeVal)) return JsValue.NaN;
            Span<double> f = stackalloc double[8];
            FillDateFields(wall, f);
            if (id == 15) return JsValue.Num(f[0] - 1900.0); // getYear
            return JsValue.Num(f[(int)(id % 10)]);
        }

        // Setters: read old value before argument coercion (coercion may mutate date)
        int index = id == 18 ? 0 : (int)(id % 10);
        Span<double> v = stackalloc double[8];
        FillDateFields(double.IsNaN(wall) ? 0.0 : wall, v);
        uint max = id == 18 ? 1u : (index < 3 ? (uint)(3 - index) : (uint)(7 - index));
        uint argcClamped = Math.Clamp(a.Argc, 1u, max);
        for (uint i = 0; i < argcClamped; i++)
        {
            if (!rt.ToNumber(rt.Arg(a, i), out v[index + (int)i])) return JsValue.Empty;
        }
        if (index != 0 && double.IsNaN(timeVal)) return JsValue.NaN;
        if (id == 18) v[0] = FullYear(v[0]);
        JsValue res = JsValue.Num(ComposeDate(v, isLocal));
        rt.SetHidden(o, 0, res);
        return res;
    }

    // -- Date.parse (ISO 8601 + Legacy Browser Forms from date_parse.blood) -----------------------

    private ref struct Reader
    {
        public ReadOnlySpan<byte> Text;
        public int At;

        public Reader(ReadOnlySpan<byte> text) { Text = text; At = 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly byte Peek() => At < Text.Length ? Text[At] : (byte)0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Eat(byte c)
        {
            if (Peek() != c) return false;
            At++;
            return true;
        }

        public long ReadNumber()
        {
            long v = 0;
            while (IsDigit(Peek()))
            {
                if (v < 10_000_000L) v = v * 10 + (Peek() - '0');
                At++;
            }
            return v;
        }

        public bool ReadField(int width, long max, out long value)
        {
            int a = At;
            long x = ReadNumber();
            if (At - a != width || x > max) { value = 0; return false; }
            value = x;
            return true;
        }

        public bool ReadFraction(bool midnight, out long ms)
        {
            if (!IsDigit(Peek())) { ms = 0; return false; }
            long scale = 100;
            long acc = 0;
            while (IsDigit(Peek()))
            {
                if (midnight && Peek() != '0') { ms = 0; return false; }
                acc += (Peek() - '0') * scale;
                scale /= 10;
                At++;
            }
            ms = acc;
            return true;
        }
    }

    private struct Stamp
    {
        public long Year;
        public long Month;
        public long Day;
        public long H;
        public long M;
        public long S;
        public long Ms;
        public long? Offset;

        public static Stamp Default() => new() { Year = 2001, Month = 1, Day = 1 };

        public readonly double ToValue()
        {
            if (Month < 1 || Month > 12 || Day < 1 || Day > 31 || H > 24 || M > 59 || S > 59
                || (H == 24 && (M != 0 || S != 0 || Ms != 0)))
                return double.NaN;
            double days = MakeDay(Year, Month - 1, Day);
            double t = MakeDate(days, MakeTime(H, M, S, Ms));
            if (Offset.HasValue) return Clip(t - Offset.Value * 60_000.0);
            return Clip(UtcFromLocal(t));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigit(byte c) => c >= '0' && c <= '9';

    public static double ParseDate(ReadOnlySpan<byte> text)
    {
        if (TryParseIso(text, out double isoVal)) return isoVal;
        if (TryParseLegacy(text, out double legVal)) return legVal;
        return double.NaN;
    }

    private static bool TryParseIso(ReadOnlySpan<byte> text, out double result)
    {
        var r = new Reader(text);
        Stamp d = Stamp.Default();
        bool neg = r.Eat((byte)'-');
        if (neg || r.Eat((byte)'+'))
        {
            if (!r.ReadField(6, 999999, out d.Year)) { result = 0; return false; }
            if (neg)
            {
                if (d.Year == 0) { result = 0; return false; }
                d.Year = -d.Year;
            }
        }
        else if (!r.ReadField(4, 9999, out d.Year))
        {
            result = 0;
            return false;
        }

        if (r.Eat((byte)'-'))
        {
            if (!r.ReadField(2, 12, out d.Month) || d.Month == 0) { result = 0; return false; }
            if (r.Eat((byte)'-'))
            {
                if (!r.ReadField(2, 31, out d.Day) || d.Day == 0) { result = 0; return false; }
            }
        }

        if (r.Peek() == 0)
        {
            d.Offset = 0;
            result = d.ToValue();
            return true;
        }
        if (!r.Eat((byte)'T') && !r.Eat((byte)'t')) { result = 0; return false; }

        result = TryParseIsoClock(ref r, ref d, out double val) ? val : double.NaN;
        return true;
    }

    private static bool TryParseIsoClock(ref Reader r, ref Stamp d, out double result)
    {
        result = double.NaN;
        if (!r.ReadField(2, 24, out d.H)) return false;
        if (!r.Eat((byte)':')) return false;
        if (!r.ReadField(2, 59, out d.M)) return false;
        if (r.Eat((byte)':'))
        {
            if (!r.ReadField(2, 59, out d.S)) return false;
            if (r.Eat((byte)'.') && !r.ReadFraction(d.H == 24, out d.Ms)) return false;
        }
        if (r.Eat((byte)'Z') || r.Eat((byte)'z'))
        {
            d.Offset = 0;
        }
        else if (r.Peek() != 0)
        {
            bool neg = r.Eat((byte)'-');
            if (!neg && !r.Eat((byte)'+')) return false;
            int start = r.At;
            long hh = r.ReadNumber();
            long mm;
            if (r.At - start == 2 && r.Eat((byte)':'))
            {
                if (!r.ReadField(2, 59, out mm)) return false;
            }
            else if (r.At - start == 4)
            {
                mm = hh % 100;
                hh /= 100;
            }
            else return false;
            if (hh > 23 || mm > 59) return false;
            long off = hh * 60 + mm;
            d.Offset = neg ? -off : off;
        }
        if (r.Peek() != 0) return false;
        result = d.ToValue();
        return true;
    }

    private static long? NamedZone(string w) => w switch
    {
        "ut" or "utc" or "gmt" or "z" => 0,
        "edt" => -240,
        "est" or "cdt" => -300,
        "cst" or "mdt" => -360,
        "mst" or "pdt" => -420,
        "pst" => -480,
        _ => null
    };

    private static long NamedMonth(string w)
    {
        if (w.Length < 3) return 0;
        return w[..3] switch
        {
            "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
            "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
            _ => 0
        };
    }

    private static bool TryLegacyOffset(ref Reader r, out long offset)
    {
        offset = 0;
        bool neg = r.Peek() == '-';
        r.At++;
        int start = r.At;
        long h = r.ReadNumber();
        int n = r.At - start;
        long m = 0;
        if (r.Eat((byte)':'))
        {
            m = r.ReadNumber();
            if (m > 59 || h > 596522) return false;
        }
        else if (n == 3 || n == 4)
        {
            m = h % 100;
            h /= 100;
        }
        else if (n != 1 && n != 2)
        {
            return false;
        }
        long off = h * 60 + m;
        offset = neg ? -off : off;
        return true;
    }

    private static bool TryLegacyClock(ref Reader r, ref Stamp d, long h)
    {
        d.H = h;
        d.M = r.ReadNumber();
        if (r.Eat((byte)':'))
        {
            d.S = r.ReadNumber();
            if (r.Eat((byte)'.'))
            {
                if (!r.ReadFraction(false, out d.Ms)) return false;
            }
            if (d.Ms > 999) return false;
        }
        byte c = r.Peek();
        return c == 0 || JsNum.IsSpace(c) || c == '+' || c == '-' || c == 'z' || c == 'Z';
    }

    private static bool TryParseLegacy(ReadOnlySpan<byte> text, out double result)
    {
        result = double.NaN;
        var r = new Reader(text);
        Stamp d = Stamp.Default();
        Span<long> nums = [1, 1, 1];
        int n = 0;
        long month = 0;
        bool clock = false;
        long meridian = -1;
        Span<char> wordBuf = stackalloc char[4];

        while (r.Peek() != 0)
        {
            byte c = r.Peek();
            if (IsDigit(c))
            {
                long v = r.ReadNumber();
                if (r.Eat((byte)':'))
                {
                    if (clock || !TryLegacyClock(ref r, ref d, v)) return false;
                    if (d.S > 59)
                    {
                        if (n == 3) return false;
                        nums[n++] = d.S;
                        d.S = 0;
                        d.Ms = 0;
                    }
                    clock = true;
                }
                else
                {
                    if (n == 3) return false;
                    nums[n++] = v;
                    if (r.Peek() == '-') r.At++;
                }
            }
            else if (c == '(')
            {
                int depth = 1;
                r.At++;
                while (depth != 0 && r.Peek() != 0)
                {
                    if (r.Peek() == '(') depth++;
                    if (r.Peek() == ')') depth--;
                    r.At++;
                }
            }
            else if (c == '+' || c == '-')
            {
                if (clock || d.Offset == 0)
                {
                    if (!TryLegacyOffset(ref r, out long off)) return false;
                    d.Offset = off;
                }
                else if (n != 0)
                {
                    return false;
                }
                else
                {
                    r.At++;
                    if (r.At == 1 && IsDigit(r.Peek()))
                    {
                        long v = r.ReadNumber();
                        if (r.At == 7 && c == '-')
                        {
                            if (v == 0) return false;
                            nums[0] = -v;
                            n = 1;
                            if (r.Peek() == '-') r.At++;
                        }
                        else
                        {
                            r.At = 1;
                        }
                    }
                }
            }
            else if (JsNum.IsSpace(c))
            {
                r.At++;
            }
            else if (c >= 'A')
            {
                int wl = 0;
                while (r.Peek() >= 'A' && !JsNum.IsSpace(r.Peek()))
                {
                    if (wl < 4) wordBuf[wl++] = (char)Math.Min(r.Peek() | 32, 127);
                    r.At++;
                }
                string w = new string(wordBuf[..wl]);
                long mon = NamedMonth(w);
                if (mon != 0)
                {
                    month = mon;
                    if (r.Peek() == '-') r.At++;
                }
                else if (clock && (w == "am" || w == "pm"))
                {
                    meridian = w == "pm" ? 12 : 0;
                }
                else if ((n != 0 || clock) && NamedZone(w) is long zOff)
                {
                    d.Offset = zOff;
                }
                else if (n != 0 || clock || IsDigit(r.Peek()))
                {
                    return false;
                }
            }
            else
            {
                if (c == ')' && (n != 0 || clock)) return false;
                r.At++;
            }
        }

        if (n == 0) return false;
        if (meridian >= 0)
        {
            if (d.H > 12) return false;
            d.H = d.H % 12 + meridian;
        }
        bool yearFirst = nums[0] < 1 || nums[0] > 31;
        if (month != 0)
        {
            d.Month = month;
            d.Year = yearFirst ? nums[0] : nums[1];
            d.Day = yearFirst ? nums[1] : nums[0];
        }
        else if (yearFirst)
        {
            d.Year = nums[0];
            d.Month = nums[1];
            d.Day = nums[2];
        }
        else
        {
            d.Month = nums[0];
            d.Day = nums[1];
            d.Year = nums[2];
        }
        if (d.Year >= 0 && d.Year <= 99) d.Year += d.Year < 50 ? 2000 : 1900;
        result = d.ToValue();
        return true;
    }
}
