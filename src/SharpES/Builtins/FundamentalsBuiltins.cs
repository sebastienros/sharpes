using System.Runtime.CompilerServices;
using System.Text;
using SharpES.Ast;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Fundamental built-ins: Object, Function, Boolean, Symbol, Error + 8 subclasses,
/// eval, URI functions (encodeURI/decodeURI/encodeURIComponent/decodeURIComponent/escape/unescape),
/// DisposableStack, AsyncDisposableStack, and Annex B Object.prototype accessors.
/// Direct port of blood-browser builtins.blood, lib_fundamentals.blood, lib_error.blood,
/// lib_uri.blood, string_escape.blood, lib_disposable.blood, and bigint_native.blood (Symbol).
/// </summary>
public static class FundamentalsBuiltins
{
    private static readonly string[] ErrorNames =
    [
        "Error", "TypeError", "RangeError", "SyntaxError", "ReferenceError",
        "EvalError", "URIError", "AggregateError", "SuppressedError"
    ];

    private const string HexUpper = "0123456789ABCDEF";

    public static void Install(JsRuntime rt)
    {
        InstallErrors(rt);
        InstallCoreFundamentals(rt);
        InstallLegacyFundamentals(rt);
        InstallSymbol(rt);
        InstallUriFunctions(rt);
        InstallEscape(rt);
        InstallDisposable(rt);

        rt.SuppressDisposalHook = SuppressDisposal;
        rt.StackTextHook = StackText;
    }

    // ============================================================================================
    // Error + 8 Subclasses & Stack Formatting (lib_error.blood + realm.blood)
    // ============================================================================================

