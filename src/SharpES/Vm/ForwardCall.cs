using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Direct JS-frame forwarding for Function.prototype.call and Function.prototype.apply
/// (direct port of blood-browser forward_call.blood).
/// </summary>
public sealed partial class JsRuntime
{
    /// <summary>
    /// Attempt to forward a Function.prototype.call / .apply invocation directly onto the VM frame stack.
    /// Returns true on success with <paramref name="forwarded"/> indicating whether a frame was pushed,
    /// or false if an exception was thrown.
    /// </summary>
    internal bool ForwardCall(JsValue method, uint at, uint argc, uint dst, out bool forwarded)
    {
        forwarded = false;
        JsValue f = Stack.Items[(int)(at + 1)];
        if (ClassOf(f) != CLASS_FUNCTION) return true;
        FuncInfo info = Funcs.Items[(int)Hidden(f, 0).Ix];
        if (info.Generator || info.AsyncFn || Units[(int)info.Unit].Realm != Realm) return true;
        if (method == Proto(F_FUNCTION_CALL) && argc > 0)
        {
            if (!PushFrame(at + 1, argc - 1, JsValue.Undefined, dst)) return false;
            forwarded = true;
            return true;
        }
        JsValue receiver = argc > 0 ? Stack.Items[(int)(at + 2)] : JsValue.Undefined;
        JsValue list = argc > 1 ? Stack.Items[(int)(at + 3)] : JsValue.Undefined;
        if (!list.IsNullish && !list.IsObject) return true;
        ArenaVec<JsValue> args = ArenaVec<JsValue>.Empty;
        if (list.IsObject)
        {
            if (Depth >= MaxDepth || (RecursionGuard && Depth >= NativeLimit)) return true;
            Depth++;
            NoGc++;
            bool ok = Elements(list, out args);
            NoGc--;
            Depth--;
            if (!ok) return false;
        }
        uint top = Top;
        if ((ulong)top + (ulong)args.Count + 2 > MaxStack)
            return RangeError("Maximum call stack size exceeded");
        Push(f);
        Push(receiver);
        for (int i = 0; i < args.Count; i++) Push(args.Items[i]);
        if (!PushFrame(top, (uint)args.Count, JsValue.Undefined, dst)) return false;
        Frames.Items[Frames.Count - 1].Window = top;
        forwarded = true;
        return true;
    }
}
