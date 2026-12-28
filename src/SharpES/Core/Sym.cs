namespace SharpES;

/// <summary>
/// Pre-allocated property names and well-known symbols at fixed heap cell indices
/// (direct port of blood-browser pkg/engine/js/sym.blood).
/// </summary>
public static class Sym
{
    public static readonly JsKey LENGTH = new(0xFFFC_0000_0000_0000UL + 516);
    public static readonly JsKey NAME = new(0xFFFC_0000_0000_0000UL + 518);
    public static readonly JsKey PROTOTYPE = new(0xFFFC_0000_0000_0000UL + 520);
    public static readonly JsKey CONSTRUCTOR = new(0xFFFC_0000_0000_0000UL + 522);
    public static readonly JsKey TO_STRING = new(0xFFFC_0000_0000_0000UL + 524);
    public static readonly JsKey VALUE_OF = new(0xFFFC_0000_0000_0000UL + 526);
    public static readonly JsKey TO_JSON = new(0xFFFC_0000_0000_0000UL + 528);
    public static readonly JsKey MESSAGE = new(0xFFFC_0000_0000_0000UL + 530);
    public static readonly JsKey STACK = new(0xFFFC_0000_0000_0000UL + 532);
    public static readonly JsKey CAUSE = new(0xFFFC_0000_0000_0000UL + 534);
    public static readonly JsKey ERRORS = new(0xFFFC_0000_0000_0000UL + 536);
    public static readonly JsKey VALUE = new(0xFFFC_0000_0000_0000UL + 538);
    public static readonly JsKey DONE = new(0xFFFC_0000_0000_0000UL + 540);
    public static readonly JsKey NEXT = new(0xFFFC_0000_0000_0000UL + 542);
    public static readonly JsKey RETURN = new(0xFFFC_0000_0000_0000UL + 544);
    public static readonly JsKey THROW = new(0xFFFC_0000_0000_0000UL + 546);
    public static readonly JsKey GET = new(0xFFFC_0000_0000_0000UL + 548);
    public static readonly JsKey SET = new(0xFFFC_0000_0000_0000UL + 550);
    public static readonly JsKey WRITABLE = new(0xFFFC_0000_0000_0000UL + 552);
    public static readonly JsKey ENUMERABLE = new(0xFFFC_0000_0000_0000UL + 554);
    public static readonly JsKey CONFIGURABLE = new(0xFFFC_0000_0000_0000UL + 556);
    public static readonly JsKey THEN = new(0xFFFC_0000_0000_0000UL + 558);
    public static readonly JsKey INDEX = new(0xFFFC_0000_0000_0000UL + 560);
    public static readonly JsKey INPUT = new(0xFFFC_0000_0000_0000UL + 562);
    public static readonly JsKey GROUPS = new(0xFFFC_0000_0000_0000UL + 564);
    public static readonly JsKey INDICES = new(0xFFFC_0000_0000_0000UL + 566);
    public static readonly JsKey LAST_INDEX = new(0xFFFC_0000_0000_0000UL + 568);
    public static readonly JsKey SOURCE = new(0xFFFC_0000_0000_0000UL + 570);
    public static readonly JsKey FLAGS = new(0xFFFC_0000_0000_0000UL + 572);
    public static readonly JsKey CALLEE = new(0xFFFC_0000_0000_0000UL + 574);
    public static readonly JsKey CALLER = new(0xFFFC_0000_0000_0000UL + 576);
    public static readonly JsKey ARGUMENTS = new(0xFFFC_0000_0000_0000UL + 578);
    public static readonly JsKey APPLY = new(0xFFFC_0000_0000_0000UL + 580);
    public static readonly JsKey CALL = new(0xFFFC_0000_0000_0000UL + 582);
    public static readonly JsKey BIND = new(0xFFFC_0000_0000_0000UL + 584);
    public static readonly JsKey HAS = new(0xFFFC_0000_0000_0000UL + 586);
    public static readonly JsKey DELETE_PROPERTY = new(0xFFFC_0000_0000_0000UL + 588);
    public static readonly JsKey DEFINE_PROPERTY = new(0xFFFC_0000_0000_0000UL + 590);
    public static readonly JsKey GET_OWN_PROPERTY_DESCRIPTOR = new(0xFFFC_0000_0000_0000UL + 592);
    public static readonly JsKey OWN_KEYS = new(0xFFFC_0000_0000_0000UL + 594);
    public static readonly JsKey GET_PROTOTYPE_OF = new(0xFFFC_0000_0000_0000UL + 596);
    public static readonly JsKey SET_PROTOTYPE_OF = new(0xFFFC_0000_0000_0000UL + 598);
    public static readonly JsKey IS_EXTENSIBLE = new(0xFFFC_0000_0000_0000UL + 600);
    public static readonly JsKey PREVENT_EXTENSIONS = new(0xFFFC_0000_0000_0000UL + 602);
    public static readonly JsKey CONSTRUCT = new(0xFFFC_0000_0000_0000UL + 604);
    public static readonly JsKey PROXY = new(0xFFFC_0000_0000_0000UL + 606);
    public static readonly JsKey REVOKE = new(0xFFFC_0000_0000_0000UL + 608);
    public static readonly JsKey RAW = new(0xFFFC_0000_0000_0000UL + 610);
    public static readonly JsKey DEFAULT = new(0xFFFC_0000_0000_0000UL + 612);
    public static readonly JsKey JOIN = new(0xFFFC_0000_0000_0000UL + 614);
    public static readonly JsKey CONCAT = new(0xFFFC_0000_0000_0000UL + 616);
    public static readonly JsKey EXEC = new(0xFFFC_0000_0000_0000UL + 618);
    public static readonly JsKey GLOBAL = new(0xFFFC_0000_0000_0000UL + 620);
    public static readonly JsKey IGNORE_CASE = new(0xFFFC_0000_0000_0000UL + 622);
    public static readonly JsKey MULTILINE = new(0xFFFC_0000_0000_0000UL + 624);
    public static readonly JsKey DOT_ALL = new(0xFFFC_0000_0000_0000UL + 626);
    public static readonly JsKey UNICODE = new(0xFFFC_0000_0000_0000UL + 628);
    public static readonly JsKey UNICODE_SETS = new(0xFFFC_0000_0000_0000UL + 630);
    public static readonly JsKey STICKY = new(0xFFFC_0000_0000_0000UL + 632);
    public static readonly JsKey HAS_INDICES = new(0xFFFC_0000_0000_0000UL + 634);
    public static readonly JsKey KEYS = new(0xFFFC_0000_0000_0000UL + 636);
    public static readonly JsKey SIZE = new(0xFFFC_0000_0000_0000UL + 638);
    public static readonly JsKey ADD = new(0xFFFC_0000_0000_0000UL + 640);
    public static readonly JsKey RESOLVE = new(0xFFFC_0000_0000_0000UL + 642);
    public static readonly JsKey REJECT = new(0xFFFC_0000_0000_0000UL + 644);
    public static readonly JsKey PROMISE = new(0xFFFC_0000_0000_0000UL + 646);
    public static readonly JsKey ALL = new(0xFFFC_0000_0000_0000UL + 648);
    public static readonly JsKey STATUS = new(0xFFFC_0000_0000_0000UL + 650);
    public static readonly JsKey REASON = new(0xFFFC_0000_0000_0000UL + 652);
    public static readonly JsKey FULFILLED = new(0xFFFC_0000_0000_0000UL + 654);
    public static readonly JsKey REJECTED = new(0xFFFC_0000_0000_0000UL + 656);
    public static readonly JsKey UNDEFINED = new(0xFFFC_0000_0000_0000UL + 658);
    public static readonly JsKey NULL = new(0xFFFC_0000_0000_0000UL + 660);
    public static readonly JsKey TRUE = new(0xFFFC_0000_0000_0000UL + 662);
    public static readonly JsKey FALSE = new(0xFFFC_0000_0000_0000UL + 664);
    public static readonly JsKey OBJECT = new(0xFFFC_0000_0000_0000UL + 666);
    public static readonly JsKey FUNCTION = new(0xFFFC_0000_0000_0000UL + 668);
    public static readonly JsKey NUMBER = new(0xFFFC_0000_0000_0000UL + 670);
    public static readonly JsKey STRING = new(0xFFFC_0000_0000_0000UL + 672);
    public static readonly JsKey BOOLEAN = new(0xFFFC_0000_0000_0000UL + 674);
    public static readonly JsKey SYMBOL = new(0xFFFC_0000_0000_0000UL + 676);
    public static readonly JsKey BIGINT = new(0xFFFC_0000_0000_0000UL + 678);
    public static readonly JsKey NAN = new(0xFFFC_0000_0000_0000UL + 680);
    public static readonly JsKey INFINITY = new(0xFFFC_0000_0000_0000UL + 682);
    public static readonly JsKey EVAL = new(0xFFFC_0000_0000_0000UL + 684);
    public static readonly JsKey ANONYMOUS = new(0xFFFC_0000_0000_0000UL + 686);
    public static readonly JsKey GLOBAL_THIS = new(0xFFFC_0000_0000_0000UL + 688);
    public static readonly JsKey ASYNC = new(0xFFFC_0000_0000_0000UL + 690);
    public static readonly JsKey COLUMN = new(0xFFFC_0000_0000_0000UL + 692);
    public static readonly JsKey LINE = new(0xFFFC_0000_0000_0000UL + 694);
    public static readonly JsKey FILE_NAME = new(0xFFFC_0000_0000_0000UL + 696);
    public static readonly JsKey SUPPRESSED = new(0xFFFC_0000_0000_0000UL + 698);
    public static readonly JsKey ERROR = new(0xFFFC_0000_0000_0000UL + 700);
    public static readonly JsKey DISPOSE = new(0xFFFC_0000_0000_0000UL + 702);
    public static readonly JsKey DISPOSE_ASYNC = new(0xFFFC_0000_0000_0000UL + 704);
    public static readonly JsKey ENTRIES = new(0xFFFC_0000_0000_0000UL + 706);
    public static readonly JsKey FOR_EACH = new(0xFFFC_0000_0000_0000UL + 708);
    public static readonly JsKey MAP = new(0xFFFC_0000_0000_0000UL + 710);
    public static readonly JsKey FILTER = new(0xFFFC_0000_0000_0000UL + 712);
    public static readonly JsKey META = new(0xFFFC_0000_0000_0000UL + 714);
    public static readonly JsKey URL = new(0xFFFC_0000_0000_0000UL + 716);
    public static readonly JsKey TYPE = new(0xFFFC_0000_0000_0000UL + 718);
    public static readonly JsKey MODULE = new(0xFFFC_0000_0000_0000UL + 720);
    public static readonly JsKey PROTO = new(0xFFFC_0000_0000_0000UL + 722);
    public static readonly JsKey TO_LOCALE_STRING = new(0xFFFC_0000_0000_0000UL + 724);
    public static readonly JsKey BUFFER = new(0xFFFC_0000_0000_0000UL + 726);
    public static readonly JsKey BYTE_LENGTH = new(0xFFFC_0000_0000_0000UL + 728);
    public static readonly JsKey BYTE_OFFSET = new(0xFFFC_0000_0000_0000UL + 730);
    public static readonly JsKey SPECIES = new(0xFFFC_0000_0000_0000UL + 732);
    public static readonly JsKey DESCRIPTION = new(0xFFFC_0000_0000_0000UL + 734);
    public static readonly JsKey HAS_OWN_PROPERTY = new(0xFFFC_0000_0000_0000UL + 736);
    public static readonly JsKey IS_ARRAY = new(0xFFFC_0000_0000_0000UL + 738);
    public static readonly JsKey FROM = new(0xFFFC_0000_0000_0000UL + 740);
    public static readonly JsKey OF = new(0xFFFC_0000_0000_0000UL + 742);
    public static readonly JsKey PUSH = new(0xFFFC_0000_0000_0000UL + 744);
    public static readonly JsKey SLICE = new(0xFFFC_0000_0000_0000UL + 746);

