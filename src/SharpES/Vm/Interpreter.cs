using System.Numerics;
using System.Runtime.CompilerServices;
using SharpES.Ast;
using SharpES.Parser;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Register VM interpreter, script evaluation, unit linking with lazy names/keys,
/// zero-CLR-exception unwinding, and optimized register dispatch loop
/// (direct port of blood-browser interpreter.blood).
/// </summary>
public sealed partial class JsRuntime
{
    /// <summary>
    /// Host entry point: evaluate JavaScript source, drain microtask jobs, and throw
    /// <see cref="JsException"/> ONLY if an uncaught JS exception reaches the top-level host boundary.
    /// </summary>
    public JsValue Evaluate(string source, string name = "<script>")
    {
        ClearException();
        JsValue result = EvalScript(source, name);
        if (result.IsEmpty)
        {
            JsValue err = Exc;
            ClearException();
            throw new JsException(err, FormatUncaught(err));
        }
        if (!VmDrainJobs())
        {
            JsValue err = Exc;
            ClearException();
            throw new JsException(err, FormatUncaught(err));
        }
        return result;
    }

    /// <summary>
    /// Host entry point for invoking a JavaScript function directly (permits GC during execution
    /// via <c>VmCallOpen</c>, drains microtasks, tidies GC between calls, and throws <see cref="JsException"/> on throw).
    /// </summary>
    public JsValue InvokeFunction(JsValue fn, JsValue thisVal, ReadOnlySpan<JsValue> args)
    {
        ClearException();
        JsValue result = VmCallOpen(fn, thisVal, args);
        if (result.IsEmpty)
        {
            JsValue err = Exc;
            ClearException();
            throw new JsException(err, FormatUncaught(err));
        }
        if (Jobs.Count > 0 && !VmDrainJobs())
        {
            JsValue err = Exc;
            ClearException();
            throw new JsException(err, FormatUncaught(err));
        }
        Tidy();
        return result;
    }

    /// <summary>Evaluate a script using the zero-allocation error protocol (returns Empty on throw).</summary>
    public JsValue EvalScript(string source, string name = "<script>")
    {
        if (!Poll()) return JsValue.Empty;
        if ((ulong)source.Length > HeapLimit)
        {
            Terminated = true;
            return RangeErrorVal("JavaScript source exceeds heap limit");
        }
        AstProgram tree;
        try
        {
            tree = JsParser.Parse(source, ParseGoal.Script, new ParseOptions { Lazy = true, WebCompat = true });
        }
        catch (ParseSyntaxException ex)
        {
            return SourceError(ex.Message, source, name, ex.Pos);
        }
        return EvalProgram(tree, name);
    }

    public JsValue EvalProgram(AstProgram tree, string name = "<script>", bool reusable = false)
    {
        uint first = LinkUnit(tree, name);
        uint index = Funcs.Items[(int)first].Unit;
        try
        {
            if (!CheckGlobalDeclarations(index)) return JsValue.Empty;
            JsValue env = Realms.Items[(int)Realm].Lexical;
            JsValue f = Closure(first, env);
            Units[(int)index].Reusable = reusable;
            JsValue res = VmCallOpen(f, Global(), ReadOnlySpan<JsValue>.Empty);
            if (res.IsEmpty) Units[(int)index].Reusable = false;
            return res;
        }
        finally
        {
            if (Funcs.Items[(int)first].Start == NIL)
            {
                ulong freed = DiscardBody(Units[(int)index]);
                ReleaseSyntax(freed);
            }
        }
    }

