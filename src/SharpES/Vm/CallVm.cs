using System.Runtime.CompilerServices;
using System.Text;
using SharpES.Ast;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// VM call/construct entry points, closure unlazying, native invocation window, stack trace
/// formatting, and hook wiring (direct port of blood-browser call.blood &amp; lib_error.blood).
/// </summary>
public sealed partial class JsRuntime
{
    /// <summary>
    /// Optional MicroJit call hook (Wave 4). Checked only when <see cref="RuntimeOptions.EnableJit"/>
    /// is true; zero cost when disabled. Signature: (rt, funcIndex, argsBase, argc) -> result or Empty.
    /// </summary>
    internal Func<JsRuntime, uint, uint, uint, JsValue>? JitTryCall;

    /// <summary>
    /// Wire all VM delegates on <see cref="JsRuntime"/> (from <c>Core/SharedContracts.cs</c>)
    /// to this VM's implementations. Also initializes Class and Generator built-in dispatchers
    /// if not yet installed.
    /// </summary>
    internal void WireVmHooks()
    {
        ApplyHook = static (rt, f, thisVal, args, target) => rt.VmApply(f, thisVal, args, target);
        EvaluateStringHook = static (rt, source, env, receiver, options, within) => rt.VmEvaluateString(source, env, receiver, options, within);
        DynamicFunctionHook = static (rt, protoKind, a) => rt.VmDynamicFunction(protoKind, a);
        IndexFastHook = static (rt, obj, key) => rt.VmIndexFast(obj, key);
        SetIndexFastHook = static (rt, obj, key, v) => rt.VmSetIndexFast(obj, key, v);
        UnitNameHook = static (rt, unit, id) => rt.UnitName(unit, id);
        UnitKeyHook = static (rt, unit, id) => rt.UnitKey(unit, id);
        ClassSourceHook = static (rt, funcIdx) => rt.VmClassSource(funcIdx);
        DefaultClassHook = static (rt, f) => rt.VmDefaultClass(f);
        StackTextHook = static (rt, e, skip) => rt.VmStackText(e, skip);
    }

    // -- Closure unlazying ------------------------------------------------------------------------

    internal void VmUnlazy(uint o)
    {
        if ((Heap.Items[(int)o] & HF_LAZY) == 0) return;
        Heap.Items[(int)o] &= ~HF_LAZY;
        if (KindOf(o) == CLASS_NATIVE)
        {
            ulong raw = Val(o + 2).Bits;
            AddProp(o, Sym.LENGTH, CONFIGURABLE, JsValue.Int((int)((raw >> 28) & 0xFF)));
            AddProp(o, Sym.NAME, CONFIGURABLE, Val(o + 3));
            return;
        }
        VmUnlazyClosure(JsValue.Object(o));
    }

    internal void VmUnlazyClosure(JsValue f)
    {
        uint n = Hidden(f, 0).Ix;
        FuncInfo info = Funcs.Items[(int)n];
        uint previous = Realm;
        Realm = Units[(int)info.Unit].Realm;
        try
        {
            AstFunc ast = Units[(int)info.Unit].Tree.Funcs[(int)info.Index];
            DefineFlags(f, Sym.LENGTH, JsValue.UInt(ast.Arity), CONFIGURABLE);
            DefineFlags(f, Sym.NAME, Hidden(f, 4), CONFIGURABLE);
            if (ast.IsGenerator)
            {
                JsValue parent = Proto(ast.IsAsync ? P_ASYNC_GENERATOR : P_GENERATOR);
                JsValue prototype = NewObjectWith(parent, CLASS_OBJECT, 0);
                DefineFlags(f, Sym.PROTOTYPE, prototype, WRITABLE);
            }
            if (info.Ctor && ast.Kind == FuncKind.Normal)
            {
                JsValue p = NewObject();
                DefineFlags(p, Sym.CONSTRUCTOR, f, HIDDEN);
                DefineFlags(f, Sym.PROTOTYPE, p, WRITABLE);
            }
        }
        finally
        {
            Realm = previous;
        }
    }

