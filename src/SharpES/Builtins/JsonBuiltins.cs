using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ECMAScript JSON built-in (JSON.parse, JSON.stringify, JSON.rawJSON, JSON.isRawJSON)
/// (direct port of blood-browser json.blood, json_errors.blood, json_native.blood).
/// </summary>
public static class JsonBuiltins
{
    private const uint RawJsonKind = 90;

    private enum TokenKind : byte
    {
        Null, True, False, Number, String, Object, Array, EndObject, EndArray, Colon, Comma, Eof
    }

    private readonly struct Token
    {
        public readonly TokenKind Kind;
        public readonly int Start;
        public readonly int End;
        public readonly bool Escaped;

        public Token(TokenKind kind, int start, int end, bool escaped = false)
        {
            Kind = kind;
            Start = start;
            End = end;
            Escaped = escaped;
        }
    }

    private enum ValidateState : byte
    {
        Value, Key, FirstKey, FirstItem, Colon, After, Done
    }

    private readonly record struct JsonPlace(uint Holder, ulong Key);
    private readonly record struct JsonSource(JsValue Value, int Start, int End);

    private sealed class ByteBuf
    {
        public byte[] Data = new byte[256];
        public int Count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Ensure(int add)
        {
            int need = Count + add;
            if (need <= Data.Length) return;
            int cap = Data.Length;
            while (cap < need) cap *= 2;
            Array.Resize(ref Data, cap);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PushByte(byte b)
        {
            if (Count == Data.Length) Ensure(1);
            Data[Count++] = b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PushBytes(ReadOnlySpan<byte> src)
        {
            if (src.IsEmpty) return;
            Ensure(src.Length);
            src.CopyTo(Data.AsSpan(Count));
            Count += src.Length;
        }

        public void PushAscii(string s)
        {
            Ensure(s.Length);
            for (int i = 0; i < s.Length; i++) Data[Count++] = (byte)s[i];
        }

        public ReadOnlySpan<byte> AsSpan() => Data.AsSpan(0, Count);
    }

    private sealed class JsonWriter
    {
        public readonly ByteBuf Out = new();
        public byte[] Gap = Array.Empty<byte>();
        public readonly List<JsValue> Path = new();
        public JsValue Replacer = JsValue.Undefined;
        public bool Filter;
        public readonly List<JsKey> Names = new();
    }

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(Dispatch));
        JsValue obj = rt.NewObject();
        rt.SetTag(obj, "JSON");
        rt.Install(obj, m, [
            new Def("parse", 0, 2),
            new Def("stringify", 1, 3),
            new Def("rawJSON", 2, 1),
            new Def("isRawJSON", 3, 1)
        ]);
        rt.DefineGlobal("JSON", obj);
    }

