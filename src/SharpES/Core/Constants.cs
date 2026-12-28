namespace SharpES;

/// <summary>
/// Heap cell kinds, flags, object classes, property attributes, and intrinsic indices
/// (direct port of blood-browser heap.blood, shape.blood, object.blood, runtime.blood).
/// </summary>
public static class Constants
{
    public const uint NIL = 0xFFFF_FFFFu;
    public const uint GONE = 0xFFFF_FFFEu;

    // Heap cell kinds (0..15)
    public const byte KIND_FREE = 0;
    public const byte KIND_LIST = 1;
    public const byte KIND_STRING = 2;
    public const byte KIND_SYMBOL = 3;
    public const byte KIND_BIGINT = 4;
    public const byte KIND_SCOPE = 5;
    public const byte KIND_ACCESSOR = 6;
    public const byte KIND_RAW = 7;

    // Object classes (>= 16)
    public const byte CLASS_OBJECT = 16;
    public const byte CLASS_ARRAY = 17;
    public const byte CLASS_FUNCTION = 18;
    public const byte CLASS_NATIVE = 19;
    public const byte CLASS_BOUND = 20;
    public const byte CLASS_ERROR = 21;
    public const byte CLASS_BOOLEAN = 22;
    public const byte CLASS_NUMBER = 23;
    public const byte CLASS_STRING = 24;
    public const byte CLASS_SYMBOL = 25;
    public const byte CLASS_BIGINT = 26;
    public const byte CLASS_ARGUMENTS = 27;
    public const byte CLASS_PLAIN_ARGUMENTS = 28;
    public const byte CLASS_DATE = 29;
    public const byte CLASS_REGEXP = 30;
    public const byte CLASS_MAP = 31;
    public const byte CLASS_SET = 32;
    public const byte CLASS_WEAK_MAP = 33;
    public const byte CLASS_WEAK_REF = 34;
    public const byte CLASS_ARRAY_BUFFER = 35;
    public const byte CLASS_TYPED_ARRAY = 36;
    public const byte CLASS_DATA_VIEW = 37;
    public const byte CLASS_PROMISE = 38;
    public const byte CLASS_PROXY = 39;
    public const byte CLASS_GENERATOR = 40;
    public const byte CLASS_STATE = 41;
    public const byte CLASS_MODULE = 42;
    public const byte CLASS_HOST = 43;
    public const byte CLASS_HOST_EXOTIC = 44;
    public const byte CLASS_GLOBAL = 45;
    public const byte CLASS_HOST_ALL = 46;
    public const byte CLASS_ENV = 47;

    // Heap header flags (bits 40..47)
    public const ulong HF_MARK = 0x8000_0000_0000UL;
    public const ulong HF_WIDE = 0x0100_0000_0000UL;
    public const ulong HF_ROPE = 0x0200_0000_0000UL;
    public const ulong HF_ATOM = 0x0400_0000_0000UL;
    public const ulong HF_PRIVATE = 0x0100_0000_0000UL;
    public const ulong HF_NEG = 0x0100_0000_0000UL;
    public const ulong HF_OBJECT_SCOPE = 0x0100_0000_0000UL;
    public const ulong HF_NAMED_SCOPE = 0x0200_0000_0000UL;
    public const ulong HF_VAR_SCOPE = 0x0400_0000_0000UL;
    public const ulong HF_WATCHED = 0x0100_0000_0000UL;
    public const ulong HF_LAZY = 0x0200_0000_0000UL;
    public const ulong HF_PROTO = 0x0400_0000_0000UL;
    public const ulong HF_FROZEN_ELEMS = 0x0800_0000_0000UL;
    public const ulong HF_SEALED_ELEMS = 0x1000_0000_0000UL;
    public const ulong HF_NO_EXTEND = 0x2000_0000_0000UL;
    public const ulong HF_FIXED_LENGTH = 0x4000_0000_0000UL;