    internal JsValue VmProtoFromNewTarget(uint fallback)
    {
        if (NewTarget.IsObject)
        {
            JsValue target = NewTarget;
            JsValue p = VmGet(target, Sym.PROTOTYPE);
            if (p.IsEmpty) return JsValue.Empty;
            if (p.IsObject) return p;
            return DefaultPrototype(target, fallback);
        }
        return Proto(fallback);
    }

    // -- Call & Construct entry points ------------------------------------------------------------

    internal JsValue VmCall(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args)
    {
        JsValue v = VmCallLeaf(f, args);
        if (!v.IsEmpty) return v;
        return VmApply(f, thisVal, args, JsValue.Undefined);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue VmCallLeaf(JsValue f, ReadOnlySpan<JsValue> args)
    {
        if (NoGc != 0 && Depth != 0 && ClassOf(f) == CLASS_FUNCTION && Fuel > 0 &&
            !Terminated && !OutOfMemory && Depth < MaxDepth && Frames.Count < 16384)
        {
            uint n = Hidden(f, 0).Ix;
            uint leaf = Funcs.Items[(int)n].Leaf;
            if (leaf != 0 && (ulong)Top + (ulong)args.Length + 2 + Funcs.Items[(int)n].Regs <= MaxStack)
            {
                JsValue v = LeafValue(leaf, args);
                if (!v.IsEmpty)
                {
                    Fuel--;
                    return v;
                }
            }
        }
        return JsValue.Empty;
    }

    internal JsValue VmCallOpen(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args)
    {
        OpenCall = true;
        return VmApply(f, thisVal, args, JsValue.Undefined);
    }

    internal JsValue VmCallRooted(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args)
    {
        JsValue v = VmCallLeaf(f, args);
        if (!v.IsEmpty) return v;
        if (NoGc != Entry.Level + 1) return VmApply(f, thisVal, args, JsValue.Undefined);
        NoGc--;
        try
        {
            return VmCallOpen(f, thisVal, args);
        }
        finally
        {
            NoGc++;
        }
    }

    internal JsValue VmConstruct(JsValue f, ReadOnlySpan<JsValue> args)
    {
        if (!IsConstructor(f)) return TypeErrorVal("Not a constructor");
        return VmApply(f, JsValue.Undefined, args, f);
    }

    internal JsValue VmApply(JsValue f, JsValue thisVal, ReadOnlySpan<JsValue> args, JsValue target)
    {
        bool open = OpenCall;
        OpenCall = false;
        if (ClassOf(f) == CLASS_FUNCTION)
        {
            if (!Tick()) return JsValue.Empty;
        }
        else
        {
            if (!Poll()) return JsValue.Empty;
            if (Fuel <= 0) Refuel();
        }
        if (Depth >= MaxDepth || (ulong)Top + (ulong)args.Length + 2 > MaxStack)
            return RangeErrorVal("Maximum call stack size exceeded");
        if (RecursionGuard && Depth >= NativeLimit)
            return RangeErrorVal("Maximum call stack size exceeded");
        if (!open) NoGc++;
        uint top = Top;
        JsValue saved = NewTarget;
        Depth++;
        NewTarget = target;
        try
        {
            Push(f);
            Push(thisVal);
            for (int i = 0; i < args.Length; i++) Push(args[i]);

            byte cls = ClassOf(f);
            if (cls == CLASS_HOST_ALL)
            {
                ulong tag = Hidden(f, 0).Bits;
                if (args.Length == 0 || (tag == 0 && args[0].IsString && StrLen(args[0]) == 0))
                    return JsValue.Null;
                return JsValue.Undefined;
            }
            if (cls == CLASS_PROXY)
                return SharpES.Builtins.ProxyBuiltins.ProxyCall(this, f, thisVal, args, target);
            if (cls == CLASS_BOUND)
            {
                JsValue callee = Hidden(f, 0);
                JsValue receiver = Hidden(f, 1);
                JsValue list = Hidden(f, 2);
                if (!Elements(list, out ArenaVec<JsValue> allArgs)) return JsValue.Empty;
                for (int i = 0; i < args.Length; i++) allArgs.Push(args[i]);
                OpenCall = open;
                return VmApply(callee, receiver, allArgs.AsReadOnlySpan(), target == f ? callee : target);
            }
            if (cls == CLASS_FUNCTION) return Execute(top, (uint)args.Length, target);
            if (cls != CLASS_NATIVE) return TypeErrorVal($"{ValueText(f)} is not a function");
            return NativeWindow(f, top + 2, (uint)args.Length, target, window: false);
        }
        finally
        {
            Top = top;
            NewTarget = saved;
            Depth--;
            if (!open) NoGc--;
        }
    }

    internal JsValue NativeWindow(JsValue f, uint baseReg, uint argc, JsValue target = default, bool window = true)
    {
        if (target.Bits == 0) target = JsValue.Undefined;
        uint top = Top;
        JsValue saved = NewTarget;
        if (window)
        {
            if ((Terminated || OutOfMemory) && !Poll()) return JsValue.Empty;
            if (Depth >= MaxDepth || (RecursionGuard && Depth >= NativeLimit))
                return RangeErrorVal("Maximum call stack size exceeded");
            if (target.IsObject)
            {
                if (!IsConstructor(f)) return TypeErrorVal("Not a constructor");
                Stack.Items[(int)(baseReg - 1)] = JsValue.Undefined;
            }
            Depth++;
            NewTarget = target;
        }
        try
        {
            ulong raw = Heap.Items[(int)(f.Ix + 2)];
            uint previous = Realm;
            Realm = (uint)(raw >> 40);
            bool ok;
            try
            {
                NativeModFn dispatch = Mods[(int)(raw & 4095UL)].Fn;
                bool protect = (raw & (2UL << 36)) == 0;
                if (protect) NoGc++;
                try
                {
                    ok = dispatch(this, (uint)((raw >> 12) & 65535UL), baseReg, argc);
                }
                finally
                {
                    if (protect) NoGc--;
                }
            }
            finally
            {
                Realm = previous;
            }
            if (!ok) return JsValue.Empty;
            if (window) Fuel -= 4;
            if (!window || Fuel <= 0 || Terminated || OutOfMemory || LiveBytes + Debt > HeapLimit)
            {
                if (!Poll()) return JsValue.Empty;
                if (window) Refuel();
            }
            JsValue result = Ret;
            Ret = JsValue.Undefined;
            return result;
        }
        finally
        {
            if (window)
            {
                Top = top;
                NewTarget = saved;
                Depth--;
            }
        }
    }

    // -- VM-aware property access helpers (ensure JS getters/setters & unlazy use VmCall/VmUnlazy) -

    internal JsValue VmGet(JsValue v, JsKey key)
    {
        if (!v.IsObject) return Get(v, key);
        return VmGetProp(v.Ix, key, v);
    }

    internal JsValue VmGetProp(uint o, JsKey key, JsValue receiver)
    {
        uint at = o;
        while (true)
        {
            byte cls = KindOf(at);
            if (IsExotic(cls)) return GetProp(o, key, receiver);
            if (key.IsIndex)
            {
                uint list = Elems(at);
                if (key.Ix < ListCap(list))
                {
                    JsValue ev = ListGet(list, key.Ix);
                    if (!ev.IsEmpty) return ev;
                }
            }
            if ((Heap.Items[(int)at] & HF_LAZY) != 0 && (cls == CLASS_STATE || IsLazyKey(key)))
                VmUnlazy(at);
            uint shape = ShapeOf(at);
            uint pos = FindProp(shape, key);
            if (pos != NIL)
            {
                Prop p = PropAt(shape, pos);
                JsValue val = Val(SlotAt(at, shape, p.Slot));
                if ((p.Flags & ACCESSOR) == 0) return val;
                JsValue g = Val(val.Ix + 1);
                if ((key == Sym.CALLER || key == Sym.ARGUMENTS) && g == Proto(F_THROW_TYPE_ERROR) && at == Proto(P_FUNCTION).Ix)
                {
                    JsValue legacy = key == Sym.CALLER ? VmSloppyCaller(receiver) : VmSloppyArguments(receiver);
                    if (!legacy.IsEmpty) return legacy;
                }
                if (g.IsUndefined) return JsValue.Undefined;
                return CallAccessor(g, receiver, JsValue.Undefined, true);
            }
            at = Shapes.Items[(int)shape].Proto;
            if (at == 0) return JsValue.Undefined;
        }
    }

    internal JsValue VmGetMethod(JsValue v, JsKey key)
    {
        JsValue f = VmGet(v, key);
        if (f.IsEmpty) return JsValue.Empty;
        if (f.IsNullish) return JsValue.Undefined;
        if (!IsCallable(f))
        {
            string t = KeyText(key);
            return TypeErrorVal($"{t} is not a function");
        }
        return f;
    }

    internal bool VmTrySet(JsValue v, JsKey key, JsValue x, out bool ok)
    {
        if (v.IsObject)
        {
            uint at = v.Ix;
            while (true)
            {
                byte cls = KindOf(at);
                if (IsExotic(cls) || (Heap.Items[(int)at] & HF_LAZY) != 0 || (key.IsIndex && at != v.Ix))
                    return TrySet(v, key, x, out ok);
                if (key.IsIndex)
                {
                    uint list = Elems(at);
                    if (key.Ix < ListCap(list) && !ListGet(list, key.Ix).IsEmpty)
                        return TrySet(v, key, x, out ok);
                }
                uint shape = ShapeOf(at);
                uint pos = FindProp(shape, key);
                if (pos != NIL)
                {
                    Prop p = PropAt(shape, pos);
                    if ((p.Flags & ACCESSOR) != 0)
                    {
                        uint slot = SlotAt(at, shape, p.Slot);
                        JsValue s = Val(Val(slot).Ix + 2);
                        if (s.IsUndefined) { ok = false; return true; }
                        JsValue r = CallAccessor(s, v, x, false);
                        if (r.IsEmpty) { ok = false; return false; }
                        ok = true;
                        return true;
                    }
                    return TrySet(v, key, x, out ok);
                }
                at = Shapes.Items[(int)shape].Proto;
                if (at == 0) return TrySet(v, key, x, out ok);
            }
        }
        return TrySet(v, key, x, out ok);
    }

    internal bool VmSetProp(uint o, JsKey key, JsValue x, JsValue receiver, out bool ok)
    {
        uint at = o;
        while (true)
        {
            byte cls = KindOf(at);
            if (IsExotic(cls) || (Heap.Items[(int)at] & HF_LAZY) != 0 || key.IsIndex)
                return SetProp(o, key, x, receiver, out ok);
            uint shape = ShapeOf(at);
            uint pos = FindProp(shape, key);
            if (pos != NIL)
            {
                Prop p = PropAt(shape, pos);
                if ((p.Flags & ACCESSOR) != 0)
                {
                    uint slot = SlotAt(at, shape, p.Slot);
                    JsValue s = Val(Val(slot).Ix + 2);
                    if (s.IsUndefined) { ok = false; return true; }
                    JsValue r = CallAccessor(s, receiver, x, false);
                    if (r.IsEmpty) { ok = false; return false; }
                    ok = true;
                    return true;
                }
                return SetProp(o, key, x, receiver, out ok);
            }
            at = Shapes.Items[(int)shape].Proto;
            if (at == 0) return SetProp(o, key, x, receiver, out ok);
        }
    }

    // -- Stack traces & error locations (lib_error.blood) -----------------------------------------

    internal void VmCaptureStack(JsValue e)
    {
        JsValue stack = VmStackText(e, JsValue.Undefined);
        if (ClassOf(e) == CLASS_ERROR)
        {
            SetHidden(e, 0, stack);
            JsValue get = Proto(F_STACK_GET);
            if (!get.IsUndefined)
                OrdinaryDefine(e.Ix, Sym.STACK, Desc.Accessor(get, Proto(F_STACK_SET), CONFIGURABLE));
        }
        else
        {
            DefineFlags(e, Sym.STACK, stack, HIDDEN);
        }
    }

    internal JsValue StackData(JsValue o, JsKey k)
    {
        JsValue obj = o;
        for (int hop = 0; hop < 32; hop++)
        {
            if (!obj.IsObject || ClassOf(obj) == CLASS_PROXY) break;
            Desc? d = OrdinaryGetOwn(obj.Ix, k);
            if (d.HasValue) return d.Value.Value;
            uint parent = Shapes.Items[(int)ShapeOf(obj.Ix)].Proto;
            if (parent == 0) break;
            obj = JsValue.Object(parent);
        }
        return JsValue.Undefined;
    }

    internal uint StackPosition(Frame f, FuncInfo info)
    {
        int lo = 0;
        int hi = CallPositions.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            var pair = CallPositions.Items[mid];
            if (pair.Pc == f.Pc) return pair.Pos;
            if (pair.Pc < f.Pc) lo = mid + 1;
            else hi = mid;
        }
        return Units[(int)info.Unit].Tree.Funcs[(int)info.Index].From;
    }

