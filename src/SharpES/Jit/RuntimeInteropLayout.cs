using MicroJit.Expressions;
using MicroJit.Runtime;

namespace SharpES.Jit;

/// <summary>
/// Zero-reflection, NativeAOT-safe CLR layout metadata for SharpES's managed runtime storage
/// (<see cref="JsRuntime"/>, <see cref="JsValue"/>[], <see cref="byte"/>[], and <see cref="ushort"/>[]),
/// probed once via MicroJit 0.4.2's <see cref="ClrObjectLayout"/> and <see cref="JitField"/> APIs.
/// </summary>
internal sealed class RuntimeInteropLayout
{
    private static RuntimeInteropLayout? s_instance;

    public readonly ClrArrayLayout JsValueArray;
    public readonly ClrArrayLayout ByteArray;
    public readonly ClrArrayLayout UShortArray;

    public readonly int StackItemsOffset;
    public readonly int LatinItemsOffset;
    public readonly int WideItemsOffset;

    private RuntimeInteropLayout(JsRuntime sample)
    {
        JsValueArray = ClrObjectLayout.GetArrayLayout<JsValue>();
        ByteArray = ClrObjectLayout.GetArrayLayout<byte>();
        UShortArray = ClrObjectLayout.GetArrayLayout<ushort>();

        // Probe embedded ArenaVec<T>.Items reference offsets inside JsRuntime with zero reflection.
        StackItemsOffset = JitField.Class(sample, static (JsRuntime rt) => ref rt.Stack.Items, "JsRuntime.Stack.Items").ByteOffset;
        LatinItemsOffset = JitField.Class(sample, static (JsRuntime rt) => ref rt.Latin.Items, "JsRuntime.Latin.Items").ByteOffset;
        WideItemsOffset = JitField.Class(sample, static (JsRuntime rt) => ref rt.Wide.Items, "JsRuntime.Wide.Items").ByteOffset;
    }

    public static RuntimeInteropLayout GetOrInit(JsRuntime sample)
    {
        RuntimeInteropLayout? cached = Volatile.Read(ref s_instance);
        if (cached is not null)
            return cached;

        var created = new RuntimeInteropLayout(sample);
        return Interlocked.CompareExchange(ref s_instance, created, null) ?? created;
    }
}