    // Property attributes (Prop.Flags & Desc.Flags)
    public const uint WRITABLE = 1;
    public const uint ENUMERABLE = 2;
    public const uint CONFIGURABLE = 4;
    public const uint ACCESSOR = 8;
    public const uint PLAIN = 7;
    public const uint HIDDEN = 5;

    // Descriptor presence bits
    public const uint HAS_VALUE = 16;
    public const uint HAS_WRITABLE = 32;
    public const uint HAS_GET = 64;
    public const uint HAS_SET = 128;
    public const uint HAS_ENUMERABLE = 256;
    public const uint HAS_CONFIGURABLE = 512;
    public const uint HAS_ALL = 1008;

    // Shape flags
    public const byte SF_DICT = 1;
    public const byte SF_NO_EXTEND = 2;
    public const byte SF_INDEXES = 4;
    public const byte SF_CACHED = 8;
    public const byte SF_CACHED_MISS = 16;

    // String constants
    public const uint MAX_STRING = 0x1FFF_FFE8u;
    public const uint CHAR_CELLS = 4u;
    public const uint DEAD_ATOM = 1u;

    // Unmade unit string sentinel
    public const ulong UNMADE = 0xFFFA_8000_0000_0000UL;

    // Frame flags
    public const uint FRAME_ENTRY = 1;
    public const uint FRAME_CONSTRUCT = 2;
    public const uint FRAME_RESUMED = 4;
    public const uint MAX_DATA_NESTING = 1500;

    // Native flags
    public const uint NATIVE_CTOR = 1;
    public const uint NATIVE_SAFE = 2;
    public const uint NATIVE_NODE_GETTER = 4;

    // Exotic hooks
    public const uint EXOTIC_GET = 0;
    public const uint EXOTIC_DEFINE = 1;
    public const uint EXOTIC_DELETE = 2;
    public const uint EXOTIC_KEYS = 3;
    public const uint EXOTIC_SET = 4;

    // State object kinds
    public const uint STATE_ARRAY_ITERATOR = 1;
    public const uint STATE_STRING_ITERATOR = 2;
    public const uint STATE_MAP_ITERATOR = 3;
    public const uint STATE_SET_ITERATOR = 4;
    public const uint STATE_REGEXP_ITERATOR = 5;
    public const uint STATE_ITERATOR_HELPER = 6;
    public const uint STATE_WRAP_ITERATOR = 7;
    public const uint STATE_ASYNC_FROM_SYNC = 8;
    public const uint STATE_FINALIZATION = 9;
    public const uint STATE_DISPOSABLE = 10;
    public const uint STATE_ASYNC_DISPOSABLE = 11;
    public const uint STATE_WEAK_SET = 12;
    public const uint STATE_INTL = 100;