    internal static string SourceUrl(ReadOnlySpan<byte> b)
    {
        ReadOnlySpan<byte> mark = "# sourceURL="u8;
        int from = b.Length > 2048 ? b.Length - 2048 : 0;
        int i = b.Length;
        while (i > from + mark.Length)
        {
            i--;
            if (b[i] != (byte)'=' || i < mark.Length + 1) continue;
            int at = i + 1 - mark.Length;
            if (at < 2 || b[at - 1] != (byte)'/' || b[at - 2] != (byte)'/') continue;
            bool same = b[at] == (byte)'#' || b[at] == (byte)'@';
            for (int k = 1; k < mark.Length && same; k++)
            {
                if (b[at + k] != mark[k]) same = false;
            }
            if (!same) continue;
            int z = i + 1;
            while (z < b.Length && b[z] != (byte)'\n' && b[z] != (byte)'\r') z++;
            string name = Encoding.UTF8.GetString(b.Slice(i + 1, z - (i + 1))).Trim();
            if (name.Contains(' ') || name.Contains('\'') || name.Contains('"')) return "";
            return name;
        }
        return "";
    }

    internal string ValueText(JsValue v)
    {
        if (v.IsString) return ToUtf8(v);
        if (v.IsSymbol) return KeyText(new JsKey(v.Bits));
        if (v.IsObject) return ClassOf(v) == CLASS_ARRAY ? "[object Array]" : "#<Object>";
        JsValue savedExc = Exc;
        if (ToText(v, out string s)) return s;
        Exc = savedExc;
        return "value";
    }

