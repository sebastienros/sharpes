using SharpES.Ast;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Mapped and unmapped `arguments` objects, plus legacy `fn.arguments` and `fn.caller`
/// (direct port of blood-browser arguments.blood &amp; lib_fundamentals.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal static bool MappedArguments(AstFunc f) =>
        f.UsesArguments && f.SimpleParams && !f.Strict;

    internal JsValue ArgumentsObject(Frame frame, JsValue env)
    {
        FuncInfo info = Funcs.Items[(int)frame.Func];
        AstFunc f = Units[(int)info.Unit].Tree.Funcs[(int)info.Index];
        bool mapped = MappedArguments(f);
        uint shape = RootShape(Proto(P_OBJECT).Ix, mapped ? CLASS_ARGUMENTS : CLASS_PLAIN_ARGUMENTS, mapped ? 2u : 0u, 4);
        shape = ShapeWith(shape, Sym.LENGTH, HIDDEN);
        shape = ShapeWith(shape, Sym.AT_ITERATOR, HIDDEN);
        if (mapped) shape = ShapeWith(shape, Sym.CALLEE, HIDDEN);
        JsValue obj = JsValue.Object(NewCell(shape));
        uint slots = obj.Ix + 2 + (mapped ? 2u : 0u);
        Heap.Items[(int)slots] = JsValue.UInt(frame.Argc).Bits;
        Heap.Items[(int)(slots + 1)] = Proto(F_ARRAY_VALUES).Bits;
        if (frame.Argc != 0)
        {
            uint list = NewList(frame.Argc);
            Heap.Items[(int)(obj.Ix + 1)] = list;
            ulong[] heap = Heap.Items;
            JsValue[] stack = Stack.Items;
            for (uint i = 0; i < frame.Argc; i++)
                heap[(int)(list + 1 + i)] = stack[(int)(frame.Args + i)].Bits;
        }
        if (mapped)
        {
            Heap.Items[(int)(slots + 2)] = Stack.Items[(int)(frame.Base + 3)].Bits;
            if (Units[(int)info.Unit].SharedParams.TryGetValue(info.Index, out ArenaVec<uint> names))
            {
                int n = names.Count;
                uint map = NewList((uint)Math.Min(n, (int)frame.Argc));
                SetHidden(obj, 0, env);
                SetHidden(obj, 1, JsValue.Cell(map));
                int i = n;
                while (i > 0)
                {
                    i--;
                    uint name = names.Items[i];
                    bool repeated = false;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (names.Items[j] == name) { repeated = true; break; }
                    }
                    if (repeated || (uint)i >= frame.Argc) continue;
                    JsValue key = UnitName(info.Unit, name);
                    ListSet(map, (uint)i, key);
                }
            }
            else
            {
                uint map = NewList(0);
                SetHidden(obj, 0, env);
                SetHidden(obj, 1, JsValue.Cell(map));
            }
        }
        else
        {
            JsValue poison = Proto(F_THROW_TYPE_ERROR);
            OrdinaryDefine(obj.Ix, Sym.CALLEE, Desc.Accessor(poison, poison, 0));
        }
        return obj;
    }

    internal JsValue VmSloppyArguments(JsValue f)
    {
        if (ClassOf(f) != CLASS_FUNCTION) return JsValue.Empty;
        FuncInfo info = Funcs.Items[(int)Hidden(f, 0).Ix];
        if (info.Index == 0 || info.Strict || Units[(int)info.Unit].Realm != Realm) return JsValue.Empty;
        AstFunc ast = Units[(int)info.Unit].Tree.Funcs[(int)info.Index];
        if (ast.IsGenerator || ast.IsAsync || ast.Kind != FuncKind.Normal) return JsValue.Empty;
        int i = Frames.Count;
        while (i > 0)
        {
            i--;
            Frame frame = Frames.Items[i];
            if (Stack.Items[(int)(frame.Base + 3)] != f) continue;
            JsValue obj = NewObjectWith(Proto(P_OBJECT), CLASS_PLAIN_ARGUMENTS, 0);
            DefineFlags(obj, Sym.LENGTH, JsValue.UInt(frame.Argc), HIDDEN);
            for (uint j = 0; j < frame.Argc; j++)
            {
                JsValue arg = Stack.Items[(int)(frame.Args + j)];
                PushElem(obj.Ix, j, arg);
            }
            DefineFlags(obj, Sym.AT_ITERATOR, Proto(F_ARRAY_VALUES), HIDDEN);
            if (ast.SimpleParams) DefineFlags(obj, Sym.CALLEE, f, HIDDEN);
            else
            {
                JsValue poison = Proto(F_THROW_TYPE_ERROR);
                OrdinaryDefine(obj.Ix, Sym.CALLEE, Desc.Accessor(poison, poison, 0));
            }
            return obj;
        }
        return JsValue.Null;
    }

    internal JsValue VmSloppyCaller(JsValue f)
    {
        if (ClassOf(f) != CLASS_FUNCTION) return JsValue.Empty;
        FuncInfo info = Funcs.Items[(int)Hidden(f, 0).Ix];
        AstFunc ast = Units[(int)info.Unit].Tree.Funcs[(int)info.Index];
        if (info.Strict || ast.IsGenerator || ast.IsAsync || ast.Kind != FuncKind.Normal) return JsValue.Empty;
        int i = Frames.Count;
        while (i > 1)
        {
            i--;
            if (Stack.Items[(int)(Frames.Items[i].Base + 3)] == f)
            {
                Frame frame = Frames.Items[i - 1];
                FuncInfo caller = Funcs.Items[(int)frame.Func];
                if (caller.Index == 0 || caller.Strict) break;
                return Stack.Items[(int)(frame.Base + 3)];
            }
        }
        return JsValue.Null;
    }
}