    private static void InstallErrors(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(ErrorDispatch));
        for (int i = 0; i < ErrorNames.Length; i++)
        {
            uint which = P_ERROR + (uint)i;
            JsValue p = rt.Proto(which);
            JsValue name = rt.Str(ErrorNames[i]);
            rt.DefineFlags(p, Sym.NAME, name, HIDDEN);
            rt.DefineFlags(p, Sym.MESSAGE, JsValue.EmptyString, HIDDEN);
            uint arity = i == 7 ? 2u : i == 8 ? 3u : 1u;
            JsValue f = rt.NewCtor(m, which, ErrorNames[i], arity, p);
            if (i == 0)
                InstallErrorExtras(rt, m, f);
            else
                rt.ChangeProto(f.Ix, rt.Proto(F_STACK_ERROR).Ix);
            rt.DefineGlobal(ErrorNames[i], f);
        }
    }

    internal static void InstallErrorExtras(JsRuntime rt, uint m, JsValue f)
    {
        rt.SetIntrinsic(F_STACK_ERROR, f);
        rt.Install(rt.Proto(P_ERROR), m,
        [
            new Def("stack", 102, 0, DefKind.Getter),
            new Def("stack", 103, 0, DefKind.Setter)
        ]);
        rt.Install(f, m,
        [
            new Def("captureStackTrace", 100, 2),
            new Def("isError", 101, 1)
        ]);
        rt.DefineFlags(f, rt.Key("stackTraceLimit"), JsValue.Int(10), HIDDEN);
    }

    private static bool ErrorDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = ErrorBuiltin(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    internal static JsValue ErrorBuiltin(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue first = rt.Arg(a, 0);
        if (id >= 102)
        {
            JsValue o = rt.This(a);
            if (!o.IsObject) return rt.TypeErrorVal("Invalid stack receiver");
            if (id == 102) return rt.ClassOf(o) == CLASS_ERROR ? rt.Hidden(o, 0) : JsValue.Undefined;
            if (!rt.Proto(F_STACK_SET).IsUndefined)
            {
                if (rt.ClassOf(o) == CLASS_ERROR) rt.SetHidden(o, 0, first);
                return JsValue.Undefined;
            }
            if (!first.IsString) return rt.TypeErrorVal("Stack must be a string");
            if (o == rt.Proto(P_ERROR)) return rt.TypeErrorVal("Read-only property");
            if (!rt.GetOwn(o.Ix, Sym.STACK, out Desc? own)) return JsValue.Empty;
            if (own.HasValue)
            {
                if (!rt.Set(o, Sym.STACK, first)) return JsValue.Empty;
            }
            else
            {
                if (!rt.Create(o, Sym.STACK, first)) return JsValue.Empty;
            }
            return JsValue.Undefined;
        }
        if (id == 101)
            return JsValue.Bool(rt.ClassOf(first) == CLASS_ERROR);
        if (id == 100)
        {
            if (!first.IsObject) return rt.TypeErrorVal("Invalid stack trace target");
            JsValue stack = StackText(rt, first, rt.Arg(a, 1));
            if (!rt.DefineOwn(first.Ix, Sym.STACK, Desc.Data(stack, HIDDEN), out bool ok)) return JsValue.Empty;
            if (!ok) return rt.TypeErrorVal("Cannot install stack");
            return JsValue.Undefined;
        }

        JsValue p = rt.ProtoFromNewTarget(id);
        if (p.IsEmpty) return JsValue.Empty;
        JsValue e = rt.NewObjectWith(p, CLASS_ERROR, 1);
        uint offset = id == P_SUPPRESSED_ERROR ? 2u : id == P_AGGREGATE_ERROR ? 1u : 0u;
        JsValue msg = rt.Arg(a, offset);
        if (!msg.IsUndefined)
        {
            JsValue s = rt.ToString(msg);
            if (s.IsEmpty) return JsValue.Empty;
            rt.DefineFlags(e, Sym.MESSAGE, s, HIDDEN);
        }
        if (id == P_SUPPRESSED_ERROR)
        {
            rt.DefineFlags(e, Sym.ERROR, first, HIDDEN);
            rt.DefineFlags(e, Sym.SUPPRESSED, rt.Arg(a, 1), HIDDEN);
        }
        else
        {
            JsValue options = rt.Arg(a, offset + 1);
            if (options.IsObject)
            {
                if (!rt.Has(options, Sym.CAUSE, out bool hasCause)) return JsValue.Empty;
                if (hasCause)
                {
                    JsValue cause = rt.Get(options, Sym.CAUSE);
                    if (cause.IsEmpty) return JsValue.Empty;
                    rt.DefineFlags(e, Sym.CAUSE, cause, HIDDEN);
                }
            }
            if (id == P_AGGREGATE_ERROR)
            {
                if (!IterateToVec(rt, first, out ArenaVec<JsValue> errors)) return JsValue.Empty;
                JsValue list = rt.NewArray(errors.AsReadOnlySpan());
                rt.DefineFlags(e, Sym.ERRORS, list, HIDDEN);
            }
        }
        rt.SetHidden(e, 0, StackText(rt, e, JsValue.Undefined));
        rt.Made = e;
        rt.MadeAt = (ulong)rt.Frames.Count;
        return e;
    }

    /// <summary>Read own/inherited data property without invoking getters or proxy traps.</summary>
    internal static JsValue StackData(JsRuntime rt, JsValue o, JsKey k)
    {
        JsValue obj = o;
        for (int i = 0; i < 32; i++)
        {
            if (!obj.IsObject || rt.ClassOf(obj) == CLASS_PROXY) break;
            Desc? d = rt.OrdinaryGetOwn(obj.Ix, k);
            if (d.HasValue) return d.Value.Value;
            uint parent = rt.Shapes.Items[(int)rt.ShapeOf(obj.Ix)].Proto;
            if (parent == 0) break;
            obj = JsValue.Object(parent);
        }
        return JsValue.Undefined;
    }

    internal static string ErrorSummary(JsRuntime rt, JsValue e)
    {
        JsValue name = StackData(rt, e, Sym.NAME);
        JsValue msg = StackData(rt, e, Sym.MESSAGE);
        string text = name.IsString ? rt.ToUtf8(name) : "Error";
        if (msg.IsString && rt.StrLen(msg) != 0)
        {
            if (text.Length != 0) text += ": ";
            text += rt.ToUtf8(msg);
        }
        return text;
    }

    private static uint StackPosition(JsRuntime rt, in Frame f, in FuncInfo info)
    {
        int lo = 0;
        int hi = rt.CallPositions.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            var pair = rt.CallPositions.Items[mid];
            if (pair.Pc == f.Pc) return pair.Pos;
            if (pair.Pc < f.Pc) lo = mid + 1;
            else hi = mid;
        }
        Unit u = rt.Units[(int)info.Unit];
        return info.Index < (uint)u.Tree.Funcs.Count ? u.Tree.Funcs.Items[(int)info.Index].From : 0u;
    }

    private static ArenaVec<uint> LineStarts(ReadOnlySpan<byte> bytes)
    {
        var starts = new ArenaVec<uint>(16);
        starts.Push(0);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            if (c == '\n' || (c == '\r' && (i + 1 == bytes.Length || bytes[i + 1] != '\n')))
                starts.Push((uint)(i + 1));
            else if (c == 0xE2 && i + 2 < bytes.Length && bytes[i + 1] == 0x80 && (bytes[i + 2] == 0xA8 || bytes[i + 2] == 0xA9))
                starts.Push((uint)(i + 3));
        }
        return starts;
    }

    private static ulong Utf16Span(ReadOnlySpan<byte> bytes)
    {
        ulong count = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            if (c < 128 || c >= 192)
                count += c >= 240 ? 2UL : 1UL;
        }
        return count;
    }

    private static ulong Utf16Offset(ref ArenaVec<uint> columns, ReadOnlySpan<byte> bytes, int end)
    {
        int block = end / 1024;
        if (columns.Count == 0) columns.Push(0);
        while (columns.Count <= block)
        {
            int i = columns.Count - 1;
            ulong span = Utf16Span(bytes.Slice(i * 1024, 1024));
            columns.Push(columns.Items[i] + (uint)span);
        }
        return columns.Items[block] + Utf16Span(bytes.Slice(block * 1024, end - block * 1024));
    }

    private static (string File, uint Line, uint Col) SourceLocation(Unit u, uint pos)
    {
        ReadOnlySpan<byte> bytes = u.Tree.Text();
        if (u.Lines.Count == 0) u.Lines = LineStarts(bytes);
        int lo = 0;
        int hi = u.Lines.Count;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (u.Lines.Items[mid] <= pos) lo = mid;
            else hi = mid;
        }
        int end = Math.Min(bytes.Length, (int)pos);
        int start = (int)u.Lines.Items[lo];
        ulong col;
        if (end - start <= 1024)
            col = 1 + Utf16Span(bytes.Slice(start, Math.Max(0, end - start)));
        else
            col = 1 + Utf16Offset(ref u.Columns, bytes, end) - Utf16Offset(ref u.Columns, bytes, start);
        string file = (!string.IsNullOrEmpty(u.Origin) && (u.Name == "<eval>" || u.Name == "<Function>"))
            ? $"{u.Origin}, <anonymous>"
            : string.IsNullOrEmpty(u.Name) ? "<anonymous>" : u.Name;
        if (lo == 0) col += u.Column;
        return (file, (uint)(lo + 1) + u.Row, (uint)Math.Min(col, 0xFFFF_FFFFUL));
    }

    private static string ReceiverName(JsRuntime rt, in Frame frame, in FuncInfo info)
    {
        if (info.Kind == FuncKind.Arrow || info.Index == 0 || (frame.Flags & FRAME_CONSTRUCT) != 0) return "";
        if ((int)(frame.Base + 2) >= rt.Stack.Count) return "";
        JsValue thisVal = rt.Stack.Items[(int)(frame.Base + 2)];
        if (!thisVal.IsObject || thisVal == rt.Global() || rt.ClassOf(thisVal) == CLASS_GLOBAL || rt.ClassOf(thisVal) == CLASS_PROXY) return "";
        if (rt.IsCallable(thisVal))
        {
            JsValue own = StackData(rt, thisVal, Sym.NAME);
            return own.IsString && rt.StrLen(own) != 0 ? rt.ToUtf8(own) : "Function";
        }
        JsValue o = thisVal;
        for (int i = 0; i < 64; i++)
        {
            JsValue c = StackData(rt, o, Sym.CONSTRUCTOR);
            if (c.IsObject)
            {
                JsValue n = StackData(rt, c, Sym.NAME);
                if (n.IsString && rt.StrLen(n) != 0) return rt.ToUtf8(n);
            }
            uint parent = rt.Shapes.Items[(int)rt.ShapeOf(o.Ix)].Proto;
            if (parent == 0) break;
            o = JsValue.Object(parent);
            if (rt.ClassOf(o) == CLASS_PROXY) break;
        }
        return "Object";
    }

    internal static JsValue StackText(JsRuntime rt, JsValue e, JsValue skip)
    {
        var sb = new StringBuilder(128);
        sb.Append(ErrorSummary(rt, e));
        JsValue stackErr = rt.Proto(F_STACK_ERROR);
        uint left = 10;
        if (stackErr.IsObject)
        {
            JsValue limit = StackData(rt, stackErr, rt.Key("stackTraceLimit"));
            if (limit.IsNumber)
            {
                double d = limit.AsNum;
                left = d <= 0.0 || double.IsNaN(d) ? 0u : (uint)Math.Min(d, 256.0);
            }
        }
        bool skipping = rt.IsCallable(skip);
        for (int i = rt.Frames.Count - 1; i >= 0; i--)
        {
            if (left == 0 || sb.Length > 1_048_576) break;
            ref Frame frame = ref rt.Frames.Items[i];
            JsValue func = (int)(frame.Base + 3) < rt.Stack.Count ? rt.Stack.Items[(int)(frame.Base + 3)] : JsValue.Undefined;
            if (skipping)
            {
                if (func == skip) skipping = false;
                continue;
            }
            if (frame.Func >= (uint)rt.Funcs.Count) continue;
            ref FuncInfo info = ref rt.Funcs.Items[(int)frame.Func];
            if (info.Unit >= (uint)rt.Units.Count) continue;
            Unit u = rt.Units[(int)info.Unit];
            uint pos = StackPosition(rt, in frame, in info);
            var (file, line, col) = SourceLocation(u, pos);
            string loc = $"{file}:{line}:{col}";
            JsValue label = rt.ClassOf(func) == CLASS_FUNCTION ? rt.Hidden(func, 4) : JsValue.Undefined;
            sb.Append("\n    at ");
            string name = label.IsString ? rt.ToUtf8(label) : "";
            if ((name == "" || name == "anonymous") && !string.IsNullOrEmpty(u.Origin)) name = "eval";
            string owner = ReceiverName(rt, in frame, in info);
            if (owner.Length != 0)
                name = name.Length == 0 ? $"{owner}.<anonymous>" : name.StartsWith(owner, StringComparison.Ordinal) ? name : $"{owner}.{name}";
            if ((frame.Flags & FRAME_CONSTRUCT) != 0)
            {
                sb.Append("new ");
                if (name.Length == 0) name = "<anonymous>";
            }
            if (name.Length != 0) sb.Append(name).Append(" (").Append(loc).Append(')');
            else sb.Append(loc);
            left--;
        }
        return rt.Str(sb.ToString());
    }

    // ============================================================================================
    // Object, Function, Boolean, Error.prototype.toString, eval (builtins.blood)
    // ============================================================================================

    private static void InstallCoreFundamentals(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(BuiltinDispatch));
        JsValue obj = rt.Proto(P_OBJECT);
        JsValue ctor = rt.NewCtor(m, 0, "Object", 1, obj);
        rt.DefineGlobal("Object", ctor);
        rt.Install(obj, m,
        [
            new Def("valueOf", 1),
            new Def("toString", 2),
            new Def("hasOwnProperty", 3, 1),
            new Def("propertyIsEnumerable", 4, 1),
            new Def("isPrototypeOf", 5, 1),
            new Def("toLocaleString", 6),
            new Def("__proto__", 7, 0, DefKind.Getter),
            new Def("__proto__", 8, 0, DefKind.Setter)
        ]);
        JsValue valueOf = rt.Get(obj, Sym.VALUE_OF);
        rt.SetIntrinsic(F_OBJECT_VALUE_OF, valueOf.IsEmpty ? JsValue.Undefined : valueOf);
        rt.Install(ctor, m,
        [
            new Def("is", 10, 2),
            new Def("hasOwn", 11, 2),
            new Def("getPrototypeOf", 12, 1),
            new Def("setPrototypeOf", 13, 2),
            new Def("create", 14, 2),
            new Def("defineProperty", 15, 3),
            new Def("defineProperties", 16, 2),
            new Def("getOwnPropertyDescriptor", 17, 2),
            new Def("getOwnPropertyDescriptors", 18, 1),
            new Def("assign", 19, 2),
            new Def("keys", 20, 1),
            new Def("values", 21, 1),
            new Def("entries", 22, 1),
            new Def("getOwnPropertyNames", 23, 1),
            new Def("getOwnPropertySymbols", 24, 1),
            new Def("fromEntries", 25, 1),
            new Def("preventExtensions", 26, 1),
            new Def("seal", 27, 1),
            new Def("freeze", 28, 1),
            new Def("isExtensible", 29, 1),
            new Def("isSealed", 30, 1),
            new Def("isFrozen", 31, 1)
        ]);

        JsValue fp = rt.Proto(P_FUNCTION);
        JsValue function = rt.NewCtor(m, 32, "Function", 1, fp);
        rt.DefineGlobal("Function", function);
        rt.Install(fp, m,
        [
            new Def("call", 33, 1, DefKind.Method, safe: true),
            new Def("apply", 34, 2, DefKind.Method, safe: true),
            new Def("bind", 35, 1),
            new Def("toString", 36),
            new Def("@@hasInstance", 37, 1, DefKind.Method, safe: false, flags: 0)
        ]);
        JsValue callFn = rt.GetStr(fp, "call");
        JsValue applyFn = rt.Get(fp, Sym.APPLY);
        rt.SetIntrinsic(F_FUNCTION_CALL, callFn.IsEmpty ? JsValue.Undefined : callFn);
        rt.SetIntrinsic(F_FUNCTION_APPLY, applyFn.IsEmpty ? JsValue.Undefined : applyFn);

        JsValue poison = rt.NewNative(m, 38, "", 0);
        rt.Unlazy(poison.Ix);
        rt.DefineFlags(poison, Sym.LENGTH, JsValue.Int(0), 0);
        rt.DefineFlags(poison, Sym.NAME, JsValue.EmptyString, 0);
        rt.StopExtending(poison.Ix);
        rt.SetIntrinsic(F_THROW_TYPE_ERROR, poison);
        rt.OrdinaryDefine(fp.Ix, Sym.CALLER, Desc.Accessor(poison, poison, CONFIGURABLE));
        rt.OrdinaryDefine(fp.Ix, Sym.ARGUMENTS, Desc.Accessor(poison, poison, CONFIGURABLE));

        JsValue bp = rt.NewObjectWith(obj, CLASS_BOOLEAN, 1);
        rt.SetHidden(bp, 0, JsValue.False);
        rt.SetIntrinsic(P_BOOLEAN, bp);
        JsValue booleanCtor = rt.NewCtor(m, 40, "Boolean", 1, bp);
        rt.DefineGlobal("Boolean", booleanCtor);
        rt.Install(bp, m, [new Def("valueOf", 41), new Def("toString", 42)]);

        rt.Install(rt.Proto(P_ERROR), m, [new Def("toString", 43)]);

        JsValue evalFn = rt.NewNative(m, 44, "eval", 1);
        rt.SetIntrinsic(F_EVAL, evalFn);
        rt.DefineGlobal("eval", evalFn);
    }

    private static bool BuiltinDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = Builtin(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static JsValue Builtin(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue thisVal = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);
        if (id >= 32) return FunctionBuiltin(rt, id, a, thisVal, x, y);
        if (id >= 26) return Integrity(rt, id, x);

        if (id == 0)
        {
            if (rt.NewTarget.IsObject && rt.NewTarget != rt.Callee(a))
            {
                JsValue p = rt.ProtoFromNewTarget(P_OBJECT);
                if (p.IsEmpty) return JsValue.Empty;
                return rt.NewObjectWith(p, CLASS_OBJECT, 0);
            }
            if (x.IsNullish) return rt.NewObject();
            return rt.ToObject(x);
        }
        if (id == 2) return ObjectString(rt, thisVal);
        if (id == 10) return JsValue.Bool(rt.SameValue(x, y));
        if (id == 14)
        {
            if (!x.IsObject && !x.IsNull) return rt.TypeErrorVal("Invalid prototype");
            JsValue oNew = rt.NewObjectWith(x, CLASS_OBJECT, 0);
            if (!y.IsUndefined && !DefineProperties(rt, oNew, y)) return JsValue.Empty;
            return oNew;
        }
        if (id == 25)
        {
            if (!rt.Iterate(x, out JsIter entries)) return JsValue.Empty;
            JsValue result = rt.NewObject();
            while (true)
            {
                if (!rt.Step(entries, out JsValue pair, out bool done)) return JsValue.Empty;
                if (done) break;
                if (!pair.IsObject)
                {
                    JsValue err = rt.NewError(P_TYPE_ERROR, "Expected entry object");
                    IteratorBuiltins.CloseAfterThrow(rt, entries);
                    return rt.FailVal(err);
                }
                JsValue name = rt.Get(pair, JsKey.Index(0));
                if (name.IsEmpty) { JsValue e = rt.Exc; rt.ClearException(); IteratorBuiltins.CloseAfterThrow(rt, entries); return rt.FailVal(e); }
                JsValue value = rt.Get(pair, JsKey.Index(1));
                if (value.IsEmpty) { JsValue e = rt.Exc; rt.ClearException(); IteratorBuiltins.CloseAfterThrow(rt, entries); return rt.FailVal(e); }
                if (!rt.ToKey(name, out JsKey key)) { JsValue e = rt.Exc; rt.ClearException(); IteratorBuiltins.CloseAfterThrow(rt, entries); return rt.FailVal(e); }
                rt.Define(result, key, value);
            }
            return result;
        }
        if (id == 5 && !x.IsObject) return JsValue.False;
        if (id == 3 || id == 4)
        {
            if (!rt.ToKey(x, out JsKey k)) return JsValue.Empty;
            JsValue oTmp = rt.ToObject(thisVal);
            if (oTmp.IsEmpty) return JsValue.Empty;
            if (!rt.GetOwn(oTmp.Ix, k, out Desc? d)) return JsValue.Empty;
            if (!d.HasValue) return JsValue.False;
            return JsValue.Bool(id == 3 || (d.Value.Flags & ENUMERABLE) != 0);
        }
        if ((id == 15 || id == 16) && !x.IsObject) return rt.TypeErrorVal("Expected object");
        JsValue o = rt.ToObject(id < 10 ? thisVal : x);
        if (o.IsEmpty) return JsValue.Empty;

        switch (id)
        {
            case 1:
                return o;
            case 5:
                {
                    JsValue p = x;
                    while (p.IsObject)
                    {
                        p = rt.ProtoOf(p.Ix);
                        if (p.IsEmpty) return JsValue.Empty;
                        if (p == o) return JsValue.True;
                    }
                    return JsValue.False;
                }
            case 6:
                return rt.Invoke(thisVal, Sym.TO_STRING, ReadOnlySpan<JsValue>.Empty);
            case 7:
            case 12:
                return rt.ProtoOf(o.Ix);
            case 8:
            case 13:
                {
                    JsValue proto = id == 8 ? x : y;
                    if (!proto.IsNull && !proto.IsObject)
                    {
                        if (id == 8) return JsValue.Undefined;
                        return rt.TypeErrorVal("Invalid prototype");
                    }
                    JsValue obj = id == 8 ? thisVal : x;
                    if (obj.IsObject)
                    {
                        if (!rt.SetProtoOf(obj.Ix, proto, out bool ok)) return JsValue.Empty;
                        if (!ok) return rt.TypeErrorVal("Cannot change prototype");
                    }
                    return id == 8 ? JsValue.Undefined : x;
                }
            case 11:
            case 17:
                {
                    if (!rt.ToKey(y, out JsKey key)) return JsValue.Empty;
                    if (!rt.GetOwn(o.Ix, key, out Desc? d)) return JsValue.Empty;
                    if (id == 11) return JsValue.Bool(d.HasValue);
                    return d.HasValue ? FromDescriptor(rt, d.Value) : JsValue.Undefined;
                }
            case 15:
                {
                    if (!rt.ToKey(y, out JsKey key)) return JsValue.Empty;
                    JsValue arg = rt.Arg(a, 2);
                    if (!ToDescriptor(rt, arg, out Desc d)) return JsValue.Empty;
                    if (!rt.DefineOwn(o.Ix, key, d, out bool ok)) return JsValue.Empty;
                    if (!ok) return rt.TypeErrorVal("Cannot redefine property");
                    return o;
                }
            case 16:
                return DefineProperties(rt, o, y) ? o : JsValue.Empty;
            case 19:
                {
                    for (uint i = 1; i < a.Argc; i++)
                    {
                        JsValue v = rt.Arg(a, i);
                        if (v.IsNullish) continue;
                        JsValue source = rt.ToObject(v);
                        if (source.IsEmpty) return JsValue.Empty;
                        if (!rt.OwnKeys(source.Ix, out ArenaVec<JsKey> keys)) return JsValue.Empty;
                        for (int j = 0; j < keys.Count; j++)
                        {
                            JsKey k = keys.Items[j];
                            if (!rt.GetOwn(source.Ix, k, out Desc? d)) return JsValue.Empty;
                            if (d.HasValue && (d.Value.Flags & ENUMERABLE) != 0)
                            {
                                JsValue item = rt.Get(source, k);
                                if (item.IsEmpty) return JsValue.Empty;
                                if (!rt.Set(o, k, item)) return JsValue.Empty;
                            }
                        }
                    }
                    return o;
                }
            default:
                return ObjectList(rt, o, id);
        }
    }

    internal static JsValue ObjectString(JsRuntime rt, JsValue thisVal)
    {
        if (thisVal.IsNull) return rt.Str("[object Null]");
        if (thisVal.IsUndefined) return rt.Str("[object Undefined]");
        JsValue o = rt.ToObject(thisVal);
        if (o.IsEmpty) return JsValue.Empty;
        if (!rt.IsArray(o, out bool array)) return JsValue.Empty;
        JsValue tag = rt.Get(o, Sym.AT_TO_STRING_TAG);
        if (tag.IsEmpty) return JsValue.Empty;
        if (tag.IsString)
        {
            JsValue start = rt.Str("[object ");
            JsValue left = rt.Concat(start, tag);
            if (left.IsEmpty) return JsValue.Empty;
            return rt.Concat(left, rt.StrUnit(']'));
        }
        string name = array ? "Array"
            : rt.IsCallable(o) ? "Function"
            : rt.ClassOf(o) switch
            {
                CLASS_STRING => "String",
                CLASS_BOOLEAN => "Boolean",
                CLASS_NUMBER => "Number",
                CLASS_ARGUMENTS or CLASS_PLAIN_ARGUMENTS => "Arguments",
                CLASS_REGEXP => "RegExp",
                CLASS_DATE => "Date",
                CLASS_ERROR => "Error",
                _ => "Object"
            };
        return rt.Str($"[object {name}]");
    }

    private static JsValue ObjectList(JsRuntime rt, JsValue o, uint id)
    {
        JsValue result = id == 18 ? rt.NewObject() : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        if (!rt.OwnKeys(o.Ix, out ArenaVec<JsKey> keys)) return JsValue.Empty;
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey k = keys.Items[i];
            if (id != 18 && k.IsSymbol != (id == 24)) continue;
            JsValue name = rt.KeyValue(k);
            if (id == 23 || id == 24)
            {
                rt.ArrayPush(result, name);
                continue;
            }
            if (!rt.GetOwn(o.Ix, k, out Desc? d)) return JsValue.Empty;
            if (!d.HasValue) continue;
            if (id == 18)
            {
                JsValue v = FromDescriptor(rt, d.Value);
                rt.Define(result, k, v);
            }
            else if ((d.Value.Flags & ENUMERABLE) != 0)
            {
                JsValue v = id == 20 ? name : rt.Get(o, k);
                if (v.IsEmpty) return JsValue.Empty;
                if (id == 22) v = rt.NewArray([name, v]);
                rt.ArrayPush(result, v);
            }
        }
        return result;
    }

    internal static JsValue FromDescriptor(JsRuntime rt, Desc d)
    {
        JsValue o = rt.NewObject();
        if ((d.Flags & HAS_VALUE) != 0) rt.Define(o, Sym.VALUE, d.Value);
        if ((d.Flags & HAS_WRITABLE) != 0) rt.Define(o, Sym.WRITABLE, JsValue.Bool((d.Flags & WRITABLE) != 0));
        if ((d.Flags & HAS_GET) != 0) rt.Define(o, Sym.GET, d.Get);
        if ((d.Flags & HAS_SET) != 0) rt.Define(o, Sym.SET, d.Set);
        if ((d.Flags & HAS_ENUMERABLE) != 0) rt.Define(o, Sym.ENUMERABLE, JsValue.Bool((d.Flags & ENUMERABLE) != 0));
        if ((d.Flags & HAS_CONFIGURABLE) != 0) rt.Define(o, Sym.CONFIGURABLE, JsValue.Bool((d.Flags & CONFIGURABLE) != 0));
        return o;
    }

    private static readonly JsKey[] DescriptorKeys =
    [
        Sym.ENUMERABLE, Sym.CONFIGURABLE, Sym.VALUE, Sym.WRITABLE, Sym.GET, Sym.SET
    ];

    internal static bool ToDescriptor(JsRuntime rt, JsValue o, out Desc d)
    {
        d = new Desc { Value = JsValue.Undefined, Get = JsValue.Undefined, Set = JsValue.Undefined, Flags = 0 };
        if (!o.IsObject) return rt.TypeError("Property description must be an object");
        for (int i = 0; i < DescriptorKeys.Length; i++)
        {
            JsKey k = DescriptorKeys[i];
            if (!rt.Has(o, k, out bool has)) return false;
            if (!has) continue;
            JsValue v = rt.Get(o, k);
            if (v.IsEmpty) return false;
            if (k == Sym.VALUE)
            {
                d.Flags |= HAS_VALUE;
                d.Value = v;
            }
            else if (k == Sym.GET || k == Sym.SET)
            {
                if (!v.IsUndefined && !rt.IsCallable(v))
                    return rt.TypeError("Invalid getter or setter");
                if (k == Sym.GET) { d.Flags |= HAS_GET; d.Get = v; }
                else { d.Flags |= HAS_SET; d.Set = v; }
            }
            else
            {
                uint flag = k == Sym.WRITABLE ? WRITABLE : k == Sym.ENUMERABLE ? ENUMERABLE : CONFIGURABLE;
                d.Flags |= flag == WRITABLE ? HAS_WRITABLE : flag == ENUMERABLE ? HAS_ENUMERABLE : HAS_CONFIGURABLE;
                if (rt.Truthy(v)) d.Flags |= flag;
            }
        }
        if (d.IsData && d.IsAccessor)
            return rt.TypeError("Mixed descriptor");
        return true;
    }

    private static bool DefineProperties(JsRuntime rt, JsValue o, JsValue properties)
    {
        JsValue props = rt.ToObject(properties);
        if (props.IsEmpty) return false;
        if (!rt.OwnKeys(props.Ix, out ArenaVec<JsKey> keys)) return false;
        var entries = new ArenaVec<(JsKey Key, Desc Desc)>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey k = keys.Items[i];
            if (!rt.GetOwn(props.Ix, k, out Desc? d)) return false;
            if (d.HasValue && (d.Value.Flags & ENUMERABLE) != 0)
            {
                JsValue v = rt.Get(props, k);
                if (v.IsEmpty) return false;
                if (!ToDescriptor(rt, v, out Desc parsed)) return false;
                entries.Push((k, parsed));
            }
        }
        for (int i = 0; i < entries.Count; i++)
        {
            ref var pair = ref entries.Items[i];
            if (!rt.DefineOwn(o.Ix, pair.Key, pair.Desc, out bool ok)) return false;
            if (!ok) return rt.TypeError("Cannot define property");
        }
        return true;
    }

    private static JsValue Integrity(JsRuntime rt, uint id, JsValue o)
    {
        bool query = id >= 29;
        if (!o.IsObject) return query ? JsValue.Bool(id != 29) : o;
        if (query)
        {
            if (!rt.IsExtensible(o.Ix, out bool extensible)) return JsValue.Empty;
            if (id == 29) return JsValue.Bool(extensible);
            if (extensible) return JsValue.False;
        }
        else
        {
            if (!rt.PreventExtensions(o.Ix, out bool ok)) return JsValue.Empty;
            if (!ok) return rt.TypeErrorVal("Cannot prevent extensions");
            if (id == 26) return o;
        }
        bool freeze = id == 28 || id == 31;
        if (!rt.OwnKeys(o.Ix, out ArenaVec<JsKey> keys)) return JsValue.Empty;
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey key = keys.Items[i];
            if (!rt.GetOwn(o.Ix, key, out Desc? d)) return JsValue.Empty;
            if (!d.HasValue) continue;
            Desc desc = d.Value;
            bool lockProp = freeze && !desc.IsAccessor;
            if (query)
            {
                if ((desc.Flags & CONFIGURABLE) != 0 || (lockProp && (desc.Flags & WRITABLE) != 0))
                    return JsValue.False;
            }
            else
            {
                uint flags = HAS_CONFIGURABLE | (lockProp ? HAS_WRITABLE : 0u);
                var next = new Desc { Flags = flags, Value = JsValue.Undefined, Get = JsValue.Undefined, Set = JsValue.Undefined };
                if (!rt.DefineOwn(o.Ix, key, next, out bool ok)) return JsValue.Empty;
                if (!ok) return rt.TypeErrorVal("Cannot lock property");
            }
        }
        return query ? JsValue.True : o;
    }

    internal static bool Elements(JsRuntime rt, JsValue listObj, out JsValue[] args)
    {
        if (!rt.LengthOf(listObj, out ulong n))
        {
            args = Array.Empty<JsValue>();
            return false;
        }
        if (n > rt.MaxStack)
        {
            args = Array.Empty<JsValue>();
            return rt.RangeError("Too many arguments");
        }
        args = n == 0 ? Array.Empty<JsValue>() : new JsValue[(int)n];
        for (ulong i = 0; i < n; i++)
        {
            JsValue v = rt.IndexFast(listObj, JsValue.Int((int)i));
            if (v.IsEmpty)
            {
                v = rt.Get(listObj, JsKey.Index((uint)i));
                if (v.IsEmpty) return false;
            }
            args[(int)i] = v;
        }
        return true;
    }

    private static JsValue FunctionBuiltin(JsRuntime rt, uint id, JsArgs a, JsValue thisVal, JsValue x, JsValue y)
    {
        if (id >= 33 && id <= 36 && !rt.IsCallable(thisVal))
            return rt.TypeErrorVal("Not callable");
        switch (id)
        {
            case 32:
                return rt.DynamicFunction(P_FUNCTION, a);
            case 33:
                {
                    int start = (int)(a.Base + (a.Argc > 0 ? 1u : 0u));
                    int count = a.Argc > 0 ? (int)(a.Argc - 1) : 0;
                    ReadOnlySpan<JsValue> callArgs = count > 0
                        ? new ReadOnlySpan<JsValue>(rt.Stack.Items, start, count)
                        : ReadOnlySpan<JsValue>.Empty;
                    return rt.CallOpen(thisVal, x, callArgs);
                }
            case 34:
                {
                    if (y.IsNullish) return rt.CallOpen(thisVal, x, ReadOnlySpan<JsValue>.Empty);
                    if (!y.IsObject) return rt.TypeErrorVal("Invalid arguments list");
                    rt.NoGc++;
                    bool ok = Elements(rt, y, out JsValue[] args);
                    rt.NoGc--;
                    if (!ok) return JsValue.Empty;
                    return rt.CallOpen(thisVal, x, args);
                }
            case 35:
                {
                    JsValue p = rt.ProtoOf(thisVal.Ix);
                    if (p.IsEmpty) return JsValue.Empty;
                    JsValue bound = rt.NewObjectWith(p, CLASS_BOUND, 3);
                    JsValue args = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                    for (uint i = 1; i < a.Argc; i++)
                        rt.ArrayPush(args, rt.Arg(a, i));
                    rt.SetHidden(bound, 0, thisVal);
                    rt.SetHidden(bound, 1, x);
                    rt.SetHidden(bound, 2, args);
                    if (!rt.GetOwn(thisVal.Ix, Sym.LENGTH, out Desc? hasLen)) return JsValue.Empty;
                    JsValue len = JsValue.Undefined;
                    if (hasLen.HasValue)
                    {
                        len = rt.Get(thisVal, Sym.LENGTH);
                        if (len.IsEmpty) return JsValue.Empty;
                    }
                    double n = len.IsNumber ? JsNum.ToInteger(len.AsNum) - rt.ArrayLen(args.Ix) : 0.0;
                    rt.DefineFlags(bound, Sym.LENGTH, JsValue.Num(n > 0.0 ? n : 0.0), CONFIGURABLE);
                    JsValue name = rt.Get(thisVal, Sym.NAME);
                    if (name.IsEmpty) return JsValue.Empty;
                    JsValue prefix = rt.Str("bound ");
                    JsValue full = name.IsString ? rt.Concat(prefix, name) : prefix;
                    if (full.IsEmpty) return JsValue.Empty;
                    rt.DefineFlags(bound, Sym.NAME, full, CONFIGURABLE);
                    return bound;
                }
            case 36:
                {
                    if (rt.ClassOf(thisVal) == CLASS_FUNCTION)
                    {
                        uint funcIdx = rt.Hidden(thisVal, 0).Ix;
                        if (rt.ClassSourceHook is not null) return rt.ClassSourceHook(rt, funcIdx);
                        if (funcIdx < (uint)rt.Funcs.Count)
                        {
                            ref FuncInfo info = ref rt.Funcs.Items[(int)funcIdx];
                            Unit u = rt.Units[(int)info.Unit];
                            AstFunc ast = u.Tree.Funcs.Items[(int)info.Index];
                            uint start = ast.From;
                            uint end = ast.To;
                            if (ast.Kind is FuncKind.ClassConstructor or FuncKind.DerivedConstructor)
                            {
                                for (int i = 0; i < u.Tree.Classes.Count; i++)
                                {
                                    AstClass c = u.Tree.Classes.Items[i];
                                    if (c.Constructor == info.Index) { start = c.From; end = c.To; break; }
                                }
                            }
                            if (end >= start && (int)end <= u.Tree.Source.Length)
                                return rt.StrWtf8(new ReadOnlySpan<byte>(u.Tree.Source, (int)start, (int)(end - start)));
                        }
                    }
                    if (rt.DefaultClassHook is not null)
                    {
                        var at = rt.DefaultClassHook(rt, thisVal);
                        if (at.HasValue)
                        {
                            Unit u = rt.Units[(int)at.Value.Unit];
                            AstClass c = u.Tree.Classes.Items[(int)at.Value.ClassIndex];
                            return rt.StrWtf8(new ReadOnlySpan<byte>(u.Tree.Source, (int)c.From, (int)(c.To - c.From)));
                        }
                    }
                    string name = rt.ClassOf(thisVal) == CLASS_NATIVE ? rt.ToUtf8(rt.Hidden(thisVal, 1)) : "";
                    for (int i = 0; i < name.Length; i++)
                    {
                        char c = name[i];
                        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
                            return rt.Str("function () { [native code] }");
                    }
                    return rt.Str($"function {name}() {{ [native code] }}");
                }
            case 37:
                return rt.OrdinaryInstance(thisVal, x);
            case 38:
                return rt.TypeErrorVal("Restricted function property");
            case 40:
                {
                    JsValue value = JsValue.Bool(rt.Truthy(x));
                    if (rt.NewTarget.IsUndefined) return value;
                    JsValue proto = rt.ProtoFromNewTarget(P_BOOLEAN);
                    if (proto.IsEmpty) return JsValue.Empty;
                    JsValue o = rt.NewObjectWith(proto, CLASS_BOOLEAN, 1);
                    rt.SetHidden(o, 0, value);
                    return o;
                }
            case 41:
            case 42:
                {
                    JsValue v = rt.ClassOf(thisVal) == CLASS_BOOLEAN ? rt.Hidden(thisVal, 0) : thisVal;
                    if (!v.IsBool) return rt.TypeErrorVal("Not a Boolean");
                    return id == 41 ? v : rt.ToString(v);
                }
            case 43:
                {
                    if (!thisVal.IsObject) return rt.TypeErrorVal("Invalid Error receiver");
                    JsValue name = rt.Get(thisVal, Sym.NAME);
                    if (name.IsEmpty) return JsValue.Empty;
                    JsValue left = name.IsUndefined ? rt.Str("Error") : rt.ToString(name);
                    if (left.IsEmpty) return JsValue.Empty;
                    JsValue message = rt.Get(thisVal, Sym.MESSAGE);
                    if (message.IsEmpty) return JsValue.Empty;
                    JsValue right = message.IsUndefined ? JsValue.EmptyString : rt.ToString(message);
                    if (right.IsEmpty) return JsValue.Empty;
                    if (rt.StrLen(left) == 0) return right;
                    if (rt.StrLen(right) == 0) return left;
                    JsValue sep = rt.Str(": ");
                    JsValue prefix = rt.Concat(left, sep);
                    if (prefix.IsEmpty) return JsValue.Empty;
                    return rt.Concat(prefix, right);
                }
            default:
                {
                    if (!x.IsString) return x;
                    byte[] s = rt.ToWtf8(x);
                    JsValue env = rt.Realms.Items[(int)rt.Realm].Lexical;
                    return rt.EvaluateString(s, env, rt.Global(), default);
                }
        }
    }

    // ============================================================================================
    // Annex B Legacy Object.prototype Accessors (lib_fundamentals.blood)
    // ============================================================================================

    private static void InstallLegacyFundamentals(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(LegacyDispatch));
        rt.Install(rt.Proto(P_OBJECT), m,
        [
            new Def("__defineGetter__", 0, 2),
            new Def("__defineSetter__", 1, 2),
            new Def("__lookupGetter__", 2, 1),
            new Def("__lookupSetter__", 3, 1)
        ]);
    }

    private static bool LegacyDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue o = rt.ToObject(rt.This(a));
        if (o.IsEmpty) return false;
        JsValue f = rt.Arg(a, 1);
        if (id < 2 && !rt.IsCallable(f)) return rt.TypeError("Expected an accessor function");
        if (!rt.ToKey(rt.Arg(a, 0), out JsKey k)) return false;
        if (id < 2)
        {
            var d = new Desc
            {
                Get = id == 0 ? f : JsValue.Undefined,
                Set = id == 1 ? f : JsValue.Undefined,
                Value = JsValue.Undefined,
                Flags = ENUMERABLE | CONFIGURABLE | HAS_ENUMERABLE | HAS_CONFIGURABLE | (id == 0 ? HAS_GET : HAS_SET)
            };
            if (!rt.DefineOwn(o.Ix, k, d, out bool ok)) return false;
            if (!ok) return rt.TypeError("Cannot define accessor");
            rt.Ret = JsValue.Undefined;
            return true;
        }
        while (o.IsObject)
        {
            if (!rt.GetOwn(o.Ix, k, out Desc? d)) return false;
            if (d.HasValue)
            {
                rt.Ret = id == 2 ? d.Value.Get : d.Value.Set;
                return true;
            }
            o = rt.ProtoOf(o.Ix);
            if (o.IsEmpty) return false;
        }
        rt.Ret = JsValue.Undefined;
        return true;
    }

    // ============================================================================================
    // Symbol (bigint_native.blood)
    // ============================================================================================

    private static void InstallSymbol(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(SymbolDispatch));
        JsValue sp = rt.Proto(P_SYMBOL);
        JsValue sf = rt.NewCtor(m, 30, "Symbol", 0, sp);
        rt.SetTag(sp, "Symbol");
        rt.DefineGlobal("Symbol", sf);
        rt.Install(sf, m,
        [
            new Def("for", 31, 1),
            new Def("keyFor", 32, 1)
        ]);
        rt.Install(sp, m,
        [
            new Def("valueOf", 33),
            new Def("toString", 34),
            new Def("description", 35, 0, DefKind.Getter),
            new Def("@@toPrimitive", 36, 1, DefKind.Method, safe: false, flags: CONFIGURABLE)
        ]);
        for (int i = 0; i < Sym.SYMBOLS.Length; i++)
        {
            JsKey key = rt.Key(Sym.SYMBOLS[i]);
            rt.DefineFlags(sf, key, JsValue.Symbol(Sym.FIRST_SYMBOL + (uint)i * 2), 0);
        }
    }

    private static bool SymbolDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue arg = rt.Arg(a, 0);
        JsValue receiver = rt.This(a);
        if (id == 30)
        {
            if (!rt.NewTarget.IsUndefined) return rt.TypeError("Cannot construct Symbol");
            JsValue s = JsValue.Undefined;
            if (!arg.IsUndefined)
            {
                s = rt.ToString(arg);
                if (s.IsEmpty) return false;
            }
            rt.Ret = rt.NewSymbol(s);
            return true;
        }
        if (id == 31)
        {
            JsValue name = rt.ToString(arg);
            if (name.IsEmpty) return false;
            rt.Ret = RegisteredSymbol(rt, name);
            return true;
        }
        if (id == 32)
        {
            if (!arg.IsSymbol) return rt.TypeError("Not a Symbol");
            rt.Ret = SymbolRegistryContains(rt, arg) ? rt.Val(arg.Ix + 1) : JsValue.Undefined;
            return true;
        }
        JsValue v = rt.ClassOf(receiver) == CLASS_SYMBOL ? rt.Hidden(receiver, 0) : receiver;
        if (!v.IsSymbol) return rt.TypeError("Symbol method requires a Symbol");
        if (id == 34)
        {
            JsValue d = rt.Val(v.Ix + 1);
            JsValue left = rt.Str("Symbol(");
            JsValue right = rt.Str(")");
            JsValue s = d.IsUndefined ? left : rt.Concat(left, d);
            if (s.IsEmpty) return false;
            JsValue full = rt.Concat(s, right);
            if (full.IsEmpty) return false;
            rt.Ret = full;
            return true;
        }
        if (id == 35)
        {
            rt.Ret = rt.Val(v.Ix + 1);
            return true;
        }
        rt.Ret = v;
        return true;
    }

    internal static JsValue RegisteredSymbol(JsRuntime rt, JsValue name)
    {
        for (int i = 0; i < rt.SymbolRegistry.Count; i++)
        {
            JsValue v = rt.SymbolRegistry.Items[i];
            JsValue d = rt.Val(v.Ix + 1);
            if (rt.StrEq(name, d)) return v;
        }
        JsValue sym = rt.NewSymbol(name);
        rt.SymbolRegistry.Push(sym);
        return sym;
    }

    internal static bool SymbolRegistryContains(JsRuntime rt, JsValue sym)
    {
        for (int i = 0; i < rt.SymbolRegistry.Count; i++)
        {
            if (rt.SymbolRegistry.Items[i] == sym) return true;
        }
        return false;
    }

    // ============================================================================================
    // URI Functions (lib_uri.blood) & Annex B escape/unescape (string_escape.blood)
    // ============================================================================================

    private static void InstallUriFunctions(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(UriDispatch));
        rt.Install(rt.Global(), m,
        [
            new Def("encodeURI", 0, 1),
            new Def("encodeURIComponent", 1, 1),
            new Def("decodeURI", 2, 1),
            new Def("decodeURIComponent", 3, 1)
        ]);
    }

    private static bool UriDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = rt.Arg(new JsArgs(baseReg, argc), 0);
        JsValue res = UriTransform(rt, id, v);
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UriReserved(uint c) => c switch
    {
        ';' or '/' or '?' or ':' or '@' or '&' or '=' or '+' or '$' or ',' or '#' => true,
        _ => false
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UriUnescaped(uint c)
    {
        if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return true;
        return c is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EscapeOctet(ref StrBuf buf, uint n)
    {
        buf.PushUnit('%');
        buf.PushUnit(HexUpper[(int)((n >> 4) & 15)]);
        buf.PushUnit(HexUpper[(int)(n & 15)]);
    }

    private static void EscapePoint(ref StrBuf buf, uint cp)
    {
        if (cp < 128) { EscapeOctet(ref buf, cp); return; }
        if (cp < 2048) EscapeOctet(ref buf, 192u | (cp >> 6));
        else
        {
            if (cp < 65536) EscapeOctet(ref buf, 224u | (cp >> 12));
            else
            {
                EscapeOctet(ref buf, 240u | (cp >> 18));
                EscapeOctet(ref buf, 128u | ((cp >> 12) & 63u));
            }
            EscapeOctet(ref buf, 128u | ((cp >> 6) & 63u));
        }
        EscapeOctet(ref buf, 128u | (cp & 63u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint UriNibble(uint c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        uint lower = c | 32u;
        if (lower >= 'a' && lower <= 'f') return lower - 'a' + 10u;
        return 16u;
    }

    private static bool UriOctet(JsRuntime rt, Chars s, uint i, out uint octet)
    {
        if (s.Len - i < 3 || rt.UnitAt(s, i) != '%')
        {
            octet = 0;
            return rt.UriError("URI malformed");
        }
        uint hi = UriNibble(rt.UnitAt(s, i + 1));
        uint lo = UriNibble(rt.UnitAt(s, i + 2));
        if (hi >= 16 || lo >= 16)
        {
            octet = 0;
            return rt.UriError("URI malformed");
        }
        octet = (hi << 4) | lo;
        return true;
    }

    private static JsValue UriTransform(JsRuntime rt, uint id, JsValue v)
    {
        JsValue text = rt.ToString(v);
        if (text.IsEmpty) return JsValue.Empty;
        Chars s = rt.CharsOf(text);
        StrBuf buf = StrBuf.New();
        uint i = 0;
        while (i < s.Len)
        {
            if ((i & 1023) == 0 && !rt.Poll()) return JsValue.Empty;
            uint c = rt.UnitAt(s, i);
            if (id < 2)
            {
                i++;
                if (UriUnescaped(c) || (id == 0 && UriReserved(c)))
                {
                    buf.PushUnit(c);
                }
                else
                {
                    if (c >= 0xD800 && c <= 0xDFFF)
                    {
                        if (c >= 0xDC00 || i == s.Len) return rt.UriErrorVal("URI malformed");
                        uint low = rt.UnitAt(s, i);
                        if (low < 0xDC00 || low > 0xDFFF) return rt.UriErrorVal("URI malformed");
                        c = 0x10000u + ((c - 0xD800u) << 10) + (low - 0xDC00u);
                        i++;
                    }
                    EscapePoint(ref buf, c);
                }
            }
            else if (c != '%')
            {
                buf.PushUnit(c);
                i++;
            }
            else
            {
                if (!UriOctet(rt, s, i, out uint b)) return JsValue.Empty;
                i += 3;
                if (b < 128)
                {
                    if (id == 2 && UriReserved(b)) buf.PushChars(rt, s, i - 3, i);
                    else buf.PushUnit(b);
                }
                else
                {
                    if (b < 194 || b > 244) return rt.UriErrorVal("URI malformed");
                    uint more = b < 224 ? 1u : b < 240 ? 2u : 3u;
                    uint cp = b & (63u >> (int)more);
                    for (uint k = 0; k < more; k++)
                    {
                        if (!UriOctet(rt, s, i, out uint oct)) return JsValue.Empty;
                        i += 3;
                        if (oct < 128 || oct > 191) return rt.UriErrorVal("URI malformed");
                        cp = (cp << 6) | (oct & 63u);
                    }
                    if ((more == 2 && cp < 2048) || (more == 3 && cp < 65536) ||
                        (cp >= 0xD800 && cp <= 0xDFFF) || cp > 0x10FFFF)
                        return rt.UriErrorVal("URI malformed");
                    buf.PushCodePoint(cp);
                }
            }
            if ((ulong)buf.Len > MAX_STRING || (ulong)buf.Len > rt.HeapLimit / 2)
                return rt.RangeErrorVal("Invalid string length");
        }
        return rt.Build(buf);
    }

    private static void InstallEscape(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(EscapeDispatch));
        rt.Install(rt.Global(), m,
        [
            new Def("escape", 0, 1),
            new Def("unescape", 1, 1)
        ]);
    }

    private static bool EscapeDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue x = rt.Arg(new JsArgs(baseReg, argc), 0);
        JsValue res = LegacyEscape(rt, x, id == 0);
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static bool LegacyDigits(JsRuntime rt, Chars c, uint at, uint n, out uint value)
    {
        value = 0;
        if (at + n > c.Len) return false;
        uint v = 0;
        for (uint i = at; i < at + n; i++)
        {
            uint d = UriNibble(rt.UnitAt(c, i));
            if (d > 15) return false;
            v = (v << 4) | d;
        }
        value = v;
        return true;
    }

    private static JsValue LegacyEscape(JsRuntime rt, JsValue x, bool encode)
    {
        JsValue s = rt.ToString(x);
        if (s.IsEmpty) return JsValue.Empty;
        Chars c = rt.CharsOf(s);
        StrBuf b = StrBuf.New();
        uint i = 0;
        uint start = 0;
        while (i < c.Len)
        {
            uint u = rt.UnitAt(c, i);
            if (encode)
            {
                if ((u >= '0' && u <= '9') || (u >= 'A' && u <= 'Z') || (u >= 'a' && u <= 'z')
                    || u is '@' or '*' or '_' or '+' or '-' or '.' or '/')
                {
                    i++;
                    continue;
                }
                b.PushChars(rt, c, start, i);
                if (u < 256)
                {
                    EscapeOctet(ref b, u);
                }
                else
                {
                    b.PushAscii("%u");
                    b.PushUnit(HexUpper[(int)((u >> 12) & 15)]);
                    b.PushUnit(HexUpper[(int)((u >> 8) & 15)]);
                    b.PushUnit(HexUpper[(int)((u >> 4) & 15)]);
                    b.PushUnit(HexUpper[(int)(u & 15)]);
                }
                i++;
            }
            else
            {
                if (u != '%') { i++; continue; }
                bool wide = i + 1 < c.Len && rt.UnitAt(c, i + 1) == 'u';
                if (!LegacyDigits(rt, c, i + (wide ? 2u : 1u), wide ? 4u : 2u, out uint v))
                {
                    i++;
                    continue;
                }
                b.PushChars(rt, c, start, i);
                b.PushUnit(v);
                i += wide ? 6u : 3u;
            }
            start = i;
            if ((ulong)b.Len + (c.Len - i) > Math.Min(rt.HeapLimit, (ulong)MAX_STRING))
                return rt.RangeErrorVal("Invalid string length");
        }
        if (start == 0) return s;
        b.PushChars(rt, c, start, c.Len);
        return rt.Build(b);
    }

    // ============================================================================================
    // DisposableStack & AsyncDisposableStack (lib_disposable.blood)
    // ============================================================================================

    private static void InstallDisposable(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(DisposableDispatch));
        for (int idx = 0; idx < 2; idx++)
        {
            uint offset = idx == 0 ? 0u : 8u;
            bool sync = offset == 0;
            JsValue p = rt.Proto(sync ? P_DISPOSABLE_STACK : P_ASYNC_DISPOSABLE_STACK);
            string name = sync ? "DisposableStack" : "AsyncDisposableStack";
            JsValue ctor = rt.NewCtor(m, offset, name, 0, p);
            rt.DefineGlobal(name, ctor);
            rt.SetTag(p, name);
            rt.Install(p, m,
            [
                new Def("disposed", offset + 1, 0, DefKind.Getter),
                new Def("use", offset + 2, 1),
                new Def("adopt", offset + 3, 2),
                new Def("defer", offset + 4, 1),
                new Def("move", offset + 5)
            ]);
            JsValue f = rt.NewNative(m, offset + 6, sync ? "dispose" : "disposeAsync", 0);
            rt.DefineFlags(p, sync ? Sym.DISPOSE : Sym.DISPOSE_ASYNC, f, HIDDEN);
            rt.DefineFlags(p, sync ? Sym.AT_DISPOSE : Sym.AT_ASYNC_DISPOSE, f, HIDDEN);
        }
    }

    private static bool DisposableDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = Disposable(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    internal static JsValue SuppressDisposal(JsRuntime rt, JsValue next, JsValue previous)
    {
        if (previous.IsEmpty) return next;
        JsValue e = rt.NewError(P_SUPPRESSED_ERROR, "An error was suppressed during disposal");
        rt.DefineFlags(e, Sym.ERROR, next, HIDDEN);
        rt.DefineFlags(e, Sym.SUPPRESSED, previous, HIDDEN);
        return e;
    }

    private static JsValue InvokeResource(JsRuntime rt, uint list)
    {
        uint op = rt.ListGet(list, 1).Ix;
        JsValue x = rt.ListGet(list, 2);
        JsValue f = rt.ListGet(list, 3);
        if (f.IsUndefined) return JsValue.Undefined;
        if (op == 3) return rt.Call(f, JsValue.Undefined, [x]);
        if (op == 4) return rt.Call(f, JsValue.Undefined, ReadOnlySpan<JsValue>.Empty);
        JsValue result = rt.Call(f, x, ReadOnlySpan<JsValue>.Empty);
        if (result.IsEmpty) return JsValue.Empty;
        return op == 7 ? JsValue.Undefined : result;
    }

    private static void DisposeResume(JsRuntime rt, uint m, JsValue p, JsValue head, JsValue error, bool awaited)
    {
        JsValue node = head;
        JsValue failure = error;
        bool emptyAwait = false;
        while (node.IsCell)
        {
            uint list = node.Ix;
            node = rt.ListGet(list, 0);
            if (rt.ListGet(list, 3).IsUndefined)
            {
                emptyAwait = true;
                continue;
            }
            JsValue value = InvokeResource(rt, list);
            if (value.IsEmpty)
            {
                JsValue v = rt.Exc;
                rt.ClearException();
                if (rt.ListGet(list, 1).Ix != 7)
                {
                    failure = SuppressDisposal(rt, v, failure);
                    continue;
                }
                JsValue rejected = rt.NewPromise();
                rt.RejectPromise(rejected, v);
                value = rejected;
            }
            JsValue wait = rt.PromiseOf(value);
            if (wait.IsEmpty)
            {
                JsValue v = rt.Exc;
                rt.ClearException();
                failure = SuppressDisposal(rt, v, failure);
                continue;
            }
            JsValue yes = rt.NewNativeWith(m, 16, "", 1, [p, node, failure]);
            JsValue no = rt.NewNativeWith(m, 17, "", 1, [p, node, failure]);
            rt.ThenPromise(wait, yes, no);
            return;
        }
        if (emptyAwait && !awaited)
        {
            PromiseBuiltins.Enqueue(rt, rt.NewNativeWith(m, 16, "", 1, [p, node, failure]));
            return;
        }
        if (failure.IsEmpty) rt.ResolvePromise(p, JsValue.Undefined);
        else rt.RejectPromise(p, failure);
    }

    private static JsValue Disposable(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue o = rt.This(a);
        JsValue f = rt.Callee(a);
        uint m = rt.Hidden(f, 0).Ix & 4095u;
        JsValue x = rt.Arg(a, 0);
        if (id >= 16)
        {
            JsValue failure = rt.Hidden(f, 4);
            if (id == 17) failure = SuppressDisposal(rt, x, failure);
            DisposeResume(rt, m, rt.Hidden(f, 2), rt.Hidden(f, 3), failure, true);
            return JsValue.Undefined;
        }
        bool sync = id < 8;
        uint state = sync ? STATE_DISPOSABLE : STATE_ASYNC_DISPOSABLE;
        uint proto = sync ? P_DISPOSABLE_STACK : P_ASYNC_DISPOSABLE_STACK;
        uint op = id & 7u;
        if (op == 0)
        {
            if (rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Disposable stack requires new");
            JsValue p = rt.ProtoFromNewTarget(proto);
            if (p.IsEmpty) return JsValue.Empty;
            return rt.NewStateObject(p, state, [JsValue.False, JsValue.Undefined]);
        }
        if (id == 14)
        {
            JsValue p = rt.NewPromise();
            if (!rt.IsState(o, state))
            {
                JsValue e = rt.NewError(P_TYPE_ERROR, "Invalid async stack receiver");
                rt.RejectPromise(p, e);
            }
            else
            {
                JsValue head = rt.Hidden(o, 2);
                rt.SetHidden(o, 1, JsValue.True);
                rt.SetHidden(o, 2, JsValue.Undefined);
                DisposeResume(rt, m, p, head, JsValue.Empty, false);
            }
            return p;
        }
        if (!rt.IsState(o, state)) return rt.TypeErrorVal("Invalid disposable stack receiver");
        if (op == 1) return rt.Hidden(o, 1);
        if (rt.Hidden(o, 1) == JsValue.True)
        {
            if (op == 6) return JsValue.Undefined;
            return rt.ReferenceErrorVal("Stack already disposed");
        }
        if (op == 5 || op == 6)
        {
            JsValue head = rt.Hidden(o, 2);
            rt.SetHidden(o, 1, JsValue.True);
            rt.SetHidden(o, 2, JsValue.Undefined);
            if (op == 5) return rt.NewStateObject(rt.Proto(proto), state, [JsValue.False, head]);
            JsValue failure = JsValue.Empty;
            while (head.IsCell)
            {
                JsValue r = InvokeResource(rt, head.Ix);
                if (r.IsEmpty)
                {
                    JsValue v = rt.Exc;
                    rt.ClearException();
                    failure = SuppressDisposal(rt, v, failure);
                }
                head = rt.ListGet(head.Ix, 0);
            }
            if (!failure.IsEmpty) return rt.FailVal(failure);
            return JsValue.Undefined;
        }

        JsValue method = op == 3 ? rt.Arg(a, 1) : x;
        uint mode = op;
        if (op == 2)
        {
            if (x.IsNullish)
            {
                if (sync) return x;
                method = JsValue.Undefined;
            }
            else
            {
                if (!x.IsObject) return rt.TypeErrorVal("Resource is not an object");
                method = sync ? JsValue.Undefined : rt.GetMethod(x, Sym.AT_ASYNC_DISPOSE);
                if (method.IsEmpty) return JsValue.Empty;
                if (method.IsUndefined)
                {
                    method = rt.GetMethod(x, Sym.AT_DISPOSE);
                    if (method.IsEmpty) return JsValue.Empty;
                    if (!sync) mode = 7;
                }
                if (method.IsUndefined) return rt.TypeErrorVal("Missing dispose method");
            }
        }
        else if (!rt.IsCallable(method))
        {
            return rt.TypeErrorVal("Disposer is not callable");
        }

        uint list = rt.NewList(4);
        rt.ListSet(list, 0, rt.Hidden(o, 2));
        rt.ListSet(list, 1, JsValue.Raw(mode));
        rt.ListSet(list, 2, x);
        rt.ListSet(list, 3, method);
        rt.SetHidden(o, 2, JsValue.Cell(list));
        return op == 4 ? JsValue.Undefined : x;
    }

    // ============================================================================================
    // Shared Helper: IterateToVec
    // ============================================================================================

    internal static bool IterateToVec(JsRuntime rt, JsValue v, out ArenaVec<JsValue> items)
    {
        items = ArenaVec<JsValue>.Empty;
        if (!rt.Iterate(v, out JsIter it)) return false;
        rt.NoGc++;
        try
        {
            while (true)
            {
                if (!rt.Step(it, out JsValue x, out bool done)) return false;
                if (done) break;
                if ((uint)items.Count >= rt.MaxStack)
                {
                    IteratorBuiltins.CloseAfterThrow(rt, it);
                    return rt.RangeError("Too many iterator results");
                }
                items.Push(x);
            }
            return true;
        }
        finally
        {
            rt.NoGc--;
        }
    }
}