    internal uint LinkUnit(AstProgram tree, string name0)
    {
        uint first = (uint)Funcs.Count;
        uint unitIdx = (uint)Units.Count;
        string given = SourceUrl(tree.Text());
        string name = given.Length == 0 ? name0 : given;

        int strCount = tree.Strs.Count;
        var names = new ArenaVec<JsValue>(strCount);
        var keys = new ArenaVec<JsKey>(strCount);
        var bindings = ArenaVec<NameIC>.Filled(strCount, default);
        for (uint i = 0; i < (uint)strCount; i++)
        {
            names.Push(new JsValue(UNMADE | i));
            keys.Push(new JsKey(UNMADE | i));
        }

        for (int i = 0; i < tree.Funcs.Count; i++)
        {
            AstFunc f = tree.Funcs.Items[i];
            bool ctor = i != 0 && !f.IsAsync && !f.IsGenerator && f.Kind is FuncKind.Normal or FuncKind.ClassConstructor or FuncKind.DerivedConstructor;
            Funcs.Push(new FuncInfo
            {
                Unit = unitIdx,
                Index = (uint)i,
                Start = NIL,
                End = 0,
                Regs = 0,
                Ctor = ctor,
                Strict = f.Strict,
                Kind = f.Kind,
                Generator = f.IsGenerator,
                AsyncFn = f.IsAsync,
                SelfName = NIL,
                ThisName = NIL
            });
        }

        ChargeSyntax(384UL
            + (ulong)tree.Nodes.Count * 24UL + (ulong)tree.Source.Length + (ulong)tree.Extra.Count
            + (ulong)tree.Lists.Count * 4UL + (ulong)tree.Refs.Count * 20UL + (ulong)tree.Nums.Count * 8UL
            + (ulong)tree.Strs.Count * 40UL + (ulong)tree.Funcs.Count * 116UL + (ulong)tree.Bindings.Count * 20UL
            + (ulong)tree.Scopes.Count * 24UL + (ulong)tree.Classes.Count * 44UL + (ulong)tree.Members.Count * 16UL
            + (ulong)tree.Spans.Count * 60UL);

        uint row = OriginRow;
        uint col = OriginColumn;
        OriginRow = 0;
        OriginColumn = 0;
        string origin = (name0 == "<eval>" || name0 == "<Function>") ? EvalOrigin() : "";
        string? actual = name == name0 ? null : name0;

        var u = new Unit
        {
            Realm = Realm,
            Tree = tree,
            Referrer = actual,
            Name = name,
            First = first,
            Names = names,
            Keys = keys,
            Bindings = bindings,
            Row = row,
            Column = col,
            Origin = origin
        };
        Units.Add(u);
        if (tree.IsModule) LinkNames(unitIdx);
        return first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsUnmade(ulong bits) => (bits >> 32) == 0xFFFA_8000UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue UnitName(uint unit, uint id)
    {
        JsValue v = Units[(int)unit].Names.Items[(int)id];
        if (IsUnmade(v.Bits))
        {
            MakeName(unit, id);
            return Units[(int)unit].Names.Items[(int)id];
        }
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsKey UnitKey(uint unit, uint id)
    {
        JsKey k = Units[(int)unit].Keys.Items[(int)id];
        if (IsUnmade(k.Bits))
        {
            MakeName(unit, id);
            return Units[(int)unit].Keys.Items[(int)id];
        }
        return k;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void MakeName(uint unit, uint id)
    {
        Unit u = Units[(int)unit];
        byte[] text = u.Tree.Str(id).ToArray();
        JsValue v = StrWtf8(text);
        JsKey k = KeyOf(v);
        u.Keys.Items[(int)id] = k;
        u.Names.Items[(int)id] = k.IsIndex ? v : new JsValue(k.Bits);
    }

    private void LinkNames(uint unit)
    {
        AstProgram t = Units[(int)unit].Tree;
        var ids = new ArenaVec<uint>(32);
        ReadOnlySpan<uint> bindings = t.List(t.Scopes[0].Bindings);
        for (int i = 0; i < bindings.Length; i++) ids.Push(t.Bindings[(int)bindings[i]].Name);
        ReadOnlySpan<uint> hoisted = t.List(t.Scopes[0].Hoisted);
        for (int i = 0; i < hoisted.Length; i++) ids.Push(t.Refs[(int)t.Nodes[(int)hoisted[i]].B].Name);
        for (int i = 0; i < t.Imports.Count; i++)
        {
            ImportEntry x = t.Imports.Items[i];
            ids.Push(x.Name);
            ids.Push(t.Bindings[(int)x.Binding].Name);
        }
        for (int i = 0; i < t.Exports.Count; i++)
        {
            ExportEntry x = t.Exports.Items[i];
            ids.Push(x.Name);
            ids.Push(x.ImportName);
            if (x.Binding != NIL) ids.Push(t.Bindings[(int)x.Binding].Name);
        }
        for (int i = 0; i < t.Requests.Count; i++)
        {
            ImportRequest x = t.Requests.Items[i];
            ids.Push(x.Specifier);
            if (x.Attributes != 0 && x.Attributes != AstConst.GONE)
            {
                ReadOnlySpan<uint> attrs = t.List(x.Attributes);
                for (int j = 0; j < attrs.Length; j++) ids.Push(attrs[j]);
            }
        }
        for (int i = 0; i < ids.Count; i++)
        {
            if (ids.Items[i] != NIL) UnitName(unit, ids.Items[i]);
        }
    }

    internal JsValue Closure(uint number, JsValue env)
    {
        FuncInfo info = Funcs.Items[(int)number];
        AstFunc ast = Units[(int)info.Unit].Tree.Funcs[(int)info.Index];
        JsValue name = ast.Name == NIL ? JsValue.EmptyString : UnitName(info.Unit, ast.Name);
        JsValue f = NewObjectWith(Proto(FunctionProto(ast)), CLASS_FUNCTION, 6);
        SetHidden(f, 0, JsValue.Raw(number));
        SetHidden(f, 1, env);
        SetHidden(f, 4, name);
        Heap.Items[(int)f.Ix] |= HF_LAZY;
        return f;
    }

    internal bool PushFrame(uint args, uint argc, JsValue target, uint dst)
    {
        JsValue f = Stack.Items[(int)args];
        uint callerRealm = Realm;
        uint number = (uint)Heap.Items[(int)(f.Ix + 2)];
        if (Funcs.Items[(int)number].Start == NIL)
        {
            if (!Compile(number)) return false;
        }
        FuncInfo info = Funcs.Items[(int)number];
        Realm = Units[(int)info.Unit].Realm;
        uint baseReg = Top;
        if (Frames.Count >= 16384 || (ulong)baseReg + info.Regs > MaxStack)
            return RangeError("Maximum call stack size exceeded");
        if (RecursionGuard && Frames.Count >= 16000)
            return RangeError("Maximum call stack size exceeded");

        JsValue thisVal = Stack.Items[(int)(args + 1)];
        FuncKind kind = info.Kind;
        if (kind is FuncKind.ClassConstructor or FuncKind.DerivedConstructor && !target.IsObject)
            return TypeError("Class constructor requires new");
        if (kind == FuncKind.DerivedConstructor)
        {
            thisVal = JsValue.Empty;
        }
        else if (target.IsObject)
        {
            if (!info.Ctor) return TypeError("Not a constructor");
            JsValue p = VmGet(target, Sym.PROTOTYPE);
            if (p.IsEmpty) return false;
            if (!p.IsObject)
            {
                p = DefaultPrototype(target, P_OBJECT);
                if (p.IsEmpty) return false;
            }
            thisVal = NewObjectWith(p, CLASS_OBJECT, 0);
        }
        else if (kind == FuncKind.Arrow)
        {
            thisVal = Units[(int)info.Unit].Tree.IsModule ? JsValue.Undefined : Global();
        }
        else if (!info.Strict && info.Index != 0)
        {
            if (thisVal.IsNullish) thisVal = Intrinsics.Items[(int)(Realm * INTRINSICS + P_GLOBAL)];
            else if (!thisVal.IsObject)
            {
                thisVal = ToObject(thisVal);
                if (thisVal.IsEmpty) return false;
            }
        }

        Top = baseReg + info.Regs;
        if (Top > (uint)Stack.Count) ReserveStack(Top);
        JsValue[] stack = Stack.Items;
        if (info.Generator || info.AsyncFn)
        {
            for (uint i = baseReg + 5; i < Top; i++) stack[(int)i] = JsValue.Undefined;
        }
        stack[(int)baseReg] = JsValue.Undefined;
        stack[(int)(baseReg + 1)] = new JsValue(Heap.Items[(int)(f.Ix + 3)]);
        stack[(int)(baseReg + 2)] = thisVal;
        stack[(int)(baseReg + 3)] = f;
        stack[(int)(baseReg + 4)] = target;
        if (kind == FuncKind.ClassConstructor)
        {
            JsValue fields = Hidden(f, 3);
            if (!InitFields(thisVal, fields)) return false;
            stack = Stack.Items;
        }
        uint copied = Math.Min((uint)info.Prefix, argc);
        for (uint i = 0; i < copied; i++) stack[(int)(baseReg + 5 + i)] = stack[(int)(args + 2 + i)];
        bool isAsync = info.AsyncFn && !info.Generator;
        JsValue owner = isAsync ? StartAsync() : target;
        Frames.Push(new Frame
        {
            Window = NIL,
            Pc = info.Start + copied,
            Base = baseReg,
            FirstSite = info.FirstSite,
            Func = number,
            Dst = dst,
            Argc = argc,
            Args = args + 2,
            Handler = (uint)Handlers.Count,
            Flags = isAsync ? FRAME_RESUMED : target.IsObject ? FRAME_CONSTRUCT : 0u,
            Realm = Realm,
            NewTarget = owner,
            CallerRealm = target.IsObject ? callerRealm : 0u
        });
        return true;
    }

    internal JsValue Execute(uint args, uint argc, JsValue target)
    {
        int depth = Frames.Count;
        uint previous = Realm;
        int handler = Handlers.Count;
        uint top = Top;
        try
        {
            if (!PushFrame(args, argc, target, 0)) return JsValue.Empty;
            JsValue result = RunFrames(depth, handler);
            if (result.IsEmpty) return JsValue.Empty;
            if (!Tick()) return JsValue.Empty;
            return result;
        }
        finally
        {
            Frames.Truncate(depth);
            Handlers.Truncate(handler);
            Top = top;
            Realm = previous;
        }
    }

    internal JsValue RunFrames(int depth, int handler)
    {
        if (NoGc == Entry.Level) return UnwindFrames(depth, handler);
        Entry before = Enter();
        try
        {
            JsValue result = UnwindFrames(depth, handler);
            LastChance(result.IsEmpty ? Exc : result);
            return result;
        }
        finally
        {
            Leave(before);
        }
    }

    internal JsValue UnwindFrames(int depth, int handler)
    {
        while (true)
        {
            JsValue result = Dispatch(depth);
            if (!result.IsEmpty) return result;
            if (Terminated || Handlers.Count <= handler) return JsValue.Empty;
            JsValue thrown = Exc;
            ClearException();
            int last = Handlers.Count - 1;
            Handler h = Handlers.Items[last];
            Handlers.Truncate(last);
            Frames.Truncate((int)h.Frame + 1);
            Frames.Items[(int)h.Frame].Pc = h.Pc;
            Frame frame = Frames.Items[(int)h.Frame];
            Realm = frame.Realm;
            Top = frame.Base + Funcs.Items[(int)frame.Func].Regs;
            Stack.Items[(int)(frame.Base + 1)] = h.Env;
            Stack.Items[(int)h.Dst] = thrown;
            if (h.Cleanup) Stack.Items[(int)(h.Dst + 1)] = JsValue.False;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue Dispatch(int entry)
    {
        int fi = Frames.Count - 1;
        Frame frame = Frames.Items[fi];
        uint baseReg = frame.Base;
        uint pc = frame.Pc;
        uint[] code = Code.Items;
        JsValue[] stack = Stack.Items;
        Site[] sites = Sites.Items;
        JsValue[] consts = Consts.Items;

        while (true)
        {
            uint ins = code[(int)pc++];
            uint op = ins & 127u;
            uint a = (ins >> 8) & 255u;
            uint b = (ins >> 16) & 255u;
            uint c = ins >> 24;
            if ((ins & 128) != 0)
            {
                a = code[(int)pc];
                b = code[(int)(pc + 1)];
                c = code[(int)(pc + 2)];
                pc += 3;
            }
            uint dst = baseReg + a;

            if ((op >= BIN && op < UN) || op == JFCMP)
            {
                bool branch = op == JFCMP;
                uint k = branch ? (ins >> 24) : (op - BIN);
                JsValue x = stack[(int)(branch ? dst : baseReg + b)];
                if (branch && c == NIL)
                {
                    bool equal = k >= 14
                        ? x.IsNull
                        : (x.IsNullish || (x.IsObject && (byte)(Heap.Items[(int)x.Ix] >> 32) == CLASS_HOST_ALL));
                    if (equal == ((k & 1) != 0)) pc = b;
                    continue;
                }
                JsValue y = c < 128 ? stack[(int)(baseReg + c)]
                    : c < RHS_CONST ? JsValue.Int((int)(c - 128))
                    : c < 0x8000_0000u ? consts[(int)(c & ~RHS_CONST)]
                    : stack[(int)(baseReg + (c & 0x7FFF_FFFFu))];

                JsValue result = JsValue.Empty;
                if (x.IsInt && y.IsInt)
                {
                    int left = x.AsInt;
                    int right = y.AsInt;
                    switch (k)
                    {
                        case 0:
                        case 1:
                        case 2:
                            {
                                long l = left;
                                long r = right;
                                long n = k == 0 ? l + r : k == 1 ? l - r : l * r;
                                result = (k == 2 && n == 0 && (left | right) < 0) ? JsValue.Double(-0.0)
                                    : ((int)n == n) ? JsValue.Int((int)n)
                                    : JsValue.Double((double)n);
                                break;
                            }
                        case 3: result = JsValue.Num((double)left / (double)right); break;
                        case 4:
                            if (right == 0) result = JsValue.NaN;
                            else
                            {
                                long r = (long)left % (long)right;
                                result = (left < 0 && r == 0) ? JsValue.Double(-0.0) : JsValue.Int((int)r);
                            }
                            break;
                        case 6: result = JsValue.Int(unchecked((int)((uint)left << (int)((uint)right & 31u)))); break;
                        case 7: result = JsValue.Int(left >> (right & 31)); break;
                        case 8: result = JsValue.UInt((uint)left >> (int)((uint)right & 31u)); break;
                        case 9: result = JsValue.Int(left & right); break;
                        case 10: result = JsValue.Int(left | right); break;
                        case 11: result = JsValue.Int(left ^ right); break;
                        case 12:
                        case 14: result = JsValue.Bool(left == right); break;
                        case 13:
                        case 15: result = JsValue.Bool(left != right); break;
                        case 16: result = JsValue.Bool(left < right); break;
                        case 17: result = JsValue.Bool(left <= right); break;
                        case 18: result = JsValue.Bool(left > right); break;
                        case 19: result = JsValue.Bool(left >= right); break;
                    }
                }
                else if (x.IsNumber && y.IsNumber)
                {
                    double left = x.AsNum;
                    double right = y.AsNum;
                    result = k switch
                    {
                        0 => JsValue.Num(left + right),
                        1 => JsValue.Num(left - right),
                        2 => JsValue.Num(left * right),
                        3 => JsValue.Num(left / right),
                        12 or 14 => JsValue.Bool(left == right),
                        13 or 15 => JsValue.Bool(left != right),
                        16 => JsValue.Bool(left < right),
                        17 => JsValue.Bool(left <= right),
                        18 => JsValue.Bool(left > right),
                        19 => JsValue.Bool(left >= right),
                        _ => JsValue.Empty
                    };
                }
                else if (k == 0 && x.IsString && y.IsString)
                {
                    result = Concat(x, y);
                    if (result.IsEmpty) return JsValue.Empty;
                }
                else if (k >= 12 && k < 16)
                {
                    result = QuickEqual(k, x, y);
                }

                if (result.IsEmpty)
                {
                    Frames.Items[fi].Pc = pc;
                    result = Binary(k, x, y);
                    if (result.IsEmpty) return JsValue.Empty;
                    stack = Stack.Items;
                    code = Code.Items;
                    sites = Sites.Items;
                    consts = Consts.Items;
                }
                if (!branch) stack[(int)dst] = result;
                else if (result == JsValue.False) pc = b;
                continue;
            }

            switch (op)
            {
                case LOOP_LT:
                    {
                        JsValue x = stack[(int)dst];
                        if (x.IsInt && x.AsInt != int.MaxValue)
                        {
                            stack[(int)dst] = JsValue.Int(x.AsInt + 1);
                        }
                        else
                        {
                            Frames.Items[fi].Pc = pc;
                            JsValue v = StepSlow(x, 0);
                            if (v.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items;
                            stack[(int)dst] = v;
                        }
                        Fuel--;
                        if (Fuel <= 0)
                        {
                            Frames.Items[fi].Pc = pc;
                            Safepoint();
                            if (!Poll()) return JsValue.Empty;
                            Refuel();
                        }
                        JsValue left = stack[(int)dst];
                        JsValue right = c < 128 ? stack[(int)(baseReg + c)]
                            : c < RHS_CONST ? JsValue.Int((int)(c - 128))
                            : Operand(baseReg, c);
                        if (left.IsInt && right.IsInt)
                        {
                            if (left.AsInt < right.AsInt)
                            {
                                uint rem = unchecked((uint)(right.AsInt - left.AsInt));
                                if (JitTier is not null && JitTier.TryOsrLoopFast(in frame, b, pc, rem, out uint nextPc))
                                {
                                    if (HasException) return JsValue.Empty;
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    pc = nextPc;
                                }
                                else
                                {
                                    pc = b;
                                }
                            }
                        }
                        else
                        {
                            Frames.Items[fi].Pc = pc;
                            JsValue cmp = Binary(16, left, right);
                            if (cmp.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            if (cmp == JsValue.True)
                            {
                                if (JitTier is not null && JitTier.TryOsrLoopFast(in frame, b, pc, uint.MaxValue, out uint nextPc))
                                {
                                    if (HasException) return JsValue.Empty;
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    pc = nextPc;
                                }
                                else
                                {
                                    pc = b;
                                }
                            }
                        }
                        break;
                    }
                case STEP_LOCAL:
                    {
                        JsValue x = stack[(int)dst];
                        if (x.IsInt)
                        {
                            long n = (long)x.AsInt + (c == 0 ? 1L : -1L);
                            if ((int)n == n) { stack[(int)dst] = JsValue.Int((int)n); continue; }
                        }
                        Frames.Items[fi].Pc = pc;
                        JsValue v = StepSlow(x, c);
                        if (v.IsEmpty) return JsValue.Empty;
                        stack = Stack.Items;
                        stack[(int)dst] = v;
                        break;
                    }
                case AWAIT_VALUE:
                    {
                        if ((frame.Flags & FRAME_RESUMED) == 0) return SyntaxErrorVal("Invalid await");
                        Frames.Items[fi].Pc = pc;
                        JsValue g = frame.NewTarget;
                        JsValue x = stack[(int)dst];
                        if (!AwaitInput(g, x)) return JsValue.Empty;
                        SaveFrame(frame, g, GEN_S_AWAIT, pc, a, b, c);
                        Handlers.Truncate((int)frame.Handler);
                        Top = frame.Window == NIL ? baseReg : frame.Window;
                        Frames.Truncate(fi);
                        JsValue p = Hidden(g, GEN_PROMISE);
                        if (fi == entry) return p;
                        stack = Stack.Items;
                        stack[(int)frame.Dst] = p;
                        fi--;
                        frame = Frames.Items[fi];
                        Realm = frame.Realm;
                        baseReg = frame.Base;
                        pc = frame.Pc;
                        code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case REJECT_ASYNC:
                    {
                        JsValue g = frame.NewTarget;
                        JsValue p = Hidden(g, GEN_PROMISE);
                        VmRejectPromise(p, stack[(int)dst]);
                        FinishGenerator(g);
                        stack = Stack.Items;
                        stack[(int)dst] = p;
                        break;
                    }
                case PAUSE:
                case PAUSE_DELEGATE:
                    if ((frame.Flags & FRAME_RESUMED) == 0) return SyntaxErrorVal("Invalid suspension");
                    SaveFrame(frame, frame.NewTarget, op == PAUSE ? GEN_S_YIELD : GEN_S_DELEGATE, pc, a, b, c);
                    return Stack.Items[(int)dst];
                case MOV:
                    stack[(int)dst] = stack[(int)(baseReg + b)];
                    break;
                case LOAD:
                    stack[(int)dst] = consts[(int)(b | (c << 8))];
                    break;
                case ARG:
                    stack[(int)dst] = b < frame.Argc ? stack[(int)(frame.Args + b)] : JsValue.Undefined;
                    break;
                case JMP:
                case JF:
                case JT:
                case JNULL:
                case JDEF:
                case JEMPTY:
                    {
                        JsValue v = stack[(int)dst];
                        bool take = op switch
                        {
                            JMP => true,
                            JF => v == JsValue.False || (v != JsValue.True && !Truthy(v)),
                            JT => v == JsValue.True || (v != JsValue.False && Truthy(v)),
                            JNULL => v.IsNullish,
                            JEMPTY => v.IsEmpty,
                            _ => !v.IsUndefined
                        };
                        if (take)
                        {
                            if (b < pc)
                            {
                                Fuel--;
                                if (Fuel <= 0)
                                {
                                    Frames.Items[fi].Pc = pc;
                                    Safepoint();
                                    if (!Poll()) return JsValue.Empty;
                                    Refuel();
                                }
                                if (JitTier is not null && JitTier.TryOsrLoopFast(in frame, b, pc, uint.MaxValue, out uint nextPc))
                                {
                                    if (HasException) return JsValue.Empty;
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    pc = nextPc;
                                    break;
                                }
                            }
                            pc = b;
                        }
                        break;
                    }
                case SCOPED:
                    {
                        JsValue v = new(Heap.Items[(int)EnvSlot(ScopeOut(stack[(int)(baseReg + 1)], b), c)]);
                        if (v.IsEmpty)
                        {
                            Frames.Items[fi].Pc = pc;
                            return ReferenceErrorVal("Cannot access before initialization");
                        }
                        stack[(int)dst] = v;
                        break;
                    }
                case SET_SCOPED:
                    {
                        uint at = EnvSlot(ScopeOut(stack[(int)(baseReg + 1)], b >> 1), c);
                        if ((b & 1) == 0 && Heap.Items[(int)at] == JsValue.Empty.Bits)
                        {
                            Frames.Items[fi].Pc = pc;
                            return ReferenceErrorVal("Cannot access before initialization");
                        }
                        Heap.Items[(int)at] = stack[(int)dst].Bits;
                        break;
                    }
                case TOP:
                case SET_TOP:
                    {
                        uint unit = Funcs.Items[(int)frame.Func].Unit;
                        uint at = TopSlot(unit, stack[(int)(baseReg + 1)], b, c);
                        if (at != 0)
                        {
                            NameIC ic = Units[(int)unit].Bindings.Items[(int)b];
                            if (op == TOP ? !ic.Accessor : ic.Writable)
                            {
                                JsValue v = new(Heap.Items[(int)at]);
                                if (!v.IsEmpty)
                                {
                                    if (op == TOP) stack[(int)dst] = v;
                                    else Heap.Items[(int)at] = stack[(int)dst].Bits;
                                    continue;
                                }
                            }
                        }
                        Frames.Items[fi].Pc = pc;
                        if (!TopSlow(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case ENV:
                    stack[(int)dst] = NewEnvScope(stack[(int)dst], b, c);
                    break;
                case LEAVE:
                    stack[(int)dst] = new JsValue(Heap.Items[(int)(stack[(int)dst].Ix + 2)]);
                    break;
                case CLEAR:
                    {
                        JsValue fill = c == 0 ? JsValue.Undefined : JsValue.Empty;
                        for (uint i = 0; i < b; i++) stack[(int)(dst + i)] = fill;
                        break;
                    }
                case COERCIBLE:
                    if (stack[(int)dst].IsNullish)
                    {
                        Frames.Items[fi].Pc = pc;
                        return TypeErrorVal("Cannot destructure null or undefined");
                    }
                    break;
                case RARE:
                    if (((ins >> 8) & 255u) == SWITCH)
                    {
                        JsValue x = stack[(int)dst];
                        if (x.IsDouble || x.IsBigInt || (x.IsString && (Heap.Items[(int)x.Ix] & HF_ATOM) == 0))
                        {
                            pc += (c + 1) * 2;
                            continue;
                        }
                        uint idx = CaseHash(x.Bits) & c;
                        while (true)
                        {
                            uint constant = code[(int)(pc + idx * 2)];
                            if (constant == NIL) { pc = b; break; }
                            if (consts[(int)constant].Bits == x.Bits) { pc = code[(int)(pc + idx * 2 + 1)]; break; }
                            idx = (idx + 1) & c;
                        }
                        continue;
                    }
                    Frames.Items[fi].Pc = pc;
                    if (!SlowOp(frame, (ins >> 8) & 255u, dst, b, c)) return JsValue.Empty;
                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                    break;
                case UN:
                    {
                        JsValue x = stack[(int)(baseReg + b)];
                        JsValue v = (c == 2 && x.IsBool) ? JsValue.Bool(x == JsValue.False) : QuickUnary(c, x);
                        if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                        Frames.Items[fi].Pc = pc;
                        if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case AS_NUM:
                case TO_KEY:
                    {
                        JsValue v = stack[(int)(baseReg + b)];
                        if (op == AS_NUM ? v.IsNumber : (v.IsString && (Heap.Items[(int)v.Ix] & HF_ATOM) != 0))
                        {
                            stack[(int)dst] = v;
                            continue;
                        }
                        Frames.Items[fi].Pc = pc;
                        if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case UPDATE:
                    {
                        JsValue v = stack[(int)(baseReg + b)];
                        if (v.IsInt)
                        {
                            long n = (long)v.AsInt + (c == 0 ? 1L : -1L);
                            if ((int)n == n) { stack[(int)dst] = JsValue.Int((int)n); continue; }
                        }
                        Frames.Items[fi].Pc = pc;
                        if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case APPEND:
                    ArrayPush(stack[(int)dst], stack[(int)(baseReg + b)]);
                    break;
                case ARRAY:
                    {
                        JsValue v = NewArraySized(b);
                        uint list = Elems(v.Ix);
                        ulong[] heap = Heap.Items;
                        for (uint i = 0; i < b; i++) heap[(int)(list + 1 + i)] = stack[(int)(baseReg + c + i)].Bits;
                        stack[(int)dst] = v;
                        break;
                    }
                case CLOSURE:
                    stack[(int)dst] = Closure(b, stack[(int)(baseReg + 1)]);
                    break;
                case RECORD:
                    {
                        uint o = NewCell(b);
                        uint count = Shapes.Items[(int)b].Count;
                        ulong[] heap = Heap.Items;
                        for (uint i = 0; i < count; i++) heap[(int)(o + 2 + i)] = stack[(int)(baseReg + c + i)].Bits;
                        stack[(int)dst] = JsValue.Object(o);
                        break;
                    }
                case ENUM_NEXT:
                    {
                        uint cursor = baseReg + c;
                        JsValue state = stack[(int)cursor];
                        if (state.IsObject)
                        {
                            Frames.Items[fi].Pc = pc;
                            if (!SlowOp(frame, op, cursor - 1, c, 0)) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            JsValue v = stack[(int)(cursor - 1)];
                            if (v.IsEmpty) pc = b;
                            else stack[(int)dst] = v;
                            continue;
                        }
                        JsValue src = stack[(int)(cursor + 1)];
                        Shape s = Shapes.Items[(int)state.Ix];
                        uint idx = (uint)(state.Bits >> 32);
                        if (idx < s.Count && (uint)Heap.Items[(int)src.Ix] == state.Ix)
                        {
                            Prop p = Tables.Items[(int)s.Table].Props.Items[(int)idx];
                            stack[(int)dst] = new JsValue(p.Key);
                            stack[(int)cursor] = JsValue.Raw(state.Bits + (1UL << 32));
                            uint next = code[(int)pc];
                            if ((next & 255u) == INDEX && (next >> 24) == a &&
                                stack[(int)(baseReg + ((next >> 16) & 255u))] == src &&
                                (p.Flags & ACCESSOR) == 0 && p.Slot < s.InlineSlots)
                            {
                                uint slot = src.Ix + 2u + s.Hidden + p.Slot;
                                stack[(int)(baseReg + ((next >> 8) & 255u))] = new JsValue(Heap.Items[(int)slot]);
                                pc++;
                            }
                            continue;
                        }
                        bool done = true;
                        while (idx < s.Count)
                        {
                            var key = new JsKey(Tables.Items[(int)s.Table].Props.Items[(int)idx].Key);
                            idx++;
                            Frames.Items[fi].Pc = pc;
                            if (!Has(src, key, out bool has)) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            if (!has) continue;
                            stack[(int)dst] = new JsValue(key.Bits);
                            stack[(int)cursor] = JsValue.Raw(((ulong)idx << 32) | state.Ix);
                            done = false;
                            break;
                        }
                        if (done) pc = b;
                        break;
                    }
                case NEXT:
                    {
                        JsValue state = stack[(int)(baseReg + b)];
                        JsValue arrIterNext = Intrinsics.Items[(int)(Realm * INTRINSICS + F_ARRAY_ITERATOR_NEXT)];
                        if (arrIterNext.IsObject && state.IsObject &&
                            (c == 0 || (c == 1 && Heap.Items[(int)(state.Ix + 5)] != JsValue.True.Bits)) &&
                            Heap.Items[(int)(state.Ix + 4)] == arrIterNext.Bits)
                        {
                            JsValue it = new(Heap.Items[(int)(state.Ix + 3)]);
                            if (IsState(it, STATE_ARRAY_ITERATOR) && Heap.Items[(int)(it.Ix + 5)] == 3)
                            {
                                JsValue obj = new(Heap.Items[(int)(it.Ix + 3)]);
                                if (obj.IsObject && (byte)(Heap.Items[(int)obj.Ix] >> 32) == CLASS_ARRAY)
                                {
                                    JsValue index = new(Heap.Items[(int)(it.Ix + 4)]);
                                    uint i = index.Ix;
                                    uint list = (uint)Heap.Items[(int)(obj.Ix + 1)];
                                    if (index.IsInt && i < (uint)Heap.Items[(int)list])
                                    {
                                        JsValue v = new(Heap.Items[(int)(list + 1 + i)]);
                                        if (!v.IsEmpty)
                                        {
                                            Heap.Items[(int)(it.Ix + 4)] = JsValue.UInt((ulong)i + 1).Bits;
                                            stack[(int)dst] = v;
                                            continue;
                                        }
                                    }
                                }
                                else if (obj.IsObject && (byte)(Heap.Items[(int)obj.Ix] >> 32) == CLASS_TYPED_ARRAY)
                                {
                                    JsValue index = new(Heap.Items[(int)(it.Ix + 4)]);
                                    JsValue v = index.IsInt ? TypedGetQuick(obj.Ix, index.Ix) : JsValue.Empty;
                                    if (!v.IsEmpty && !v.IsUndefined)
                                    {
                                        Heap.Items[(int)(it.Ix + 4)] = JsValue.UInt((ulong)index.Ix + 1).Bits;
                                        stack[(int)dst] = v;
                                        continue;
                                    }
                                }
                            }
                        }
                        Frames.Items[fi].Pc = pc;
                        if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case INDEX:
                case SETINDEX:
                    {
                        JsValue key = stack[(int)(baseReg + c)];
                        JsValue obj = stack[(int)(baseReg + b)];
                        if (key.IsInt && obj.IsObject)
                        {
                            uint o = obj.Ix;
                            byte cls = (byte)(Heap.Items[(int)o] >> 32);
                            if (cls == CLASS_ARRAY)
                            {
                                uint list = (uint)Heap.Items[(int)(o + 1)];
                                uint i = key.Ix;
                                if (i < (uint)Heap.Items[(int)list])
                                {
                                    uint at = list + 1 + i;
                                    JsValue v = new(Heap.Items[(int)at]);
                                    if (!v.IsEmpty)
                                    {
                                        if (op == INDEX) { stack[(int)dst] = v; continue; }
                                        if ((Heap.Items[(int)o] & HF_FROZEN_ELEMS) == 0)
                                        {
                                            Heap.Items[(int)at] = stack[(int)dst].Bits;
                                            continue;
                                        }
                                    }
                                }
                            }
                            else if (cls == CLASS_TYPED_ARRAY && key.AsInt >= 0)
                            {
                                if (op == INDEX)
                                {
                                    JsValue v = TypedGetQuick(o, key.Ix);
                                    if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                                }
                                else if (TypedSetQuick(o, key.Ix, stack[(int)dst]))
                                {
                                    continue;
                                }
                            }
                        }
                        if (op == INDEX && key.IsString && obj.IsObject && (byte)(Heap.Items[(int)obj.Ix] >> 32) == CLASS_OBJECT)
                        {
                            Shape s = Shapes.Items[(int)(uint)Heap.Items[(int)obj.Ix]];
                            if ((s.Flags & SF_DICT) == 0 && s.Hidden == 0 && s.Count <= s.InlineSlots)
                            {
                                bool found = false;
                                Prop[] props = Tables.Items[(int)s.Table].Props.Items;
                                for (uint i = 0; i < s.Count; i++)
                                {
                                    Prop p = props[(int)i];
                                    if (p.Key != key.Bits) continue;
                                    if ((p.Flags & ACCESSOR) == 0)
                                    {
                                        stack[(int)dst] = new JsValue(Heap.Items[(int)(obj.Ix + 2 + i)]);
                                        found = true;
                                    }
                                    break;
                                }
                                if (found) continue;
                            }
                        }
                        if (op == INDEX)
                        {
                            JsValue v = VmIndexFast(obj, key);
                            if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                        }
                        else if (VmSetIndexFast(obj, key, stack[(int)dst]))
                        {
                            continue;
                        }
                        Frames.Items[fi].Pc = pc;
                        if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case GET:
                case PUT:
                    {
                        c += frame.FirstSite;
                        JsValue o = stack[(int)(baseReg + b)];
                        ref Site st = ref sites[(int)c];
                        if (o.IsObject && st.InlineOffset != 0 && st.Shapes[0] == (uint)Heap.Items[(int)o.Ix])
                        {
                            uint at = o.Ix + st.InlineOffset;
                            if (op == GET) stack[(int)dst] = new JsValue(Heap.Items[(int)at]);
                            else Heap.Items[(int)at] = stack[(int)dst].Bits;
                            continue;
                        }
                        uint slot = (o.IsObject && st.Holder != 0 && st.Inherited == (uint)Heap.Items[(int)o.Ix] && st.Epoch == Epoch)
                            ? (st.Slot >= ACCESS_SLOT ? NIL : op == GET ? st.Holder : 0u)
                            : CachedSlot(c, o, op == GET);
                        if (slot == NIL)
                        {
                            if (op == GET && st.Key.Bits == Sym.LENGTH.Bits)
                            {
                                JsValue n = TypedLengthQuick(c, o);
                                if (!n.IsEmpty) { stack[(int)dst] = n; continue; }
                            }
                            Frames.Items[fi].Pc = pc;
                            JsValue v = AccessorHit(c, o, stack[(int)dst], op == GET, Funcs.Items[(int)frame.Func].Strict);
                            if (v.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            if (op == GET) stack[(int)dst] = v;
                        }
                        else if (slot != 0)
                        {
                            if (op == GET) stack[(int)dst] = new JsValue(Heap.Items[(int)slot]);
                            else Heap.Items[(int)slot] = stack[(int)dst].Bits;
                        }
                        else if (o.IsString && op == GET && st.Key.Bits == Sym.LENGTH.Bits)
                        {
                            stack[(int)dst] = JsValue.UInt(StrLen(o));
                        }
                        else
                        {
                            Frames.Items[fi].Pc = pc;
                            JsKey k = st.Key;
                            if (op == GET)
                            {
                                JsValue v = VmGet(o, k);
                                if (v.IsEmpty) return JsValue.Empty;
                                stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                stack[(int)dst] = v;
                            }
                            else
                            {
                                JsValue v = stack[(int)dst];
                                uint before = ClassOf(o) == CLASS_OBJECT ? ShapeOf(o.Ix) : 0u;
                                if (!AssignProperty(o, k, v, Funcs.Items[(int)frame.Func].Strict)) return JsValue.Empty;
                                stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                if (before != 0 && before != ShapeOf(o.Ix))
                                    CacheTransition(c, before, ShapeOf(o.Ix), k);
                            }
                            FillSite(c, o);
                        }
                        break;
                    }
                case CALL:
                case NEW:
                case DIRECT:
                case BARE_CALL:
                case INVOKE:
                    {
                        Frames.Items[fi].Pc = pc;
                        if (op == INVOKE)
                        {
                            c += frame.FirstSite;
                            JsValue o = stack[(int)(baseReg + b)];
                            ref Site st = ref sites[(int)c];
                            uint param = st.Parameter;
                            b = st.Scratch;
                            JsValue function;
                            if (o.IsObject && st.Slot == DATA_SLOT && st.Holder != 0 &&
                                st.Inherited == (uint)Heap.Items[(int)o.Ix] && st.Epoch == Epoch)
                            {
                                function = new JsValue(Heap.Items[(int)st.Holder]);
                            }
                            else
                            {
                                function = MethodLookup(c, o);
                                if (function.IsEmpty) return JsValue.Empty;
                                stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            }
                            stack[(int)(baseReg + b)] = function;
                            stack[(int)(baseReg + b + 1)] = o;
                            c = param == 0 ? 0u : 1u;
                            if (param != 0) stack[(int)(baseReg + b + 2)] = stack[(int)(baseReg + param - 1)];
                        }
                        else if (op == BARE_CALL)
                        {
                            stack[(int)(baseReg + b + 1)] = JsValue.Undefined;
                        }
                        Fuel--;
                        if (Fuel <= 0)
                        {
                            Safepoint();
                            if (!Poll()) return JsValue.Empty;
                            Refuel();
                        }
                        JsValue f = stack[(int)(baseReg + b)];
                        if (op == DIRECT && f.IsObject && f == Proto(F_EVAL))
                        {
                            JsValue arg = c > 0 ? stack[(int)(baseReg + b + 2)] : JsValue.Undefined;
                            JsValue result = DirectEval(arg, frame);
                            if (result.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            stack[(int)dst] = result;
                            continue;
                        }
                        JsValue target = op == NEW ? f : JsValue.Undefined;
                        byte kind = f.IsObject ? (byte)(Heap.Items[(int)f.Ix] >> 32) : (byte)0;
                        if (kind == CLASS_FUNCTION)
                        {
                            uint n = (uint)Heap.Items[(int)(f.Ix + 2)];
                            ref FuncInfo fn = ref Funcs.Items[(int)n];
                            if (op != NEW && Units[(int)fn.Unit].Realm == Realm && (fn.Leaf != 0 || fn.Expression.Op != 0) &&
                                fi < 16383 && (ulong)Top + fn.Regs <= MaxStack)
                            {
                                JsValue v = fn.Leaf != 0
                                    ? LeafValue(fn.Leaf, stack.AsSpan((int)(baseReg + b + 2), (int)c))
                                    : InlineExprEval(n, f, baseReg + b, c);
                                if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                            }
                            if (op != NEW && fn.Scalar != 0 && Units[(int)fn.Unit].Realm == Realm)
                            {
                                if (JitTier is not null)
                                {
                                    JsValue jv = JitTier.TryInvokeScalarFunction(f, n, baseReg + b + 2, c);
                                    if (HasException) return JsValue.Empty;
                                    if (!jv.IsEmpty)
                                    {
                                        stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                        stack[(int)dst] = jv;
                                        continue;
                                    }
                                }
                                JsValue v = ScalarCall(f, n, baseReg + b + 2, c);
                                if (HasException) return JsValue.Empty;
                                if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                            }
                            if (op != NEW && JitTier is not null && fn.JitState != SharpES.Jit.MicroJitTier.StateRejected && fn.Start != NIL && Units[(int)fn.Unit].Realm == Realm)
                            {
                                JsValue jv = JitTier.TryInvokeFunctionFast(f, n, fn.JitState, baseReg + b, c);
                                if (HasException) return JsValue.Empty;
                                if (!jv.IsEmpty)
                                {
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    stack[(int)dst] = jv;
                                    continue;
                                }
                            }
                            if (op != NEW && Options.EnableJit && JitTryCall is not null && Units[(int)fn.Unit].Realm == Realm)
                            {
                                JsValue jv = JitTryCall(this, n, baseReg + b + 2, c);
                                if (HasException) return JsValue.Empty;
                                if (!jv.IsEmpty)
                                {
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    stack[(int)dst] = jv;
                                    continue;
                                }
                            }
                            if (op != NEW && frame.Flags == 0 && (uint)Handlers.Count == frame.Handler &&
                                Funcs.Items[(int)frame.Func].Strict && TailReturn(code, pc, a))
                            {
                                uint start = frame.Window == NIL ? baseReg : frame.Window;
                                for (uint i = 0; i < c + 2; i++) stack[(int)(start + i)] = stack[(int)(baseReg + b + i)];
                                Frames.Truncate(fi);
                                Top = start + c + 2;
                                if (!PushFrame(start, c, JsValue.Undefined, frame.Dst)) return JsValue.Empty;
                                Frames.Items[fi].Window = start;
                            }
                            else
                            {
                                uint top = Top;
                                uint args = baseReg + b;
                                ulong end = (ulong)top + fn.Regs;
                                if (op != NEW && fn.Start != NIL && fi < 15999 &&
                                    end <= MaxStack && end <= (ulong)stack.Length &&
                                    Units[(int)fn.Unit].Realm == Realm &&
                                    !fn.AsyncFn && !fn.Generator &&
                                    fn.Kind is FuncKind.Normal or FuncKind.Method &&
                                    (fn.Strict || stack[(int)(args + 1)].IsObject))
                                {
                                    uint copied = Math.Min((uint)fn.Prefix, c);
                                    stack[(int)top] = JsValue.Undefined;
                                    stack[(int)(top + 1)] = new JsValue(Heap.Items[(int)(f.Ix + 3)]);
                                    stack[(int)(top + 2)] = stack[(int)(args + 1)];
                                    stack[(int)(top + 3)] = f;
                                    stack[(int)(top + 4)] = JsValue.Undefined;
                                    for (uint i = 0; i < copied; i++) stack[(int)(top + 5 + i)] = stack[(int)(args + 2 + i)];
                                    Top = (uint)end;
                                    frame = new Frame
                                    {
                                        Window = NIL,
                                        Pc = fn.Start + copied,
                                        Base = top,
                                        FirstSite = fn.FirstSite,
                                        Func = n,
                                        Dst = dst,
                                        Argc = c,
                                        Args = args + 2,
                                        Handler = (uint)Handlers.Count,
                                        Flags = 0,
                                        Realm = Realm,
                                        NewTarget = JsValue.Undefined
                                    };
                                    Frames.Push(frame);
                                    fi++;
                                    baseReg = top;
                                    pc = frame.Pc;
                                    continue;
                                }
                                if (!PushFrame(args, c, target, dst)) return JsValue.Empty;
                                fi++;
                            }
                            frame = Frames.Items[fi];
                            baseReg = frame.Base;
                            pc = frame.Pc;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        }
                        else if (kind == CLASS_NATIVE)
                        {
                            if (op != NEW)
                            {
                                byte q = QuickNumber(f);
                                if (q != 0)
                                {
                                    JsValue v = VmQuickNative(q, baseReg + b, c);
                                    if (!v.IsEmpty) { stack[(int)dst] = v; continue; }
                                }
                            }
                            if (op != NEW && (f == Proto(F_FUNCTION_APPLY) || f == Proto(F_FUNCTION_CALL)))
                            {
                                if (!ForwardCall(f, baseReg + b, c, dst, out bool forwarded)) return JsValue.Empty;
                                if (forwarded)
                                {
                                    fi++;
                                    frame = Frames.Items[fi];
                                    baseReg = frame.Base;
                                    pc = frame.Pc;
                                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                                    continue;
                                }
                            }
                            JsValue result = NativeWindow(f, baseReg + b + 2, c, target);
                            if (result.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            stack[(int)dst] = result;
                        }
                        else
                        {
                            JsValue thisVal = stack[(int)(baseReg + b + 1)];
                            JsValue[] callArgs = c == 0 ? Array.Empty<JsValue>() : stack.AsSpan((int)(baseReg + b + 2), (int)c).ToArray();
                            if (op == NEW && !IsConstructor(f))
                                return TypeErrorVal($"{CalleeText(true)} is not a constructor");
                            if (op != NEW && kind != CLASS_HOST_ALL && !IsCallable(f))
                                return TypeErrorVal($"{CalleeText(false)} is not a function");
                            JsValue result = op == NEW ? VmConstruct(f, callArgs) : VmCallOpen(f, thisVal, callArgs);
                            if (result.IsEmpty) return JsValue.Empty;
                            stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                            stack[(int)dst] = result;
                        }
                        break;
                    }
                case RET:
                case EXIT:
                case RESUME:
                    {
                        JsValue v = stack[(int)dst];
                        if (op == RET && frame.Flags == 0 && frame.Window == NIL &&
                            fi > entry && (uint)Handlers.Count == frame.Handler)
                        {
                            Top = baseReg;
                            Frames.Truncate(fi);
                            stack[(int)frame.Dst] = v;
                            fi--;
                            frame = Frames.Items[fi];
                            Realm = frame.Realm;
                            baseReg = frame.Base;
                            pc = frame.Pc;
                            continue;
                        }
                        JsValue mode = op == RESUME ? stack[(int)(dst + 1)] : op == EXIT ? JsValue.Null : JsValue.True;
                        if (mode == JsValue.False) return FailVal(v);
                        if (mode.IsUndefined) { stack[(int)baseReg] = v; continue; }
                        if (op == RESUME && mode.IsNull)
                        {
                            b = stack[(int)(dst + 2)].Ix;
                            c = stack[(int)(dst + 3)].Ix;
                        }
                        uint to = frame.Handler + (mode.IsNull ? c : 0u);
                        bool diverted = false;
                        while ((uint)Handlers.Count > to)
                        {
                            int last = Handlers.Count - 1;
                            Handler h = Handlers.Items[last];
                            Handlers.Truncate(last);
                            if (!h.Cleanup) continue;
                            stack[(int)h.Dst] = v;
                            stack[(int)(h.Dst + 1)] = mode;
                            stack[(int)(h.Dst + 2)] = JsValue.Raw(b);
                            stack[(int)(h.Dst + 3)] = JsValue.Raw(c);
                            stack[(int)(h.Dst + 4)] = stack[(int)baseReg];
                            stack[(int)(baseReg + 1)] = h.Env;
                            pc = h.Pc;
                            diverted = true;
                            break;
                        }
                        if (diverted) continue;
                        if (mode.IsNull)
                        {
                            if (op == RESUME) stack[(int)baseReg] = stack[(int)(dst + 4)];
                            stack[(int)(baseReg + 1)] = v;
                            pc = b;
                            continue;
                        }
                        if ((frame.Flags & FRAME_CONSTRUCT) != 0 && !v.IsObject)
                        {
                            uint savedRealm = Realm;
                            Realm = frame.CallerRealm;
                            try
                            {
                                FuncInfo info = Funcs.Items[(int)frame.Func];
                                if (!v.IsUndefined && Units[(int)info.Unit].Tree.Funcs[(int)info.Index].Kind == FuncKind.DerivedConstructor)
                                    return TypeErrorVal("Derived constructor returned a primitive");
                                v = stack[(int)(baseReg + 2)];
                                if (v.IsEmpty)
                                {
                                    uint slot = SharedThisSlot(frame);
                                    if (slot != 0) v = Val(slot);
                                }
                                if (v.IsEmpty) return ReferenceErrorVal("super() has not been called");
                            }
                            finally
                            {
                                Realm = savedRealm;
                            }
                        }
                        if ((frame.Flags & FRAME_RESUMED) != 0 && Hidden(frame.NewTarget, GEN_ASYNC).IsUndefined)
                        {
                            JsValue g = frame.NewTarget;
                            JsValue p = Hidden(g, GEN_PROMISE);
                            if (Hidden(g, GEN_STATE).Ix == GEN_S_RUNNING)
                            {
                                FinishGenerator(g);
                                VmResolvePromise(p, v);
                            }
                            v = p;
                        }
                        Handlers.Truncate((int)frame.Handler);
                        Top = frame.Window == NIL ? baseReg : frame.Window;
                        Frames.Truncate(fi);
                        if (fi == entry) return v;
                        stack = Stack.Items;
                        stack[(int)frame.Dst] = v;
                        fi--;
                        frame = Frames.Items[fi];
                        Realm = frame.Realm;
                        baseReg = frame.Base;
                        pc = frame.Pc;
                        code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                        break;
                    }
                case RAISE:
                    if (b == 1) return ReferenceErrorVal("Invalid left-hand side in assignment");
                    {
                        JsValue v = stack[(int)dst];
                        if (ClassOf(v) != CLASS_ERROR)
                        {
                            Thrown = v;
                            ThrownAt = CallerLocation();
                        }
                        return FailVal(v);
                    }
                case TRY:
                case FINALLY:
                    Handlers.Push(new Handler
                    {
                        Frame = (uint)fi,
                        Pc = b,
                        Env = stack[(int)(baseReg + 1)],
                        Dst = dst,
                        Cleanup = op == FINALLY
                    });
                    break;
                case END_TRY:
                    if ((uint)Handlers.Count > frame.Handler)
                        Handlers.Truncate(Handlers.Count - 1);
                    break;
                default:
                    Frames.Items[fi].Pc = pc;
                    if (!SlowOp(frame, op, dst, b, c)) return JsValue.Empty;
                    stack = Stack.Items; code = Code.Items; sites = Sites.Items; consts = Consts.Items;
                    break;
            }
        }
    }

    internal bool AssignProperty(JsValue o, JsKey k, JsValue x, bool strict)
    {
        if (!VmTrySet(o, k, x, out bool ok)) return false;
        if (strict && !ok)
        {
            string name = KeyText(k);
            return TypeError($"Cannot assign to read only property '{name}' of object");
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool SlowOp(Frame frame, uint op, uint dst, uint b, uint c)
    {
        uint baseReg = frame.Base;
        JsValue env = Stack.Items[(int)(baseReg + 1)];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        uint unit = info.Unit;
        JsValue x = Stack.Items[(int)dst];
        JsValue outVal = JsValue.Undefined;

        switch (op)
        {
            case CLASS_NEW:
                {
                    JsValue parent = Stack.Items[(int)(baseReg + b)];
                    outVal = MakeClass(unit, c, parent, env);
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case CLASS_MEMBER:
                {
                    JsValue name = Stack.Items[(int)(baseReg + b)];
                    return AddMember(unit, c, x, name, env);
                }
            case CLASS_INIT:
                {
                    JsValue list = StaticList(x);
                    return InitFields(x, list);
                }
            case NAME_VALUE:
                {
                    JsValue v = c == 0 ? UnitName(unit, b) : Stack.Items[(int)(baseReg + b)];
                    if (!ToKey(v, out JsKey key)) return false;
                    NameValue(x, key);
                    return true;
                }
            case HOME:
                {
                    JsValue v = Stack.Items[(int)(baseReg + c)];
                    if (!ToKey(v, out JsKey k)) return false;
                    JsValue home = Stack.Items[(int)(baseReg + b)];
                    SetHome(x, home, k);
                    return true;
                }
            case PRIVATE_KEY:
                {
                    JsValue name = UnitName(unit, b);
                    outVal = new JsValue(NewPrivateName(name).Bits);
                    break;
                }
            case BRAND:
                {
                    var key = new JsKey(Stack.Items[(int)(baseReg + b)].Bits);
                    if (!x.IsObject) return TypeError("Invalid private field receiver");
                    bool has = PrivateSlots.TryGetValue(x.Ix, out JsValue record) && FindProp(ShapeOf(record.Ix), key) != NIL;
                    if (c == 0)
                    {
                        if (!has) return TypeError("Private member not present");
                        return true;
                    }
                    outVal = JsValue.Bool(has);
                    break;
                }
            case SUPER_CALL:
                {
                    JsValue f = Stack.Items[(int)(baseReg + b)];
                    JsValue target = Stack.Items[(int)(baseReg + b + 1)];
                    JsValue list = Stack.Items[(int)(baseReg + c)];
                    if (!Elements(list, out ArenaVec<JsValue> args)) return false;
                    if (!f.IsObject) return TypeError("Invalid super");
                    JsValue parent = ProtoOf(f.Ix);
                    if (parent.IsEmpty) return false;
                    if (!IsConstructor(parent)) return TypeError("Invalid superclass");
                    outVal = VmApply(parent, JsValue.Undefined, args.AsReadOnlySpan(), target);
                    if (outVal.IsEmpty) return false;
                    if (!BindSuperThis(frame, outVal)) return false;
                    break;
                }
            case INIT_INSTANCE:
                {
                    JsValue f = Stack.Items[(int)(baseReg + b)];
                    if (ClassOf(f) != CLASS_FUNCTION) return TypeError("Invalid super");
                    JsValue fields = Hidden(f, 3);
                    return InitFields(x, fields);
                }
            case SUPER_BASE:
                if (b != 0) return ReferenceError("Cannot delete super property");
                if (ClassOf(x) != CLASS_FUNCTION) return TypeError("Invalid super");
                {
                    JsValue home = Hidden(x, 2);
                    if (!home.IsObject) return TypeError("Missing home object");
                    outVal = ProtoOf(home.Ix);
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case SUPER_GET:
            case SUPER_SET:
                {
                    JsValue receiver = Stack.Items[(int)(baseReg + b)];
                    JsValue parent = Stack.Items[(int)(baseReg + b + 1)];
                    if (!parent.IsObject) return TypeError("No superclass");
                    JsValue name = Stack.Items[(int)(baseReg + c)];
                    if (!ToKey(name, out JsKey key)) return false;
                    if (op == SUPER_GET)
                    {
                        outVal = VmGetProp(parent.Ix, key, receiver);
                        if (outVal.IsEmpty) return false;
                    }
                    else
                    {
                        if (!VmSetProp(parent.Ix, key, x, receiver, out bool ok)) return false;
                        if (!ok && info.Strict) return TypeError("Cannot set property");
                        return true;
                    }
                    break;
                }
            case REGEXP_LITERAL:
                {
                    JsValue source = UnitName(unit, b);
                    JsValue flags = UnitName(unit, c);
                    outVal = RegexpLiteral(source, flags);
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case BIG:
                {
                    if (!JsBig.TryFromLiteral(Units[(int)unit].Tree.Str(b), out BigInteger big))
                        return RangeError("BigInt too large");
                    outVal = StoreBig(big);
                    break;
                }
            case OBJECT:
                outVal = NewObject();
                break;
            case SPREAD:
                {
                    JsValue v = Stack.Items[(int)(baseReg + b)];
                    if (!Iterate(v, out JsIter it)) return false;
                    return AppendRest(x, it);
                }
            case COPY:
            case UNPACK:
                {
                    JsValue src = Stack.Items[(int)(baseReg + b)];
                    outVal = op == COPY ? x : NewObject();
                    JsValue omit = op == COPY ? JsValue.Undefined : Stack.Items[(int)(baseReg + c)];
                    if (!CopyProperties(outVal, src, omit)) return false;
                    break;
                }
            case DEFINE:
            case PROTO:
            case ACCESS:
            case METHOD:
                {
                    JsValue value = Stack.Items[(int)(baseReg + c)];
                    if (op == PROTO)
                    {
                        if (value.IsObject || value.IsNull)
                            if (!SetProtoOf(x.Ix, value, out _)) return false;
                    }
                    else
                    {
                        JsValue key = Stack.Items[(int)(baseReg + b)];
                        if (!ToKey(key, out JsKey k)) return false;
                        if (op == DEFINE)
                        {
                            Define(x, k, value);
                        }
                        else
                        {
                            var d = new Desc
                            {
                                Get = op == ACCESS ? value : JsValue.Undefined,
                                Set = op == METHOD ? value : JsValue.Undefined,
                                Value = JsValue.Undefined,
                                Flags = ENUMERABLE | CONFIGURABLE | HAS_ENUMERABLE | HAS_CONFIGURABLE | (op == ACCESS ? HAS_GET : HAS_SET)
                            };
                            if (!DefineOwn(x.Ix, k, d, out _)) return false;
                        }
                    }
                    return true;
                }
            case UN:
            case AS_NUM:
            case UPDATE:
            case TO_TEXT:
            case TO_KEY:
                {
                    JsValue v = Stack.Items[(int)(baseReg + b)];
                    if (op == UN) outVal = Unary(c, v);
                    else if (op == AS_NUM) outVal = ToNumeric(v);
                    else if (op == UPDATE)
                    {
                        JsValue one = v.IsBigInt ? NewBigInt(false, [1UL]) : JsValue.Int(1);
                        outVal = Binary(c, v, one);
                    }
                    else if (op == TO_TEXT) outVal = ToString(v);
                    else
                    {
                        if (!ToKey(v, out JsKey k)) return false;
                        outVal = KeyValue(k);
                    }
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case INDEX:
            case SETINDEX:
            case DEL:
                {
                    JsValue obj = Stack.Items[(int)(baseReg + b)];
                    JsValue key = Stack.Items[(int)(baseReg + c)];
                    if (obj.IsNullish)
                    {
                        string what = obj.IsNull ? "null" : "undefined";
                        if (op == DEL) return TypeError("Cannot convert undefined or null to object");
                        string name = ValueText(key);
                        return TypeError(op == INDEX
                            ? $"Cannot read properties of {what} (reading '{name}')"
                            : $"Cannot set properties of {what} (setting '{name}')");
                    }
                    if (!ToKey(key, out JsKey k)) return false;
                    if (IsPrivate(k))
                    {
                        JsValue result = PrivateAccess(obj, k, op == SETINDEX, x);
                        if (result.IsEmpty) return false;
                        if (op == INDEX) Stack.Items[(int)dst] = result;
                        return true;
                    }
                    if (op == INDEX)
                    {
                        outVal = VmGet(obj, k);
                        if (outVal.IsEmpty) return false;
                    }
                    else if (op == SETINDEX)
                    {
                        return AssignProperty(obj, k, x, info.Strict);
                    }
                    else
                    {
                        JsValue o = ToObject(obj);
                        if (o.IsEmpty) return false;
                        if (!Delete(o, k, out bool ok)) return false;
                        if (!ok && info.Strict) return TypeError("Cannot delete property");
                        outVal = JsValue.Bool(ok);
                    }
                    break;
                }
            case TO_ARGS:
                outVal = ArgumentsObject(frame, env);
                break;
            case REST:
                outVal = NewArray(ReadOnlySpan<JsValue>.Empty);
                for (uint i = b; i < frame.Argc; i++)
                    ArrayPush(outVal, Stack.Items[(int)(frame.Args + i)]);
                break;
            case CALL_LIST:
            case NEW_LIST:
            case DIRECT_LIST:
                {
                    JsValue f = Stack.Items[(int)(baseReg + b)];
                    JsValue thisVal = Stack.Items[(int)(baseReg + b + 1)];
                    JsValue list = Stack.Items[(int)(baseReg + c)];
                    if (!Elements(list, out ArenaVec<JsValue> args)) return false;
                    if (op == DIRECT_LIST && f.IsObject && f == Proto(F_EVAL))
                        outVal = DirectEval(args.Count == 0 ? JsValue.Undefined : args.Items[0], frame);
                    else
                        outVal = op == NEW_LIST ? VmConstruct(f, args.AsReadOnlySpan()) : VmCallOpen(f, thisVal, args.AsReadOnlySpan());
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case REENV:
                outVal = CopyScope(env);
                if (outVal.IsEmpty) return false;
                break;
            case SCOPE:
            case DYNAMIC:
                outVal = NewObjectWith(JsValue.Null, CLASS_ENV, 3);
                SetHidden(outVal, 0, env);
                if (op == SCOPE) SetHidden(outVal, 2, JsValue.Raw(b));
                if (op == DYNAMIC)
                {
                    JsValue value = Stack.Items[(int)(baseReg + b)];
                    JsValue o = ToObject(value);
                    if (o.IsEmpty) return false;
                    SetHidden(outVal, 1, o);
                }
                break;
            case PARAMETERS_DONE:
                if (ClassOf(env) == CLASS_ENV) SetHidden(env, 2, JsValue.Raw(2));
                return true;
            case DECLARE:
                {
                    JsKey k = UnitKey(unit, b);
                    if (c == 1)
                    {
                        JsValue global = Global();
                        if (!GetOwn(env.Ix, k, out Desc? ed)) return false;
                        if (ed.HasValue) return Redeclared(k);
                        if (!GetOwn(global.Ix, k, out Desc? gd)) return false;
                        if (!gd.HasValue) DefineFlags(global, k, x, WRITABLE | ENUMERABLE);
                    }
                    else
                    {
                        if (!GetOwn(env.Ix, k, out Desc? ed)) return false;
                        if (ed.HasValue) return Redeclared(k);
                        uint flags = c switch
                        {
                            2 => CONFIGURABLE,
                            3 => WRITABLE | ENUMERABLE,
                            4 => ENUMERABLE,
                            _ => HIDDEN
                        };
                        if (env == Realms.Items[(int)Realm].Lexical)
                        {
                            JsValue global = Global();
                            if (!GetOwn(global.Ix, k, out Desc? gd)) return false;
                            if (gd.HasValue && (gd.Value.Flags & CONFIGURABLE) == 0) return Redeclared(k);
                        }
                        DefineFlags(env, k, x, flags);
                    }
                    return true;
                }
            case CHECK:
                if (x.IsEmpty) return ReferenceError("Cannot access before initialization");
                return true;
            case CONST_ERR:
                if (c == 1 && !info.Strict) return true;
                return TypeError("Assignment to constant variable");
            case RESOLVE:
                {
                    JsKey key = UnitKey(unit, b);
                    if (!ResolveName(env, key, out JsValue owner, out _)) return false;
                    outVal = owner;
                    break;
                }
            case WITH_THIS:
                {
                    JsValue receiver = Stack.Items[(int)(baseReg + b)];
                    if (receiver != Global() && ClassOf(receiver) != CLASS_ENV) outVal = receiver;
                    break;
                }
            case READ:
            case WRITE:
            case DEL_NAME:
            case READ_AT:
            case WRITE_AT:
                {
                    bool bound = op == READ_AT || op == WRITE_AT;
                    JsKey key = UnitKey(unit, bound ? c : b);
                    JsValue start = (op == WRITE && c == 3) ? Hidden(env, 0) : env;
                    JsValue obj;
                    if (bound)
                    {
                        obj = Stack.Items[(int)(baseReg + b)];
                    }
                    else
                    {
                        if (!ResolveName(start, key, out obj, out _)) return false;
                    }
                    bool init = !bound && c != 0;
                    JsValue global = Global();
                    bool lexical = ClassOf(obj) == CLASS_ENV;
                    if (op == READ || op == READ_AT)
                    {
                        if (obj.IsUndefined)
                        {
                            if (!init) return ReferenceError($"{KeyText(key)} is not defined");
                        }
                        else
                        {
                            if (!lexical && obj != global)
                            {
                                if (!Has(obj, key, out bool has)) return false;
                                if (!has)
                                {
                                    if (info.Strict) return ReferenceError("Binding has been deleted");
                                    outVal = JsValue.Undefined;
                                }
                                else
                                {
                                    outVal = VmGet(obj, key);
                                    if (outVal.IsEmpty) return false;
                                }
                            }
                            else
                            {
                                if (lexical)
                                {
                                    if (!GetOwn(obj.Ix, key, out Desc? ld)) return false;
                                    if (ld.HasValue)
                                    {
                                        if ((ld.Value.Flags & ACCESSOR) != 0)
                                        {
                                            outVal = CallGetter(ld.Value.Get, obj);
                                            if (outVal.IsEmpty) return false;
                                        }
                                        else
                                        {
                                            outVal = ld.Value.Value;
                                            if (outVal.IsEmpty) return ReferenceError("Cannot access before initialization");
                                        }
                                    }
                                    else
                                    {
                                        outVal = JsValue.Undefined;
                                    }
                                }
                                else
                                {
                                    outVal = VmGet(obj, key);
                                    if (outVal.IsEmpty) return false;
                                }
                            }
                        }
                    }
                    else if (op == DEL_NAME)
                    {
                        if (lexical)
                        {
                            if (!GetOwn(obj.Ix, key, out Desc? d)) return false;
                            bool canDelete = d.HasValue && (d.Value.Flags & 7u) == PLAIN;
                            if (canDelete)
                            {
                                if (!Delete(obj, key, out bool delOk)) return false;
                                outVal = JsValue.Bool(delOk);
                            }
                            else
                            {
                                outVal = JsValue.False;
                            }
                        }
                        else if (obj.IsUndefined)
                        {
                            outVal = JsValue.True;
                        }
                        else
                        {
                            if (!Delete(obj, key, out bool delOk)) return false;
                            outVal = JsValue.Bool(delOk);
                        }
                    }
                    else
                    {
                        if (lexical)
                        {
                            if (!GetOwn(obj.Ix, key, out Desc? d)) return false;
                            if (d.HasValue)
                            {
                                Desc desc = d.Value;
                                if (!init && desc.Value.IsEmpty) return ReferenceError("Cannot access before initialization");
                                if (!init && !info.Strict && (desc.Flags & 7u) == ENUMERABLE) return true;
                                if (!init && (desc.Flags & WRITABLE) == 0) return TypeError("Assignment to constant variable");
                                DefineFlags(obj, key, x, desc.Flags & 7u);
                            }
                        }
                        else
                        {
                            if (bound && obj.IsObject && (info.Strict || obj != global))
                            {
                                if (!Has(obj, key, out bool has)) return false;
                                if (!has && info.Strict) return ReferenceError("Binding has been deleted");
                            }
                            if (obj.IsUndefined && info.Strict) return ReferenceError($"{KeyText(key)} is not defined");
                            if (!AssignProperty(obj.IsUndefined ? global : obj, key, x, info.Strict)) return false;
                        }
                        return true;
                    }
                    break;
                }
            case ACQUIRE:
                outVal = AcquireResource(x, Stack.Items[(int)(baseReg + b)], c == 4);
                if (outVal.IsEmpty) return false;
                break;
            case DISPOSE_NEXT:
                outVal = DisposeNext(baseReg + b);
                if (HasException) return false;
                break;
            case SUPPRESS:
                {
                    JsValue previous = Stack.Items[(int)(dst + 1)] == JsValue.False ? x : JsValue.Empty;
                    outVal = SuppressDisposal(Stack.Items[(int)(baseReg + b)], previous);
                    Stack.Items[(int)(dst + 1)] = JsValue.False;
                    break;
                }
            case IMPORT_CALL:
                return TypeError("Dynamic import is not configured");
            case IMPORT_META:
                return SyntaxError("Not in module");
            case ASYNC_ITER:
                {
                    if (!AsyncIterate(Stack.Items[(int)(baseReg + b)], out JsIter it)) return false;
                    outVal = NewStateObject(JsValue.Null, 0, [it.Object, it.Next]);
                    break;
                }
            case ASYNC_NEXT:
            case ASYNC_CLOSE:
                {
                    JsValue state = Stack.Items[(int)(baseReg + b)];
                    JsValue obj = Hidden(state, 1);
                    JsValue f = op == ASYNC_NEXT ? Hidden(state, 2) : VmGetMethod(obj, Sym.RETURN);
                    if (f.IsEmpty) return false;
                    if (op == ASYNC_CLOSE && f.IsUndefined) outVal = JsValue.Empty;
                    else
                    {
                        outVal = VmCall(f, obj, ReadOnlySpan<JsValue>.Empty);
                        if (outVal.IsEmpty) return false;
                    }
                    break;
                }
            case ASYNC_DELEGATE:
                outVal = AsyncDelegate(Stack.Items[(int)(baseReg + b)], x, baseReg + c);
                if (outVal.IsEmpty) return false;
                break;
            case NO_THROW:
                return TypeError("Missing throw method");
            case CHECK_RESULT:
                if (!x.IsObject) return TypeError("Iterator result is not an object");
                return true;
            case START_GEN:
                outVal = StartGenerator(frame, b, c);
                if (outVal.IsEmpty) return false;
                break;
            case DELEGATE:
                {
                    JsValue state = Stack.Items[(int)(baseReg + b)];
                    JsValue mode = Stack.Items[(int)(baseReg + c)];
                    outVal = DelegateStep(state, x, mode);
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case UNWRAP_ITER:
                {
                    if (!x.IsObject) return TypeError("Iterator result is not an object");
                    JsValue done = VmGet(x, Sym.DONE);
                    if (done.IsEmpty) return false;
                    bool finished = Truthy(done);
                    Stack.Items[(int)(baseReg + b)] = JsValue.Bool(finished);
                    if (!finished && c == 0) return true;
                    if (finished && c == 2) return true;
                    outVal = VmGet(x, Sym.VALUE);
                    if (outVal.IsEmpty) return false;
                    break;
                }
            case FOR_KEYS:
                {
                    JsValue src = Stack.Items[(int)(baseReg + b)];
                    uint shape = EnumerationShape(src);
                    if (shape != 0)
                    {
                        Stack.Items[(int)dst] = JsValue.Raw(shape);
                        return true;
                    }
                    JsValue keys = Enumerate(src);
                    if (keys.IsEmpty) return false;
                    outVal = NewStateObject(JsValue.Null, 0, [keys, src, JsValue.Raw(0)]);
                    break;
                }
            case ENUM_NEXT:
                {
                    JsValue state = Stack.Items[(int)(baseReg + b)];
                    JsValue keys = Hidden(state, 1);
                    JsValue src = Hidden(state, 2);
                    uint i = Hidden(state, 3).Ix;
                    outVal = JsValue.Empty;
                    uint len = ArrayLen(keys.Ix);
                    while (i < len)
                    {
                        JsValue key = ListGet(Elems(keys.Ix), i);
                        i++;
                        if (!ToKey(key, out JsKey k)) return false;
                        if (!src.IsObject) { outVal = key; break; }
                        if (!Has(src, k, out bool has)) return false;
                        if (has) { outVal = key; break; }
                    }
                    SetHidden(state, 3, JsValue.Raw(i));
                    break;
                }
            case ITER:
                {
                    JsValue src = Stack.Items[(int)(baseReg + b)];
                    if (!Iterate(src, out JsIter it)) return false;
                    outVal = NewStateObject(JsValue.Null, 0, [it.Object, it.Next, JsValue.False]);
                    break;
                }
            case NEXT:
            case CLOSE_ITER:
                {
                    JsValue state = op == NEXT ? Stack.Items[(int)(baseReg + b)] : x;
                    if (!state.IsObject) return true;
                    var it = new JsIter(Hidden(state, 1), Hidden(state, 2));
                    if (op == CLOSE_ITER)
                    {
                        if (Hidden(state, 3) != JsValue.True)
                        {
                            if (c != 0 && Stack.Items[(int)(baseReg + b)] == JsValue.False)
                            {
                                JsValue savedExc = Exc;
                                CloseIter(it);
                                Exc = savedExc;
                            }
                            else if (!CloseIter(it))
                            {
                                return false;
                            }
                        }
                        return true;
                    }
                    if (c == 2) outVal = NewArray(ReadOnlySpan<JsValue>.Empty);
                    if (Hidden(state, 3) != JsValue.True)
                    {
                        SetHidden(state, 3, JsValue.True);
                        if (c == 2)
                        {
                            uint root = Push(outVal);
                            try
                            {
                                if (!AppendRest(outVal, it)) return false;
                            }
                            finally
                            {
                                Top = root;
                            }
                        }
                        else if (c == 3 && PlainIterator(it) == 0)
                        {
                            JsValue result = VmCall(it.Next, it.Object, ReadOnlySpan<JsValue>.Empty);
                            if (result.IsEmpty) return false;
                            if (!result.IsObject) return TypeError("Iterator result must be an object");
                            JsValue done = VmGet(result, Sym.DONE);
                            if (done.IsEmpty) return false;
                            if (!Truthy(done)) SetHidden(state, 3, JsValue.False);
                        }
                        else
                        {
                            if (!Step(it, out JsValue val, out bool done)) return false;
                            if (!done)
                            {
                                outVal = val;
                                SetHidden(state, 3, JsValue.False);
                            }
                        }
                    }
                    if (c == 0 && Hidden(state, 3) == JsValue.True) outVal = JsValue.Empty;
                    break;
                }
            default:
                return SyntaxError("Unknown instruction");
        }

        Stack.Items[(int)dst] = outVal;
        return true;
    }

    internal bool ResolveName(JsValue env, JsKey key, out JsValue owner, out uint pos)
    {
        JsValue e = env;
        while (e.IsObject)
        {
            JsValue obj = Hidden(e, 1);
            if (obj.IsObject)
            {
                if (!Has(obj, key, out bool has)) { owner = JsValue.Undefined; pos = NIL; return false; }
                if (has)
                {
                    JsValue mask = VmGet(obj, Sym.AT_UNSCOPABLES);
                    if (mask.IsEmpty) { owner = JsValue.Undefined; pos = NIL; return false; }
                    if (!mask.IsObject) { owner = obj; pos = NIL; return true; }
                    JsValue skip = VmGet(mask, key);
                    if (skip.IsEmpty) { owner = JsValue.Undefined; pos = NIL; return false; }
                    if (!Truthy(skip)) { owner = obj; pos = NIL; return true; }
                }
            }
            uint found = FindProp(ShapeOf(e.Ix), key);
            if (found != NIL)
            {
                owner = e;
                pos = key.IsIndex ? NIL : found;
                return true;
            }
            e = Hidden(e, 0);
        }
        JsValue global = Global();
        if (!key.IsIndex && ClassOf(global) == CLASS_GLOBAL && (Heap.Items[(int)global.Ix] & HF_LAZY) == 0)
        {
            uint shape = ShapeOf(global.Ix);
            uint found = FindProp(shape, key);
            if (found != NIL) { owner = global; pos = found; return true; }
            uint proto = Shapes.Items[(int)shape].Proto;
            if (proto != 0)
            {
                if (!HasProp(proto, key, out bool hasProto)) { owner = JsValue.Undefined; pos = NIL; return false; }
                if (hasProto) { owner = global; pos = NIL; return true; }
            }
            owner = JsValue.Undefined;
            pos = NIL;
            return true;
        }
        if (!Has(global, key, out bool hasGlobal)) { owner = JsValue.Undefined; pos = NIL; return false; }
        owner = hasGlobal ? global : JsValue.Undefined;
        pos = NIL;
        return true;
    }

    internal bool Elements(JsValue list, out ArenaVec<JsValue> args)
    {
        if (!LengthOf(list, out ulong n)) { args = ArenaVec<JsValue>.Empty; return false; }
        if (n > MaxStack) { args = ArenaVec<JsValue>.Empty; return RangeError("Too many arguments"); }
        args = new ArenaVec<JsValue>((int)n);
        for (ulong i = 0; i < n; i++)
        {
            JsValue v = VmIndexFast(list, JsValue.Int((int)i));
            if (v.IsEmpty)
            {
                v = VmGet(list, JsKey.Index((uint)i));
                if (v.IsEmpty) return false;
            }
            args.Push(v);
        }
        return true;
    }

    internal bool CopyProperties(JsValue dst, JsValue src, JsValue omit)
    {
        if (src.IsNullish && omit.IsUndefined) return true;
        JsValue o = ToObject(src);
        if (o.IsEmpty) return false;
        if (!OwnKeys(o.Ix, out ArenaVec<JsKey> keys)) return false;
        for (int i = 0; i < keys.Count; i++)
        {
            JsKey k = keys.Items[i];
            bool skip = false;
            if (omit.IsObject)
            {
                uint omitLen = ArrayLen(omit.Ix);
                uint omitElems = Elems(omit.Ix);
                for (uint j = 0; j < omitLen; j++)
                {
                    JsValue v = ListGet(omitElems, j);
                    if (!ToKey(v, out JsKey ok)) return false;
                    if (ok == k) { skip = true; break; }
                }
            }
            if (skip) continue;
            if (!GetOwn(o.Ix, k, out Desc? d)) return false;
            if (d.HasValue && (d.Value.Flags & ENUMERABLE) != 0)
            {
                JsValue val = VmGet(o, k);
                if (val.IsEmpty) return false;
                if (!Create(dst, k, val)) return false;
            }
        }
        return true;
    }

    internal JsValue Enumerate(JsValue src)
    {
        JsValue result = NewArray(ReadOnlySpan<JsValue>.Empty);
        if (src.IsNullish) return result;
        JsValue o = ToObject(src);
        if (o.IsEmpty) return JsValue.Empty;
        var seen = new HashSet<ulong>();
        while (o.IsObject)
        {
            uint at = o.Ix;
            uint shape = ShapeOf(at);
            Shape s = Shapes.Items[(int)shape];
            if (s.Class == CLASS_OBJECT && (Heap.Items[(int)at] & HF_LAZY) == 0 && (s.Flags & SF_INDEXES) == 0 && Elems(at) == 0)
            {
                Prop[] props = Tables.Items[(int)s.Table].Props.Items;
                for (uint i = 0; i < s.Count; i++)
                {
                    Prop p = props[(int)i];
                    var k = new JsKey(p.Key);
                    if (k.IsString && seen.Add(p.Key) && (p.Flags & ENUMERABLE) != 0)
                        ArrayPush(result, new JsValue(p.Key));
                }
                if (s.Proto == 0) break;
                o = JsValue.Object(s.Proto);
                continue;
            }
            if (!OwnKeys(at, out ArenaVec<JsKey> keys)) return JsValue.Empty;
            for (int i = 0; i < keys.Count; i++)
            {
                JsKey k = keys.Items[i];
                if (k.IsSymbol || !seen.Add(k.Bits)) continue;
                if (!GetOwn(o.Ix, k, out Desc? d)) return JsValue.Empty;
                if (d.HasValue && (d.Value.Flags & ENUMERABLE) != 0)
                {
                    JsValue name = KeyValue(k);
                    ArrayPush(result, name);
                }
            }
            o = ProtoOf(o.Ix);
            if (o.IsEmpty) return JsValue.Empty;
        }
        return result;
    }

    private static bool TailReturn(uint[] code, uint at, uint result)
    {
        uint pc = at;
        for (int i = 0; i < 16; i++)
        {
            uint w = code[(int)pc];
            if ((w & 127u) == RET)
                return ((w & 128) != 0 ? code[(int)(pc + 1)] : ((w >> 8) & 255u)) == result;
            if ((w & 127u) != JMP) break;
            uint next = (w & 128) != 0 ? code[(int)(pc + 2)] : ((w >> 16) & 255u);
            if (next <= pc) break;
            pc = next;
        }
        return false;
    }
}
