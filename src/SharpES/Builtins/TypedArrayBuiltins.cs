using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ArrayBuffer, SharedArrayBuffer, DataView, %TypedArray% + all 12 concrete TypedArrays
/// (Int8Array..Float64Array, BigInt64Array, BigUint64Array, Float16Array), Uint8Array
/// base64/hex methods, quick element/length accessors, and Atomics.
/// Direct port of blood-browser typed.blood, typed_methods.blood, typed_quick.blood,
/// typed_encoding.blood, and typed_atomics.blood.
/// </summary>
public static class TypedArrayBuiltins
{
    private const uint OWN_ACCESS = 0x8000_0001u;
    private const byte Q_TYPED_LENGTH = 16;

    private static readonly string[] TypedNames =
    [
        "Int8Array", "Uint8Array", "Uint8ClampedArray", "Int16Array", "Uint16Array",
        "Int32Array", "Uint32Array", "BigInt64Array", "BigUint64Array",
        "Float16Array", "Float32Array", "Float64Array"
    ];

    private static readonly ulong[] Widths = [1, 1, 1, 2, 2, 4, 4, 8, 8, 2, 4, 8];
    private static readonly byte[] TypedShifts = [0, 0, 0, 1, 1, 2, 2, 3, 3, 1, 2, 3];