    internal string CalleeText(bool made)
    {
        const string none = "(intermediate value)";
        if (Frames.Count == 0) return none;
        Frame frame = Frames.Items[Frames.Count - 1];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        int pos = (int)StackPosition(frame, info);
        ReadOnlySpan<byte> b = Units[(int)info.Unit].Tree.Text();
        int i = pos;
        if (made && i + 3 < b.Length && b[i] == 'n' && b[i + 1] == 'e' && b[i + 2] == 'w')
        {
            i += 3;
            while (i < b.Length && b[i] <= ' ') i++;
        }
        int end = i;
        while (end < b.Length && (IsNameByte(b[end]) || (made && b[end] == '.'))) end++;
        if (end == i) return none;
        int from = i;
        bool more = false;
        while (true)
        {
            int k = from;
            while (k > 0 && b[k - 1] <= ' ') k--;
            if (made || k == 0 || b[k - 1] != '.') break;
            k--;
            if (k > 0 && b[k - 1] == '?') k--;
            while (k > 0 && b[k - 1] <= ' ') k--;
            int z = k;
            while (k > 0 && IsNameByte(b[k - 1])) k--;
            if (k == z) { more = true; break; }
            from = k;
        }
        string text = Encoding.UTF8.GetString(b.Slice(from, end - from));
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c > ' ') sb.Append(c);
        }
        return more ? $"{none}.{sb}" : sb.ToString();
    }

    private static bool IsNameByte(byte c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '$' || c == '#' || c >= 128;

    private static ArenaVec<uint> LineStarts(ReadOnlySpan<byte> bytes)
    {
        var outVec = new ArenaVec<uint>(16);
        outVec.Push(0);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            if (c == '\n' || (c == '\r' && (i + 1 == bytes.Length || bytes[i + 1] != '\n')))
                outVec.Push((uint)(i + 1));
            if (c == 0xE2 && i + 2 < bytes.Length && bytes[i + 1] == 0x80 && (bytes[i + 2] == 0xA8 || bytes[i + 2] == 0xA9))
                outVec.Push((uint)(i + 3));
        }
        return outVec;
    }

    private static ulong Utf16Span(ReadOnlySpan<byte> bytes)
    {
        ulong count = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            if (c < 128 || c >= 192) count += c >= 240 ? 2UL : 1UL;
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

    internal static (string File, uint Line, uint Column) SourceLocation(Unit u, uint pos)
    {
        if (u.Lines.Count == 0) u.Lines = LineStarts(u.Tree.Text());
        int lo = 0;
        int hi = u.Lines.Count;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (u.Lines.Items[mid] <= pos) lo = mid;
            else hi = mid;
        }
        ReadOnlySpan<byte> bytes = u.Tree.Text();
        int end = Math.Min(bytes.Length, (int)pos);
        int start = (int)u.Lines.Items[lo];
        ulong col;
        if (end - start <= 1024)
        {
            col = 1 + Utf16Span(bytes.Slice(start, end - start));
        }
        else
        {
            ulong last = Utf16Offset(ref u.Columns, bytes, end);
            col = 1 + last - Utf16Offset(ref u.Columns, bytes, start);
        }
        string file = u.Origin.Length != 0 && (u.Name == "<eval>" || u.Name == "<Function>")
            ? $"{u.Origin}, <anonymous>"
            : u.Name.Length == 0 ? "<anonymous>" : u.Name;
        if (lo == 0) col += u.Column;
        return (file, (uint)(lo + 1) + u.Row, (uint)Math.Min(col, 0xFFFF_FFFFUL));
    }

    internal static string StackLocation(Unit u, uint pos)
    {
        var (file, line, col) = SourceLocation(u, pos);
        return $"{file}:{line}:{col}";
    }

    internal (string File, uint Line, uint Column)? CallerLocation()
    {
        if (Frames.Count == 0) return null;
        Frame frame = Frames.Items[Frames.Count - 1];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        uint pos = StackPosition(frame, info);
        return SourceLocation(Units[(int)info.Unit], pos);
    }

    internal JsValue SourceError(string message, string source, string name, uint pos)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(source);
        int end = Math.Min(bytes.Length, (int)pos);
        ArenaVec<uint> lines = LineStarts(bytes.AsSpan(0, end));
        int start = (int)lines.Items[lines.Count - 1];
        ulong col = 1 + Utf16Span(bytes.AsSpan(start, end - start)) + (lines.Count == 1 ? OriginColumn : 0UL);
        uint row = (uint)lines.Count + OriginRow;
        OriginRow = 0;
        OriginColumn = 0;
        string own = SourceUrl(bytes);
        JsValue e = NewError(P_SYNTAX_ERROR, message);
        Thrown = e;
        ThrownAt = (own.Length != 0 ? own : name, row, (uint)Math.Min(col, 0xFFFF_FFFFUL));
        return FailVal(e);
    }

    internal string ErrorSummary(JsValue e)
    {
        JsValue name = StackData(e, Sym.NAME);
        JsValue msg = StackData(e, Sym.MESSAGE);
        string text = name.IsString ? ToUtf8(name) : "Error";
        if (msg.IsString && StrLen(msg) != 0)
        {
            if (text.Length != 0) text += ": ";
            text += ToUtf8(msg);
        }
        return text;
    }

    internal string EvalOrigin()
    {
        if (Frames.Count == 0) return "";
        Frame frame = Frames.Items[Frames.Count - 1];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        JsValue func = Stack.Items[(int)(frame.Base + 3)];
        JsValue label = ClassOf(func) == CLASS_FUNCTION ? Hidden(func, 4) : JsValue.Undefined;
        string name = label.IsString && StrLen(label) != 0 ? ToUtf8(label) : "<anonymous>";
        Unit u = Units[(int)info.Unit];
        string place;
        if (u.Origin.Length != 0)
        {
            place = u.Origin;
        }
        else
        {
            uint pos = StackPosition(frame, info);
            string at = StackLocation(u, pos);
            place = at.StartsWith("<anonymous>:", StringComparison.Ordinal) ? at[11..] : at;
        }
        return $"eval at {name} ({place})";
    }

    internal string ReceiverName(Frame frame, FuncInfo info)
    {
        if (info.Kind == FuncKind.Arrow || info.Index == 0 || (frame.Flags & FRAME_CONSTRUCT) != 0) return "";
        JsValue thisVal = Stack.Items[(int)(frame.Base + 2)];
        if (!thisVal.IsObject || thisVal == Global() || ClassOf(thisVal) == CLASS_GLOBAL || ClassOf(thisVal) == CLASS_PROXY)
            return "";
        if (IsCallable(thisVal))
        {
            JsValue own = StackData(thisVal, Sym.NAME);
            return own.IsString && StrLen(own) != 0 ? ToUtf8(own) : "Function";
        }
        JsValue o = thisVal;
        for (int i = 0; i < 64; i++)
        {
            JsValue c = StackData(o, Sym.CONSTRUCTOR);
            if (c.IsObject)
            {
                JsValue n = StackData(c, Sym.NAME);
                if (n.IsString && StrLen(n) != 0) return ToUtf8(n);
            }
            JsValue savedExc = Exc;
            o = ProtoOf(o.Ix);
            if (o.IsEmpty) { Exc = savedExc; return "Object"; }
            if (!o.IsObject || ClassOf(o) == CLASS_PROXY) break;
        }
        return "Object";
    }

    internal JsValue VmStackText(JsValue e, JsValue skip)
    {
        var sb = new StringBuilder(ErrorSummary(e));
        JsKey key = Key("stackTraceLimit");
        JsValue limitVal = StackData(Proto(F_STACK_ERROR), key);
        uint left = limitVal.IsNumber ? Math.Min((uint)Math.Max(0, limitVal.AsNum), 256u) : 10u;
        bool skipping = IsCallable(skip);
        for (int i = 0; i < Frames.Count; i++)
        {
            if (left == 0 || sb.Length > 1048576) break;
            Frame frame = Frames.Items[Frames.Count - 1 - i];
            JsValue func = Stack.Items[(int)(frame.Base + 3)];
            if (skipping)
            {
                if (func == skip) skipping = false;
                continue;
            }
            FuncInfo info = Funcs.Items[(int)frame.Func];
            uint pos = StackPosition(frame, info);
            string loc = StackLocation(Units[(int)info.Unit], pos);
            JsValue label = ClassOf(func) == CLASS_FUNCTION ? Hidden(func, 4) : JsValue.Undefined;
            sb.Append("\n    at ");
            string name = label.IsString ? ToUtf8(label) : "";
            if ((name.Length == 0 || name == "anonymous") && Units[(int)info.Unit].Origin.Length != 0)
                name = "eval";
            string owner = ReceiverName(frame, info);
            if (owner.Length != 0)
                name = name.Length == 0 ? $"{owner}.<anonymous>" : name.StartsWith(owner, StringComparison.Ordinal) ? name : $"{owner}.{name}";
            if ((frame.Flags & FRAME_CONSTRUCT) != 0)
            {
                sb.Append("new ");
                if (name.Length == 0) name = "<anonymous>";
            }
            if (name.Length != 0) sb.Append($"{name} ({loc})");
            else sb.Append(loc);
            left--;
        }
        return Str(sb.ToString());
    }
}
