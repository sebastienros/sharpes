namespace SharpES;

/// <summary>
/// Register bytecode opcodes and inline-cache bit masks
/// (direct port of blood-browser bytecode.blood, lexical.blood, generator.blood, async.blood, using.blood, module.blood).
/// Common form (32-bit): op(7b) | a(8b) | b(8b) | c(8b).
/// Wide form: bit 7 set in first word, followed by three uint32 words (a, b, c).
/// Rare opcodes (>= 128): RARE | 128 | (op &lt;&lt; 8), followed by three uint32 words.
/// Registers 0..4 hold completion, environment, this, callee, and new.target.
/// </summary>
internal static class Opcodes
{
    public const uint MOV = 0;
    public const uint LOAD = 1;
    public const uint BIN = 2; // 2..23 (22 binary ops)
    public const uint UN = 24;
    public const uint JMP = 25;
    public const uint JF = 26;
    public const uint JT = 27;
    public const uint JNULL = 28;
    public const uint JDEF = 29;
    public const uint GET = 30;
    public const uint PUT = 31;
    public const uint INDEX = 32;
    public const uint SETINDEX = 33;
    public const uint DEL = 34;
    public const uint OBJECT = 35;
    public const uint ARRAY = 36;
    public const uint APPEND = 37;
    public const uint SPREAD = 38;
    public const uint DEFINE = 39;
    public const uint CLOSURE = 40;
    public const uint CALL = 41;
    public const uint NEW = 42;
    public const uint RET = 43;
    public const uint RAISE = 44;
    public const uint ARG = 45;
    public const uint REST = 46;
    public const uint SCOPE = 47;
    public const uint LEAVE = 48;
    public const uint DECLARE = 49;
    public const uint READ = 50;
    public const uint WRITE = 51;
    public const uint CHECK = 52;
    public const uint CONST_ERR = 53;
    public const uint TRY = 54;
    public const uint END_TRY = 55;
    public const uint ITER = 56;
    public const uint NEXT = 57;
    public const uint COPY = 58;
    public const uint UNPACK = 59;
    public const uint TO_TEXT = 60;
    public const uint TO_KEY = 61;
    public const uint PROTO = 62;
    public const uint DYNAMIC = 63;
    public const uint REENV = 64;
    public const uint ACCESS = 65;
    public const uint AS_NUM = 66;
    public const uint UPDATE = 67;
    public const uint TO_ARGS = 68;
    public const uint CALL_LIST = 69;
    public const uint NEW_LIST = 70;
    public const uint DEL_NAME = 71;
    public const uint CLOSE_ITER = 72;
    public const uint METHOD = 73;

    public const uint CLEAR = 74;
    public const uint TOP = 75;
    public const uint FOR_KEYS = 76;
    public const uint JEMPTY = 77;
    public const uint DIRECT = 78;
    public const uint FINALLY = 79;
    public const uint RESUME = 80;
    public const uint EXIT = 81;
    public const uint SCOPED = 82;
    public const uint SET_SCOPED = 83;
    public const uint ENV = 84;
    public const uint SET_TOP = 85;
    public const uint SUPER_GET = 86;
    public const uint SUPER_SET = 87;
    public const uint PRIVATE_KEY = 88;
    public const uint BRAND = 89;
    public const uint HOME = 90;
    public const uint RESOLVE = 91;
    public const uint READ_AT = 92;
    public const uint WRITE_AT = 93;
    public const uint WITH_THIS = 94;
    public const uint PARAMETERS_DONE = 95;

    // Modules & suspension (96..110)
    public const uint IMPORT_META = 96;
    public const uint IMPORT_CALL = 97;
    public const uint PAUSE_DELEGATE = 98;
    public const uint ASYNC_CLOSE = 99;
    public const uint CHECK_RESULT = 100;
    public const uint ASYNC_DELEGATE = 101;
    public const uint NO_THROW = 102;
    public const uint START_GEN = 103;
    public const uint PAUSE = 104;
    public const uint DELEGATE = 105;
    public const uint UNWRAP_ITER = 106;
    public const uint AWAIT_VALUE = 107;
    public const uint REJECT_ASYNC = 108;
    public const uint ASYNC_ITER = 109;
    public const uint ASYNC_NEXT = 110;

    // Fast paths & super / disposal (111..127)
    public const uint NAME_VALUE = 111;
    public const uint COERCIBLE = 112;
    public const uint ENUM_NEXT = 113;
    public const uint INVOKE = 114;
    public const uint BARE_CALL = 115;
    public const uint RECORD = 116;
    public const uint LOOP_LT = 117;
    public const uint STEP_LOCAL = 118;
    public const uint REGEXP_LITERAL = 119;
    public const uint ACQUIRE = 120;
    public const uint DISPOSE_NEXT = 121;
    public const uint SUPPRESS = 122;
    public const uint SUPER_BASE = 123;
    public const uint INIT_INSTANCE = 124;
    public const uint DIRECT_LIST = 125;
    public const uint RARE = 126;
    public const uint JFCMP = 127;

    // Rare opcodes (>= 128, encoded with RARE prefix)
    public const uint CLASS_NEW = 128;
    public const uint CLASS_MEMBER = 129;
    public const uint CLASS_INIT = 130;
    public const uint SUPER_CALL = 131;
    public const uint BIG = 132;
    public const uint SWITCH = 133;

    // Inline cache sentinels & operand encodings
    public const uint ACCESS_SLOT = 0x8000_0000u;
    public const uint DATA_SLOT = 0x4000_0000u;
    public const uint OWN_ACCESS = 0x8000_0001u;
    public const uint OVERFLOW_OFFSET = 0x8000_0000u;
    public const uint OF_STRING = 0xFFFF_FFFEu;
    public const uint RHS_CONST = 0x4000_0000u;

    // Lexical / TOP flags
    public const uint TOP_OPTIONAL = 128;
    public const uint ENV_INLINE = 121;
    public const uint ENV_FIRST = 5;

    // Generator hidden slots & states (matching generator.blood & async.blood)
    public const uint GEN_STATE = 0;
    public const uint GEN_DATA = 1;
    public const uint GEN_COUNT = 2;
    public const uint GEN_PC = 3;
    public const uint GEN_INPUT = 4;
    public const uint GEN_MODE = 5;
    public const uint GEN_ASYNC = 6;
    public const uint GEN_PROMISE = 7;
    public const uint GEN_HEAD = 8;
    public const uint GEN_TAIL = 9;
    public const uint GEN_RETURNING = 10;

    public const uint GEN_S_START = 1;
    public const uint GEN_S_RUNNING = 2;
    public const uint GEN_S_YIELD = 3;
    public const uint GEN_S_DELEGATE = 4;
    public const uint GEN_S_DONE = 5;
    public const uint GEN_S_AWAIT = 6;

    // Job kinds (matching promise.blood)
    public const byte JOB_THEN = 1;
    public const byte JOB_ASSIMILATE = 2;
    public const byte JOB_CALL = 3;
}
