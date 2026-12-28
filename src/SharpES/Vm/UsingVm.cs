using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Explicit Resource Management (`using` and `await using`) runtime support
/// (direct port of blood-browser using.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal JsValue AcquireResource(JsValue head, JsValue value, bool isAsync)
    {
        JsValue method = JsValue.Undefined;
        ulong mode = isAsync ? 1UL : 0UL;
        if (value.IsNullish)
        {
            if (!isAsync) return head;
        }
        else
        {
            if (!value.IsObject) return TypeErrorVal("Resource is not an object");
            if (isAsync)
            {
                method = VmGetMethod(value, Sym.AT_ASYNC_DISPOSE);
                if (method.IsEmpty) return JsValue.Empty;
            }
            if (method.IsUndefined)
            {
                method = VmGetMethod(value, Sym.AT_DISPOSE);
                if (method.IsEmpty) return JsValue.Empty;
                if (method.IsUndefined) return TypeErrorVal("Missing dispose method");
                if (isAsync) mode = 2UL;
            }
        }
        uint node = NewList(4);
        ListSet(node, 0, head);
        ListSet(node, 1, JsValue.Raw(mode));
        ListSet(node, 2, value);
        ListSet(node, 3, method);
        return JsValue.Cell(node);
    }

    internal JsValue DisposeNext(uint at)
    {
        while (Stack.Items[(int)at].IsCell)
        {
            uint list = Stack.Items[(int)at].Ix;
            ulong mode = ListGet(list, 1).Bits;
            if (mode == 0 && Stack.Items[(int)(at + 1)].IsUndefined)
            {
                Stack.Items[(int)(at + 1)] = JsValue.False;
                return JsValue.Undefined;
            }
            JsValue receiver = ListGet(list, 2);
            JsValue method = ListGet(list, 3);
            Stack.Items[(int)at] = ListGet(list, 0);
            if (method.IsUndefined)
            {
                if (Stack.Items[(int)(at + 1)] == JsValue.False)
                    Stack.Items[(int)(at + 1)] = JsValue.Undefined;
                continue;
            }
            if (mode == 2)
            {
                Stack.Items[(int)(at + 1)] = JsValue.True;
                JsValue r = VmCall(method, receiver, ReadOnlySpan<JsValue>.Empty);
                if (r.IsEmpty)
                {
                    JsValue v = Exc;
                    ClearException();
                    JsValue p = VmNewPromise();
                    VmRejectPromise(p, v);
                    return p;
                }
                return JsValue.Undefined;
            }
            JsValue res = VmCall(method, receiver, ReadOnlySpan<JsValue>.Empty);
            if (res.IsEmpty) return JsValue.Empty;
            if (mode == 1)
            {
                Stack.Items[(int)(at + 1)] = JsValue.True;
                return res;
            }
        }
        if (Stack.Items[(int)(at + 1)].IsUndefined)
        {
            Stack.Items[(int)(at + 1)] = JsValue.True;
            return JsValue.Undefined;
        }
        return JsValue.Empty;
    }
}