    private readonly struct ByteSpan
    {
        public readonly uint Index;
        public readonly ulong Off;
        public readonly ulong Bytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ByteSpan(uint index, ulong off, ulong bytes)
        {
            Index = index;
            Off = off;
            Bytes = bytes;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBigType(uint kind) => kind == 7 || kind == 8;

    public static void Install(JsRuntime rt)
    {
        InstallTyped(rt);
        InstallAtomics(rt);

        rt.TypedGetQuickHook = TypedGetQuick;
        rt.TypedSetQuickHook = TypedSetQuick;
        rt.TypedLengthQuickHook = TypedLengthQuick;
    }

    private static void InstallTyped(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(TypedDispatch));
        for (uint i = 0; i < 2; i++)
        {
            JsValue p = rt.Proto(P_ARRAY_BUFFER + i);
            string name = i == 0 ? "ArrayBuffer" : "SharedArrayBuffer";
            JsValue ctor = rt.NewCtor(m, i, name, 1, p);
            rt.DefineGlobal(name, ctor);
            rt.SetTag(p, name);
            rt.Install(ctor, m, [new Def("@@species", 2, 0, DefKind.Getter)]);
            rt.Install(p, m,
            [
                new Def("byteLength", 4 + 10 * i, 0, DefKind.Getter),
                new Def("maxByteLength", 5 + 10 * i, 0, DefKind.Getter),
                new Def(i == 0 ? "resizable" : "growable", 6 + 10 * i, 0, DefKind.Getter),
                new Def(i == 0 ? "resize" : "grow", 7 + 10 * i, 1),
                new Def("slice", 8 + 10 * i, 2)
            ]);
            if (i == 0)
            {
                rt.Install(ctor, m, [new Def("isView", 3, 1)]);
                rt.Install(p, m,
                [
                    new Def("detached", 9, 0, DefKind.Getter),
                    new Def("transfer", 10),
                    new Def("transferToFixedLength", 11),
                    new Def("immutable", 12, 0, DefKind.Getter),
                    new Def("sliceToImmutable", 13, 2),
                    new Def("transferToImmutable", 19)
                ]);
            }
        }

        JsValue dv = rt.Proto(P_DATA_VIEW);
        JsValue dvCtor = rt.NewCtor(m, 20, "DataView", 1, dv);
        rt.DefineGlobal("DataView", dvCtor);
        rt.SetTag(dv, "DataView");
        rt.Install(dv, m,
        [
            new Def("buffer", 21, 0, DefKind.Getter),
            new Def("byteOffset", 22, 0, DefKind.Getter),
            new Def("byteLength", 23, 0, DefKind.Getter)
        ]);

        JsValue common = rt.Proto(P_TYPED_ARRAY);
        JsValue baseCtor = rt.NewCtor(m, 70, "TypedArray", 0, common);
        rt.Install(baseCtor, m,
        [
            new Def("@@species", 2, 0, DefKind.Getter),
            new Def("from", 71, 1),
            new Def("of", 72)
        ]);
        rt.Install(common, m,
        [
            new Def("buffer", 73, 0, DefKind.Getter),
            new Def("byteOffset", 74, 0, DefKind.Getter),
            new Def("byteLength", 75, 0, DefKind.Getter),
            new Def("length", 76, 0, DefKind.Getter),
            new Def("@@toStringTag", 77, 0, DefKind.Getter)
        ]);

        JsKey sizeKey = rt.Key("BYTES_PER_ELEMENT");
        for (uint i = 0; i < 12; i++)
        {
            string name = TypedNames[i];
            JsValue p = rt.Proto(P_INT8_ARRAY + i);
            rt.ChangeProto(p.Ix, common.Ix);
            JsValue f = rt.NewCtor(m, 50 + i, name, 3, p);
            rt.ChangeProto(f.Ix, baseCtor.Ix);
            rt.DefineGlobal(name, f);
            if (i == 1) InstallByteEncoding(rt, f, p, m);
            JsValue width = JsValue.UInt(Widths[i]);
            rt.DefineFlags(p, sizeKey, width, 0);
            rt.DefineFlags(f, sizeKey, width, 0);
            if (i != 2)
            {
                string suffix = name[..^5];
                rt.Install(dv, m,
                [
                    new Def($"get{suffix}", 24 + i, 1),
                    new Def($"set{suffix}", 36 + i, 2)
                ]);
            }
        }

        InstallTypedMethods(rt, common, m);

        JsValue arrToStr = rt.Get(rt.Proto(P_ARRAY), Sym.TO_STRING);
        if (!arrToStr.IsEmpty && rt.IsCallable(arrToStr))
            rt.DefineFlags(common, Sym.TO_STRING, arrToStr, HIDDEN);
        else if (rt.HasException)
            rt.ClearException();
    }

    private static void InstallByteEncoding(JsRuntime rt, JsValue ctor, JsValue proto, uint m)
    {
        rt.Install(ctor, m,
        [
            new Def("fromHex", 120, 1),
            new Def("fromBase64", 121, 1)
        ]);
        rt.Install(proto, m,
        [
            new Def("setFromHex", 122, 1),
            new Def("setFromBase64", 123, 1),
            new Def("toHex", 124),
            new Def("toBase64", 125)
        ]);
    }

    private static void InstallTypedMethods(JsRuntime rt, JsValue p, uint m)
    {
        rt.Install(p, m,
        [
            new Def("at", 80, 1),
            new Def("set", 81, 1),
            new Def("subarray", 82, 2),
            new Def("slice", 83, 2),
            new Def("fill", 84, 1),
            new Def("copyWithin", 85, 2),
            new Def("reverse", 86),
            new Def("toReversed", 87),
            new Def("with", 88, 2),
            new Def("join", 89, 1),
            new Def("toLocaleString", 91),
            new Def("keys", 92),
            new Def("entries", 93),
            new Def("values", 94),
            new Def("includes", 95, 1),
            new Def("indexOf", 96, 1),
            new Def("lastIndexOf", 97, 1),
            new Def("every", 100, 1),
            new Def("some", 101, 1),
            new Def("map", 102, 1),
            new Def("filter", 103, 1),
            new Def("find", 104, 1),
            new Def("findIndex", 105, 1),
            new Def("findLast", 106, 1),
            new Def("findLastIndex", 107, 1),
            new Def("reduce", 108, 1),
            new Def("reduceRight", 109, 1),
            new Def("forEach", 110, 1),
            new Def("sort", 111, 1),
            new Def("toSorted", 112, 1)
        ]);
        JsValue f = rt.GetStr(p, "values");
        if (!f.IsEmpty) rt.DefineFlags(p, Sym.AT_ITERATOR, f, HIDDEN);
    }

    private static bool TypedDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = TypedCall(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static JsValue TypedCall(JsRuntime rt, uint id, JsArgs a)
    {
        if (id >= 120) return ByteEncoding(rt, id, a);
        if (id < 20) return BufferCall(rt, id, a);
        if (id < 50) return DataViewCall(rt, id, a);
        if (id < 62) return TypedCtor(rt, id - 50, a);
        if (id == 70) return rt.TypeErrorVal("Abstract TypedArray constructor");
        if (id >= 73 && id <= 77)
        {
            JsValue v = rt.This(a);
            if (rt.ClassOf(v) != CLASS_TYPED_ARRAY)
            {
                if (id == 77) return JsValue.Undefined;
                return rt.TypeErrorVal("Not a typed array");
            }
            if (id == 73) return rt.Hidden(v, 0);
            uint kind = rt.Hidden(v, 3).Ix;
            if (id == 77) return rt.Str(TypedNames[kind]);
            if (!TryViewSpan(rt, v, out ByteSpan span)) return JsValue.Int(0);
            return JsValue.UInt(id == 74 ? span.Off : id == 75 ? span.Bytes : span.Bytes / Widths[kind]);
        }
        return TypedMethod(rt, id, a);
    }

    // ============================================================================================
    // Buffer Helpers & ArrayBuffer / SharedArrayBuffer
    // ============================================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Detached(JsRuntime rt, JsValue buffer) => rt.Hidden(buffer, 0).AsInt < 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BufferSize(JsRuntime rt, JsValue buffer)
    {
        if (Detached(rt, buffer)) return 0;
        return (ulong)rt.Buffers[rt.Hidden(buffer, 0).AsInt].Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ImmutableBuffer(JsRuntime rt, JsValue b) => rt.Hidden(b, 3) == JsValue.True;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ImmutableView(JsRuntime rt, JsValue v) => ImmutableBuffer(rt, rt.Hidden(v, 0));

    private static bool CheckBufferSize(JsRuntime rt, ulong n)
    {
        if (n > 0x7FFF_FFFFUL || rt.BufferBytes + n > rt.HeapLimit)
            return rt.RangeError("Invalid buffer length");
        return true;
    }

    private static JsValue NewBuffer(JsRuntime rt, JsValue proto, ulong size, JsValue max, bool shared)
    {
        if (!CheckBufferSize(rt, size)) return JsValue.Empty;
        if (!max.IsUndefined && max.AsNum > 2147483647.0) return rt.RangeErrorVal("Unsupported maximum buffer length");
        if (!max.IsUndefined && size > max.AsNum) return rt.RangeErrorVal("Length exceeds maximum");

        JsValue o = rt.NewObjectWith(proto, CLASS_ARRAY_BUFFER, 4);
        int index;
        if (rt.FreeBuffers.Count > 0)
        {
            index = (int)rt.FreeBuffers.Pop();
            rt.Buffers[index] = size == 0 ? Array.Empty<byte>() : new byte[size];
        }
        else
        {
            index = rt.Buffers.Count;
            rt.Buffers.Add(size == 0 ? Array.Empty<byte>() : new byte[size]);
        }
        rt.BufferBytes += size;
        rt.Charge(size);
        rt.SetHidden(o, 0, JsValue.Int(index));
        rt.SetHidden(o, 1, max);
        rt.SetHidden(o, 2, JsValue.Bool(shared));
        rt.SetHidden(o, 3, JsValue.Undefined);
        return o;
    }

    private static void DetachBuffer(JsRuntime rt, JsValue o)
    {
        if (Detached(rt, o)) return;
        int i = rt.Hidden(o, 0).AsInt;
        rt.BufferBytes -= Math.Min(rt.BufferBytes, (ulong)rt.Buffers[i].Length);
        rt.Buffers[i] = Array.Empty<byte>();
        rt.FreeBuffers.Push((uint)i);
        rt.SetHidden(o, 0, JsValue.Int(-1));
    }

    internal static bool DetachArrayBuffer(JsRuntime rt, JsValue buffer)
    {
        if (rt.ClassOf(buffer) != CLASS_ARRAY_BUFFER || rt.Hidden(buffer, 2) == JsValue.True || ImmutableBuffer(rt, buffer))
            return rt.TypeError("Expected a detachable ArrayBuffer");
        DetachBuffer(rt, buffer);
        return true;
    }

    private static void CopyBufferPrefix(JsRuntime rt, JsValue dst, JsValue src, ulong start, ulong limit)
    {
        int from = rt.Hidden(src, 0).AsInt;
        int to = rt.Hidden(dst, 0).AsInt;
        byte[] srcBuf = rt.Buffers[from];
        byte[] dstBuf = rt.Buffers[to];
        ulong avail = (ulong)srcBuf.Length > start ? (ulong)srcBuf.Length - start : 0UL;
        ulong n = Math.Min((ulong)dstBuf.Length, Math.Min(avail, limit));
        if (n == 0) return;
        Buffer.BlockCopy(srcBuf, (int)start, dstBuf, 0, (int)n);
    }

    private static bool CopyElements(JsRuntime rt, JsValue dst, ulong to, JsValue src, ulong from, ulong count, bool snapshot = false)
    {
        if (rt.Hidden(dst, 3) != rt.Hidden(src, 3)) return false;
        if (!TryViewSpan(rt, src, out ByteSpan a) || !TryViewSpan(rt, dst, out ByteSpan b)) return false;
        ulong width = Widths[rt.Hidden(src, 3).Ix];
        if ((from + count) * width > a.Bytes || (to + count) * width > b.Bytes) return false;
        if (count == 0) return true;
        if (a.Index == b.Index && !snapshot) return false;
        Buffer.BlockCopy(rt.Buffers[(int)a.Index], (int)(a.Off + from * width),
                         rt.Buffers[(int)b.Index], (int)(b.Off + to * width),
                         (int)(count * width));
        return true;
    }

    private static bool ConvertElements(JsRuntime rt, JsValue dst, JsValue src, ulong count, out bool converted)
    {
        converted = false;
        uint from = rt.Hidden(src, 3).Ix;
        uint to = rt.Hidden(dst, 3).Ix;
        if (IsBigType(from) || IsBigType(to)) return true;
        if (!TryViewSpan(rt, src, out ByteSpan a) || !TryViewSpan(rt, dst, out ByteSpan b)) return true;
        ulong w = Widths[from];
        ulong v = Widths[to];
        if (a.Index == b.Index || count * w > a.Bytes || count * v > b.Bytes) return true;
        bool whole = from < 7 && to < 7 && to != 2;
        for (ulong i = 0; i < count; i++)
        {
            ulong raw = ReadBits(rt, a, i * w, w, true);
            ulong bits;
            if (whole)
            {
                bits = from switch
                {
                    0 => unchecked((ulong)(long)(sbyte)raw),
                    3 => unchecked((ulong)(long)(short)raw),
                    5 => unchecked((ulong)(long)(int)raw),
                    _ => raw
                };
            }
            else
            {
                bits = NumberBits(to, DecodeElement(rt, from, raw).AsNum);
            }
            WriteBits(rt, b, i * v, v, true, bits);
            if ((i & 65535) == 65535 && !rt.Poll()) return false;
        }
        converted = true;
        return true;
    }

    private static JsValue BufferCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue o = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        if (id == 2) return o;
        if (id == 3)
        {
            byte cls = rt.ClassOf(x);
            return JsValue.Bool(cls == CLASS_TYPED_ARRAY || cls == CLASS_DATA_VIEW);
        }
        if (id < 2)
        {
            if (rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Buffer requires new");
            if (!rt.ToIndex(x, out ulong n)) return JsValue.Empty;
            JsValue options = rt.Arg(a, 1);
            JsValue limit = JsValue.Undefined;
            if (options.IsObject)
            {
                limit = rt.GetStr(options, "maxByteLength");
                if (limit.IsEmpty) return JsValue.Empty;
            }
            JsValue max = JsValue.Undefined;
            if (!limit.IsUndefined)
            {
                if (!rt.ToIndex(limit, out ulong maxLen)) return JsValue.Empty;
                max = JsValue.UInt(maxLen);
            }
            if (!max.IsUndefined && n > max.AsNum) return rt.RangeErrorVal("Length exceeds maximum");
            JsValue proto = rt.ProtoFromNewTarget(P_ARRAY_BUFFER + id);
            if (proto.IsEmpty) return JsValue.Empty;
            return NewBuffer(rt, proto, n, max, id == 1);
        }

        bool shared = id >= 14 && id < 19;
        if (rt.ClassOf(o) != CLASS_ARRAY_BUFFER || rt.Hidden(o, 2) != JsValue.Bool(shared))
            return rt.TypeErrorVal("Incompatible buffer");
        ulong len = BufferSize(rt, o);
        JsValue maxVal = rt.Hidden(o, 1);
        uint op = shared ? id - 10 : id;
        if (op == 12) return JsValue.Bool(ImmutableBuffer(rt, o));
        if (op == 4) return JsValue.UInt(len);
        if (op == 5) return maxVal.IsUndefined || Detached(rt, o) ? JsValue.UInt(len) : maxVal;
        if (op == 6) return JsValue.Bool(!maxVal.IsUndefined);
        if (op == 9) return JsValue.Bool(Detached(rt, o));

        if (op == 7) // resize / grow
        {
            if (maxVal.IsUndefined) return rt.TypeErrorVal("Fixed length buffer");
            if (!rt.ToInteger(x, out double n)) return JsValue.Empty;
            if (Detached(rt, o)) return rt.TypeErrorVal("Detached buffer");
            ulong old = BufferSize(rt, o);
            if (n < 0.0 || n > maxVal.AsNum || (shared && n < old)) return rt.RangeErrorVal("Invalid resize");
            ulong size = (ulong)n;
            int idx = rt.Hidden(o, 0).AsInt;
            if (size <= old)
            {
                byte[] next = size == 0 ? Array.Empty<byte>() : new byte[size];
                if (size > 0) Buffer.BlockCopy(rt.Buffers[idx], 0, next, 0, (int)size);
                rt.Buffers[idx] = next;
                rt.BufferBytes -= old - size;
            }
            else
            {
                if (!CheckBufferSize(rt, size - old)) return JsValue.Empty;
                byte[] next = new byte[size];
                if (old > 0) Buffer.BlockCopy(rt.Buffers[idx], 0, next, 0, (int)old);
                rt.Buffers[idx] = next;
                rt.BufferBytes += size - old;
                rt.Charge(size - old);
            }
            return JsValue.Undefined;
        }

        if (op == 8 || op == 13) // slice / sliceToImmutable
        {
            if (Detached(rt, o)) return rt.TypeErrorVal("Detached buffer");
            if (!rt.ToPosition(x, len, 0, out ulong start)) return JsValue.Empty;
            if (!rt.ToPosition(rt.Arg(a, 1), len, len, out ulong end)) return JsValue.Empty;
            JsValue proto = rt.Proto(shared ? P_SHARED_ARRAY_BUFFER : P_ARRAY_BUFFER);
            ulong n = end > start ? end - start : 0UL;
            JsValue ctor = JsValue.Undefined;
            if (op == 8 && !ViewSpecies(rt, o, out ctor)) return JsValue.Empty;
            JsValue result = ctor.IsUndefined
                ? NewBuffer(rt, proto, n, JsValue.Undefined, shared)
                : rt.Construct(ctor, [JsValue.UInt(n)]);
            if (result.IsEmpty) return JsValue.Empty;
            if (rt.ClassOf(result) != CLASS_ARRAY_BUFFER || rt.Hidden(result, 2) != JsValue.Bool(shared)
                || Detached(rt, result) || ImmutableBuffer(rt, result) || result == o
                || BufferSize(rt, result) < n)
                return rt.TypeErrorVal("Invalid buffer species result");
            if (Detached(rt, o)) return rt.TypeErrorVal("Detached buffer");
            if (op == 13 && end > BufferSize(rt, o)) return rt.RangeErrorVal("Buffer shrank during slice");
            CopyBufferPrefix(rt, result, o, start, n);
            if (op == 13) rt.SetHidden(result, 3, JsValue.True);
            return result;
        }

        // transfer / transferToFixedLength / transferToImmutable
        ulong newSize = len;
        if (!x.IsUndefined && !rt.ToIndex(x, out newSize)) return JsValue.Empty;
        if (Detached(rt, o)) return rt.TypeErrorVal("Detached buffer");
        if (ImmutableBuffer(rt, o)) return rt.TypeErrorVal("Buffer cannot be detached");
        JsValue transferred = NewBuffer(rt, rt.Proto(P_ARRAY_BUFFER), newSize, op == 10 ? maxVal : JsValue.Undefined, false);
        if (transferred.IsEmpty) return JsValue.Empty;
        CopyBufferPrefix(rt, transferred, o, 0, ulong.MaxValue);
        if (op == 19) rt.SetHidden(transferred, 3, JsValue.True);
        DetachBuffer(rt, o);
        return transferred;
    }

    // ============================================================================================
    // Views, Element Encoding/Decoding, DataView & Core Hooks
    // ============================================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryViewSpan(JsRuntime rt, JsValue v, out ByteSpan span)
    {
        span = default;
        JsValue buffer = rt.Hidden(v, 0);
        if (Detached(rt, buffer)) return false;
        ulong size = BufferSize(rt, buffer);
        ulong off = (ulong)rt.Hidden(v, 1).AsNum;
        JsValue length = rt.Hidden(v, 2);
        if (off > size) return false;
        ulong bytes = length.IsUndefined ? size - off : (ulong)length.AsNum;
        if (bytes > size - off) return false;
        if (rt.ClassOf(v) == CLASS_TYPED_ARRAY)
            bytes -= bytes % Widths[rt.Hidden(v, 3).Ix];
        span = new ByteSpan((uint)rt.Hidden(buffer, 0).AsInt, off, bytes);
        return true;
    }

    internal static bool TryViewLength(JsRuntime rt, JsValue v, out ulong length)
    {
        if (!TryViewSpan(rt, v, out ByteSpan span))
        {
            length = 0;
            return false;
        }
        length = span.Bytes / Widths[rt.Hidden(v, 3).Ix];
        return true;
    }

    private static JsValue NewView(JsRuntime rt, JsValue proto, JsValue buffer, ulong off, JsValue bytes, uint kind, bool isData)
    {
        if (Detached(rt, buffer)) return rt.TypeErrorVal("Detached buffer");
        ulong size = BufferSize(rt, buffer);
        if (off > size || (!bytes.IsUndefined && (ulong)bytes.AsNum > size - off))
            return rt.RangeErrorVal("Invalid view length");
        JsValue v = rt.NewObjectWith(proto, isData ? CLASS_DATA_VIEW : CLASS_TYPED_ARRAY, 4);
        rt.SetHidden(v, 0, buffer);
        rt.SetHidden(v, 1, JsValue.UInt(off));
        rt.SetHidden(v, 2, bytes);
        rt.SetHidden(v, 3, JsValue.Raw(kind));
        return v;
    }

    private static JsValue ViewFromBuffer(JsRuntime rt, JsValue proto, JsValue buffer, JsArgs a, uint kind, bool isData)
    {
        ulong width = Widths[kind];
        if (!rt.ToIndex(rt.Arg(a, 1), out ulong off)) return JsValue.Empty;
        if (off % width != 0) return rt.RangeErrorVal("Unaligned offset");
        ulong initialSize = BufferSize(rt, buffer);
        if (isData)
        {
            if (Detached(rt, buffer)) return rt.TypeErrorVal("Detached buffer");
            if (off > initialSize) return rt.RangeErrorVal("Invalid byte offset");
        }
        JsValue n = rt.Arg(a, 2);
        JsValue explicitBytes = JsValue.Undefined;
        if (!n.IsUndefined)
        {
            if (!rt.ToIndex(n, out ulong elemCount)) return JsValue.Empty;
            explicitBytes = JsValue.UInt(elemCount * width);
        }
        if (Detached(rt, buffer)) return rt.TypeErrorVal("Detached buffer");
        ulong size = BufferSize(rt, buffer);
        if (off > size) return rt.RangeErrorVal("Invalid byte offset");
        JsValue bytes = explicitBytes;
        if (n.IsUndefined && rt.Hidden(buffer, 1).IsUndefined)
        {
            if ((size - off) % width != 0) return rt.RangeErrorVal("Unaligned length");
            bytes = JsValue.UInt(size - off);
        }
        if (isData && !bytes.IsUndefined && (ulong)bytes.AsNum > initialSize - off)
            return rt.RangeErrorVal("Invalid byte length");
        JsValue p = isData ? rt.ProtoFromNewTarget(P_DATA_VIEW) : proto;
        if (p.IsEmpty) return JsValue.Empty;
        return NewView(rt, p, buffer, off, bytes, kind, isData);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadBits(JsRuntime rt, ByteSpan span, ulong pos, ulong width, bool le)
    {
        byte[] b = rt.Buffers[(int)span.Index];
        int at = (int)(span.Off + pos);
        if (le)
        {
            return width switch
            {
                1 => b[at],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at, 2)),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at, 4)),
                8 => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at, 8)),
                _ => 0UL
            };
        }
        return width switch
        {
            1 => b[at],
            2 => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at, 2)),
            4 => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at, 4)),
            8 => BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at, 8)),
            _ => 0UL
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBits(JsRuntime rt, ByteSpan span, ulong pos, ulong width, bool le, ulong raw)
    {
        byte[] b = rt.Buffers[(int)span.Index];
        int at = (int)(span.Off + pos);
        if (le)
        {
            switch (width)
            {
                case 1: b[at] = (byte)raw; break;
                case 2: BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at, 2), (ushort)raw); break;
                case 4: BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at, 4), (uint)raw); break;
                case 8: BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at, 8), raw); break;
            }
        }
        else
        {
            switch (width)
            {
                case 1: b[at] = (byte)raw; break;
                case 2: BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at, 2), (ushort)raw); break;
                case 4: BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at, 4), (uint)raw); break;
                case 8: BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(at, 8), raw); break;
            }
        }
    }

    private static JsValue ToBigIntValue(JsRuntime rt, JsValue v, bool allowNumber)
    {
        JsValue x = rt.ToPrimitive(v, Hint.Number);
        if (x.IsEmpty) return JsValue.Empty;
        if (x.IsBigInt) return x;
        if (x.IsBool) return x == JsValue.True ? rt.NewBigInt(false, [1UL]) : rt.NewBigInt(false, ReadOnlySpan<ulong>.Empty);
        if (x.IsString)
        {
            string s = rt.ToUtf8(x);
            if (!JsBig.TryFromText(s.AsSpan(), out BigInteger n)) return rt.SyntaxErrorVal("Invalid BigInt");
            return rt.StoreBig(n);
        }
        if (x.IsNumber && allowNumber)
        {
            if (!JsBig.TryFromF64(x.AsNum, out BigInteger n)) return rt.RangeErrorVal("BigInt requires an integer");
            return rt.StoreBig(n);
        }
        return rt.TypeErrorVal("Cannot convert to BigInt");
    }

    private static bool EncodeElement(JsRuntime rt, uint kind, JsValue value, out ulong raw)
    {
        if (IsBigType(kind))
        {
            JsValue v = ToBigIntValue(rt, value, false);
            if (v.IsEmpty) { raw = 0; return false; }
            ReadOnlySpan<ulong> limbs = rt.BigIntDigits(v);
            if (limbs.IsEmpty) { raw = 0; return true; }
            raw = rt.BigIntNegative(v) ? unchecked(0UL - limbs[0]) : limbs[0];
            return true;
        }
        if (!rt.ToNumber(value, out double num)) { raw = 0; return false; }
        raw = NumberBits(kind, num);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NumberBits(uint kind, double n) => kind switch
    {
        2 => JsNum.ToUInt8Clamp(n),
        9 => BitConverter.HalfToUInt16Bits((Half)n),
        10 => BitConverter.SingleToUInt32Bits((float)n),
        11 => BitConverter.DoubleToUInt64Bits(n),
        _ => JsNum.ToUInt32(n)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static JsValue DecodeElement(JsRuntime rt, uint kind, ulong raw) => kind switch
    {
        0 => JsValue.Int((sbyte)raw),
        1 or 2 or 4 or 6 => JsValue.UInt(raw),
        3 => JsValue.Int((short)raw),
        5 => JsValue.Int(unchecked((int)raw)),
        7 or 8 => DecodeBigInt(rt, kind, raw),
        9 => JsValue.Num((double)BitConverter.UInt16BitsToHalf((ushort)raw)),
        10 => JsValue.Num(BitConverter.UInt32BitsToSingle((uint)raw)),
        _ => JsValue.Num(BitConverter.UInt64BitsToDouble(raw))
    };

    private static JsValue DecodeBigInt(JsRuntime rt, uint kind, ulong raw)
    {
        if (raw == 0) return rt.NewBigInt(false, ReadOnlySpan<ulong>.Empty);
        bool neg = kind == 7 && unchecked((long)raw) < 0;
        ulong mag = neg ? unchecked(0UL - raw) : raw;
        return rt.NewBigInt(neg, [mag]);
    }

    private static JsValue DataViewCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue x = rt.Arg(a, 0);
        if (id == 20)
        {
            if (rt.NewTarget.IsUndefined || rt.ClassOf(x) != CLASS_ARRAY_BUFFER)
                return rt.TypeErrorVal("Expected a buffer");
            return ViewFromBuffer(rt, JsValue.Undefined, x, a, 0, true);
        }
        JsValue v = rt.This(a);
        if (rt.ClassOf(v) != CLASS_DATA_VIEW) return rt.TypeErrorVal("Not a DataView");
        if (id == 21) return rt.Hidden(v, 0);
        if (id >= 36 && ImmutableView(rt, v)) return rt.TypeErrorVal("Immutable buffer");
        if (id <= 23 && !TryViewSpan(rt, v, out _)) return JsValue.Int(0);

        ulong pos = 0;
        if (id >= 24 && !rt.ToIndex(x, out pos)) return JsValue.Empty;
        bool isSet = id >= 36;
        uint kind = id < 24 ? 0u : isSet ? id - 36 : id - 24;
        ulong raw = 0;
        if (isSet && !EncodeElement(rt, kind, rt.Arg(a, 1), out raw)) return JsValue.Empty;
        bool le = rt.Truthy(rt.Arg(a, isSet ? 2u : 1u));

        if (!TryViewSpan(rt, v, out ByteSpan span)) return rt.TypeErrorVal("Invalid view");
        if (id == 22) return JsValue.UInt(span.Off);
        if (id == 23) return JsValue.UInt(span.Bytes);
        ulong width = Widths[kind];
        if (pos + width > span.Bytes) return rt.RangeErrorVal("Outside DataView");
        if (isSet)
        {
            WriteBits(rt, span, pos, width, le, raw);
            return JsValue.Undefined;
        }
        return DecodeElement(rt, kind, ReadBits(rt, span, pos, width, le));
    }

    // ---- Core TypedArray Object Hooks ----

    internal static ulong TypedLength(JsRuntime rt, JsValue v)
    {
        if (!TryViewSpan(rt, v, out ByteSpan span)) return 0;
        return span.Bytes / Widths[rt.Hidden(v, 3).Ix];
    }

    internal static JsValue TypedRead(JsRuntime rt, JsValue v, ulong index)
    {
        if (!TryViewSpan(rt, v, out ByteSpan span)) return JsValue.Undefined;
        uint kind = rt.Hidden(v, 3).Ix;
        ulong width = Widths[kind];
        if (index >= span.Bytes / width) return JsValue.Undefined;
        return DecodeElement(rt, kind, ReadBits(rt, span, index * width, width, true));
    }

    internal static bool TypedWrite(JsRuntime rt, JsValue v, ulong index, JsValue x)
    {
        uint kind = rt.Hidden(v, 3).Ix;
        if (ImmutableView(rt, v)) return rt.TypeError("Immutable buffer");
        if (!EncodeElement(rt, kind, x, out ulong raw)) return false;
        if (!TryViewSpan(rt, v, out ByteSpan span)) return true;
        ulong width = Widths[kind];
        if (index < span.Bytes / width) WriteBits(rt, span, index * width, width, true, raw);
        return true;
    }

    internal static bool TypedIndex(JsRuntime rt, JsKey k, out ulong index)
    {
        if (k.IsIndex) { index = k.Ix; return true; }
        if (!k.IsString) { index = 0; return false; }
        var s = new JsValue(k.Bits);
        if (rt.StrLen(s) > 25) { index = 0; return false; }
        string text = rt.ToUtf8(s);
        if (text == "-0") { index = ulong.MaxValue; return true; }
        Chars c = rt.CharsOf(s);
        if (!c.Wide && text == JsNum.ToText(JsNum.FromText(rt.Narrow(c))))
        {
            index = ulong.MaxValue;
            return true;
        }
        index = 0;
        return false;
    }

    internal static bool TypedDefine(JsRuntime rt, JsValue v, ulong index, Desc d, out bool ok)
    {
        ok = false;
        if (index >= TypedLength(rt, v) || d.IsAccessor) return true;
        if (ImmutableView(rt, v))
        {
            if ((d.Flags & (CONFIGURABLE | WRITABLE)) != 0 || ((d.Flags & HAS_ENUMERABLE) != 0 && (d.Flags & ENUMERABLE) == 0))
                return true;
            JsValue current = TypedRead(rt, v, index);
            ok = (d.Flags & HAS_VALUE) == 0 || rt.SameValue(current, d.Value);
            return true;
        }
        if (((d.Flags & HAS_CONFIGURABLE) != 0 && (d.Flags & CONFIGURABLE) == 0)
            || ((d.Flags & HAS_ENUMERABLE) != 0 && (d.Flags & ENUMERABLE) == 0)
            || ((d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) == 0))
            return true;
        if ((d.Flags & HAS_VALUE) != 0 && !TypedWrite(rt, v, index, d.Value)) return false;
        ok = true;
        return true;
    }

    // ---- Quick VM Hooks (typed_quick.blood) ----

    internal static JsValue TypedGetQuick(JsRuntime rt, uint o, uint index)
    {
        JsValue buffer = rt.Val(o + 2);
        JsValue place = rt.Hidden(buffer, 0);
        JsValue off = rt.Val(o + 3);
        JsValue size = rt.Val(o + 4);
        if (!off.IsInt || !size.IsInt || !place.IsInt || place.AsInt < 0) return JsValue.Empty;
        byte[] b = rt.Buffers[place.AsInt];
        ulong from = (uint)off.AsInt;
        ulong bytes = (uint)size.AsInt;
        if (from + bytes > (ulong)b.Length) return JsValue.Empty;
        uint kind = rt.Val(o + 5).Ix;
        ulong at = (ulong)index << TypedShifts[kind];
        if (at >= bytes) return JsValue.Undefined;
        int pos = (int)(from + at);
        return kind switch
        {
            1 or 2 => JsValue.Int(b[pos]),
            0 => JsValue.Int((sbyte)b[pos]),
            3 => JsValue.Int(BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(pos, 2))),
            4 => JsValue.Int(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos, 2))),
            5 => JsValue.Int(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(pos, 4))),
            6 => JsValue.UInt(BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos, 4))),
            10 => JsValue.Num(BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos, 4)))),
            11 => JsValue.Num(BitConverter.UInt64BitsToDouble(BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(pos, 8)))),
            _ => JsValue.Empty
        };
    }

    internal static JsValue TypedLengthQuick(JsRuntime rt, uint site, JsValue v)
    {
        uint o = v.Ix;
        if (rt.Sites.Items[(int)site].Slot == OWN_ACCESS || rt.KindOf(o) != CLASS_TYPED_ARRAY) return JsValue.Empty;
        JsValue f = rt.Val((uint)rt.Heap.Items[(int)rt.Sites.Items[(int)site].Holder] + 1);
        if (!f.IsObject || rt.KindOf(f.Ix) != CLASS_NATIVE || rt.QuickNumber(f) != Q_TYPED_LENGTH) return JsValue.Empty;
        JsValue place = rt.Hidden(rt.Val(o + 2), 0);
        JsValue off = rt.Val(o + 3);
        JsValue size = rt.Val(o + 4);
        if (!off.IsInt || !size.IsInt || !place.IsInt || place.AsInt < 0) return JsValue.Empty;
        ulong bytes = (uint)size.AsInt;
        if ((ulong)(uint)off.AsInt + bytes > (ulong)rt.Buffers[place.AsInt].Length) return JsValue.Empty;
        return JsValue.UInt(bytes >> TypedShifts[rt.Val(o + 5).Ix]);
    }

    internal static bool TypedSetQuick(JsRuntime rt, uint o, uint index, JsValue x)
    {
        if (!x.IsNumber) return false;
        JsValue buffer = rt.Val(o + 2);
        JsValue place = rt.Hidden(buffer, 0);
        JsValue off = rt.Val(o + 3);
        JsValue size = rt.Val(o + 4);
        if (!off.IsInt || !size.IsInt || !place.IsInt || place.AsInt < 0 || ImmutableBuffer(rt, buffer)) return false;
        uint kind = rt.Val(o + 5).Ix;
        if (kind >= 7 && kind <= 9) return false;
        byte[] b = rt.Buffers[place.AsInt];
        ulong from = (uint)off.AsInt;
        ulong bytes = (uint)size.AsInt;
        if (from + bytes > (ulong)b.Length) return false;
        ulong at = (ulong)index << TypedShifts[kind];
        if (at >= bytes) return true;
        int pos = (int)(from + at);
        switch (kind)
        {
            case 2:
                b[pos] = x.IsInt
                    ? (byte)(x.AsInt < 0 ? 0 : x.AsInt > 255 ? 255 : x.AsInt)
                    : JsNum.ToUInt8Clamp(x.AsNum);
                break;
            case 10:
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(pos, 4), BitConverter.SingleToUInt32Bits((float)x.AsNum));
                break;
            case 11:
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(pos, 8), BitConverter.DoubleToUInt64Bits(x.AsNum));
                break;
            default:
                uint raw = x.IsInt ? x.Ix : JsNum.ToUInt32(x.AsNum);
                if (kind <= 1) b[pos] = (byte)raw;
                else if (kind <= 4) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(pos, 2), (ushort)raw);
                else BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(pos, 4), raw);
                break;
        }
        return true;
    }

    // ============================================================================================
    // TypedArray Constructors & Prototype Methods (typed.blood + typed_methods.blood)
    // ============================================================================================

    private static JsValue TypedAlloc(JsRuntime rt, JsValue proto, uint kind, ulong length)
    {
        if (length > 0x7FFF_FFFFUL) return rt.RangeErrorVal("Invalid typed array length");
        ulong bytes = length * Widths[kind];
        JsValue buffer = NewBuffer(rt, rt.Proto(P_ARRAY_BUFFER), bytes, JsValue.Undefined, false);
        if (buffer.IsEmpty) return JsValue.Empty;
        return NewView(rt, proto, buffer, 0, JsValue.UInt(bytes), kind, false);
    }

    private static bool TypedIterValues(JsRuntime rt, JsValue x, JsValue method, out ArenaVec<JsValue> values)
    {
        values = ArenaVec<JsValue>.Empty;
        if (method.IsUndefined) return true;
        JsValue o = rt.Call(method, x, ReadOnlySpan<JsValue>.Empty);
        if (o.IsEmpty) return false;
        if (!o.IsObject) return rt.TypeError("Expected iterator");
        JsValue next = rt.Get(o, Sym.NEXT);
        if (next.IsEmpty) return false;
        var it = new JsIter(o, next);
        while (true)
        {
            if (!rt.Step(it, out JsValue v, out bool done)) return false;
            if (done) break;
            if ((ulong)values.Count >= rt.HeapLimit / 16) return rt.RangeError("Too many iterator results");
            values.Push(v);
        }
        return true;
    }

    private static JsValue TypedCtor(JsRuntime rt, uint kind, JsArgs a)
    {
        if (rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Typed arrays require new");
        JsValue x = rt.Arg(a, 0);
        ulong length = 0;
        if (!x.IsObject && !rt.ToIndex(x, out length)) return JsValue.Empty;
        JsValue proto = rt.ProtoFromNewTarget(P_INT8_ARRAY + kind);
        if (proto.IsEmpty) return JsValue.Empty;
        if (rt.ClassOf(x) == CLASS_ARRAY_BUFFER) return ViewFromBuffer(rt, proto, x, a, kind, false);
        if (!x.IsObject) return TypedAlloc(rt, proto, kind, length);

        bool typed = rt.ClassOf(x) == CLASS_TYPED_ARRAY;
        if (typed && (!TryViewSpan(rt, x, out _) || IsBigType(kind) != IsBigType(rt.Hidden(x, 3).Ix)))
            return rt.TypeErrorVal("Invalid typed array source");
        JsValue method = JsValue.Undefined;
        if (!typed)
        {
            method = rt.GetMethod(x, Sym.AT_ITERATOR);
            if (method.IsEmpty) return JsValue.Empty;
        }
        if (!TypedIterValues(rt, x, method, out ArenaVec<JsValue> values)) return JsValue.Empty;
        ulong n;
        if (typed) n = TypedLength(rt, x);
        else if (method.IsUndefined) { if (!rt.LengthOf(x, out n)) return JsValue.Empty; }
        else n = (ulong)values.Count;

        JsValue v = TypedAlloc(rt, proto, kind, n);
        if (v.IsEmpty) return JsValue.Empty;
        if (typed)
        {
            if (CopyElements(rt, v, 0, x, 0, n)) return v;
            if (!ConvertElements(rt, v, x, n, out bool converted)) return JsValue.Empty;
            if (converted) return v;
        }
        for (ulong i = 0; i < n; i++)
        {
            JsValue item = typed ? TypedRead(rt, x, i)
                : method.IsUndefined ? rt.Get(x, JsKey.Index((uint)i))
                : values.Items[(int)i];
            if (item.IsEmpty) return JsValue.Empty;
            if (!TypedWrite(rt, v, i, item)) return JsValue.Empty;
            if ((i & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
        }
        return v;
    }

    private static bool ViewSpecies(JsRuntime rt, JsValue v, out JsValue species)
    {
        species = JsValue.Undefined;
        JsValue ctor = rt.Get(v, Sym.CONSTRUCTOR);
        if (ctor.IsEmpty) return false;
        if (ctor.IsUndefined) return true;
        if (!ctor.IsObject) return rt.TypeError("Expected a constructor object");
        JsValue s = rt.Get(ctor, Sym.AT_SPECIES);
        if (s.IsEmpty) return false;
        if (s.IsNullish) return true;
        if (!rt.IsConstructor(s)) return rt.TypeError("Invalid species constructor");
        species = s;
        return true;
    }

    private static JsValue TypedSpecies(JsRuntime rt, JsValue src, uint kind, ulong length)
    {
        if (!ViewSpecies(rt, src, out JsValue f)) return JsValue.Empty;
        if (f.IsUndefined) return TypedAlloc(rt, rt.Proto(P_INT8_ARRAY + kind), kind, length);
        JsValue v = rt.Construct(f, [JsValue.UInt(length)]);
        if (v.IsEmpty) return JsValue.Empty;
        return CheckedSpecies(rt, v, kind, length, true);
    }

    private static JsValue CheckedSpecies(JsRuntime rt, JsValue v, uint kind, ulong length, bool writing)
    {
        if (rt.ClassOf(v) != CLASS_TYPED_ARRAY || !TryViewSpan(rt, v, out _) || TypedLength(rt, v) < length
            || IsBigType(rt.Hidden(v, 3).Ix) != IsBigType(kind) || (writing && ImmutableView(rt, v)))
            return rt.TypeErrorVal("Invalid typed array species result");
        return v;
    }

    private static bool AppendString(JsRuntime rt, ref StrBuf b, JsValue s)
    {
        if ((ulong)b.Len + rt.StrLen(s) > Math.Min(rt.HeapLimit, (ulong)MAX_STRING))
            return rt.RangeError("Invalid string length");
        b.PushValue(rt, s);
        return true;
    }

    private static JsValue TypedMethod(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue v = rt.This(a);
        if (id == 71 || id == 72) return TypedStatic(rt, id, a);
        if (rt.ClassOf(v) != CLASS_TYPED_ARRAY || (id != 82 && !TryViewSpan(rt, v, out _)))
            return rt.TypeErrorVal("Invalid typed array");

        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);
        ulong len = TypedLength(rt, v);
        uint kind = rt.Hidden(v, 3).Ix;
        ulong width = Widths[kind];
        if ((id == 81 || (id >= 84 && id <= 86) || id == 111) && ImmutableView(rt, v))
            return rt.TypeErrorVal("Immutable buffer");
        if (id >= 100) return TypedEach(rt, id, a, v, len, kind);

        if (id == 80) // at
        {
            if (!rt.ToInteger(x, out double i)) return JsValue.Empty;
            if (i < 0.0) i += len;
            if (i < 0.0 || i >= len) return JsValue.Undefined;
            return TypedRead(rt, v, (ulong)i);
        }

        if (id == 81) // set
        {
            if (!rt.ToIndex(y, out ulong off)) return JsValue.Empty;
            if (!TryViewSpan(rt, v, out _)) return rt.TypeErrorVal("Invalid target");
            ulong available = TypedLength(rt, v);
            JsValue src = rt.ToObject(x);
            if (src.IsEmpty) return JsValue.Empty;
            bool typed = rt.ClassOf(src) == CLASS_TYPED_ARRAY;
            if (typed && (!TryViewSpan(rt, src, out _) || IsBigType(kind) != IsBigType(rt.Hidden(src, 3).Ix)))
                return rt.TypeErrorVal("Invalid source");
            ulong count;
            if (typed) count = TypedLength(rt, src);
            else if (!rt.LengthOf(src, out count)) return JsValue.Empty;
            if (off + count > available) return rt.RangeErrorVal("Source too large");
            if (typed && CopyElements(rt, v, off, src, 0, count, snapshot: true)) return JsValue.Undefined;

            bool overlap = typed && rt.Hidden(src, 0) == rt.Hidden(v, 0);
            JsValue[]? temp = null;
            if (overlap)
            {
                if (count > rt.HeapLimit / 8) return rt.RangeErrorVal("Source too large");
                temp = new JsValue[(int)count];
                for (ulong i = 0; i < count; i++) temp[(int)i] = TypedRead(rt, src, i);
            }
            for (ulong i = 0; i < count; i++)
            {
                JsValue item = overlap ? temp![(int)i] : typed ? TypedRead(rt, src, i) : rt.Get(src, JsKey.Index((uint)i));
                if (item.IsEmpty) return JsValue.Empty;
                if (!TypedWrite(rt, v, off + i, item)) return JsValue.Empty;
                if ((i & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
            }
            return JsValue.Undefined;
        }

        if (id == 82 || id == 83) // subarray / slice
        {
            if (!rt.ToPosition(x, len, 0, out ulong start)) return JsValue.Empty;
            if (!rt.ToPosition(y, len, len, out ulong endPos)) return JsValue.Empty;
            ulong count = endPos > start ? endPos - start : 0UL;
            JsValue p = rt.Proto(P_INT8_ARRAY + kind);
            if (id == 82)
            {
                ulong offset = (ulong)rt.Hidden(v, 1).AsNum + start * width;
                JsValue bytes = y.IsUndefined && rt.Hidden(v, 2).IsUndefined ? JsValue.Undefined : JsValue.UInt(count * width);
                if (!ViewSpecies(rt, v, out JsValue ctor)) return JsValue.Empty;
                if (ctor.IsUndefined) return NewView(rt, p, rt.Hidden(v, 0), offset, bytes, kind, false);
                JsValue buffer = rt.Hidden(v, 0);
                JsValue result = bytes.IsUndefined
                    ? rt.Construct(ctor, [buffer, JsValue.UInt(offset)])
                    : rt.Construct(ctor, [buffer, JsValue.UInt(offset), JsValue.UInt(count)]);
                if (result.IsEmpty) return JsValue.Empty;
                return CheckedSpecies(rt, result, kind, 0, false);
            }
            JsValue dest = TypedSpecies(rt, v, kind, count);
            if (dest.IsEmpty) return JsValue.Empty;
            if (count > 0 && !TryViewSpan(rt, v, out _)) return rt.TypeErrorVal("Invalid view");
            ulong curLen = TypedLength(rt, v);
            ulong left = Math.Min(count, curLen > start ? curLen - start : 0UL);
            if (CopyElements(rt, dest, 0, v, start, left)) return dest;
            for (ulong i = 0; i < left; i++)
            {
                JsValue item = TypedRead(rt, v, i + start);
                if (!TypedWrite(rt, dest, i, item)) return JsValue.Empty;
                if ((i & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
            }
            return dest;
        }

        if (id == 84 || id == 85) // fill / copyWithin
        {
            ulong raw = 0;
            if (id == 84 && !EncodeElement(rt, kind, x, out raw)) return JsValue.Empty;
            ulong target = 0;
            if (id == 85 && !rt.ToPosition(x, len, 0, out target)) return JsValue.Empty;
            if (!rt.ToPosition(y, len, 0, out ulong start)) return JsValue.Empty;
            if (!rt.ToPosition(rt.Arg(a, 2), len, len, out ulong end)) return JsValue.Empty;
            if (!TryViewSpan(rt, v, out ByteSpan span)) return rt.TypeErrorVal("Invalid view");
            ulong n = Math.Min(span.Bytes / width, len);
            ulong endClamped = Math.Min(end, n);
            ulong count = Math.Min(n > target ? n - target : 0UL, endClamped > start ? endClamped - start : 0UL);
            if (count == 0) return v;

            byte[] buf = rt.Buffers[(int)span.Index];
            if (id == 85)
            {
                Buffer.BlockCopy(buf, (int)(span.Off + start * width), buf, (int)(span.Off + target * width), (int)(count * width));
            }
            else if (width == 1)
            {
                buf.AsSpan((int)(span.Off + start), (int)count).Fill((byte)raw);
            }
            else
            {
                for (ulong i = 0; i < count; i++)
                    WriteBits(rt, span, (start + i) * width, width, true, raw);
            }
            return v;
        }

        if (id >= 86 && id <= 88) // reverse / toReversed / with
        {
            double at = 0.0;
            if (id == 88 && !rt.ToInteger(x, out at)) return JsValue.Empty;
            if (at < 0.0) at += len;
            ulong replace = 0;
            if (id == 88 && !EncodeElement(rt, kind, y, out replace)) return JsValue.Empty;
            if (id == 88 && (at < 0.0 || at >= TypedLength(rt, v))) return rt.RangeErrorVal("Invalid index");
            JsValue dest = id == 86 ? v : TypedAlloc(rt, rt.Proto(P_INT8_ARRAY + kind), kind, len);
            if (dest.IsEmpty) return JsValue.Empty;
            if (!TryViewSpan(rt, v, out ByteSpan src)) return rt.TypeErrorVal("Invalid view");
            if (!TryViewSpan(rt, dest, out ByteSpan dst)) return rt.TypeErrorVal("Invalid view");
            ulong limit = id == 86 ? len / 2 : len;
            ulong atU = id == 88 ? (ulong)at : 0UL;
            for (ulong i = 0; i < limit; i++)
            {
                ulong j = id == 88 ? i : len - 1 - i;
                ulong bits;
                if (id == 88 && i == atU) bits = replace;
                else if (j >= src.Bytes / width)
                {
                    if (!EncodeElement(rt, kind, JsValue.Undefined, out bits)) return JsValue.Empty;
                }
                else bits = ReadBits(rt, src, j * width, width, true);
                if (id == 86) WriteBits(rt, src, j * width, width, true, ReadBits(rt, src, i * width, width, true));
                WriteBits(rt, dst, i * width, width, true, bits);
            }
            return dest;
        }

        if (id <= 91) // join / toLocaleString
        {
            JsValue sep = id != 89 || x.IsUndefined ? rt.StrUnit(',') : rt.ToString(x);
            if (sep.IsEmpty) return JsValue.Empty;
            StrBuf b = StrBuf.New();
            for (ulong i = 0; i < len; i++)
            {
                if (i > 0 && !AppendString(rt, ref b, sep)) return JsValue.Empty;
                JsValue val = TypedRead(rt, v, i);
                if (!val.IsUndefined)
                {
                    JsValue item = id == 91 ? rt.Invoke(val, Sym.TO_LOCALE_STRING, ReadOnlySpan<JsValue>.Empty) : val;
                    if (item.IsEmpty) return JsValue.Empty;
                    JsValue s = rt.ToString(item);
                    if (s.IsEmpty) return JsValue.Empty;
                    if (!AppendString(rt, ref b, s)) return JsValue.Empty;
                }
                if ((i & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
            }
            return rt.Build(b);
        }

        if (id <= 94) // keys / entries / values
            return IteratorBuiltins.ArrayIterator(rt, v, id - 91);

        // includes (95) / indexOf (96) / lastIndexOf (97)
        JsValue miss = id == 95 ? JsValue.False : JsValue.Int(-1);
        if (len == 0) return miss;
        double startD;
        if (id == 97 && a.Argc < 2) startD = len - 1.0;
        else if (!rt.ToInteger(y, out startD)) return JsValue.Empty;
        if (startD < 0.0) startD += len;
        if (id == 97 && startD < 0.0) return miss;
        ulong idx = id == 97
            ? (startD >= len - 1.0 ? len - 1 : (ulong)startD)
            : (startD <= 0.0 ? 0UL : startD >= len ? len : (ulong)startD);

        if (width == 1 && x.IsNumber && idx < len && TryViewSpan(rt, v, out ByteSpan byteSpan) && byteSpan.Bytes >= len)
        {
            double xNum = x.AsNum;
            int iv = (int)xNum;
            byte bv = (byte)iv;
            int check = kind == 0 ? (sbyte)bv : bv;
            if ((double)check != xNum) return miss;
            ReadOnlySpan<byte> slice = rt.Buffers[(int)byteSpan.Index].AsSpan((int)byteSpan.Off, (int)len);
            if (id == 97)
            {
                int found = slice[..((int)idx + 1)].LastIndexOf(bv);
                return found >= 0 ? JsValue.UInt((ulong)found) : miss;
            }
            int at = slice[(int)idx..].IndexOf(bv);
            if (id == 95) return JsValue.Bool(at >= 0);
            return at >= 0 ? JsValue.UInt(idx + (ulong)at) : miss;
        }

        while (idx < len)
        {
            JsValue val = TypedRead(rt, v, idx);
            if (id == 95 && rt.SameValueZero(val, x)) return JsValue.True;
            if (id != 95 && !val.IsUndefined && rt.StrictEq(val, x)) return JsValue.UInt(idx);
            if (id == 97) { if (idx == 0) break; idx--; }
            else idx++;
        }
        return miss;
    }

    private static JsValue TypedTarget(JsRuntime rt, JsValue ctor, ulong n)
    {
        JsValue result = rt.Construct(ctor, [JsValue.UInt(n)]);
        if (result.IsEmpty) return JsValue.Empty;
        if (rt.ClassOf(result) != CLASS_TYPED_ARRAY || ImmutableView(rt, result) || !TryViewSpan(rt, result, out _) || TypedLength(rt, result) < n)
            return rt.TypeErrorVal("Invalid typed array result");
        return result;
    }

    private static JsValue TypedFromString(JsRuntime rt, JsValue ctor, JsValue text, JsValue map, JsValue receiver)
    {
        Chars c = rt.CharsOf(text);
        ulong n = c.Len;
        if (c.Wide)
        {
            n = 0;
            uint at = 0;
            while (at < c.Len)
            {
                Chars now = rt.CharsOf(text);
                at = IteratorBuiltins.CharEnd(rt, now, at);
                n++;
                if ((n & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
            }
        }
        JsValue result = TypedTarget(rt, ctor, n);
        if (result.IsEmpty) return JsValue.Empty;
        uint pos = 0;
        for (ulong i = 0; i < n; i++)
        {
            Chars now = rt.CharsOf(text);
            uint end = IteratorBuiltins.CharEnd(rt, now, pos);
            JsValue val = rt.Substring(text, pos, end);
            pos = end;
            if (!map.IsUndefined)
            {
                val = rt.Call(map, receiver, [val, JsValue.UInt(i)]);
                if (val.IsEmpty) return JsValue.Empty;
            }
            if (!TypedWrite(rt, result, i, val)) return JsValue.Empty;
            if ((i & 4095) == 0 && !rt.Poll()) return JsValue.Empty;
        }
        return result;
    }

    private static JsValue TypedStatic(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue ctor = rt.This(a);
        if (!rt.IsConstructor(ctor)) return rt.TypeErrorVal("Expected a constructor");
        JsValue map = id == 71 ? rt.Arg(a, 1) : JsValue.Undefined;
        if (!map.IsUndefined && !rt.IsCallable(map)) return rt.TypeErrorVal("Expected a callback");
        JsValue x = rt.Arg(a, 0);
        JsValue method = JsValue.Undefined;
        if (id == 71)
        {
            method = rt.GetMethod(x, Sym.AT_ITERATOR);
            if (method.IsEmpty) return JsValue.Empty;
            if (!IteratorBuiltins.WalksString(rt, x, method, out bool walks)) return JsValue.Empty;
            if (walks) return TypedFromString(rt, ctor, x, map, rt.Arg(a, 2));
        }
        if (!TypedIterValues(rt, x, method, out ArenaVec<JsValue> values)) return JsValue.Empty;
        ulong n;
        if (id == 72) n = a.Argc;
        else if (method.IsUndefined) { if (!rt.LengthOf(x, out n)) return JsValue.Empty; }
        else n = (ulong)values.Count;

        JsValue result = TypedTarget(rt, ctor, n);
        if (result.IsEmpty) return JsValue.Empty;
        for (ulong i = 0; i < n; i++)
        {
            JsValue val = id == 72 ? rt.Arg(a, (uint)i)
                : method.IsUndefined ? rt.Get(x, JsKey.Index((uint)i))
                : values.Items[(int)i];
            if (val.IsEmpty) return JsValue.Empty;
            if (!map.IsUndefined)
            {
                val = rt.Call(map, rt.Arg(a, 2), [val, JsValue.UInt(i)]);
                if (val.IsEmpty) return JsValue.Empty;
            }
            if (!TypedWrite(rt, result, i, val)) return JsValue.Empty;
        }
        return result;
    }

    private static JsValue TypedEach(JsRuntime rt, uint id, JsArgs a, JsValue v, ulong len, uint kind)
    {
        JsValue f = rt.Arg(a, 0);
        JsValue receiver = rt.Arg(a, 1);
        if (id >= 111) return TypedSort(rt, v, kind, len, f, id == 112);
        if (!rt.IsCallable(f)) return rt.TypeErrorVal("Expected a callable");

        bool right = id == 106 || id == 107 || id == 109;
        bool reduce = id == 108 || id == 109;
        JsValue acc = receiver;
        JsValue result = JsValue.Undefined;
        if (id == 102)
        {
            result = TypedSpecies(rt, v, kind, len);
            if (result.IsEmpty) return JsValue.Empty;
        }
        var selected = ArenaVec<JsValue>.Empty;
        if (reduce && len == 0 && a.Argc < 2) return rt.TypeErrorVal("No initial value");

        for (ulong j = 0; j < len; j++)
        {
            ulong i = right ? len - j - 1 : j;
            JsValue x = TypedRead(rt, v, i);
            if (reduce)
            {
                if (j == 0 && a.Argc < 2) acc = x;
                else
                {
                    acc = rt.Call(f, JsValue.Undefined, [acc, x, JsValue.UInt(i), v]);
                    if (acc.IsEmpty) return JsValue.Empty;
                }
                continue;
            }
            JsValue r = rt.Call(f, receiver, [x, JsValue.UInt(i), v]);
            if (r.IsEmpty) return JsValue.Empty;
            bool testResult = rt.Truthy(r);
            switch (id)
            {
                case 100: if (!testResult) return JsValue.False; break;
                case 101: if (testResult) return JsValue.True; break;
                case 102: if (!TypedWrite(rt, result, i, r)) return JsValue.Empty; break;
                case 103:
                    if (testResult)
                    {
                        if ((ulong)selected.Count >= rt.HeapLimit / 8) return rt.RangeErrorVal("Too many elements");
                        selected.Push(x);
                    }
                    break;
                case 104:
                case 106: if (testResult) return x; break;
                case 105:
                case 107: if (testResult) return JsValue.UInt(i); break;
            }
        }
        return id switch
        {
            100 => JsValue.True,
            101 => JsValue.False,
            102 => result,
            103 => BuildFilteredTyped(rt, v, kind, selected),
            105 or 107 => JsValue.Int(-1),
            108 or 109 => acc,
            _ => JsValue.Undefined
        };
    }

    private static JsValue BuildFilteredTyped(JsRuntime rt, JsValue v, uint kind, ArenaVec<JsValue> selected)
    {
        JsValue arr = TypedSpecies(rt, v, kind, (ulong)selected.Count);
        if (arr.IsEmpty) return JsValue.Empty;
        for (int i = 0; i < selected.Count; i++)
        {
            if (!TypedWrite(rt, arr, (ulong)i, selected.Items[i])) return JsValue.Empty;
        }
        return arr;
    }

    private static bool TypedCompare(JsRuntime rt, JsValue f, JsValue x, JsValue y, out int cmp)
    {
        if (!f.IsUndefined)
        {
            JsValue r = rt.Call(f, JsValue.Undefined, [x, y]);
            if (r.IsEmpty) { cmp = 0; return false; }
            if (!rt.ToNumber(r, out double n)) { cmp = 0; return false; }
            cmp = n < 0.0 ? -1 : n > 0.0 ? 1 : 0;
            return true;
        }
        if (x.IsBigInt)
        {
            cmp = rt.RuntimeBig(x).CompareTo(rt.RuntimeBig(y));
            return true;
        }
        double a = x.AsNum;
        double b = y.AsNum;
        if (double.IsNaN(a)) { cmp = double.IsNaN(b) ? 0 : 1; return true; }
        if (double.IsNaN(b) || a < b) { cmp = -1; return true; }
        if (a > b) { cmp = 1; return true; }
        if (a == 0.0) { cmp = BitConverter.DoubleToUInt64Bits(b).CompareTo(BitConverter.DoubleToUInt64Bits(a)); return true; }
        cmp = 0;
        return true;
    }

    private static bool Halves(JsRuntime rt, JsValue f, JsValue[] work, JsValue[] outArr, int from, int to)
    {
        if (to - from < 2) return true;
        int mid = from + ((to - from) >> 1);
        if (!Halves(rt, f, outArr, work, from, mid)) return false;
        if (!Halves(rt, f, outArr, work, mid, to)) return false;
        int l = from;
        int r = mid;
        for (int i = from; i < to; i++)
        {
            bool takeLeft;
            if (l >= mid) takeLeft = false;
            else if (r >= to) takeLeft = true;
            else
            {
                if (!TypedCompare(rt, f, work[l], work[r], out int c)) return false;
                takeLeft = c <= 0;
            }
            outArr[i] = takeLeft ? work[l++] : work[r++];
        }
        return rt.Poll();
    }

    private static JsValue TypedSort(JsRuntime rt, JsValue v, uint kind, ulong len, JsValue f, bool copy)
    {
        if (!f.IsUndefined && !rt.IsCallable(f)) return rt.TypeErrorVal("Expected a comparator");
        if (len > rt.HeapLimit / 16) return rt.RangeErrorVal("Too many elements");
        JsValue dest = copy ? TypedAlloc(rt, rt.Proto(P_INT8_ARRAY + kind), kind, len) : v;
        if (dest.IsEmpty) return JsValue.Empty;
        int n = (int)len;
        if (n == 0) return dest;
        JsValue[] src = new JsValue[n];
        JsValue[] tmp = new JsValue[n];
        for (int i = 0; i < n; i++) src[i] = TypedRead(rt, v, (ulong)i);

        if (!f.IsUndefined)
        {
            Array.Copy(src, tmp, n);
            if (!Halves(rt, f, tmp, src, 0, n)) return JsValue.Empty;
            for (int i = 0; i < n; i++)
                if (!TypedWrite(rt, dest, (ulong)i, src[i])) return JsValue.Empty;
            return dest;
        }

        int step = 1;
        while (step < n)
        {
            int start = 0;
            while (start < n)
            {
                int mid = Math.Min(start + step, n);
                int end = Math.Min(mid + step, n);
                int i = start;
                int j = mid;
                int k = start;
                while (i < mid || j < end)
                {
                    bool takeLeft;
                    if (j == end) takeLeft = true;
                    else if (i >= mid) takeLeft = false;
                    else
                    {
                        if (!TypedCompare(rt, f, src[i], src[j], out int c)) return JsValue.Empty;
                        takeLeft = c <= 0;
                    }
                    tmp[k++] = takeLeft ? src[i++] : src[j++];
                }
                start = end;
            }
            (src, tmp) = (tmp, src);
            step *= 2;
            if (!rt.Poll()) return JsValue.Empty;
        }
        for (int i = 0; i < n; i++)
            if (!TypedWrite(rt, dest, (ulong)i, src[i])) return JsValue.Empty;
        return dest;
    }

    // ============================================================================================
    // Uint8Array Base64 / Hex Methods (typed_encoding.blood)
    // ============================================================================================

    private static JsValue ByteEncoding(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue v = rt.This(a);
        if (id >= 122 && (rt.ClassOf(v) != CLASS_TYPED_ARRAY || rt.Hidden(v, 3).Ix != 1))
            return rt.TypeErrorVal("Expected a Uint8Array");
        if ((id == 122 || id == 123) && ImmutableView(rt, v))
            return rt.TypeErrorVal("Immutable buffer");
        JsValue input = rt.Arg(a, 0);
        if (id < 124 && !input.IsString) return rt.TypeErrorVal("Expected a string");

        bool url = false;
        bool omit = false;
        string last = "loose";
        if ((id & 1) == 1)
        {
            JsValue options = rt.Arg(a, id == 125 ? 0u : 1u);
            if (!options.IsUndefined)
            {
                if (!options.IsObject) return rt.TypeErrorVal("Invalid Base64 options");
                JsValue alphabet = rt.GetStr(options, "alphabet");
                if (alphabet.IsEmpty) return JsValue.Empty;
                if (!alphabet.IsUndefined)
                {
                    if (!alphabet.IsString) return rt.TypeErrorVal("Invalid alphabet");
                    string name = rt.ToUtf8(alphabet);
                    if (name == "base64url") url = true;
                    else if (name != "base64") return rt.TypeErrorVal("Invalid alphabet");
                }
                if (id == 125)
                {
                    JsValue op = rt.GetStr(options, "omitPadding");
                    if (op.IsEmpty) return JsValue.Empty;
                    omit = rt.Truthy(op);
                }
                else
                {
                    JsValue op = rt.GetStr(options, "lastChunkHandling");
                    if (op.IsEmpty) return JsValue.Empty;
                    if (!op.IsUndefined)
                    {
                        if (!op.IsString) return rt.TypeErrorVal("Expected lastChunkHandling string");
                        last = rt.ToUtf8(op);
                        if (last != "loose" && last != "strict" && last != "stop-before-partial")
                            return rt.TypeErrorVal("Invalid lastChunkHandling");
                    }
                }
            }
        }

        ByteSpan span = new(0, 0, rt.HeapLimit);
        if (id >= 122 && !TryViewSpan(rt, v, out span))
            return rt.TypeErrorVal("Invalid view");

        if (id >= 124)
        {
            ReadOnlySpan<byte> slice = rt.Buffers[(int)span.Index].AsSpan((int)span.Off, (int)span.Bytes);
            if (id == 124) return rt.Str(Convert.ToHexStringLower(slice));
            string b64 = Convert.ToBase64String(slice);
            if (url) b64 = b64.Replace('+', '-').Replace('/', '_');
            if (omit) b64 = b64.TrimEnd('=');
            return rt.Str(b64);
        }

        Chars chars = rt.CharsOf(input);
        var bytes = new ArenaVec<byte>((int)Math.Min(chars.Len, 4096u));
        bool ok = (id & 1) == 0
            ? DecodeHex(rt, chars, span.Bytes, ref bytes, out uint readCount)
            : DecodeBase64(rt, chars, span.Bytes, url, last, ref bytes, out readCount);
        if (id >= 122 && bytes.Count > 0)
            Buffer.BlockCopy(bytes.Items, 0, rt.Buffers[(int)span.Index], (int)span.Off, bytes.Count);
        if (!ok) return rt.SyntaxErrorVal("Invalid byte encoding");
        if (id >= 122)
        {
            JsValue resObj = rt.NewObject();
            rt.Define(resObj, rt.Key("read"), JsValue.UInt(readCount));
            rt.Define(resObj, rt.Key("written"), JsValue.UInt((ulong)bytes.Count));
            return resObj;
        }
        JsValue result = TypedAlloc(rt, rt.Proto(P_UINT8_ARRAY), 1, (ulong)bytes.Count);
        if (result.IsEmpty) return JsValue.Empty;
        if (bytes.Count > 0)
        {
            int bufIdx = rt.Hidden(rt.Hidden(result, 0), 0).AsInt;
            Buffer.BlockCopy(bytes.Items, 0, rt.Buffers[bufIdx], 0, bytes.Count);
        }
        return result;
    }

    private static bool DecodeHex(JsRuntime rt, Chars c, ulong cap, ref ArenaVec<byte> outBuf, out uint read)
    {
        read = 0;
        if ((c.Len & 1) != 0) return false;
        uint i = 0;
        while (i < c.Len && (ulong)outBuf.Count < cap)
        {
            uint hi = FundamentalsBuiltins.UriNibble(rt.UnitAt(c, i));
            uint lo = FundamentalsBuiltins.UriNibble(rt.UnitAt(c, i + 1));
            if (hi > 15 || lo > 15) return false;
            outBuf.Push((byte)((hi << 4) | lo));
            i += 2;
        }
        read = i;
        return true;
    }

    private static bool Sextet(uint c, bool url, out uint val)
    {
        if (c >= 'A' && c <= 'Z') { val = c - 'A'; return true; }
        if (c >= 'a' && c <= 'z') { val = c - 'a' + 26; return true; }
        if (c >= '0' && c <= '9') { val = c - '0' + 52; return true; }
        if (c == (url ? '-' : '+')) { val = 62; return true; }
        if (c == (url ? '_' : '/')) { val = 63; return true; }
        val = 0;
        return false;
    }

    private static void SkipB64Space(JsRuntime rt, Chars c, ref uint i)
    {
        while (i < c.Len)
        {
            uint u = rt.UnitAt(c, i);
            if (u is 9 or 10 or 12 or 13 or 32) i++;
            else break;
        }
    }

    private static bool DecodeBase64(JsRuntime rt, Chars c, ulong cap, bool url, string last, ref ArenaVec<byte> outBuf, out uint read)
    {
        read = 0;
        uint i = 0;
        uint committed = 0;
        while ((ulong)outBuf.Count < cap)
        {
            uint n = 0;
            uint bits = 0;
            while (n < 4)
            {
                SkipB64Space(rt, c, ref i);
                if (i == c.Len)
                {
                    if (n == 0) { read = i; return true; }
                    if (last == "stop-before-partial") { read = committed; return true; }
                    if (last == "strict" || n == 1) return false;
                    break;
                }
                uint ch = rt.UnitAt(c, i);
                if (ch == '=')
                {
                    if (n < 2) return false;
                    i++;
                    SkipB64Space(rt, c, ref i);
                    if (n == 2)
                    {
                        if (i == c.Len && last == "stop-before-partial") { read = committed; return true; }
                        if (i == c.Len || rt.UnitAt(c, i) != '=') return false;
                        i++;
                        SkipB64Space(rt, c, ref i);
                    }
                    if (i < c.Len) return false;
                    if (last == "strict" && (bits & (n == 2 ? 15u : 3u)) != 0) return false;
                    break;
                }
                if (n > cap - (ulong)outBuf.Count) { read = committed; return true; }
                if (!Sextet(ch, url, out uint s)) return false;
                bits = (bits << 6) | s;
                n++;
                i++;
            }
            bits <<= (int)((4 - n) * 6);
            outBuf.Push((byte)(bits >> 16));
            if (n > 2) outBuf.Push((byte)(bits >> 8));
            if (n > 3) outBuf.Push((byte)bits);
            committed = i;
        }
        read = committed;
        return true;
    }

    // ============================================================================================
    // Atomics (typed_atomics.blood)
    // ============================================================================================

    private static void InstallAtomics(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(AtomicsDispatch));
        JsValue obj = rt.NewObject();
        rt.DefineGlobal("Atomics", obj);
        rt.SetTag(obj, "Atomics");
        rt.Install(obj, m,
        [
            new Def("isLockFree", 0, 1),
            new Def("load", 1, 2),
            new Def("store", 2, 3),
            new Def("add", 3, 3),
            new Def("sub", 4, 3),
            new Def("and", 5, 3),
            new Def("or", 6, 3),
            new Def("xor", 7, 3),
            new Def("exchange", 8, 3),
            new Def("compareExchange", 9, 4),
            new Def("notify", 10, 3),
            new Def("wait", 11, 4),
            new Def("waitAsync", 12, 4),
            new Def("pause", 13)
        ]);
    }

    private static bool AtomicsDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = AtomicCall(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static JsValue AtomicCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue v = rt.Arg(a, 0);
        if (id == 0)
        {
            if (!rt.ToInteger(v, out double n)) return JsValue.Empty;
            return JsValue.Bool(n == 1.0 || n == 2.0 || n == 4.0 || n == 8.0);
        }
        if (id == 13)
        {
            if (!v.IsUndefined && (!v.IsNumber || !double.IsFinite(v.AsNum) || Math.Truncate(v.AsNum) != v.AsNum))
                return rt.TypeErrorVal("Expected an integral pause hint");
            return JsValue.Undefined;
        }
        if (rt.ClassOf(v) != CLASS_TYPED_ARRAY || !TryViewSpan(rt, v, out _))
            return rt.TypeErrorVal("Expected an integer typed array");
        uint kind = rt.Hidden(v, 3).Ix;
        if (kind == 2 || kind >= 9 || (id >= 10 && kind != 5 && kind != 7))
            return rt.TypeErrorVal("Invalid element kind");
        JsValue buffer = rt.Hidden(v, 0);
        bool shared = rt.Hidden(buffer, 2) == JsValue.True;
        if (id > 1 && id < 10 && ImmutableBuffer(rt, buffer)) return rt.TypeErrorVal("Immutable buffer");
        if (id >= 11 && !shared) return rt.TypeErrorVal("SharedArrayBuffer required");

        ulong len = TypedLength(rt, v);
        if (!rt.ToIndex(rt.Arg(a, 1), out ulong index)) return JsValue.Empty;
        if (index >= len) return rt.RangeErrorVal("Invalid atomic index");

        JsValue arg = rt.Arg(a, 2);
        ulong width = Widths[kind];
        ulong pos = index * width;
        if (id == 10)
        {
            ulong count = ulong.MaxValue;
            if (!arg.IsUndefined && !rt.ToLength(arg, out count)) return JsValue.Empty;
            if (!shared) return JsValue.Int(0);
            return NotifyWaiters(rt, buffer, (ulong)rt.Hidden(v, 1).AsNum + pos, count);
        }

        JsValue value = JsValue.Undefined;
        if (id != 1)
        {
            if (IsBigType(kind))
            {
                value = ToBigIntValue(rt, arg, false);
                if (value.IsEmpty) return JsValue.Empty;
            }
            else
            {
                if (!rt.ToInteger(arg, out double iv)) return JsValue.Empty;
                value = JsValue.Num(iv);
            }
        }
        ulong x = 0;
        if (id != 1 && !EncodeElement(rt, kind, value, out x)) return JsValue.Empty;
        ulong y = 0;
        if (id == 9 && !EncodeElement(rt, kind, rt.Arg(a, 3), out y)) return JsValue.Empty;
        double timeout = 0.0;
        if (id >= 11 && !rt.ToNumber(rt.Arg(a, 3), out timeout)) return JsValue.Empty;

        if (!TryViewSpan(rt, v, out ByteSpan span)) return rt.TypeErrorVal("Invalid view");
        if (pos + width > span.Bytes) return rt.RangeErrorVal("Invalid index after resize");
        ulong old = ReadBits(rt, span, pos, width, true);
        ulong mask = ulong.MaxValue >> (int)(64 - width * 8);
        if (id == 11) return rt.TypeErrorVal("Cannot block the page agent");
        if (id == 12)
        {
            JsValue result = rt.NewObject();
            bool same = (x & mask) == old;
            bool sleep = same && !(timeout <= 0.0);
            rt.Define(result, Sym.ASYNC, JsValue.Bool(sleep));
            JsValue status = sleep
                ? QueueWaiter(rt, buffer, span.Off + pos, timeout)
                : rt.Str(same ? "timed-out" : "not-equal");
            rt.Define(result, Sym.VALUE, status);
            return result;
        }
        if (id != 1)
        {
            ulong bits = id switch
            {
                3 => unchecked(old + x),
                4 => unchecked(old - x),
                5 => old & x,
                6 => old | x,
                7 => old ^ x,
                9 => old == (x & mask) ? y : old,
                _ => x
            };
            WriteBits(rt, span, pos, width, true, bits);
        }
        return id == 2 ? value : DecodeElement(rt, kind, old);
    }

    private static double NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static JsValue QueueWaiter(JsRuntime rt, JsValue buffer, ulong pos, double timeout)
    {
        JsValue queue = rt.Hidden(buffer, 3);
        if (queue.IsUndefined)
        {
            queue = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            rt.SetHidden(buffer, 3, queue);
        }
        JsValue promise = rt.NewPromise();
        double deadline = double.IsNaN(timeout) ? double.PositiveInfinity : NowMs() + timeout;
        rt.ArrayPush(queue, JsValue.UInt(pos));
        rt.ArrayPush(queue, JsValue.Num(deadline));
        rt.ArrayPush(queue, promise);
        return promise;
    }

    private static JsValue NotifyWaiters(JsRuntime rt, JsValue buffer, ulong pos, ulong count)
    {
        JsValue queue = rt.Hidden(buffer, 3);
        if (queue.IsUndefined) return JsValue.Int(0);
        JsValue pending = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        rt.SetHidden(buffer, 3, pending);
        double now = NowMs();
        ulong woken = 0;
        uint qLen = rt.ArrayLen(queue.Ix);
        for (uint i = 0; i < qLen; i += 3)
        {
            JsValue slot = rt.Get(queue, JsKey.Index(i));
            if (slot.IsEmpty) return JsValue.Empty;
            JsValue deadline = rt.Get(queue, JsKey.Index(i + 1));
            if (deadline.IsEmpty) return JsValue.Empty;
            JsValue promise = rt.Get(queue, JsKey.Index(i + 2));
            if (promise.IsEmpty) return JsValue.Empty;
            bool expired = deadline.AsNum <= now;
            if (expired || (woken < count && slot.AsNum == pos))
            {
                rt.ResolvePromise(promise, rt.Str(expired ? "timed-out" : "ok"));
                if (!expired) woken++;
            }
            else
            {
                rt.ArrayPush(pending, slot);
                rt.ArrayPush(pending, deadline);
                rt.ArrayPush(pending, promise);
            }
        }
        return JsValue.UInt(woken);
    }
}
