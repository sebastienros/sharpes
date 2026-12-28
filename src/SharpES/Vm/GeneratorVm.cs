using System.Text;
using SharpES.Ast;
using SharpES.Parser;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Generators (`function*`, `yield`, `yield*`), async generator prototypes, and dynamic
/// `Function` / `GeneratorFunction` / `AsyncFunction` / `AsyncGeneratorFunction` constructors
/// (direct port of blood-browser generator.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal static uint FunctionProto(AstFunc f)
    {
        if (f.IsGenerator) return f.IsAsync ? P_ASYNC_GENERATOR_FUNCTION : P_GENERATOR_FUNCTION;
        return f.IsAsync ? P_ASYNC_FUNCTION : P_FUNCTION;
    }

    internal void InstallGenerators()
    {
        uint m = AddMod(new NativeMod(GeneratorDispatch));
        JsValue ctor = VmGet(Proto(P_FUNCTION), Sym.CONSTRUCTOR);
        if (ctor.IsEmpty) { ClearException(); ctor = JsValue.Undefined; }
        for (uint i = P_GENERATOR_FUNCTION; i <= P_ASYNC_GENERATOR_FUNCTION; i++)
        {
            JsValue p = Proto(i);
            string name = i == P_GENERATOR_FUNCTION ? "GeneratorFunction"
                : i == P_ASYNC_FUNCTION ? "AsyncFunction"
                : "AsyncGeneratorFunction";
            JsValue c = NewCtor(m, i, name, 1, p);
            if (ctor.IsObject) ChangeProto(c.Ix, ctor.Ix);
            ChangeProto(p.Ix, Proto(P_FUNCTION).Ix);
            DefineFlags(p, Sym.CONSTRUCTOR, c, CONFIGURABLE);
            SetTag(p, name);
            if (i == P_ASYNC_FUNCTION) continue;
            bool isAsync = i == P_ASYNC_GENERATOR_FUNCTION;
            JsValue g = Proto(isAsync ? P_ASYNC_GENERATOR : P_GENERATOR);
            if (isAsync) ChangeProto(g.Ix, Proto(P_ASYNC_ITERATOR).Ix);
            DefineFlags(p, Sym.PROTOTYPE, g, CONFIGURABLE);
            DefineFlags(g, Sym.CONSTRUCTOR, p, CONFIGURABLE);
            SetTag(g, isAsync ? "AsyncGenerator" : "Generator");
            uint first = isAsync ? 3u : 0u;
            Install(g, m,
            [
                new Def("next", first, 1),
                new Def("return", first + 1, 1),
                new Def("throw", first + 2, 1)
            ]);
        }
    }

    private static bool GeneratorDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue g = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        JsValue v = id >= P_GENERATOR_FUNCTION
            ? rt.VmDynamicFunction(id, a)
            : id >= 3
                ? rt.EnqueueGenerator(g, id - 3, x)
                : rt.GeneratorStep(g, id, x);
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    internal JsValue VmDynamicFunction(uint id, JsArgs a)
    {
        var sb = new StringBuilder(64);
        sb.Append(id == P_FUNCTION ? "(function "
            : id == P_GENERATOR_FUNCTION ? "(function* "
            : id == P_ASYNC_FUNCTION ? "(async function "
            : "(async function* ");
        sb.Append("anonymous(");
        for (uint i = 1; i < a.Argc; i++)
        {
            if (i > 1) sb.Append(',');
            JsValue arg = Arg(a, i - 1);
            if (!ToText(arg, out string part)) return JsValue.Empty;
            sb.Append(part);
        }
        int paramsEnd = Encoding.UTF8.GetByteCount(sb.ToString()) + 1;
        sb.Append("\n) {\n");
        if (a.Argc > 0)
        {
            JsValue body = Arg(a, a.Argc - 1);
            if (!ToText(body, out string bodyStr)) return JsValue.Empty;
            sb.Append(bodyStr);
        }
        sb.Append("\n})");
        string src = sb.ToString();
        if (!Poll()) return JsValue.Empty;
        if ((ulong)src.Length > HeapLimit)
        {
            Terminated = true;
            return RangeErrorVal("JavaScript source exceeds heap limit");
        }
        var options = new ParseOptions
        {
            DynamicParamsEnd = paramsEnd,
            WebCompat = id == P_FUNCTION
        };
        AstProgram tree;
        try
        {
            tree = JsParser.Parse(src, ParseGoal.Script, options);
        }
        catch (ParseSyntaxException ex)
        {
            return SyntaxErrorVal(ex.Message);
        }
        if (tree.Funcs.Count < 2 || FunctionProto(tree.Funcs[1]) != id || (int)tree.Funcs[1].To + 1 != tree.SourceLength)
            return SyntaxErrorVal("Invalid function source");
        JsValue proto = VmProtoFromNewTarget(id);
        if (proto.IsEmpty) return JsValue.Empty;
        JsValue f = EvalProgram(tree, "<Function>");
        if (f.IsEmpty) return JsValue.Empty;
        if (proto != Proto(id)) ChangeProto(f.Ix, proto.Ix);
        return f;
    }

    internal JsValue StartGenerator(Frame frame, uint pc, uint live)
    {
        JsValue f = Stack.Items[(int)(frame.Base + 3)];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        bool isAsync = Units[(int)info.Unit].Tree.Funcs[(int)info.Index].IsAsync;
        JsValue p = VmGet(f, Sym.PROTOTYPE);
        if (p.IsEmpty) return JsValue.Empty;
        JsValue proto = p.IsObject ? p : Proto(isAsync ? P_ASYNC_GENERATOR : P_GENERATOR);
        JsValue g = NewObjectWith(proto, CLASS_GENERATOR, 11);
        SetHidden(g, GEN_ASYNC, JsValue.Bool(isAsync));
        SaveFrame(frame, g, GEN_S_START, pc, 0, 0, live);
        return g;
    }

    internal void SaveFrame(Frame frame, JsValue g, uint state, uint pc, uint input, uint mode, uint regs)
    {
        uint count = (uint)Handlers.Count - frame.Handler;
        uint n = regs + 3 * count;
        JsValue data = Hidden(g, GEN_DATA);
        if (!data.IsCell || ListCap(data.Ix) < n)
        {
            data = JsValue.Cell(NewList(n));
            SetHidden(g, GEN_DATA, data);
        }
        uint list = data.Ix;
        JsValue[] stack = Stack.Items;
        for (uint i = 0; i < regs; i++) ListSet(list, i, stack[(int)(frame.Base + i)]);
        for (uint i = 0; i < count; i++)
        {
            Handler h = Handlers.Items[(int)(frame.Handler + i)];
            uint at = regs + i * 3;
            ListSet(list, at, JsValue.Raw(h.Pc));
            ListSet(list, at + 1, JsValue.Raw((ulong)(h.Dst - frame.Base) * 2UL + (h.Cleanup ? 1UL : 0UL)));
            ListSet(list, at + 2, h.Env);
        }
        ulong old = Hidden(g, GEN_COUNT).Bits;
        uint used = (uint)(old >> 16) + 3u * (uint)(old & 65535UL);
        uint cap = ListCap(list);
        uint clearEnd = Math.Min(used, cap);
        for (uint i = n; i < clearEnd; i++) ListSet(list, i, JsValue.Empty);
        SetHidden(g, GEN_STATE, JsValue.Raw(state));
        SetHidden(g, GEN_COUNT, JsValue.Raw(((ulong)regs << 16) | count));
        SetHidden(g, GEN_PC, JsValue.Raw(pc));
        SetHidden(g, GEN_INPUT, JsValue.Raw(input));
        SetHidden(g, GEN_MODE, JsValue.Raw(mode));
    }

    internal void FinishGenerator(JsValue g)
    {
        SetHidden(g, GEN_STATE, JsValue.Raw(GEN_S_DONE));
        SetHidden(g, GEN_DATA, JsValue.Undefined);
    }

    internal JsValue ResumeFrame(JsValue g, JsValue mode, JsValue input)
    {
        int depth = Frames.Count;
        int handler = Handlers.Count;
        uint baseReg = Top;
        try
        {
            uint list = Hidden(g, GEN_DATA).Ix;
            JsValue f = ListGet(list, 3);
            uint func = Hidden(f, 0).Ix;
            uint regs = Funcs.Items[(int)func].Regs;
            if (depth >= 16384 || (ulong)baseReg + regs > MaxStack)
                return RangeErrorVal("Maximum call stack size exceeded");
            if (RecursionGuard && (depth >= 16000 || Depth >= NativeLimit))
                return RangeErrorVal("Maximum call stack size exceeded");
            Depth++;
            try
            {
                Top = baseReg + regs;
                ReserveStack(Top);
                ulong saved = Hidden(g, GEN_COUNT).Bits;
                uint live = (uint)(saved >> 16);
                uint count = (uint)(saved & 65535UL);
                JsValue[] stack = Stack.Items;
                for (uint i = 0; i < live; i++) stack[(int)(baseReg + i)] = ListGet(list, i);
                for (uint i = live; i < regs; i++) stack[(int)(baseReg + i)] = JsValue.Undefined;
                for (uint i = 0; i < count; i++)
                {
                    uint at = live + i * 3;
                    ulong reg = ListGet(list, at + 1).Bits;
                    Handlers.Push(new Handler
                    {
                        Frame = (uint)depth,
                        Pc = ListGet(list, at).Ix,
                        Env = ListGet(list, at + 2),
                        Dst = baseReg + (uint)(reg >> 1),
                        Cleanup = (reg & 1) != 0
                    });
                }
                if (Hidden(g, GEN_STATE).Ix != GEN_S_START)
                {
                    Stack.Items[(int)(baseReg + Hidden(g, GEN_INPUT).Ix)] = input;
                    Stack.Items[(int)(baseReg + Hidden(g, GEN_MODE).Ix)] = mode;
                }
                Frames.Push(new Frame
                {
                    Window = NIL,
                    Pc = Hidden(g, GEN_PC).Ix,
                    Base = baseReg,
                    Func = func,
                    Dst = 0,
                    Args = baseReg,
                    Argc = 0,
                    Handler = (uint)handler,
                    Flags = FRAME_RESUMED,
                    Realm = Realm,
                    NewTarget = g,
                    FirstSite = Funcs.Items[(int)func].FirstSite
                });
                SetHidden(g, GEN_STATE, JsValue.Raw(GEN_S_RUNNING));
                JsValue v = RunFrames(depth, handler);
                if (v.IsEmpty)
                {
                    FinishGenerator(g);
                    return JsValue.Empty;
                }
                if (Hidden(g, GEN_STATE).Ix == GEN_S_RUNNING) FinishGenerator(g);
                return v;
            }
            finally
            {
                Depth--;
            }
        }
        finally
        {
            Frames.Truncate(depth);
            Handlers.Truncate(handler);
            Top = baseReg;
        }
    }

    internal JsValue GeneratorStep(JsValue g, uint id, JsValue x)
    {
        if (ClassOf(g) != CLASS_GENERATOR || Hidden(g, GEN_ASYNC) != JsValue.False)
            return TypeErrorVal("Not a Generator");
        uint state = Hidden(g, GEN_STATE).Ix;
        if (state == GEN_S_RUNNING) return TypeErrorVal("Generator is already running");
        if (state == GEN_S_DONE || (state == GEN_S_START && id != 0))
        {
            FinishGenerator(g);
            if (id == 2) return FailVal(x);
            return IterResult(id == 1 ? x : JsValue.Undefined, true);
        }
        JsValue mode = id == 0 ? JsValue.Undefined : JsValue.Bool(id == 1);
        JsValue result = ResumeFrame(g, mode, x);
        if (result.IsEmpty) return JsValue.Empty;
        uint after = Hidden(g, GEN_STATE).Ix;
        if (after == GEN_S_DELEGATE) return result;
        return IterResult(result, after == GEN_S_DONE);
    }

    internal JsValue DelegateStep(JsValue state, JsValue input, JsValue mode)
    {
        JsValue obj = Hidden(state, 1);
        JsValue next = Hidden(state, 2);
        if (mode.IsUndefined) return VmCall(next, obj, [input]);
        JsValue f = VmGetMethod(obj, mode == JsValue.True ? Sym.RETURN : Sym.THROW);
        if (f.IsEmpty) return JsValue.Empty;
        if (!f.IsUndefined) return VmCall(f, obj, [input]);
        if (mode == JsValue.True) return IterResult(input, true);
        if (!CloseIter(new JsIter(obj, next))) return JsValue.Empty;
        return TypeErrorVal("No throw method on delegated iterator");
    }
}