    /// <summary>Well-known symbols: @@iterator is Sym.AT_ITERATOR.</summary>
    public static readonly JsKey AT_ITERATOR = new(0xFFFD_0000_0000_0000UL + 748);
    public static readonly JsKey AT_ASYNC_ITERATOR = new(0xFFFD_0000_0000_0000UL + 750);
    public static readonly JsKey AT_HAS_INSTANCE = new(0xFFFD_0000_0000_0000UL + 752);
    public static readonly JsKey AT_TO_PRIMITIVE = new(0xFFFD_0000_0000_0000UL + 754);
    public static readonly JsKey AT_TO_STRING_TAG = new(0xFFFD_0000_0000_0000UL + 756);
    public static readonly JsKey AT_SPECIES = new(0xFFFD_0000_0000_0000UL + 758);
    public static readonly JsKey AT_IS_CONCAT_SPREADABLE = new(0xFFFD_0000_0000_0000UL + 760);
    public static readonly JsKey AT_UNSCOPABLES = new(0xFFFD_0000_0000_0000UL + 762);
    public static readonly JsKey AT_MATCH = new(0xFFFD_0000_0000_0000UL + 764);
    public static readonly JsKey AT_MATCH_ALL = new(0xFFFD_0000_0000_0000UL + 766);
    public static readonly JsKey AT_REPLACE = new(0xFFFD_0000_0000_0000UL + 768);
    public static readonly JsKey AT_SEARCH = new(0xFFFD_0000_0000_0000UL + 770);
    public static readonly JsKey AT_SPLIT = new(0xFFFD_0000_0000_0000UL + 772);
    public static readonly JsKey AT_DISPOSE = new(0xFFFD_0000_0000_0000UL + 774);
    public static readonly JsKey AT_ASYNC_DISPOSE = new(0xFFFD_0000_0000_0000UL + 776);