    private static bool Dispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue result = Call(rt, id, new JsArgs(baseReg, argc));
        if (result.IsEmpty) return false;
        rt.Ret = result;
        return true;
    }

    private static JsValue Call(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue arg = rt.Arg(a, 0);
        if (id == 1) return Stringify(rt, arg, rt.Arg(a, 1), rt.Arg(a, 2));
        if (id == 3) return JsValue.Bool(rt.IsState(arg, RawJsonKind));

        JsValue text = rt.ToString(arg);
        if (text.IsEmpty) return JsValue.Empty;
        byte[] b = rt.ToWtf8(text);
        if (!Validate(b))
            return rt.SyntaxErrorVal(FormatJsonError(b));

        if (id == 2)
        {
            if (!Scan(b, 0, out Token t))
                return rt.SyntaxErrorVal("Invalid JSON");
            if (t.Start != 0 || t.End != b.Length || t.Kind == TokenKind.Object || t.Kind == TokenKind.Array)
                return rt.SyntaxErrorVal("Expected a JSON primitive");
            JsValue raw = rt.NewStateObject(JsValue.Null, RawJsonKind, [text]);
            JsKey k = rt.Key("rawJSON");
            rt.DefineFlags(raw, k, text, ENUMERABLE);
            if (!rt.PreventExtensions(raw.Ix, out _)) return JsValue.Empty;
            return raw;
        }

        return Parse(rt, b, rt.Arg(a, 1));
    }

    // -- Non-recursive Lexer & Validator ----------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigit(byte c) => c >= '0' && c <= '9';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsRawSurrogate(ReadOnlySpan<byte> b, int i) =>
        i + 2 < b.Length && b[i] == 0xED && (b[i + 1] & 0xE0) == 0xA0 && (b[i + 2] & 0xC0) == 0x80;

    private static int Utf8Step(ReadOnlySpan<byte> b, int i)
    {
        byte c = b[i];
        if (c < 0x80) return 1;
        if (c >= 0xC2 && c <= 0xDF)
        {
            if (i + 1 < b.Length && (b[i + 1] & 0xC0) == 0x80) return 2;
            return -1;
        }
        if (c >= 0xE0 && c <= 0xEF)
        {
            if (i + 2 >= b.Length) return -1;
            byte b1 = b[i + 1];
            byte b2 = b[i + 2];
            if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80) return -1;
            if (c == 0xE0 && b1 < 0xA0) return -1;
            if (c == 0xED && b1 >= 0xA0) return -1; // surrogates handled by IsRawSurrogate
            return 3;
        }
        if (c >= 0xF0 && c <= 0xF4)
        {
            if (i + 3 >= b.Length) return -1;
            byte b1 = b[i + 1];
            byte b2 = b[i + 2];
            byte b3 = b[i + 3];
            if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80 || (b3 & 0xC0) != 0x80) return -1;
            if (c == 0xF0 && b1 < 0x90) return -1;
            if (c == 0xF4 && b1 > 0x8F) return -1;
            return 4;
        }
        return -1;
    }

    private static bool ScanNumber(ReadOnlySpan<byte> b, int start, out int end)
    {
        int i = start;
        if (b[i] == '-') i++;
        if (i == b.Length || !IsDigit(b[i])) { end = i; return false; }
        if (b[i] == '0')
        {
            i++;
            if (i < b.Length && IsDigit(b[i])) { end = i; return false; }
        }
        else
        {
            while (i < b.Length && IsDigit(b[i])) i++;
        }
        if (i < b.Length && b[i] == '.')
        {
            i++;
            if (i == b.Length || !IsDigit(b[i])) { end = i; return false; }
            while (i < b.Length && IsDigit(b[i])) i++;
        }
        if (i < b.Length && (b[i] | 32) == 'e')
        {
            i++;
            if (i < b.Length && (b[i] == '-' || b[i] == '+')) i++;
            if (i == b.Length || !IsDigit(b[i])) { end = i; return false; }
            while (i < b.Length && IsDigit(b[i])) i++;
        }
        end = i;
        return true;
    }

    private static bool ScanEscape(ReadOnlySpan<byte> b, ref int at, out ushort unit)
    {
        unit = 0;
        if (at == b.Length) return false;
        byte c = b[at++];
        switch (c)
        {
            case (byte)'"':
            case (byte)'\\':
            case (byte)'/':
                unit = c;
                return true;
            case (byte)'b': unit = 8; return true;
            case (byte)'f': unit = 12; return true;
            case (byte)'n': unit = 10; return true;
            case (byte)'r': unit = 13; return true;
            case (byte)'t': unit = 9; return true;
            case (byte)'u':
                ushort v = 0;
                for (int k = 0; k < 4; k++)
                {
                    if (at == b.Length) return false;
                    byte x = b[at++];
                    byte lower = (byte)(x | 32);
                    int d = IsDigit(x) ? x - '0'
                        : (lower >= 'a' && lower <= 'f') ? lower - 'a' + 10
                        : -1;
                    if (d < 0) return false;
                    v = (ushort)((v << 4) | d);
                }
                unit = v;
                return true;
            default:
                return false;
        }
    }

    private static bool ScanString(ReadOnlySpan<byte> b, int start, out Token token)
    {
        int i = start + 1;
        bool escaped = false;
        while (i < b.Length)
        {
            byte c = b[i];
            if (c == '"')
            {
                token = new Token(TokenKind.String, start, i + 1, escaped);
                return true;
            }
            if (c < 32) { token = default; return false; }
            if (c == '\\')
            {
                escaped = true;
                i++;
                if (!ScanEscape(b, ref i, out _)) { token = default; return false; }
            }
            else if (c < 128)
            {
                i++;
            }
            else if (IsRawSurrogate(b, i))
            {
                i += 3;
            }
            else
            {
                int step = Utf8Step(b, i);
                if (step < 0) { token = default; return false; }
                i += step;
            }
        }
        token = default;
        return false;
    }

    private static bool Unquote(ReadOnlySpan<byte> b, ref ArenaVec<ushort> outUnits)
    {
        if (b.Length < 2 || b[0] != '"' || b[^1] != '"') return false;
        int n = b.Length - 1;
        int i = 1;
        while (i < n)
        {
            byte c = b[i];
            if (c < 32 || c == '"') return false;
            if (c == '\\')
            {
                i++;
                if (!ScanEscape(b[..n], ref i, out ushort u)) return false;
                outUnits.Push(u);
            }
            else if (c < 128)
            {
                outUnits.Push(c);
                i++;
            }
            else if (IsRawSurrogate(b, i))
            {
                outUnits.Push((ushort)(0xD000 | ((b[i + 1] & 63) << 6) | (b[i + 2] & 63)));
                i += 3;
            }
            else
            {
                int step = Utf8Step(b, i);
                if (step < 0) return false;
                uint cp = step switch
                {
                    2 => ((uint)(c & 0x1F) << 6) | (uint)(b[i + 1] & 0x3F),
                    3 => ((uint)(c & 0x0F) << 12) | ((uint)(b[i + 1] & 0x3F) << 6) | (uint)(b[i + 2] & 0x3F),
                    _ => ((uint)(c & 0x07) << 18) | ((uint)(b[i + 1] & 0x3F) << 12) | ((uint)(b[i + 2] & 0x3F) << 6) | (uint)(b[i + 3] & 0x3F)
                };
                if (cp <= 0xFFFF)
                {
                    outUnits.Push((ushort)cp);
                }
                else
                {
                    uint v = cp - 0x10000;
                    outUnits.Push((ushort)(0xD800 | (v >> 10)));
                    outUnits.Push((ushort)(0xDC00 | (v & 0x3FF)));
                }
                i += step;
            }
        }
        return true;
    }

    private static bool Scan(ReadOnlySpan<byte> b, int at, out Token token)
    {
        int i = at;
        while (i < b.Length && (b[i] == ' ' || b[i] == '\n' || b[i] == '\r' || b[i] == '\t')) i++;
        if (i >= b.Length)
        {
            token = new Token(TokenKind.Eof, b.Length, b.Length);
            return true;
        }
        byte c = b[i];
        switch (c)
        {
            case (byte)'"': return ScanString(b, i, out token);
            case (byte)'{': token = new Token(TokenKind.Object, i, i + 1); return true;
            case (byte)'}': token = new Token(TokenKind.EndObject, i, i + 1); return true;
            case (byte)'[': token = new Token(TokenKind.Array, i, i + 1); return true;
            case (byte)']': token = new Token(TokenKind.EndArray, i, i + 1); return true;
            case (byte)':': token = new Token(TokenKind.Colon, i, i + 1); return true;
            case (byte)',': token = new Token(TokenKind.Comma, i, i + 1); return true;
            case (byte)'t':
                if (i + 4 <= b.Length && b.Slice(i, 4).SequenceEqual("true"u8))
                {
                    token = new Token(TokenKind.True, i, i + 4);
                    return true;
                }
                break;
            case (byte)'n':
                if (i + 4 <= b.Length && b.Slice(i, 4).SequenceEqual("null"u8))
                {
                    token = new Token(TokenKind.Null, i, i + 4);
                    return true;
                }
                break;
            case (byte)'f':
                if (i + 5 <= b.Length && b.Slice(i, 5).SequenceEqual("false"u8))
                {
                    token = new Token(TokenKind.False, i, i + 5);
                    return true;
                }
                break;
            default:
                if (c == '-' || IsDigit(c))
                {
                    if (!ScanNumber(b, i, out int end)) break;
                    token = new Token(TokenKind.Number, i, end);
                    return true;
                }
                break;
        }
        token = default;
        return false;
    }

    private static bool Validate(ReadOnlySpan<byte> b)
    {
        var stack = new List<TokenKind>();
        int at = 0;
        ValidateState state = ValidateState.Value;
        while (true)
        {
            if (!Scan(b, at, out Token t)) return false;
            at = t.End;
            switch (state)
            {
                case ValidateState.Done:
                    return t.Kind == TokenKind.Eof;
                case ValidateState.After:
                    TokenKind top = stack[^1];
                    if (t.Kind == TokenKind.Comma)
                    {
                        state = top == TokenKind.EndObject ? ValidateState.Key : ValidateState.Value;
                        continue;
                    }
                    if (t.Kind != top) return false;
                    stack.RemoveAt(stack.Count - 1);
                    break;
                case ValidateState.Colon:
                    if (t.Kind != TokenKind.Colon) return false;
                    state = ValidateState.Value;
                    continue;
                case ValidateState.Key:
                case ValidateState.FirstKey:
                    if (t.Kind == TokenKind.String) { state = ValidateState.Colon; continue; }
                    if (state != ValidateState.FirstKey || t.Kind != TokenKind.EndObject) return false;
                    stack.RemoveAt(stack.Count - 1);
                    break;
                case ValidateState.Value:
                case ValidateState.FirstItem:
                    switch (t.Kind)
                    {
                        case TokenKind.Object:
                        case TokenKind.Array:
                            if (stack.Count >= 1_048_576) return false;
                            bool isObj = t.Kind == TokenKind.Object;
                            stack.Add(isObj ? TokenKind.EndObject : TokenKind.EndArray);
                            state = isObj ? ValidateState.FirstKey : ValidateState.FirstItem;
                            continue;
                        case TokenKind.EndArray when state == ValidateState.FirstItem:
                            stack.RemoveAt(stack.Count - 1);
                            break;
                        case TokenKind.Null:
                        case TokenKind.True:
                        case TokenKind.False:
                        case TokenKind.Number:
                        case TokenKind.String:
                            break;
                        default:
                            return false;
                    }
                    break;
            }
            state = stack.Count == 0 ? ValidateState.Done : ValidateState.After;
        }
    }

    // -- Error Messages (json_errors.blood) -------------------------------------------------------

    private const byte JwValue = 0;
    private const byte JwItem = 1;
    private const byte JwKey = 2;
    private const byte JwNextKey = 3;
    private const byte JwColon = 4;
    private const byte JwMore = 5;
    private const byte JwEnd = 6;

    private static string FormatJsonError(ReadOnlySpan<byte> b)
    {
        int i = 0;
        var open = new List<byte>();
        byte want = JwValue;
        int steps = 0;
        while (steps <= b.Length)
        {
            steps++;
            while (i < b.Length && (b[i] == ' ' || b[i] == '\n' || b[i] == '\r' || b[i] == '\t')) i++;
            byte c = i < b.Length ? b[i] : (byte)0;
            byte after = open.Count == 0 ? JwEnd : JwMore;

            if (want == JwValue || want == JwItem)
            {
                if (want == JwItem && c == ']')
                {
                    if (open.Count > 0) open.RemoveAt(open.Count - 1);
                    i++;
                    want = open.Count == 0 ? JwEnd : JwMore;
                    continue;
                }
                if (c == '{' || c == '[')
                {
                    open.Add(c);
                    want = c == '{' ? JwKey : JwItem;
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    if (!ErrorStringEnd(b, i, out int end, out string? why))
                        return FormatPlace(b, end, why!);
                    i = end;
                    want = after;
                    continue;
                }
                if (c == '-' || (c >= '0' && c <= '9'))
                {
                    if (!ErrorNumberEnd(b, i, out int end, out string? why))
                        return FormatPlace(b, end, why!);
                    i = end;
                    want = after;
                    continue;
                }
                string word = c == 't' ? "true" : c == 'f' ? "false" : c == 'n' ? "null" : "";
                if (word.Length == 0) return FormatTokenMessage(b, i);
                int at = 0;
                while (at < word.Length && i < b.Length && b[i] == (byte)word[at]) { i++; at++; }
                if (at < word.Length) return FormatTokenMessage(b, i);
                want = after;
                continue;
            }
            if (want == JwKey || want == JwNextKey)
            {
                if (want == JwKey && c == '}')
                {
                    if (open.Count > 0) open.RemoveAt(open.Count - 1);
                    i++;
                    want = open.Count == 0 ? JwEnd : JwMore;
                    continue;
                }
                if (c != '"')
                    return FormatPlace(b, i, want == JwKey ? "Expected property name or '}' in" : "Expected double-quoted property name in");
                if (!ErrorStringEnd(b, i, out int end, out string? why))
                    return FormatPlace(b, end, why!);
                i = end;
                want = JwColon;
                continue;
            }
            if (want == JwColon)
            {
                if (c != ':') return FormatPlace(b, i, "Expected ':' after property name in");
                i++;
                want = JwValue;
                continue;
            }
            if (want == JwEnd)
                return FormatPlace(b, i, "Unexpected non-whitespace character after");

            byte inner = open.Count == 0 ? (byte)'{' : open[^1];
            if (c == ',')
            {
                i++;
                want = inner == '{' ? JwNextKey : JwValue;
                continue;
            }
            if (c == (inner == '{' ? (byte)'}' : (byte)']') && i < b.Length)
            {
                if (open.Count > 0) open.RemoveAt(open.Count - 1);
                i++;
                want = open.Count == 0 ? JwEnd : JwMore;
                continue;
            }
            return FormatPlace(b, i, inner == '{' ? "Expected ',' or '}' after property value in" : "Expected ',' or ']' after array element in");
        }
        return FormatTokenMessage(b, b.Length);
    }

    private static bool ErrorStringEnd(ReadOnlySpan<byte> b, int from, out int pos, out string? why)
    {
        int i = from + 1;
        while (i < b.Length)
        {
            byte c = b[i];
            if (c == '"') { pos = i + 1; why = null; return true; }
            if (c < 32) { pos = i; why = "Bad control character in string literal in"; return false; }
            i++;
            if (c != '\\') continue;
            if (i >= b.Length) break;
            if (b[i] == 'u')
            {
                for (int k = 1; k < 5; k++)
                {
                    if (i + k >= b.Length) { pos = b.Length; why = "Bad Unicode escape in"; return false; }
                    byte h = b[i + k];
                    if (!((h >= '0' && h <= '9') || (h >= 'a' && h <= 'f') || (h >= 'A' && h <= 'F')))
                    {
                        pos = i + k;
                        why = "Bad Unicode escape in";
                        return false;
                    }
                }
                i += 5;
            }
            else if (b[i] is (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t')
            {
                i++;
            }
            else
            {
                pos = i;
                why = "Bad escaped character in";
                return false;
            }
        }
        pos = b.Length;
        why = "Unterminated string in";
        return false;
    }

    private static bool ErrorNumberEnd(ReadOnlySpan<byte> b, int from, out int pos, out string? why)
    {
        int i = from;
        if (b[i] == '-')
        {
            i++;
            if (i >= b.Length || !IsDigit(b[i])) { pos = i; why = "No number after minus sign in"; return false; }
        }
        if (b[i] == '0')
        {
            i++;
            if (i < b.Length && IsDigit(b[i])) { pos = i; why = "Unexpected number in"; return false; }
        }
        while (i < b.Length && IsDigit(b[i])) i++;
        if (i < b.Length && b[i] == '.')
        {
            i++;
            if (i >= b.Length || !IsDigit(b[i])) { pos = i; why = "Unterminated fractional number in"; return false; }
            while (i < b.Length && IsDigit(b[i])) i++;
        }
        if (i < b.Length && (b[i] == 'e' || b[i] == 'E'))
        {
            i++;
            if (i < b.Length && (b[i] == '+' || b[i] == '-')) i++;
            if (i >= b.Length || !IsDigit(b[i])) { pos = i; why = "Exponent part is missing a number in"; return false; }
            while (i < b.Length && IsDigit(b[i])) i++;
        }
        pos = i;
        why = null;
        return true;
    }

    private static string FormatPlace(ReadOnlySpan<byte> b, int at, string why)
    {
        int pos = 0;
        int line = 1;
        int start = 0;
        int limit = Math.Min(at, b.Length);
        for (int i = 0; i < limit; i++)
        {
            if ((b[i] & 0xC0) != 0x80) pos += b[i] >= 0xF0 ? 2 : 1;
            if (b[i] == '\n') { line++; start = pos; }
        }
        return $"{why} JSON at position {pos} (line {line} column {pos - start + 1})";
    }

    private static string FormatTokenMessage(ReadOnlySpan<byte> b, int at)
    {
        if (at >= b.Length) return "Unexpected end of JSON input";
        if (b.Length <= 20)
        {
            string all = Encoding.UTF8.GetString(b);
            if (all is "undefined" or "NaN" or "Infinity" or "[object Object]")
                return $"\"{all}\" is not valid JSON";
        }
        int stop = at + 1;
        while (stop < b.Length && (b[stop] & 0xC0) == 0x80) stop++;
        string token = Encoding.UTF8.GetString(b[at..stop]);
        if (token == "\"") return FormatPlace(b, at, "Unexpected string in");

        int from = at;
        int to = at;
        bool isLong = b.Length > 20;
        int n = 0;
        while (from > 0 && (n < 10 || !isLong))
        {
            from--;
            if ((b[from] & 0xC0) != 0x80) n++;
        }
        n = 0;
        while (to < b.Length && (n < 10 || !isLong))
        {
            to++;
            while (to < b.Length && (b[to] & 0xC0) == 0x80) to++;
            n++;
        }
        string around = Encoding.UTF8.GetString(b[from..to]);
        return $"Unexpected token '{token}', {(from > 0 ? "..." : "")}\"{around}\"{(to < b.Length ? "..." : "")} is not valid JSON";
    }

    // -- JSON.parse -------------------------------------------------------------------------------

    private static JsValue Parse(JsRuntime rt, byte[] b, JsValue reviver)
    {
        bool revive = rt.IsCallable(reviver);
        Dictionary<JsonPlace, JsonSource>? sources = revive ? new Dictionary<JsonPlace, JsonSource>() : null;
        JsValue root = rt.NewObject();
        JsKey empty = rt.Key("");
        var stack = new List<JsValue>();
        JsValue holder = root;
        JsKey key = empty;
        var scratch = new ArenaVec<ushort>(64);
        int at = 0;

        while (at < b.Length)
        {
            if (!Scan(b, at, out Token t)) return rt.SyntaxErrorVal("Invalid JSON");
            at = t.End;
            JsValue v;
            switch (t.Kind)
            {
                case TokenKind.Eof:
                    goto Done;
                case TokenKind.Comma:
                case TokenKind.Colon:
                    continue;
                case TokenKind.EndObject:
                case TokenKind.EndArray:
                    holder = stack.Count > 0 ? stack[^1] : root;
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    continue;
                case TokenKind.Object:
                    v = rt.NewObject();
                    break;
                case TokenKind.Array:
                    v = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                    break;
                case TokenKind.Null:
                    v = JsValue.Null;
                    break;
                case TokenKind.True:
                    v = JsValue.True;
                    break;
                case TokenKind.False:
                    v = JsValue.False;
                    break;
                case TokenKind.Number:
                    v = JsValue.Num(JsNum.DecimalValue(b, t.Start, t.End));
                    break;
                default: // String
                    if (!t.Escaped)
                    {
                        v = rt.StrWtf8(b.AsSpan(t.Start + 1, t.End - t.Start - 2));
                    }
                    else
                    {
                        scratch.Clear();
                        if (!Unquote(b.AsSpan(t.Start, t.End - t.Start), ref scratch))
                            return rt.SyntaxErrorVal("Invalid string");
                        v = rt.StrUtf16(scratch.AsReadOnlySpan());
                    }
                    break;
            }

            bool isArray = rt.ClassOf(holder) == CLASS_ARRAY;
            if (isArray)
            {
                key = JsKey.Index(rt.ArrayLen(holder.Ix));
                rt.ArrayPush(holder, v);
            }
            else
            {
                if (holder != root && key.Bits == 0)
                {
                    key = rt.KeyOf(v);
                    continue;
                }
                rt.Define(holder, key, v);
            }

            if (sources is not null && !v.IsObject)
                sources[new JsonPlace(holder.Ix, key.Bits)] = new JsonSource(v, t.Start, t.End);

            key = default;
            if (v.IsObject)
            {
                stack.Add(holder);
                holder = v;
            }
            if (rt.Debt >= rt.HeapLimit && !rt.Poll()) return JsValue.Empty;
        }

    Done:
        if (!revive) return rt.Get(root, empty);
        return Revive(rt, root, empty, reviver, b, sources!);
    }

    private static bool EnumerableNames(JsRuntime rt, JsValue obj, out List<JsKey> result)
    {
        result = new List<JsKey>();
        if (!rt.OwnKeys(obj.Ix, out ArenaVec<JsKey> keys)) return false;
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey k = keys.Items[i];
            if (k.IsSymbol) continue;
            if (!rt.GetOwn(obj.Ix, k, out Desc? d)) return false;
            if (d.HasValue && (d.Value.Flags & ENUMERABLE) != 0) result.Add(k);
        }
        return true;
    }

    private static JsValue Revive(JsRuntime rt, JsValue obj, JsKey key, JsValue reviver, byte[] b, Dictionary<JsonPlace, JsonSource> sources)
    {
        if (rt.Nesting >= MAX_DATA_NESTING) return rt.RangeErrorVal("Maximum call stack size exceeded");
        rt.Nesting++;
        try
        {
            JsValue v = rt.Get(obj, key);
            if (v.IsEmpty) return JsValue.Empty;
            JsValue context = rt.NewObject();
            if (v.IsObject)
            {
                if (!rt.IsArray(v, out bool isArray)) return JsValue.Empty;
                List<JsKey>? keys = null;
                ulong n;
                if (isArray)
                {
                    if (!rt.LengthOf(v, out n)) return JsValue.Empty;
                }
                else
                {
                    if (!EnumerableNames(rt, v, out keys)) return JsValue.Empty;
                    n = (ulong)keys.Count;
                }

                for (ulong i = 0; i < n; i++)
                {
                    JsKey k = isArray ? rt.KeyAt(i) : keys![(int)i];
                    JsValue child = Revive(rt, v, k, reviver, b, sources);
                    if (child.IsEmpty) return JsValue.Empty;
                    if (child.IsUndefined)
                    {
                        if (!rt.Delete(v, k, out _)) return JsValue.Empty;
                    }
                    else
                    {
                        if (!rt.DefineOwn(v.Ix, k, Desc.Data(child, PLAIN), out _)) return JsValue.Empty;
                    }
                }
            }
            else if (sources.TryGetValue(new JsonPlace(obj.Ix, key.Bits), out JsonSource src) && rt.SameValue(v, src.Value))
            {
                JsValue text = rt.StrWtf8(b.AsSpan(src.Start, src.End - src.Start));
                rt.Define(context, Sym.SOURCE, text);
            }

            JsValue name = rt.KeyValue(key);
            return rt.Call(reviver, obj, [name, v, context]);
        }
        finally
        {
            rt.Nesting--;
        }
    }

    // -- JSON.stringify ---------------------------------------------------------------------------

    private static JsValue Stringify(JsRuntime rt, JsValue v, JsValue replacer, JsValue space)
    {
        bool callable = rt.IsCallable(replacer);
        bool filter = false;
        if (!callable)
        {
            if (!rt.IsArray(replacer, out filter)) return JsValue.Empty;
        }

        var w = new JsonWriter
        {
            Replacer = callable ? replacer : JsValue.Undefined,
            Filter = filter
        };

        if (filter)
        {
            if (!rt.LengthOf(replacer, out ulong count)) return JsValue.Empty;
            var seen = new HashSet<ulong>();
            for (ulong i = 0; i < count; i++)
            {
                if ((i & 1023UL) == 0 && !rt.Poll()) return JsValue.Empty;
                JsValue x = rt.Get(replacer, rt.KeyAt(i));
                if (x.IsEmpty) return JsValue.Empty;
                byte cls = rt.ClassOf(x);
                if (x.IsNumber || x.IsString || cls == CLASS_STRING || cls == CLASS_NUMBER)
                {
                    JsValue s = rt.ToString(x);
                    if (s.IsEmpty) return JsValue.Empty;
                    JsKey k = rt.KeyOf(s);
                    if (seen.Add(k.Bits)) w.Names.Add(k);
                }
            }
        }

        JsValue pad = space;
        byte spaceCls = rt.ClassOf(space);
        if (spaceCls == CLASS_NUMBER)
        {
            if (!rt.ToNumber(space, out double num)) return JsValue.Empty;
            pad = JsValue.Num(num);
        }
        else if (spaceCls == CLASS_STRING)
        {
            pad = rt.ToString(space);
            if (pad.IsEmpty) return JsValue.Empty;
        }

        if (pad.IsNumber)
        {
            double d = JsNum.ToInteger(pad.AsNum);
            int n = d <= 0.0 ? 0 : (d >= 10.0 ? 10 : (int)d);
            if (n > 0)
            {
                w.Gap = new byte[n];
                Array.Fill(w.Gap, (byte)' ');
            }
        }
        else if (pad.IsString)
        {
            uint len = Math.Min(rt.StrLen(pad), 10u);
            if (len > 0) w.Gap = rt.ToWtf8(rt.Substring(pad, 0, len));
        }

        JsValue root = rt.NewObject();
        JsKey empty = rt.Key("");
        rt.Define(root, empty, v);
        int wrote = WriteValue(rt, w, root, empty);
        if (wrote < 0) return JsValue.Empty;
        if (wrote == 0) return JsValue.Undefined;
        return rt.StrWtf8(w.Out.AsSpan());
    }

    private static void Indent(JsonWriter w)
    {
        if (w.Gap.Length == 0) return;
        w.Out.PushByte((byte)'\n');
        for (int i = 0; i < w.Path.Count; i++) w.Out.PushBytes(w.Gap);
    }

    private static void PushEscapedUnit(ByteBuf outBuf, ushort u)
    {
        outBuf.PushByte((byte)'\\');
        switch (u)
        {
            case '"':
            case '\\':
                outBuf.PushByte((byte)u);
                break;
            case 8: outBuf.PushByte((byte)'b'); break;
            case 9: outBuf.PushByte((byte)'t'); break;
            case 10: outBuf.PushByte((byte)'n'); break;
            case 12: outBuf.PushByte((byte)'f'); break;
            case 13: outBuf.PushByte((byte)'r'); break;
            default:
                ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
                outBuf.PushByte((byte)'u');
                outBuf.PushByte(hex[(u >> 12) & 15]);
                outBuf.PushByte(hex[(u >> 8) & 15]);
                outBuf.PushByte(hex[(u >> 4) & 15]);
                outBuf.PushByte(hex[u & 15]);
                break;
        }
    }

    private static void QuoteLatin1(ByteBuf outBuf, ReadOnlySpan<byte> s)
    {
        outBuf.PushByte((byte)'"');
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            byte c = s[i];
            if (c >= 32 && c < 128 && c != '"' && c != '\\') continue;
            if (start < i) outBuf.PushBytes(s[start..i]);
            if (c < 128)
            {
                PushEscapedUnit(outBuf, c);
            }
            else
            {
                outBuf.PushByte((byte)(0xC0 | (c >> 6)));
                outBuf.PushByte((byte)(0x80 | (c & 63)));
            }
            start = i + 1;
        }
        if (start < s.Length) outBuf.PushBytes(s[start..]);
        outBuf.PushByte((byte)'"');
    }

    private static void QuoteWide(ByteBuf outBuf, ReadOnlySpan<ushort> s)
    {
        outBuf.PushByte((byte)'"');
        int i = 0;
        while (i < s.Length)
        {
            ushort u = s[i++];
            if (u < 32 || u == '"' || u == '\\')
            {
                PushEscapedUnit(outBuf, u);
            }
            else if (u < 128)
            {
                outBuf.PushByte((byte)u);
            }
            else if (u < 2048)
            {
                outBuf.PushByte((byte)(0xC0 | (u >> 6)));
                outBuf.PushByte((byte)(0x80 | (u & 63)));
            }
            else if (u >= 0xD800 && u <= 0xDBFF && i < s.Length && s[i] >= 0xDC00 && s[i] <= 0xDFFF)
            {
                uint cp = 0x10000u + (((uint)u - 0xD800u) << 10) + ((uint)s[i++] - 0xDC00u);
                outBuf.PushByte((byte)(0xF0 | (cp >> 18)));
                outBuf.PushByte((byte)(0x80 | ((cp >> 12) & 63)));
                outBuf.PushByte((byte)(0x80 | ((cp >> 6) & 63)));
                outBuf.PushByte((byte)(0x80 | (cp & 63)));
            }
            else if (u >= 0xD800 && u <= 0xDFFF)
            {
                PushEscapedUnit(outBuf, u);
            }
            else
            {
                outBuf.PushByte((byte)(0xE0 | (u >> 12)));
                outBuf.PushByte((byte)(0x80 | ((u >> 6) & 63)));
                outBuf.PushByte((byte)(0x80 | (u & 63)));
            }
        }
        outBuf.PushByte((byte)'"');
    }

    private static void Quote(JsRuntime rt, JsonWriter w, JsValue v)
    {
        Chars c = rt.CharsOf(v);
        if (c.Wide) QuoteWide(w.Out, rt.UnitsOf(c));
        else QuoteLatin1(w.Out, rt.Narrow(c));
    }

    /// <summary>Returns 1 if written, 0 if omitted, -1 on exception.</summary>
    private static int WriteValue(JsRuntime rt, JsonWriter w, JsValue obj, JsKey k)
    {
        JsValue v = rt.Get(obj, k);
        if (v.IsEmpty) return -1;
        if (v.IsObject || v.IsBigInt)
        {
            JsValue method = rt.Get(v, Sym.TO_JSON);
            if (method.IsEmpty) return -1;
            if (rt.IsCallable(method))
            {
                JsValue name = rt.KeyValue(k);
                v = rt.Call(method, v, [name]);
                if (v.IsEmpty) return -1;
            }
        }
        if (!w.Replacer.IsUndefined)
        {
            JsValue name = rt.KeyValue(k);
            v = rt.Call(w.Replacer, obj, [name, v]);
            if (v.IsEmpty) return -1;
        }

        switch (rt.ClassOf(v))
        {
            case CLASS_NUMBER:
                if (!rt.ToNumber(v, out double num)) return -1;
                v = JsValue.Num(num);
                break;
            case CLASS_STRING:
                v = rt.ToString(v);
                if (v.IsEmpty) return -1;
                break;
            case CLASS_BOOLEAN:
            case CLASS_BIGINT:
                v = rt.Hidden(v, 0);
                break;
        }

        if (v.IsString)
        {
            Quote(rt, w, v);
        }
        else if (v.IsNumber)
        {
            double d = v.AsNum;
            w.Out.PushAscii(double.IsFinite(d) ? JsNum.ToText(d) : "null");
        }
        else if (v.IsNull)
        {
            w.Out.PushBytes("null"u8);
        }
        else if (v.IsBool)
        {
            w.Out.PushBytes(v == JsValue.True ? "true"u8 : "false"u8);
        }
        else if (v.IsBigInt)
        {
            rt.TypeError("Cannot serialize BigInt");
            return -1;
        }
        else if (rt.IsState(v, RawJsonKind))
        {
            byte[] raw = rt.ToWtf8(rt.Hidden(v, 1));
            w.Out.PushBytes(raw);
        }
        else if (!v.IsObject || rt.IsCallable(v))
        {
            return 0;
        }
        else
        {
            if (!WriteContainer(rt, w, v)) return -1;
        }

        if ((ulong)w.Out.Count > Math.Min((ulong)MAX_STRING, rt.HeapLimit))
        {
            rt.RangeError("JSON output too long");
            return -1;
        }
        return 1;
    }

    private static bool WriteContainer(JsRuntime rt, JsonWriter w, JsValue v)
    {
        for (int i = 0; i < w.Path.Count; i++)
        {
            if (w.Path[i] == v) return rt.TypeError("Converting circular structure to JSON");
        }
        if (rt.Nesting >= MAX_DATA_NESTING) return rt.RangeError("Maximum call stack size exceeded");
        rt.Nesting++;
        try
        {
            if (!rt.IsArray(v, out bool isArray)) return false;
            List<JsKey>? keys = null;
            ulong count;
            if (isArray)
            {
                if (!rt.LengthOf(v, out count)) return false;
            }
            else if (w.Filter)
            {
                count = (ulong)w.Names.Count;
            }
            else
            {
                if (!EnumerableNames(rt, v, out keys)) return false;
                count = (ulong)keys.Count;
            }

            w.Path.Add(v);
            w.Out.PushByte(isArray ? (byte)'[' : (byte)'{');
            bool any = false;
            for (ulong i = 0; i < count; i++)
            {
                if ((i & 1023UL) == 0 && !rt.Poll()) return false;
                JsKey k = isArray ? rt.KeyAt(i) : (w.Filter ? w.Names[(int)i] : keys![(int)i]);
                int checkpoint = w.Out.Count;
                if (any) w.Out.PushByte((byte)',');
                Indent(w);
                if (!isArray)
                {
                    JsValue name = rt.KeyValue(k);
                    Quote(rt, w, name);
                    w.Out.PushByte((byte)':');
                    if (w.Gap.Length > 0) w.Out.PushByte((byte)' ');
                }
                int wrote = WriteValue(rt, w, v, k);
                if (wrote < 0) return false;
                if (wrote == 0)
                {
                    if (!isArray)
                    {
                        w.Out.Count = checkpoint;
                        continue;
                    }
                    w.Out.PushBytes("null"u8);
                }
                any = true;
                if ((ulong)w.Out.Count > rt.HeapLimit) return rt.RangeError("JSON output too long");
            }
            w.Path.RemoveAt(w.Path.Count - 1);
            if (any) Indent(w);
            w.Out.PushByte(isArray ? (byte)']' : (byte)'}');
            return true;
        }
        finally
        {
            rt.Nesting--;
        }
    }
}
