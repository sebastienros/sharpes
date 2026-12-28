using System.Diagnostics;
using SharpES.Builtins;
using Xunit;
using static SharpES.Constants;

namespace SharpES.Tests;

public class BuiltinsATests
{
    private static JsRuntime CreateRuntime(bool regexpFirst = false)
    {
        var rt = new JsRuntime();
        NumbersBuiltins.Install(rt);
        JsonBuiltins.Install(rt);
        DateBuiltins.Install(rt);
        if (regexpFirst)
        {
            RegExpBuiltins.Install(rt);
            StringsBuiltins.Install(rt);
        }
        else
        {
            StringsBuiltins.Install(rt);
            RegExpBuiltins.Install(rt);
        }
        return rt;
    }

    private static JsValue Global(JsRuntime rt, string name) => rt.GetStr(rt.Global(), name);

    private static string ExpectStr(JsRuntime rt, JsValue v)
    {
        Assert.False(v.IsEmpty, $"Unexpected JS exception: {rt.FormatUncaught(rt.Exc)}");
        Assert.True(v.IsString, $"Expected string, got tag {v.Tag}");
        return rt.ToClrString(v);
    }

    private static double ExpectNum(JsRuntime rt, JsValue v)
    {
        Assert.False(v.IsEmpty, $"Unexpected JS exception: {rt.FormatUncaught(rt.Exc)}");
        Assert.True(v.IsNumber, $"Expected number, got tag {v.Tag}");
        return v.AsNum;
    }

    private static void ExpectError(JsRuntime rt, JsValue v, string expectedName)
    {
        Assert.True(v.IsEmpty, "Expected an exception to be thrown");
        Assert.True(rt.HasException);
        JsValue err = rt.Exc;
        rt.ClearException();
        JsValue nameVal = rt.Get(err, Sym.NAME);
        Assert.Equal(expectedName, rt.ToUtf8(nameVal));
    }

    // =========================================================================
    // 1. RegExp & String RegExp Methods (powered by Regine)
    // =========================================================================