    public const uint FIRST_NAME = 516;
    public const uint FIRST_SYMBOL = 748;

    public static readonly string[] NAMES =
    [
        "length", "name", "prototype", "constructor", "toString", "valueOf", "toJSON", "message",
        "stack", "cause", "errors", "value", "done", "next", "return", "throw",
        "get", "set", "writable", "enumerable", "configurable", "then", "index", "input",
        "groups", "indices", "lastIndex", "source", "flags", "callee", "caller", "arguments",
        "apply", "call", "bind", "has", "deleteProperty", "defineProperty", "getOwnPropertyDescriptor", "ownKeys",
        "getPrototypeOf", "setPrototypeOf", "isExtensible", "preventExtensions", "construct", "proxy", "revoke", "raw",
        "default", "join", "concat", "exec", "global", "ignoreCase", "multiline", "dotAll",
        "unicode", "unicodeSets", "sticky", "hasIndices", "keys", "size", "add", "resolve",
        "reject", "promise", "all", "status", "reason", "fulfilled", "rejected", "undefined",
        "null", "true", "false", "object", "function", "number", "string", "boolean",
        "symbol", "bigint", "NaN", "Infinity", "eval", "anonymous", "globalThis", "async",
        "column", "line", "fileName", "suppressed", "error", "dispose", "disposeAsync", "entries",
        "forEach", "map", "filter", "meta", "url", "type", "module", "__proto__",
        "toLocaleString", "buffer", "byteLength", "byteOffset", "species", "description", "hasOwnProperty", "isArray",
        "from", "of", "push", "slice"
    ];

    public static readonly string[] SYMBOLS =
    [
        "iterator", "asyncIterator", "hasInstance", "toPrimitive", "toStringTag", "species",
        "isConcatSpreadable", "unscopables", "match", "matchAll", "replace", "search",
        "split", "dispose", "asyncDispose"
    ];
}
