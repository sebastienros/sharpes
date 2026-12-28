using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Zero-frame fast dispatch for frequent built-in functions on numbers, strings, arrays,
/// objects, and typed arrays (direct port of blood-browser quick.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal const byte Q_CHAR_CODE_AT = 1;
    internal const byte Q_CHAR_AT = 2;
    internal const byte Q_IMUL = 3;
    internal const byte Q_SQRT = 4;
    internal const byte Q_FLOOR = 5;
    internal const byte Q_CEIL = 6;
    internal const byte Q_ABS = 7;
    internal const byte Q_MIN = 8;
    internal const byte Q_MAX = 9;
    internal const byte Q_PUSH = 10;
    internal const byte Q_IS_ARRAY = 11;
    internal const byte Q_HAS_OWN = 12;
    internal const byte Q_FROM_CHAR_CODE = 13;
    internal const byte Q_CALL = 14;
    // Q_HAS_INSTANCE = 15 is declared in Core/Operators.cs
    internal const byte Q_TYPED_LENGTH = 16;

    internal const int QUICK_SIZE = 4096;

    /// <summary>Populate the quick-native dispatch table once standard built-ins are installed.</summary>
    internal void VmFindQuick()
    {
        Quick = new byte[QUICK_SIZE];
        JsValue savedExc = Exc;

        JsValue GetSafe(JsValue obj, JsKey key)
        {
            if (!obj.IsObject) return JsValue.Undefined;
            JsValue r = Get(obj, key);
            if (r.IsEmpty) { Exc = savedExc; return JsValue.Undefined; }
            return r;
        }

        JsValue math = GetSafe(Global(), Key("Math"));
        JsValue text = Proto(P_STRING);
        JsValue ctor = GetSafe(text, Sym.CONSTRUCTOR);
        (JsValue Obj, string Name, byte Q)[] list =
        [
            (text, "charCodeAt", Q_CHAR_CODE_AT),
            (text, "charAt", Q_CHAR_AT),
            (math, "imul", Q_IMUL),
            (math, "sqrt", Q_SQRT),
            (math, "floor", Q_FLOOR),
            (math, "ceil", Q_CEIL),
            (math, "abs", Q_ABS),
            (math, "min", Q_MIN),
            (math, "max", Q_MAX),
            (Proto(P_ARRAY), "push", Q_PUSH),
            (Proto(F_ARRAY), "isArray", Q_IS_ARRAY),
            (Proto(P_OBJECT), "hasOwnProperty", Q_HAS_OWN),
            (ctor, "fromCharCode", Q_FROM_CHAR_CODE),
        ];
        foreach (var item in list)
        {
            JsValue f = GetSafe(item.Obj, Key(item.Name));
            NoteQuick(f, item.Q);
        }
        NoteQuick(Proto(F_FUNCTION_CALL), Q_CALL);
        JsValue testInstance = GetSafe(Proto(P_FUNCTION), Sym.AT_HAS_INSTANCE);
        NoteQuick(testInstance, Q_HAS_INSTANCE);

        JsValue bytes = GetSafe(Global(), Key("Uint8Array"));
        JsValue typed = JsValue.Null;
        if (bytes.IsObject)
        {
            JsValue bp = ProtoOf(bytes.Ix);
            if (bp.IsEmpty) { Exc = savedExc; bp = JsValue.Null; }
            if (bp.IsObject) typed = GetSafe(bp, Sym.PROTOTYPE);
        }
        if (typed.IsObject && GetOwn(typed.Ix, Sym.LENGTH, out Desc? d) && d.HasValue)
            NoteQuick(d.Value.Get, Q_TYPED_LENGTH);
        Exc = savedExc;
    }

    internal void NoteQuick(JsValue f, byte q)
    {
        if (ClassOf(f) != CLASS_NATIVE) return;
        ulong raw = Heap.Items[(int)(f.Ix + 2)];
        uint m = (uint)(raw & 4095UL);
        uint id = (uint)((raw >> 12) & 65535UL);
        if (m < 32 && id < 128 && Quick.Length >= QUICK_SIZE)
            Quick[(int)((m << 7) | id)] = q;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue VmQuickNative(byte q, uint at, uint argc)
    {
        if (q == Q_CALL)
        {
            if (argc == 0) return JsValue.Empty;
            JsValue f = Stack.Items[(int)(at + 1)];
            if (ClassOf(f) != CLASS_NATIVE) return JsValue.Empty;
            byte inner = QuickNumber(f);
            return (inner == 0 || inner == Q_CALL) ? JsValue.Empty : VmQuickNative(inner, at + 1, argc - 1);
        }
        JsValue thisVal = Stack.Items[(int)(at + 1)];
        JsValue x = argc > 0 ? Stack.Items[(int)(at + 2)] : JsValue.Undefined;
        switch (q)
        {
            case Q_CHAR_CODE_AT:
            case Q_CHAR_AT:
                {
                    if (!thisVal.IsString || !(x.IsInt || argc == 0)) return JsValue.Empty;
                    uint i = argc == 0 ? 0u : unchecked((uint)x.AsInt);
                    if (i >= StrLen(thisVal)) return q == Q_CHAR_AT ? JsValue.EmptyString : JsValue.NaN;
                    Chars c = CharsOf(thisVal);
                    uint u = UnitAt(c, i);
                    return q == Q_CHAR_AT ? StrUnit(u) : JsValue.Int((int)u);
                }
            case Q_IMUL:
                {
                    JsValue y = argc > 1 ? Stack.Items[(int)(at + 3)] : JsValue.Undefined;
                    if (!x.IsNumber || !y.IsNumber) return JsValue.Empty;
                    int l = x.IsInt ? x.AsInt : JsNum.ToInt32(x.AsNum);
                    int r = y.IsInt ? y.AsInt : JsNum.ToInt32(y.AsNum);
                    return JsValue.Int(unchecked((int)((uint)l * (uint)r)));
                }
            case Q_FLOOR:
            case Q_CEIL:
                if (x.IsInt) return x;
                if (x.IsNumber) return JsValue.Num(q == Q_FLOOR ? Math.Floor(x.AsNum) : Math.Ceiling(x.AsNum));
                return JsValue.Empty;
            case Q_SQRT:
                return x.IsNumber ? JsValue.Num(Math.Sqrt(x.AsNum)) : JsValue.Empty;
            case Q_ABS:
                return x.IsNumber ? JsValue.Num(Math.Abs(x.AsNum)) : JsValue.Empty;
            case Q_MIN:
            case Q_MAX:
                {
                    if (argc != 2) return JsValue.Empty;
                    JsValue y = Stack.Items[(int)(at + 3)];
                    if (!x.IsNumber || !y.IsNumber) return JsValue.Empty;
                    double l = x.AsNum;
                    double r = y.AsNum;
                    if (l < r) return q == Q_MIN ? x : y;
                    if (r < l) return q == Q_MIN ? y : x;
                    return (x.IsInt && y.IsInt) ? x : JsValue.Empty;
                }
            case Q_PUSH:
                {
                    if (argc != 1 || ClassOf(thisVal) != CLASS_ARRAY) return JsValue.Empty;
                    uint n = ArrayLen(thisVal.Ix);
                    if (n >= 0x7FFF_FFFFu || !VmSetIndexFast(thisVal, JsValue.Int((int)n), x)) return JsValue.Empty;
                    return JsValue.Int((int)n + 1);
                }
            case Q_IS_ARRAY:
                {
                    byte cls = ClassOf(x);
                    return cls == CLASS_PROXY ? JsValue.Empty : JsValue.Bool(cls == CLASS_ARRAY);
                }
            case Q_HAS_OWN:
                {
                    if (!thisVal.IsObject || !x.IsString || (Heap.Items[(int)x.Ix] & HF_ATOM) == 0) return JsValue.Empty;
                    byte cls = KindOf(thisVal.Ix);
                    if (cls != CLASS_OBJECT && cls != CLASS_FUNCTION) return JsValue.Empty;
                    var k = new JsKey(x.Bits);
                    if ((Heap.Items[(int)thisVal.Ix] & HF_LAZY) != 0 && IsLazyKey(k)) return JsValue.Empty;
                    return JsValue.Bool(FindProp(ShapeOf(thisVal.Ix), k) != NIL);
                }
            case Q_FROM_CHAR_CODE:
                return (argc == 1 && x.IsInt) ? StrUnit(unchecked((uint)x.AsInt) & 0xFFFFu) : JsValue.Empty;
            default:
                return JsValue.Empty;
        }
    }
}