    [Fact]
    public void RegExp_Construction_Flags_Source_ToString_Compile()
    {
        var rt = CreateRuntime();
        JsValue rxCtor = Global(rt, "RegExp");

        // new RegExp("a/b", "gi")
        JsValue re = rt.Construct(rxCtor, [rt.Str("a/b"), rt.Str("ig")]);
        Assert.False(re.IsEmpty);
        Assert.Equal(CLASS_REGEXP, rt.ClassOf(re));
        Assert.Equal("a\\/b", ExpectStr(rt, rt.Get(re, Sym.SOURCE)));
        Assert.Equal("gi", ExpectStr(rt, rt.Get(re, Sym.FLAGS)));
        Assert.Equal(JsValue.True, rt.Get(re, Sym.GLOBAL));
        Assert.Equal(JsValue.True, rt.Get(re, Sym.IGNORE_CASE));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.MULTILINE));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.STICKY));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.UNICODE));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.DOT_ALL));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.HAS_INDICES));
        Assert.Equal(JsValue.False, rt.Get(re, Sym.UNICODE_SETS));
        Assert.Equal("/a\\/b/gi", ExpectStr(rt, rt.Invoke(re, Sym.TO_STRING, [])));

        // Calling RegExp(re) without new returns same object
        JsValue same = rt.Call(rxCtor, JsValue.Undefined, [re]);
        Assert.Equal(re, same);

        // new RegExp(re, "ms") overrides flags
        JsValue cloned = rt.Construct(rxCtor, [re, rt.Str("sm")]);
        Assert.NotEqual(re, cloned);
        Assert.Equal("ms", ExpectStr(rt, rt.Get(cloned, Sym.FLAGS)));

        // Empty pattern -> "(?:)"
        JsValue emptyRe = rt.Construct(rxCtor, []);
        Assert.Equal("(?:)", ExpectStr(rt, rt.Get(emptyRe, Sym.SOURCE)));
        Assert.Equal("", ExpectStr(rt, rt.Get(emptyRe, Sym.FLAGS)));

        // RegExp.prototype.source == "(?:)", flag getters return undefined
        JsValue rxProto = rt.Proto(P_REGEXP);
        Assert.Equal("(?:)", ExpectStr(rt, rt.Get(rxProto, Sym.SOURCE)));
        Assert.True(rt.Get(rxProto, Sym.GLOBAL).IsUndefined);

        // Invalid flags / invalid pattern -> SyntaxError
        ExpectError(rt, rt.Construct(rxCtor, [rt.Str("a"), rt.Str("z")]), "SyntaxError");
        ExpectError(rt, rt.Construct(rxCtor, [rt.Str("a"), rt.Str("gg")]), "SyntaxError");
        ExpectError(rt, rt.Construct(rxCtor, [rt.Str("a"), rt.Str("uv")]), "SyntaxError");
        ExpectError(rt, rt.Construct(rxCtor, [rt.Str("[unclosed"), rt.Str("")]), "SyntaxError");

        // Annex B compile()
        JsValue compiled = rt.Invoke(re, rt.Key("compile"), [rt.Str("xyz"), rt.Str("y")]);
        Assert.Equal(re, compiled);
        Assert.Equal("xyz", ExpectStr(rt, rt.Get(re, Sym.SOURCE)));
        Assert.Equal("y", ExpectStr(rt, rt.Get(re, Sym.FLAGS)));
    }

    [Fact]
    public void RegExp_Exec_Test_Groups_Indices_Statics_And_Literal()
    {
        var rt = CreateRuntime();
        JsValue rxCtor = Global(rt, "RegExp");

        // Named capture groups + hasIndices (/d)
        JsValue re = rt.Construct(rxCtor, [rt.Str("(?<year>\\d{4})-(?<month>\\d{2})-(?<day>\\d{2})"), rt.Str("d")]);
        JsValue res = rt.Invoke(re, Sym.EXEC, [rt.Str("Date: 2026-12-28!")]);
        Assert.False(res.IsEmpty || res.IsNull);
        Assert.Equal("2026-12-28", ExpectStr(rt, rt.Get(res, JsKey.Index(0))));
        Assert.Equal("2026", ExpectStr(rt, rt.Get(res, JsKey.Index(1))));
        Assert.Equal("12", ExpectStr(rt, rt.Get(res, JsKey.Index(2))));
        Assert.Equal("28", ExpectStr(rt, rt.Get(res, JsKey.Index(3))));
        Assert.Equal(6.0, ExpectNum(rt, rt.Get(res, Sym.INDEX)));
        Assert.Equal("Date: 2026-12-28!", ExpectStr(rt, rt.Get(res, Sym.INPUT)));

        JsValue groups = rt.Get(res, Sym.GROUPS);
        Assert.Equal("2026", ExpectStr(rt, rt.GetStr(groups, "year")));
        Assert.Equal("12", ExpectStr(rt, rt.GetStr(groups, "month")));
        Assert.Equal("28", ExpectStr(rt, rt.GetStr(groups, "day")));

        JsValue indices = rt.Get(res, Sym.INDICES);
        JsValue idx0 = rt.Get(indices, JsKey.Index(0));
        Assert.Equal(6.0, ExpectNum(rt, rt.Get(idx0, JsKey.Index(0))));
        Assert.Equal(16.0, ExpectNum(rt, rt.Get(idx0, JsKey.Index(1))));
        JsValue grpIdx = rt.Get(indices, Sym.GROUPS);
        JsValue yearIdx = rt.GetStr(grpIdx, "year");
        Assert.Equal(6.0, ExpectNum(rt, rt.Get(yearIdx, JsKey.Index(0))));
        Assert.Equal(10.0, ExpectNum(rt, rt.Get(yearIdx, JsKey.Index(1))));

        // Annex B legacy static properties
        Assert.Equal("Date: 2026-12-28!", ExpectStr(rt, rt.GetStr(rxCtor, "input")));
        Assert.Equal("Date: 2026-12-28!", ExpectStr(rt, rt.GetStr(rxCtor, "$_")));
        Assert.Equal("2026-12-28", ExpectStr(rt, rt.GetStr(rxCtor, "$&")));
        Assert.Equal("2026", ExpectStr(rt, rt.GetStr(rxCtor, "$1")));
        Assert.Equal("12", ExpectStr(rt, rt.GetStr(rxCtor, "$2")));
        Assert.Equal("28", ExpectStr(rt, rt.GetStr(rxCtor, "$3")));
        Assert.Equal("28", ExpectStr(rt, rt.GetStr(rxCtor, "$+")));
        Assert.Equal("Date: ", ExpectStr(rt, rt.GetStr(rxCtor, "$`")));
        Assert.Equal("!", ExpectStr(rt, rt.GetStr(rxCtor, "$'")));

        // Lazy literal + global lastIndex stepping
        JsValue lit = RegExpBuiltins.CreateLiteral(rt, rt.Str("\\d+"), rt.Str("g"));
        Assert.True(rt.Hidden(lit, 2).IsUndefined); // Not compiled yet!
        Assert.Equal(JsValue.True, rt.Invoke(lit, rt.Key("test"), [rt.Str("a12b34")]));
        Assert.Equal(3.0, ExpectNum(rt, rt.Get(lit, Sym.LAST_INDEX)));
        Assert.Equal(JsValue.True, rt.Invoke(lit, rt.Key("test"), [rt.Str("a12b34")]));
        Assert.Equal(6.0, ExpectNum(rt, rt.Get(lit, Sym.LAST_INDEX)));
        Assert.Equal(JsValue.False, rt.Invoke(lit, rt.Key("test"), [rt.Str("a12b34")]));
        Assert.Equal(0.0, ExpectNum(rt, rt.Get(lit, Sym.LAST_INDEX)));
    }

    [Fact]
    public void RegExp_Escape_HotLoop_And_ReDoS_Safety()
    {
        var rt = CreateRuntime();
        JsValue rxCtor = Global(rt, "RegExp");

        // ES2025 RegExp.escape
        JsValue esc = rt.Invoke(rxCtor, rt.Key("escape"), [rt.Str("a+b*(c)?[d]^$")]);
        Assert.Equal("\\x61\\+b\\*\\(c\\)\\?\\[d\\]\\^\\$", ExpectStr(rt, esc));
        ExpectError(rt, rt.Invoke(rxCtor, rt.Key("escape"), [JsValue.Int(123)]), "TypeError");

        // Hot loop benchmark pattern: /^[a-z]+-[0-9]+$/i x 30,000
        JsValue re = RegExpBuiltins.CreateLiteral(rt, rt.Str("^[a-z]+-[0-9]+$"), rt.Str("i"));
        JsKey testKey = rt.Key("test");
        JsValue matchStr = rt.Str("hello-12345");
        JsValue missStr = rt.Str("hello_world");
        int hits = 0;
        for (int i = 0; i < 30_000; i++)
        {
            JsValue r = rt.Invoke(re, testKey, [(i & 1) == 0 ? matchStr : missStr]);
            if (r == JsValue.True) hits++;
        }
        Assert.Equal(15_000, hits);

        // ReDoS safety via Regine's linear engine fallback: (a+)+b against 60 'a's
        JsValue evil = rt.Construct(rxCtor, [rt.Str("(a+)+b"), rt.Str("")]);
        var sw = Stopwatch.StartNew();
        JsValue evilRes = rt.Invoke(evil, testKey, [rt.Str(new string('a', 60) + "!")]);
        sw.Stop();
        Assert.Equal(JsValue.False, evilRes);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"ReDoS pattern took too long: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void RegExp_StringMethods_Match_MatchAll_Search_Replace_ReplaceAll_Split()
    {
        // Also test order independence: RegExpBuiltins installed BEFORE StringsBuiltins!
        var rt = CreateRuntime(regexpFirst: true);
        JsValue rxCtor = Global(rt, "RegExp");

        // match (global & non-global)
        JsValue s = rt.Str("cat bat sat");
        JsValue reG = rt.Construct(rxCtor, [rt.Str("[a-z]at"), rt.Str("g")]);
        JsValue mArr = rt.Invoke(s, rt.Key("match"), [reG]);
        Assert.Equal(3u, rt.ArrayLen(mArr.Ix));
        Assert.Equal("cat", ExpectStr(rt, rt.Get(mArr, JsKey.Index(0))));
        Assert.Equal("bat", ExpectStr(rt, rt.Get(mArr, JsKey.Index(1))));
        Assert.Equal("sat", ExpectStr(rt, rt.Get(mArr, JsKey.Index(2))));

        // matchAll
        JsValue iter = rt.Invoke(rt.Str("a1 b2"), rt.Key("matchAll"), [rt.Construct(rxCtor, [rt.Str("([a-z])(\\d)"), rt.Str("g")])]);
        JsValue step1 = rt.Invoke(iter, Sym.NEXT, []);
        Assert.Equal(JsValue.False, rt.Get(step1, Sym.DONE));
        Assert.Equal("a1", ExpectStr(rt, rt.Get(rt.Get(step1, Sym.VALUE), JsKey.Index(0))));
        Assert.Equal("1", ExpectStr(rt, rt.Get(rt.Get(step1, Sym.VALUE), JsKey.Index(2))));
        JsValue step2 = rt.Invoke(iter, Sym.NEXT, []);
        Assert.Equal("b2", ExpectStr(rt, rt.Get(rt.Get(step2, Sym.VALUE), JsKey.Index(0))));
        JsValue step3 = rt.Invoke(iter, Sym.NEXT, []);
        Assert.Equal(JsValue.True, rt.Get(step3, Sym.DONE));

        // matchAll with non-global RegExp -> TypeError
        JsValue nonG = rt.Construct(rxCtor, [rt.Str("a"), rt.Str("")]);
        ExpectError(rt, rt.Invoke(s, rt.Key("matchAll"), [nonG]), "TypeError");

        // search preserves lastIndex
        rt.Set(reG, Sym.LAST_INDEX, JsValue.Int(5));
        Assert.Equal(0.0, ExpectNum(rt, rt.Invoke(s, rt.Key("search"), [reG])));
        Assert.Equal(5.0, ExpectNum(rt, rt.Get(reG, Sym.LAST_INDEX)));

        // replace with captures, named groups, $&, $`, $', $$
        JsValue repRe = rt.Construct(rxCtor, [rt.Str("(?<first>\\w+) (?<last>\\w+)"), rt.Str("")]);
        JsValue replaced = rt.Invoke(rt.Str("John Doe"), rt.Key("replace"), [repRe, rt.Str("$<last>, $1 ($$)")]);
        Assert.Equal("Doe, John ($)", ExpectStr(rt, replaced));

        // replace with callable replacer
        uint cbMod = rt.AddMod(new NativeMod((r, _, baseReg, argc) =>
        {
            var args = new JsArgs(baseReg, argc);
            string word = r.ToUtf8(r.Arg(args, 0));
            r.Ret = r.Str(word.ToUpperInvariant());
            return true;
        }));
        JsValue cb = rt.NewNative(cbMod, 0, "upper", 1);
        Assert.Equal("CAT BAT SAT", ExpectStr(rt, rt.Invoke(s, rt.Key("replace"), [reG, cb])));

        // replaceAll (plain string & RegExp)
        Assert.Equal("a-b-c", ExpectStr(rt, rt.Invoke(rt.Str("a.b.c"), rt.Key("replaceAll"), [rt.Str("."), rt.Str("-")])));
        ExpectError(rt, rt.Invoke(s, rt.Key("replaceAll"), [nonG, rt.Str("x")]), "TypeError");

        // split (plain string, empty sep, RegExp with capture groups & limit)
        JsValue sp1 = rt.Invoke(rt.Str("a,b,c"), rt.Key("split"), [rt.Str(","), JsValue.Int(2)]);
        Assert.Equal(2u, rt.ArrayLen(sp1.Ix));
        Assert.Equal("a", ExpectStr(rt, rt.Get(sp1, JsKey.Index(0))));
        Assert.Equal("b", ExpectStr(rt, rt.Get(sp1, JsKey.Index(1))));

        JsValue sp2 = rt.Invoke(rt.Str("a1b2c"), rt.Key("split"), [rt.Construct(rxCtor, [rt.Str("(\\d)"), rt.Str("")])]);
        Assert.Equal(5u, rt.ArrayLen(sp2.Ix));
        Assert.Equal("1", ExpectStr(rt, rt.Get(sp2, JsKey.Index(1))));
        Assert.Equal("2", ExpectStr(rt, rt.Get(sp2, JsKey.Index(3))));
    }

    // =========================================================================
    // 2. JSON
    // =========================================================================

    [Fact]
    public void Json_Parse_Stringify_Reviver_Replacer_Space_RawJson_And_Errors()
    {
        var rt = CreateRuntime();
        JsValue json = Global(rt, "JSON");

        // Parse complex JSON with escapes & Unicode
        JsValue parsed = rt.Invoke(json, rt.Key("parse"), [rt.Str("{\"a\":1,\"b\":[true,false,null,\"hi\\n\\u0041\\uD83D\\uDE00\"]}")]);
        Assert.Equal(1.0, ExpectNum(rt, rt.GetStr(parsed, "a")));
        JsValue arr = rt.GetStr(parsed, "b");
        Assert.Equal(4u, rt.ArrayLen(arr.Ix));
        Assert.Equal(JsValue.True, rt.Get(arr, JsKey.Index(0)));
        Assert.Equal(JsValue.Null, rt.Get(arr, JsKey.Index(2)));
        Assert.Equal("hi\nA\U0001F600", ExpectStr(rt, rt.Get(arr, JsKey.Index(3))));

        // Stringify with numeric & string space
        JsValue sPretty = rt.Invoke(json, rt.Key("stringify"), [parsed, JsValue.Undefined, JsValue.Int(2)]);
        string pretty = ExpectStr(rt, sPretty);
        Assert.Contains("\n  \"a\": 1,", pretty);

        // Stringify with array replacer
        JsValue filtered = rt.Invoke(json, rt.Key("stringify"), [parsed, rt.NewArray([rt.Str("a")])]);
        Assert.Equal("{\"a\":1}", ExpectStr(rt, filtered));

        // Parse with reviver + ES2025 context.source
        uint revMod = rt.AddMod(new NativeMod((r, _, baseReg, argc) =>
        {
            var args = new JsArgs(baseReg, argc);
            string k = r.ToUtf8(r.Arg(args, 0));
            JsValue v = r.Arg(args, 1);
            JsValue ctx = r.Arg(args, 2);
            if (k == "drop") { r.Ret = JsValue.Undefined; return true; }
            if (k == "n") { r.Ret = r.Get(ctx, Sym.SOURCE); return true; }
            r.Ret = v;
            return true;
        }));
        JsValue revFn = rt.NewNative(revMod, 0, "rev", 3);
        JsValue revived = rt.Invoke(json, rt.Key("parse"), [rt.Str("{\"n\":1.50,\"drop\":2}"), revFn]);
        Assert.Equal("1.50", ExpectStr(rt, rt.GetStr(revived, "n")));
        Assert.True(rt.GetStr(revived, "drop").IsUndefined);

        // JSON.rawJSON & JSON.isRawJSON
        JsValue raw = rt.Invoke(json, rt.Key("rawJSON"), [rt.Str("12345678901234567890")]);
        Assert.Equal(JsValue.True, rt.Invoke(json, rt.Key("isRawJSON"), [raw]));
        Assert.Equal("12345678901234567890", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [raw])));

        // Circular reference -> TypeError
        JsValue circ = rt.NewObject();
        rt.Define(circ, rt.Key("self"), circ);
        ExpectError(rt, rt.Invoke(json, rt.Key("stringify"), [circ]), "TypeError");

        // BigInt -> TypeError
        JsValue big = rt.NewBigInt(false, [42UL]);
        ExpectError(rt, rt.Invoke(json, rt.Key("stringify"), [big]), "TypeError");

        // Unpaired surrogate escaping
        JsValue lone = rt.StrUtf16([0x0061, 0xD800, 0x0062]);
        Assert.Equal("\"a\\ud800b\"", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [lone])));

        // SyntaxError messages
        JsValue bad = rt.Invoke(json, rt.Key("parse"), [rt.Str("{\"a\": }")]);
        Assert.True(bad.IsEmpty);
        string errMsg = rt.ToUtf8(rt.Get(rt.Exc, Sym.MESSAGE));
        rt.ClearException();
        Assert.Contains("Unexpected token", errMsg);

        // Deep nesting (non-recursive validator + parser)
        string deep = new string('[', 500) + "1" + new string(']', 500);
        JsValue deepRes = rt.Invoke(json, rt.Key("parse"), [rt.Str(deep)]);
        Assert.False(deepRes.IsEmpty);
    }

    // =========================================================================
    // 3. Numbers, Math & BigInt
    // =========================================================================

    [Fact]
    public void Numbers_Static_Global_And_Prototype_Formatting()
    {
        var rt = CreateRuntime();
        JsValue numCtor = Global(rt, "Number");

        // Constructor & conversion
        Assert.Equal(42.0, ExpectNum(rt, rt.Call(numCtor, JsValue.Undefined, [rt.Str("  42 ")])));
        Assert.Equal(0.0, ExpectNum(rt, rt.Call(numCtor, JsValue.Undefined, [])));
        JsValue boxed = rt.Construct(numCtor, [JsValue.Num(3.5)]);
        Assert.Equal(CLASS_NUMBER, rt.ClassOf(boxed));
        Assert.Equal(3.5, ExpectNum(rt, rt.Invoke(boxed, Sym.VALUE_OF, [])));

        // Constants
        Assert.Equal(9007199254740991.0, ExpectNum(rt, rt.GetStr(numCtor, "MAX_SAFE_INTEGER")));
        Assert.Equal(-9007199254740991.0, ExpectNum(rt, rt.GetStr(numCtor, "MIN_SAFE_INTEGER")));
        Assert.Equal(2.220446049250313e-16, ExpectNum(rt, rt.GetStr(numCtor, "EPSILON")));

        // Number.isNaN vs global isNaN, isFinite, isInteger, isSafeInteger
        Assert.Equal(JsValue.False, rt.Invoke(numCtor, rt.Key("isNaN"), [rt.Str("NaN")]));
        Assert.Equal(JsValue.True, rt.Invoke(numCtor, rt.Key("isNaN"), [JsValue.NaN]));
        Assert.Equal(JsValue.True, rt.Call(Global(rt, "isNaN"), JsValue.Undefined, [rt.Str("abc")]));
        Assert.Equal(JsValue.True, rt.Invoke(numCtor, rt.Key("isInteger"), [JsValue.Num(5.0)]));
        Assert.Equal(JsValue.False, rt.Invoke(numCtor, rt.Key("isInteger"), [JsValue.Num(5.1)]));
        Assert.Equal(JsValue.True, rt.Invoke(numCtor, rt.Key("isSafeInteger"), [JsValue.Num(9007199254740991.0)]));
        Assert.Equal(JsValue.False, rt.Invoke(numCtor, rt.Key("isSafeInteger"), [JsValue.Num(9007199254740992.0)]));

        // parseInt & parseFloat
        Assert.Equal(rt.GetStr(numCtor, "parseInt"), Global(rt, "parseInt"));
        Assert.Equal(rt.GetStr(numCtor, "parseFloat"), Global(rt, "parseFloat"));
        Assert.Equal(255.0, ExpectNum(rt, rt.Call(Global(rt, "parseInt"), JsValue.Undefined, [rt.Str("0xff")])));
        Assert.Equal(35.0, ExpectNum(rt, rt.Call(Global(rt, "parseInt"), JsValue.Undefined, [rt.Str("z"), JsValue.Int(36)])));
        Assert.Equal(3.14, ExpectNum(rt, rt.Call(Global(rt, "parseFloat"), JsValue.Undefined, [rt.Str("  3.14px")])));

        // toFixed, toPrecision, toExponential, toString(radix)
        JsKey toFixed = rt.Key("toFixed");
        JsKey toPrec = rt.Key("toPrecision");
        JsKey toExp = rt.Key("toExponential");
        Assert.Equal("1.00", ExpectStr(rt, rt.Invoke(JsValue.Num(1.005), toFixed, [JsValue.Int(2)])));
        Assert.Equal("3", ExpectStr(rt, rt.Invoke(JsValue.Num(2.5), toFixed, [JsValue.Int(0)])));
        Assert.Equal("-3", ExpectStr(rt, rt.Invoke(JsValue.Num(-2.5), toFixed, [JsValue.Int(0)])));
        Assert.Equal("-0.00", ExpectStr(rt, rt.Invoke(JsValue.Num(-0.0000001), toFixed, [JsValue.Int(2)])));
        Assert.Equal("1e+21", ExpectStr(rt, rt.Invoke(JsValue.Num(1e21), toFixed, [JsValue.Int(2)])));
        Assert.Equal("123.5", ExpectStr(rt, rt.Invoke(JsValue.Num(123.456), toPrec, [JsValue.Int(4)])));
        Assert.Equal("10", ExpectStr(rt, rt.Invoke(JsValue.Num(9.99), toPrec, [JsValue.Int(2)])));
        Assert.Equal("1.00e+21", ExpectStr(rt, rt.Invoke(JsValue.Num(1e21), toPrec, [JsValue.Int(3)])));
        Assert.Equal("1.23e+4", ExpectStr(rt, rt.Invoke(JsValue.Num(12345.0), toExp, [JsValue.Int(2)])));
        Assert.Equal("0e+0", ExpectStr(rt, rt.Invoke(JsValue.Int(0), toExp, [])));
        Assert.Equal("ff", ExpectStr(rt, rt.Invoke(JsValue.Int(255), Sym.TO_STRING, [JsValue.Int(16)])));
        ExpectError(rt, rt.Invoke(JsValue.Int(1), Sym.TO_STRING, [JsValue.Int(37)]), "RangeError");
        ExpectError(rt, rt.Invoke(JsValue.Int(1), toFixed, [JsValue.Int(101)]), "RangeError");
    }

    [Fact]
    public void Math_And_BigInt_AllOperations()
    {
        var rt = CreateRuntime();
        JsValue math = Global(rt, "Math");

        Assert.Equal(Math.PI, ExpectNum(rt, rt.GetStr(math, "PI")));
        Assert.Equal(5.0, ExpectNum(rt, rt.Invoke(math, rt.Key("abs"), [JsValue.Int(-5)])));
        Assert.Equal(32.0, ExpectNum(rt, rt.Invoke(math, rt.Key("clz32"), [JsValue.Int(0)])));
        Assert.Equal(31.0, ExpectNum(rt, rt.Invoke(math, rt.Key("clz32"), [JsValue.Int(1)])));
        Assert.Equal(-2.0, ExpectNum(rt, rt.Invoke(math, rt.Key("imul"), [JsValue.UInt(0xFFFF_FFFFUL), JsValue.Int(2)])));
        Assert.Equal(5.0, ExpectNum(rt, rt.Invoke(math, rt.Key("hypot"), [JsValue.Int(3), JsValue.Int(4)])));
        Assert.Equal(double.PositiveInfinity, ExpectNum(rt, rt.Invoke(math, rt.Key("hypot"), [JsValue.Double(double.PositiveInfinity), JsValue.NaN])));

        // Math.round(-0.5) === -0
        JsValue negZeroRound = rt.Invoke(math, rt.Key("round"), [JsValue.Num(-0.5)]);
        Assert.Equal(0x8000_0000_0000_0000UL, negZeroRound.Bits);

        // Math.f16round
        Assert.Equal(1.3369140625, ExpectNum(rt, rt.Invoke(math, rt.Key("f16round"), [JsValue.Num(1.337)])));
        Assert.Equal(double.PositiveInfinity, ExpectNum(rt, rt.Invoke(math, rt.Key("f16round"), [JsValue.Num(70000.0)])));

        // Math.max / Math.min with -0 and +0
        JsValue maxZero = rt.Invoke(math, rt.Key("max"), [JsValue.Num(-0.0), JsValue.Num(0.0)]);
        Assert.Equal(JsValue.Int(0), maxZero);
        JsValue minZero = rt.Invoke(math, rt.Key("min"), [JsValue.Num(0.0), JsValue.Num(-0.0)]);
        Assert.Equal(0x8000_0000_0000_0000UL, minZero.Bits);

        // Math.sumPrecise
        JsValue sumRes = rt.Invoke(math, rt.Key("sumPrecise"), [rt.NewArray([JsValue.Num(1e20), JsValue.Num(0.1), JsValue.Num(-1e20)])]);
        Assert.Equal(0.1, ExpectNum(rt, sumRes));
        JsValue emptySum = rt.Invoke(math, rt.Key("sumPrecise"), [rt.NewArray([])]);
        Assert.Equal(0x8000_0000_0000_0000UL, emptySum.Bits); // -0.0

        // Math.random in [0, 1)
        double rnd = ExpectNum(rt, rt.Invoke(math, rt.Key("random"), []));
        Assert.InRange(rnd, 0.0, 1.0);
        Assert.True(rnd < 1.0);

        // BigInt
        JsValue bigCtor = Global(rt, "BigInt");
        JsValue b1 = rt.Call(bigCtor, JsValue.Undefined, [rt.Str("0x10000000000000000")]);
        Assert.True(b1.IsBigInt);
        Assert.Equal("18446744073709551616", ExpectStr(rt, rt.Invoke(b1, Sym.TO_STRING, [])));
        Assert.Equal("10000000000000000", ExpectStr(rt, rt.Invoke(b1, Sym.TO_STRING, [JsValue.Int(16)])));

        // BigInt.asIntN / BigInt.asUintN
        JsValue b255 = rt.Call(bigCtor, JsValue.Undefined, [JsValue.Int(255)]);
        JsValue signed8 = rt.Invoke(bigCtor, rt.Key("asIntN"), [JsValue.Int(8), b255]);
        Assert.Equal("-1", ExpectStr(rt, rt.Invoke(signed8, Sym.TO_STRING, [])));
        JsValue unsigned8 = rt.Invoke(bigCtor, rt.Key("asUintN"), [JsValue.Int(8), signed8]);
        Assert.Equal("255", ExpectStr(rt, rt.Invoke(unsigned8, Sym.TO_STRING, [])));

        // BigInt errors
        ExpectError(rt, rt.Construct(bigCtor, [JsValue.Int(1)]), "TypeError");
        ExpectError(rt, rt.Call(bigCtor, JsValue.Undefined, [JsValue.Num(1.5)]), "RangeError");
        ExpectError(rt, rt.Call(bigCtor, JsValue.Undefined, [rt.Str("not_a_num")]), "SyntaxError");
    }

    // =========================================================================
    // 4. String
    // =========================================================================

    [Fact]
    public void String_Static_Prototype_Unicode_Normalize_Iterator_And_AnnexB()
    {
        var rt = CreateRuntime();
        JsValue strCtor = Global(rt, "String");

        // String.fromCharCode & String.fromCodePoint
        Assert.Equal("ABC", ExpectStr(rt, rt.Invoke(strCtor, rt.Key("fromCharCode"), [JsValue.Int(65), JsValue.Int(66), JsValue.Int(67)])));
        Assert.Equal("\U0001F600!", ExpectStr(rt, rt.Invoke(strCtor, rt.Key("fromCodePoint"), [JsValue.Int(0x1F600), JsValue.Int(33)])));
        ExpectError(rt, rt.Invoke(strCtor, rt.Key("fromCodePoint"), [JsValue.Int(-1)]), "RangeError");

        // String.raw
        JsValue tmpl = rt.NewObject();
        rt.Define(tmpl, Sym.RAW, rt.NewArray([rt.Str("Hi\\n"), rt.Str("!")]));
        Assert.Equal("Hi\\n42!", ExpectStr(rt, rt.Invoke(strCtor, rt.Key("raw"), [tmpl, JsValue.Int(42)])));

        // Indexing & code points
        JsValue emoji = rt.Str("\U0001F600a");
        Assert.Equal("a", ExpectStr(rt, rt.Invoke(emoji, rt.Key("at"), [JsValue.Int(-1)])));
        Assert.Equal(0x1F600, (int)ExpectNum(rt, rt.Invoke(emoji, rt.Key("codePointAt"), [JsValue.Int(0)])));
        Assert.Equal(0xD83D, (int)ExpectNum(rt, rt.Invoke(emoji, rt.Key("charCodeAt"), [JsValue.Int(0)])));

        // Search methods & RegExp rejection
        JsValue hello = rt.Str("hello world hello");
        Assert.Equal(JsValue.True, rt.Invoke(hello, rt.Key("startsWith"), [rt.Str("hello")]));
        Assert.Equal(JsValue.True, rt.Invoke(hello, rt.Key("endsWith"), [rt.Str("world"), JsValue.Int(11)]));
        Assert.Equal(JsValue.True, rt.Invoke(hello, rt.Key("includes"), [rt.Str("world")]));
        Assert.Equal(6.0, ExpectNum(rt, rt.Invoke(hello, rt.Key("indexOf"), [rt.Str("world")])));
        Assert.Equal(12.0, ExpectNum(rt, rt.Invoke(hello, rt.Key("lastIndexOf"), [rt.Str("hello")])));
        JsValue re = RegExpBuiltins.CreateLiteral(rt, rt.Str("a"), JsValue.EmptyString);
        ExpectError(rt, rt.Invoke(hello, rt.Key("includes"), [re]), "TypeError");

        // padStart, padEnd, repeat (rope doubling), slice, substring, substr
        Assert.Equal("00042", ExpectStr(rt, rt.Invoke(rt.Str("42"), rt.Key("padStart"), [JsValue.Int(5), rt.Str("0")])));
        Assert.Equal("42---", ExpectStr(rt, rt.Invoke(rt.Str("42"), rt.Key("padEnd"), [JsValue.Int(5), rt.Str("-")])));
        Assert.Equal("abababab", ExpectStr(rt, rt.Invoke(rt.Str("ab"), rt.Key("repeat"), [JsValue.Int(4)])));
        Assert.Equal("world", ExpectStr(rt, rt.Invoke(hello, rt.Key("slice"), [JsValue.Int(6), JsValue.Int(11)])));
        Assert.Equal("ell", ExpectStr(rt, rt.Invoke(hello, rt.Key("substring"), [JsValue.Int(4), JsValue.Int(1)])));
        Assert.Equal("wor", ExpectStr(rt, rt.Invoke(hello, rt.Key("substr"), [JsValue.Int(6), JsValue.Int(3)])));

        // Case & trim + aliases
        Assert.Equal("hello", ExpectStr(rt, rt.Invoke(rt.Str("HeLLo"), rt.Key("toLowerCase"), [])));
        Assert.Equal("HELLO", ExpectStr(rt, rt.Invoke(rt.Str("HeLLo"), rt.Key("toUpperCase"), [])));
        Assert.Equal("hi", ExpectStr(rt, rt.Invoke(rt.Str(" \t\nhi\u3000 "), rt.Key("trim"), [])));
        Assert.Equal("hi ", ExpectStr(rt, rt.Invoke(rt.Str(" hi "), rt.Key("trimLeft"), [])));
        Assert.Equal(" hi", ExpectStr(rt, rt.Invoke(rt.Str(" hi "), rt.Key("trimRight"), [])));

        // Normalization (NFC / NFD) & lone surrogate preservation
        JsValue decomposed = rt.Str("e\u0301");
        Assert.Equal("\u00E9", ExpectStr(rt, rt.Invoke(decomposed, rt.Key("normalize"), [rt.Str("NFC")])));
        Assert.Equal("e\u0301", ExpectStr(rt, rt.Invoke(rt.Str("\u00E9"), rt.Key("normalize"), [rt.Str("NFD")])));
        ExpectError(rt, rt.Invoke(decomposed, rt.Key("normalize"), [rt.Str("INVALID")]), "RangeError");

        // isWellFormed / toWellFormed
        JsValue badSurr = rt.StrUtf16([0x0061, 0xD800, 0x0062]);
        Assert.Equal(JsValue.True, rt.Invoke(emoji, rt.Key("isWellFormed"), []));
        Assert.Equal(JsValue.False, rt.Invoke(badSurr, rt.Key("isWellFormed"), []));
        Assert.Equal("a\uFFFDb", ExpectStr(rt, rt.Invoke(badSurr, rt.Key("toWellFormed"), [])));

        // String.prototype[@@iterator] yields full code points
        JsValue it = rt.Invoke(emoji, Sym.AT_ITERATOR, []);
        JsValue s1 = rt.Invoke(it, Sym.NEXT, []);
        Assert.Equal("\U0001F600", ExpectStr(rt, rt.Get(s1, Sym.VALUE)));
        JsValue s2 = rt.Invoke(it, Sym.NEXT, []);
        Assert.Equal("a", ExpectStr(rt, rt.Get(s2, Sym.VALUE)));
        JsValue s3 = rt.Invoke(it, Sym.NEXT, []);
        Assert.Equal(JsValue.True, rt.Get(s3, Sym.DONE));

        // Annex B HTML & global escape/unescape
        Assert.Equal("<a href=\"a&quot;b\">go</a>", ExpectStr(rt, rt.Invoke(rt.Str("go"), rt.Key("link"), [rt.Str("a\"b")])));
        Assert.Equal("<b>x</b>", ExpectStr(rt, rt.Invoke(rt.Str("x"), rt.Key("bold"), [])));
        JsValue escaped = rt.Call(Global(rt, "escape"), JsValue.Undefined, [rt.Str("a b\u1234")]);
        Assert.Equal("a%20b%u1234", ExpectStr(rt, escaped));
        Assert.Equal("a b\u1234", ExpectStr(rt, rt.Call(Global(rt, "unescape"), JsValue.Undefined, [escaped])));
    }

    // =========================================================================
    // 5. Date
    // =========================================================================

    [Fact]
    public void Date_Parse_UTC_ISO_Getters_Setters_ToJson_And_ToPrimitive()
    {
        var rt = CreateRuntime();
        JsValue dateCtor = Global(rt, "Date");

        // Date.now
        double now = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("now"), []));
        Assert.True(now > 1_700_000_000_000.0);

        // Date.UTC & Date.parse
        double utcMs = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("UTC"), [
            JsValue.Int(2026), JsValue.Int(11), JsValue.Int(28),
            JsValue.Int(14), JsValue.Int(30), JsValue.Int(45), JsValue.Int(123)
        ]));
        double parsedIso = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("2026-12-28T14:30:45.123Z")]));
        Assert.Equal(utcMs, parsedIso);

        // Date.parse with timezone offset & RFC string
        double parsedOff = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("2026-12-28T16:30:45.123+02:00")]));
        Assert.Equal(utcMs, parsedOff);
        double parsedRfc = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("Mon, 28 Dec 2026 14:30:45 GMT")]));
        Assert.Equal(utcMs - 123.0, parsedRfc);

        // new Date(iso) -> getters & formatting
        JsValue d = rt.Construct(dateCtor, [rt.Str("2026-12-28T14:30:45.123Z")]);
        Assert.Equal(utcMs, ExpectNum(rt, rt.Invoke(d, rt.Key("getTime"), [])));
        Assert.Equal(2026.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCFullYear"), [])));
        Assert.Equal(11.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCMonth"), [])));
        Assert.Equal(28.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCDate"), [])));
        Assert.Equal(1.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCDay"), []))); // Monday = 1
        Assert.Equal(14.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCHours"), [])));
        Assert.Equal(30.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCMinutes"), [])));
        Assert.Equal(45.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCSeconds"), [])));
        Assert.Equal(123.0, ExpectNum(rt, rt.Invoke(d, rt.Key("getUTCMilliseconds"), [])));
        Assert.Equal("2026-12-28T14:30:45.123Z", ExpectStr(rt, rt.Invoke(d, rt.Key("toISOString"), [])));
        Assert.Equal("Mon, 28 Dec 2026 14:30:45 GMT", ExpectStr(rt, rt.Invoke(d, rt.Key("toUTCString"), [])));
        Assert.Equal("2026-12-28T14:30:45.123Z", ExpectStr(rt, rt.Invoke(d, Sym.TO_JSON, [])));
        Assert.Equal("\"2026-12-28T14:30:45.123Z\"", ExpectStr(rt, rt.Invoke(Global(rt, "JSON"), rt.Key("stringify"), [d])));
        Assert.Equal(rt.GetStr(rt.Proto(P_DATE), "toUTCString"), rt.GetStr(rt.Proto(P_DATE), "toGMTString"));

        // Setters & negative/extended years
        rt.Invoke(d, rt.Key("setUTCFullYear"), [JsValue.Int(2030), JsValue.Int(0), JsValue.Int(15)]);
        Assert.Equal("2030-01-15T14:30:45.123Z", ExpectStr(rt, rt.Invoke(d, rt.Key("toISOString"), [])));

        JsValue ancient = rt.Construct(dateCtor, [rt.Str("-000001-01-01T00:00:00.000Z")]);
        Assert.Equal("-000001-01-01T00:00:00.000Z", ExpectStr(rt, rt.Invoke(ancient, rt.Key("toISOString"), [])));

        // Invalid Date behavior + repair with setUTCFullYear
        JsValue inv = rt.Construct(dateCtor, [JsValue.NaN]);
        Assert.True(double.IsNaN(ExpectNum(rt, rt.Invoke(inv, rt.Key("getTime"), []))));
        Assert.Equal("Invalid Date", ExpectStr(rt, rt.Invoke(inv, Sym.TO_STRING, [])));
        Assert.Equal(JsValue.Null, rt.Invoke(inv, Sym.TO_JSON, []));
        ExpectError(rt, rt.Invoke(inv, rt.Key("toISOString"), []), "RangeError");
        rt.Invoke(inv, rt.Key("setUTCFullYear"), [JsValue.Int(2025)]);
        Assert.Equal("2025-01-01T00:00:00.000Z", ExpectStr(rt, rt.Invoke(inv, rt.Key("toISOString"), [])));

        // @@toPrimitive
        Assert.Equal(utcMs, ExpectNum(rt, rt.Invoke(rt.Construct(dateCtor, [JsValue.Num(utcMs)]), Sym.AT_TO_PRIMITIVE, [rt.Str("number")])));
        Assert.True(rt.Invoke(d, Sym.AT_TO_PRIMITIVE, [rt.Str("default")]).IsString);
        ExpectError(rt, rt.Invoke(d, Sym.AT_TO_PRIMITIVE, [rt.Str("bogus")]), "TypeError");

        // Date() without new returns a string
        Assert.True(rt.Call(dateCtor, JsValue.Undefined, []).IsString);
    }

    [Fact]
    public void RegExp_EdgeCases_Sticky_Unicode_UnicodeSets_DuplicateNamedGroups_Generic()
    {
        var rt = CreateRuntime();
        JsValue rxCtor = Global(rt, "RegExp");

        // Sticky (/y)
        JsValue reY = rt.Construct(rxCtor, [rt.Str("foo"), rt.Str("y")]);
        rt.Set(reY, Sym.LAST_INDEX, JsValue.Int(1));
        Assert.Equal(JsValue.False, rt.Invoke(reY, rt.Key("test"), [rt.Str("foo")]));
        Assert.Equal(0.0, ExpectNum(rt, rt.Get(reY, Sym.LAST_INDEX)));
        rt.Set(reY, Sym.LAST_INDEX, JsValue.Int(3));
        Assert.Equal(JsValue.True, rt.Invoke(reY, rt.Key("test"), [rt.Str("barfoo")]));
        Assert.Equal(6.0, ExpectNum(rt, rt.Get(reY, Sym.LAST_INDEX)));

        // Unicode (/u) zero-length match does NOT split surrogate pairs
        JsValue astral = rt.Str("\U0001F600a");
        JsValue emptyU = rt.Construct(rxCtor, [rt.Str(""), rt.Str("gu")]);
        JsValue mU = rt.Invoke(astral, rt.Key("match"), [emptyU]);
        Assert.Equal(3u, rt.ArrayLen(mU.Ix)); // before emoji, after emoji (before 'a'), after 'a'

        // UnicodeSets (/v) set subtraction
        JsValue reV = rt.Construct(rxCtor, [rt.Str("^[[\\p{ASCII}]--[0-9]]+$"), rt.Str("v")]);
        Assert.Equal(JsValue.True, rt.Invoke(reV, rt.Key("test"), [rt.Str("abc!")]));
        Assert.Equal(JsValue.False, rt.Invoke(reV, rt.Key("test"), [rt.Str("abc5")]));

        // Multiline (/m) and DotAll (/s)
        JsValue reMS = rt.Construct(rxCtor, [rt.Str("^a.b$"), rt.Str("ms")]);
        Assert.Equal(JsValue.True, rt.Invoke(reMS, rt.Key("test"), [rt.Str("x\na\nb\ny")]));

        // ES2025 duplicate named capture groups
        JsValue dupNamed = rt.Construct(rxCtor, [rt.Str("(?<x>a)|(?<x>b)"), rt.Str("")]);
        JsValue mDup = rt.Invoke(dupNamed, Sym.EXEC, [rt.Str("b")]);
        Assert.Equal("b", ExpectStr(rt, rt.GetStr(rt.Get(mDup, Sym.GROUPS), "x")));

        // Generic RegExp.prototype.flags and toString on plain object
        JsValue fake = rt.NewObject();
        rt.Define(fake, Sym.SOURCE, rt.Str("hello"));
        rt.Define(fake, Sym.GLOBAL, JsValue.Int(1));
        rt.Define(fake, Sym.STICKY, JsValue.True);
        JsValue flagsGetter = rt.GetOwn(rt.Proto(P_REGEXP).Ix, Sym.FLAGS, out Desc? fd) ? fd!.Value.Get : JsValue.Undefined;
        Assert.Equal("gy", ExpectStr(rt, rt.Call(flagsGetter, fake, [])));
        JsValue toStrFn = rt.Get(rt.Proto(P_REGEXP), Sym.TO_STRING);
        rt.Define(fake, Sym.FLAGS, rt.Str("gy"));
        Assert.Equal("/hello/gy", ExpectStr(rt, rt.Call(toStrFn, fake, [])));

        // source escaping for line terminators & slash inside character class
        JsValue reClass = rt.Construct(rxCtor, [rt.Str("[a/b]\n\r\u2028\u2029"), rt.Str("")]);
        Assert.Equal("[a/b]\\n\\r\\u2028\\u2029", ExpectStr(rt, rt.Get(reClass, Sym.SOURCE)));

        // compile(re, flags) -> TypeError
        ExpectError(rt, rt.Invoke(reY, rt.Key("compile"), [reMS, rt.Str("g")]), "TypeError");

        // RegExp.escape edge cases
        Assert.Equal("\\x30abc", ExpectStr(rt, rt.Invoke(rxCtor, rt.Key("escape"), [rt.Str("0abc")])));
        Assert.Equal("\\t\\n\\r\\u2028\\u3000", ExpectStr(rt, rt.Invoke(rxCtor, rt.Key("escape"), [rt.Str("\t\n\r\u2028\u3000")])));
        Assert.Equal("\\ud800", ExpectStr(rt, rt.Invoke(rxCtor, rt.Key("escape"), [rt.StrUtf16([0xD800])])));
        Assert.Equal("\U0001F600", ExpectStr(rt, rt.Invoke(rxCtor, rt.Key("escape"), [rt.Str("\U0001F600")])));

        // RegExp.input setter
        Assert.True(rt.SetStr(rxCtor, "input", JsValue.Int(999)));
        Assert.Equal("999", ExpectStr(rt, rt.GetStr(rxCtor, "$_")));
    }

    [Fact]
    public void Json_Numbers_String_Date_EdgeCases()
    {
        var rt = CreateRuntime();
        JsValue json = Global(rt, "JSON");

        // JSON edge cases: undefined/NaN/Infinity/boxed/toJSON/__proto__/invalid inputs
        Assert.True(rt.Invoke(json, rt.Key("stringify"), [JsValue.Undefined]).IsUndefined);
        Assert.Equal("[1,null,null,0]", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [
            rt.NewArray([JsValue.Int(1), JsValue.Undefined, JsValue.NaN, JsValue.Num(-0.0)])
        ])));
        JsValue boxedStr = rt.Construct(Global(rt, "String"), [rt.Str("ok")]);
        Assert.Equal("\"ok\"", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [boxedStr])));
        JsValue spaceObj = rt.NewObject();
        rt.Define(spaceObj, rt.Key("a"), JsValue.Int(1));
        Assert.Equal("{\n0123456789\"a\": 1\n}", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [spaceObj, JsValue.Undefined, rt.Str("0123456789ABCDEF")])));
        Assert.Equal("{\"a\":1}", ExpectStr(rt, rt.Invoke(json, rt.Key("stringify"), [spaceObj, JsValue.Undefined, JsValue.Int(-5)])));

        // __proto__ creates own data property in JSON.parse
        JsValue protoObj = rt.Invoke(json, rt.Key("parse"), [rt.Str("{\"__proto__\":{\"x\":7}}")]);
        Assert.True(rt.GetOwn(protoObj.Ix, Sym.PROTO, out Desc? pd) && pd.HasValue);
        Assert.Equal(7.0, ExpectNum(rt, rt.GetStr(pd!.Value.Value, "x")));

        // JSON.parse invalid forms & JSON.rawJSON restrictions
        ExpectError(rt, rt.Invoke(json, rt.Key("parse"), [rt.Str("")]), "SyntaxError");
        ExpectError(rt, rt.Invoke(json, rt.Key("parse"), [rt.Str("[1,]")]), "SyntaxError");
        ExpectError(rt, rt.Invoke(json, rt.Key("parse"), [rt.Str("01")]), "SyntaxError");
        ExpectError(rt, rt.Invoke(json, rt.Key("rawJSON"), [rt.Str("{}")]), "SyntaxError");
        ExpectError(rt, rt.Invoke(json, rt.Key("rawJSON"), [rt.Str(" 1 ")]), "SyntaxError");

        // Number / Math / BigInt edge cases
        Assert.Equal("0.00", ExpectStr(rt, rt.Invoke(JsValue.Num(-0.0), rt.Key("toFixed"), [JsValue.Int(2)])));
        Assert.Equal("NaN", ExpectStr(rt, rt.Invoke(JsValue.NaN, rt.Key("toExponential"), [JsValue.Int(101)])));
        Assert.Equal("NaN", ExpectStr(rt, rt.Invoke(JsValue.NaN, rt.Key("toPrecision"), [JsValue.Int(0)])));
        Assert.Equal("0.1", ExpectStr(rt, rt.Invoke(JsValue.Num(0.5), Sym.TO_STRING, [JsValue.Int(2)])));
        Assert.Equal(-16.0, ExpectNum(rt, rt.Call(Global(rt, "parseInt"), JsValue.Undefined, [rt.Str("  -0x10")])));
        Assert.Equal(8.0, ExpectNum(rt, rt.Call(Global(rt, "parseInt"), JsValue.Undefined, [rt.Str("08")])));

        JsValue math = Global(rt, "Math");
        Assert.Equal(0x8000_0000_0000_0000UL, rt.Invoke(math, rt.Key("expm1"), [JsValue.Num(-0.0)]).Bits);
        Assert.Equal(0x8000_0000_0000_0000UL, rt.Invoke(math, rt.Key("log1p"), [JsValue.Num(-0.0)]).Bits);
        Assert.True(Math.Abs(ExpectNum(rt, rt.Invoke(math, rt.Key("expm1"), [JsValue.Num(1e-10)])) - 1e-10) < 1e-20);
        Assert.True(Math.Abs(ExpectNum(rt, rt.Invoke(math, rt.Key("log1p"), [JsValue.Num(1e-10)])) - 1e-10) < 1e-20);
        Assert.True(double.IsNaN(ExpectNum(rt, rt.Invoke(math, rt.Key("pow"), [JsValue.Int(1), JsValue.Double(double.PositiveInfinity)]))));
        Assert.True(double.IsNaN(ExpectNum(rt, rt.Invoke(math, rt.Key("sumPrecise"), [rt.NewArray([JsValue.Double(double.PositiveInfinity), JsValue.Double(double.NegativeInfinity)])]))));
        ExpectError(rt, rt.Invoke(math, rt.Key("sumPrecise"), [rt.NewArray([JsValue.Int(1), rt.Str("2")])]), "TypeError");

        JsValue bigCtor = Global(rt, "BigInt");
        Assert.Equal("0", ExpectStr(rt, rt.Invoke(rt.Call(bigCtor, JsValue.Undefined, [rt.Str("")]), Sym.TO_STRING, [])));
        Assert.Equal("-42", ExpectStr(rt, rt.Invoke(rt.Call(bigCtor, JsValue.Undefined, [rt.Str("  -42  ")]), Sym.TO_STRING, [])));
        ExpectError(rt, rt.Call(bigCtor, JsValue.Undefined, [rt.Str("-0x1")]), "SyntaxError");

        // String edge cases: Symbol description, ropes, normalize with lone surrogates, pad/repeat/substr/substring
        JsValue sym = rt.NewSymbol(rt.Str("mySym"));
        Assert.Equal("Symbol(mySym)", ExpectStr(rt, rt.Call(Global(rt, "String"), JsValue.Undefined, [sym])));
        JsValue rope = rt.Invoke(rt.Str("abcdefghij"), rt.Key("repeat"), [JsValue.Int(40)]); // > 256 chars rope
        Assert.Equal(400u, rt.StrLen(rope));
        Assert.Equal(390.0, ExpectNum(rt, rt.Invoke(rope, rt.Key("lastIndexOf"), [rt.Str("abcdefghij")])));
        Assert.Equal("121a", ExpectStr(rt, rt.Invoke(rt.Str("a"), rt.Key("padStart"), [JsValue.Int(4), rt.Str("12")])));
        Assert.Equal("a", ExpectStr(rt, rt.Invoke(rt.Str("a"), rt.Key("padStart"), [JsValue.Int(4), JsValue.EmptyString])));
        Assert.Equal("de", ExpectStr(rt, rt.Invoke(rt.Str("abcdef"), rt.Key("substr"), [JsValue.Int(-3), JsValue.Int(2)])));
        Assert.Equal("", ExpectStr(rt, rt.Invoke(rt.Str("abcdef"), rt.Key("substr"), [JsValue.Int(1), JsValue.Int(-2)])));
        Assert.Equal("ab", ExpectStr(rt, rt.Invoke(rt.Str("abc"), rt.Key("substring"), [JsValue.Int(-5), JsValue.Int(2)])));

        // Normalize preserving lone surrogates around NFD -> NFC
        JsValue loneNorm = rt.StrUtf16([0xD800, 'e', 0x0301, 0xDC00]);
        JsValue normOut = rt.Invoke(loneNorm, rt.Key("normalize"), [rt.Str("NFC")]);
        Chars nc = rt.CharsOf(normOut);
        Assert.Equal(3u, nc.Len);
        Assert.Equal(0xD800u, rt.UnitAt(nc, 0));
        Assert.Equal(0x00E9u, rt.UnitAt(nc, 1));
        Assert.Equal(0xDC00u, rt.UnitAt(nc, 2));

        // Date edge cases: date-only UTC, 24:00:00, -000000 invalid, legacy US AM/PM, 2-digit year UTC
        JsValue dateCtor = Global(rt, "Date");
        Assert.Equal(0.0, ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("1970-01-01")])));
        Assert.Equal(86_400_000.0, ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("1970-01-01T24:00:00.000Z")])));
        Assert.True(double.IsNaN(ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("1970-01-01T24:00:00.001Z")]))));
        Assert.True(double.IsNaN(ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("-000000-01-01")]))));
        double usTime = ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("parse"), [rt.Str("12/28/2026 2:30:00 PM UTC")]));
        Assert.Equal(ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("UTC"), [JsValue.Int(2026), JsValue.Int(11), JsValue.Int(28), JsValue.Int(14), JsValue.Int(30)])), usTime);
        Assert.Equal(ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("UTC"), [JsValue.Int(1999), JsValue.Int(0), JsValue.Int(1)])),
            ExpectNum(rt, rt.Invoke(dateCtor, rt.Key("UTC"), [JsValue.Int(99), JsValue.Int(0), JsValue.Int(1)])));
    }
}