    // Intrinsic slots per realm
    public const uint P_GLOBAL = 0;
    public const uint P_OBJECT = 1;
    public const uint P_FUNCTION = 2;
    public const uint P_ARRAY = 3;
    public const uint P_ERROR = 4;
    public const uint P_TYPE_ERROR = 5;
    public const uint P_RANGE_ERROR = 6;
    public const uint P_SYNTAX_ERROR = 7;
    public const uint P_REFERENCE_ERROR = 8;
    public const uint P_EVAL_ERROR = 9;
    public const uint P_URI_ERROR = 10;
    public const uint P_AGGREGATE_ERROR = 11;
    public const uint P_SUPPRESSED_ERROR = 12;
    public const uint P_STRING = 13;
    public const uint P_NUMBER = 14;
    public const uint P_BOOLEAN = 15;
    public const uint P_SYMBOL = 16;
    public const uint P_BIGINT = 17;
    public const uint P_ITERATOR = 18;
    public const uint P_ASYNC_ITERATOR = 19;
    public const uint P_ARRAY_ITERATOR = 20;
    public const uint P_STRING_ITERATOR = 21;
    public const uint P_MAP_ITERATOR = 22;
    public const uint P_SET_ITERATOR = 23;
    public const uint P_REGEXP_STRING_ITERATOR = 24;
    public const uint P_GENERATOR = 25;
    public const uint P_ASYNC_GENERATOR = 26;
    public const uint P_GENERATOR_FUNCTION = 27;
    public const uint P_ASYNC_FUNCTION = 28;
    public const uint P_ASYNC_GENERATOR_FUNCTION = 29;
    public const uint P_PROMISE = 30;
    public const uint P_MAP = 31;
    public const uint P_SET = 32;
    public const uint P_WEAK_MAP = 33;
    public const uint P_WEAK_SET = 34;
    public const uint P_WEAK_REF = 35;
    public const uint P_FINALIZATION_REGISTRY = 36;
    public const uint P_DATE = 37;
    public const uint P_REGEXP = 38;
    public const uint P_ARRAY_BUFFER = 39;
    public const uint P_SHARED_ARRAY_BUFFER = 40;
    public const uint P_DATA_VIEW = 41;
    public const uint P_TYPED_ARRAY = 42;
    public const uint P_INT8_ARRAY = 43;
    public const uint P_UINT8_ARRAY = 44;
    public const uint P_UINT8_CLAMPED_ARRAY = 45;
    public const uint P_INT16_ARRAY = 46;
    public const uint P_UINT16_ARRAY = 47;
    public const uint P_INT32_ARRAY = 48;
    public const uint P_UINT32_ARRAY = 49;
    public const uint P_BIGINT64_ARRAY = 50;
    public const uint P_BIGUINT64_ARRAY = 51;
    public const uint P_FLOAT16_ARRAY = 52;
    public const uint P_FLOAT32_ARRAY = 53;
    public const uint P_FLOAT64_ARRAY = 54;
    public const uint P_ITERATOR_HELPER = 55;
    public const uint P_WRAP_ITERATOR = 56;
    public const uint P_ASYNC_FROM_SYNC = 57;
    public const uint P_DISPOSABLE_STACK = 58;
    public const uint P_ASYNC_DISPOSABLE_STACK = 59;

    public const uint F_PROMISE = 64;
    public const uint F_THROW_TYPE_ERROR = 65;
    public const uint F_ARRAY_VALUES = 66;
    public const uint F_EVAL = 67;
    public const uint F_ARRAY = 68;
    public const uint F_ARRAY_ITERATOR_NEXT = 69;
    public const uint F_PROMISE_THEN = 70;
    public const uint F_PROMISE_RESOLVE = 71;
    public const uint F_STRING_VALUES = 72;
    public const uint F_STRING_ITERATOR_NEXT = 73;
    public const uint F_MAP_ITERATOR_NEXT = 74;
    public const uint F_SET_ITERATOR_NEXT = 75;
    public const uint F_STACK_ERROR = 76;
    public const uint F_STACK_GET = 77;
    public const uint F_STACK_SET = 78;
    public const uint F_REGEXP = 120;
    public const uint REGEXP_STATICS = 121;
    public const uint F_RX_EXEC = 122;
    public const uint F_OBJECT_VALUE_OF = 123;
    public const uint F_FUNCTION_CALL = 126;
    public const uint F_FUNCTION_APPLY = 127;
    public const uint P_HOST = 128;
    public const uint INTRINSICS = 512;

    // Generator hidden slots
    public const uint G_STATE = 0;
    public const uint G_FUNC = 1;
    public const uint G_PC = 2;
    public const uint G_ENV = 3;
    public const uint G_REGS = 4;
    public const uint G_HANDLERS = 5;
    public const uint G_WAIT = 6;
    public const uint G_PROMISE = 7;
    public const uint G_ASYNC = 8;
    public const uint G_QUEUE = 9;
    public const uint G_DELEGATE_OBJ = 10;

    public const uint G_SUSPENDED_START = 0;
    public const uint G_SUSPENDED_YIELD = 1;
    public const uint G_RUNNING = 2;
    public const uint G_COMPLETED = 3;
    public const uint G_YIELD = 4;
    public const uint G_DELEGATE = 5;
    public const uint G_AWAIT = 6;
}
