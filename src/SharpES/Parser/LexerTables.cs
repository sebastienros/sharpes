using System.Text;

namespace SharpES.Parser;

/// <summary>
/// Token kinds, seeded name indices, operator precedence/binary-op tables,
/// and ASCII byte dispatch table (direct port of lexer_tables.blood &amp; lexer_seeds.blood).
/// </summary>
internal static class LexerTables
{
    // Kinds up to T_ARROW can't continue an expression, so parsers return early on them.
    public const byte T_EOF = 0;
    public const byte T_SEMI = 1;
    public const byte T_COMMA = 2;
    public const byte T_RPAREN = 3;
    public const byte T_RBRACK = 4;
    public const byte T_RBRACE = 5;
    public const byte T_COLON = 6;
    public const byte T_ARROW = 7;
    public const byte T_ASSIGN = 8;
    public const byte T_ADD_A = 9;
    public const byte T_SUB_A = 10;
    public const byte T_MUL_A = 11;
    public const byte T_DIV_A = 12;
    public const byte T_MOD_A = 13;
    public const byte T_EXP_A = 14;
    public const byte T_SHL_A = 15;
    public const byte T_SHR_A = 16;
    public const byte T_USHR_A = 17;
    public const byte T_AND_A = 18;
    public const byte T_OR_A = 19;
    public const byte T_XOR_A = 20;
    public const byte T_LAND_A = 21;
    public const byte T_LOR_A = 22;
    public const byte T_NULLISH_A = 23;
    public const byte T_QUESTION = 24;
    public const byte T_NULLISH = 25;
    public const byte T_LOR = 26;
    public const byte T_LAND = 27;
    public const byte T_BOR = 28;
    public const byte T_BXOR = 29;
    public const byte T_BAND = 30;
    public const byte T_EQ = 31;
    public const byte T_NE = 32;
    public const byte T_SEQ = 33;
    public const byte T_SNE = 34;
    public const byte T_LT = 35;
    public const byte T_LE = 36;
    public const byte T_GT = 37;
    public const byte T_GE = 38;
    public const byte T_SHL = 39;
    public const byte T_SHR = 40;
    public const byte T_USHR = 41;
    public const byte T_ADD = 42;
    public const byte T_SUB = 43;
    public const byte T_MUL = 44;
    public const byte T_DIV = 45;
    public const byte T_MOD = 46;
    public const byte T_EXP = 47;
    public const byte T_LPAREN = 48;
    public const byte T_LBRACK = 49;
    public const byte T_LBRACE = 50;
    public const byte T_DOT = 51;
    public const byte T_OPTDOT = 52;
    public const byte T_ELLIPSIS = 53;
    public const byte T_NOT = 54;
    public const byte T_TILDE = 55;
    public const byte T_INC = 56;
    public const byte T_DEC = 57;
    public const byte T_BACKTICK = 58;
    public const byte T_NUM = 59;
    public const byte T_BIGINT = 60;
    public const byte T_STR = 61;
    public const byte T_PRIVATE = 62;
    public const byte T_ESCKW = 63;
    public const byte T_NAME = 64;

    /// <summary>A reserved word is T_KEYWORD plus its index into the seeded names.</summary>
    public const byte T_KEYWORD = 72;
    public const byte K_BREAK = 72;
    public const byte K_CASE = 73;
    public const byte K_CATCH = 74;
    public const byte K_CLASS = 75;
    public const byte K_CONST = 76;
    public const byte K_CONTINUE = 77;
    public const byte K_DEBUGGER = 78;
    public const byte K_DEFAULT = 79;
    public const byte K_DELETE = 80;
    public const byte K_DO = 81;
    public const byte K_ELSE = 82;
    public const byte K_ENUM = 83;
    public const byte K_EXPORT = 84;
    public const byte K_EXTENDS = 85;
    public const byte K_FALSE = 86;
    public const byte K_FINALLY = 87;
    public const byte K_FOR = 88;
    public const byte K_FUNCTION = 89;
    public const byte K_IF = 90;
    public const byte K_IMPORT = 91;
    public const byte K_IN = 92;
    public const byte K_INSTANCEOF = 93;
    public const byte K_NEW = 94;
    public const byte K_NULL = 95;
    public const byte K_RETURN = 96;
    public const byte K_SUPER = 97;
    public const byte K_SWITCH = 98;
    public const byte K_THIS = 99;
    public const byte K_THROW = 100;
    public const byte K_TRUE = 101;
    public const byte K_TRY = 102;
    public const byte K_TYPEOF = 103;
    public const byte K_VAR = 104;
    public const byte K_VOID = 105;
    public const byte K_WHILE = 106;
    public const byte K_WITH = 107;

    // Seeded string indices in AstProgram.Strs.
    public const uint N_RESERVED = 36;
    public const uint N_STRICT_END = 45;
    public const uint N_SPECIAL_END = 48;
    public const uint N_DEFAULT = 7;
    public const uint N_THIS = 27;
    public const uint N_LET = 38;
    public const uint N_STATIC = 43;
    public const uint N_YIELD = 44;
    public const uint N_AWAIT = 45;
    public const uint N_EVAL = 46;
    public const uint N_ARGUMENTS = 47;
    public const uint N_ASYNC = 48;
    public const uint N_OF = 49;
    public const uint N_GET = 50;
    public const uint N_SET = 51;
    public const uint N_FROM = 52;
    public const uint N_AS = 53;
    public const uint N_USING = 54;
    public const uint N_TARGET = 55;
    public const uint N_META = 56;
    public const uint N_CONSTRUCTOR = 57;
    public const uint N_PROTOTYPE = 58;
    public const uint N_PROTO = 59;
    public const uint N_EMPTY = 60;
    public const uint N_NEW_TARGET = 61;
    public const uint N_CALLEE = 62;
    public const uint N_DEFAULT_BINDING = 63;
    public const uint N_USE_STRICT = 64;
    public const uint N_PRIV_CONSTRUCTOR = 65;
    public const uint N_UNDEFINED = 66;
    public const uint N_SOURCE = 67;
    public const uint N_DEFER = 68;

    public const uint IN_EXTRA = 0x8000_0000u;

    public static readonly byte[] SEEDS_BYTES = Encoding.ASCII.GetBytes(
        "break\ncase\ncatch\nclass\nconst\ncontinue\ndebugger\ndefault\ndelete\ndo\nelse\nenum\nexport\nextends\nfalse\nfinally\nfor\nfunction\nif\nimport\nin\ninstanceof\nnew\nnull\nreturn\nsuper\nswitch\nthis\nthrow\ntrue\ntry\ntypeof\nvar\nvoid\nwhile\nwith\nimplements\ninterface\nlet\npackage\nprivate\nprotected\npublic\nstatic\nyield\nawait\neval\narguments\nasync\nof\nget\nset\nfrom\nas\nusing\ntarget\nmeta\nconstructor\nprototype\n__proto__\n\nnew.target\n%callee\n*default*\nuse strict\n#constructor\nundefined\nsource\ndefer\n");

    public static ReadOnlySpan<ulong> SEED_HASH =>
    [
        0xE012E27FAB90A40CUL, 0x8AFDD447FC973534UL, 0xA9C3AD68E0F6C836UL, 0x1362300185997C5FUL, 0x67854F5CA405C402UL, 0xBFD0AB91EB245C56UL,
        0x7FCAAE2650A00FFAUL, 0xAE85C43FACA58120UL, 0x0E71611FB122A815UL, 0x17E1EE1A149B6544UL, 0x37EBF26699EB2D93UL, 0x664CB7DA856FBE2FUL,
        0x4F40C824C7671C3BUL, 0x717A2268564B7A62UL, 0x1B66796A21CB8875UL, 0x109454601EB7F495UL, 0xAE45238B6BCF2CC2UL, 0x6E266B63429A8165UL,
        0x3BAFC93FDA3DF3F8UL, 0x579F845E1BCF3A45UL, 0xF77D953AC20F77FDUL, 0xFA23CC7044BCCC26UL, 0xD5DF2ED396B13322UL, 0x798F4DC08DE7B472UL,
        0x33E05715D0D8D591UL, 0x67BF37922E85FD3CUL, 0x8FE955D8BABC2D41UL, 0x02FC482844679918UL, 0x2E5BBF52E0F8F217UL, 0xBD796BD56709C8E5UL,
        0xC8AB5A1D34655DDEUL, 0xFC59206A8A580E30UL, 0x89149A2D2E7C30B4UL, 0xE549F0D1F6DCAC8BUL, 0x6553267FD763EF25UL, 0x579CB3B22B42E9DDUL,
        0x0F78473393B18DDBUL, 0x56C677655F85FE53UL, 0xA521A46668E5B27DUL, 0x5347B115748513D6UL, 0x9D7B429C7405455FUL, 0x884237510942E588UL,
        0x26730D273567C789UL, 0xA302AE84D63B971DUL, 0x64C727FF618690D3UL, 0x797FC84280C4F376UL, 0xE61D47879642F672UL, 0x4249941F80DE36D0UL,
        0x30870848EA45EF7CUL, 0x781EBCB298398E43UL, 0xD8BF696E8D2FA85AUL, 0x43591E200E578C10UL, 0x08121BD2ABCDC1D8UL, 0x1B2266EAB4A90DF5UL,
        0xFCB2B8A7EC420097UL, 0x49419D36D5C8AB6CUL, 0x39100311FE152E8CUL, 0x613F81DBEBE57A9FUL, 0xDAE00A0874F91F17UL, 0xD4D4DC0B3188622EUL,
        0x0000000000000000UL, 0xE548F24E870B00F8UL, 0xE317304A76C2A980UL, 0xD9AD100ACA36AF54UL, 0x36CD3C31FE6B2C22UL, 0x4E654FF4839A9063UL,
        0xE8DE32E426EB9320UL, 0x365AAD63BE2A7DFAUL, 0x3457AA7D63DCE688UL
    ];

    public static ReadOnlySpan<ulong> SEED_WORD =>
    [
        0x0000006B61657262UL, 0x0000000065736163UL, 0x0000006863746163UL, 0x0000007373616C63UL, 0x00000074736E6F63UL, 0x65756E69746E6F63UL,
        0x7265676775626564UL, 0x00746C7561666564UL, 0x00006574656C6564UL, 0x0000000000006F64UL, 0x0000000065736C65UL, 0x000000006D756E65UL,
        0x000074726F707865UL, 0x0073646E65747865UL, 0x00000065736C6166UL, 0x00796C6C616E6966UL, 0x0000000000726F66UL, 0x6E6F6974636E7566UL,
        0x0000000000006669UL, 0x000074726F706D69UL, 0x0000000000006E69UL, 0x65636E6174736E69UL, 0x000000000077656EUL, 0x000000006C6C756EUL,
        0x00006E7275746572UL, 0x0000007265707573UL, 0x0000686374697773UL, 0x0000000073696874UL, 0x000000776F726874UL, 0x0000000065757274UL,
        0x0000000000797274UL, 0x0000666F65707974UL, 0x0000000000726176UL, 0x0000000064696F76UL, 0x000000656C696877UL, 0x0000000068746977UL,
        0x6E656D656C706D69UL, 0x6361667265746E69UL, 0x000000000074656CUL, 0x006567616B636170UL, 0x0065746176697270UL, 0x65746365746F7270UL,
        0x000063696C627570UL, 0x0000636974617473UL, 0x000000646C656979UL, 0x0000007469617761UL, 0x000000006C617665UL, 0x746E656D75677261UL,
        0x000000636E797361UL, 0x000000000000666FUL, 0x0000000000746567UL, 0x0000000000746573UL, 0x000000006D6F7266UL, 0x0000000000007361UL,
        0x000000676E697375UL, 0x0000746567726174UL, 0x000000006174656DUL, 0x63757274736E6F63UL, 0x7079746F746F7270UL, 0x5F6F746F72705F5FUL,
        0x0000000000000000UL, 0x677261742E77656EUL, 0x0065656C6C616325UL, 0x746C75616665642AUL, 0x6972747320657375UL, 0x757274736E6F6323UL,
        0x656E696665646E75UL, 0x0000656372756F73UL, 0x0000007265666564UL
    ];

    public static ReadOnlySpan<uint> SEED_FROM =>
    [
        0, 6, 11, 17, 23, 29, 38, 47, 55, 62, 65, 70, 75, 82, 90, 96, 104, 108, 117, 120, 127, 130, 141, 145,
        150, 157, 163, 170, 175, 181, 186, 190, 197, 201, 206, 212, 217, 228, 238, 242, 250, 258, 268, 275, 282, 288, 294, 299,
        309, 315, 318, 322, 326, 331, 334, 340, 347, 352, 364, 374, 384, 385, 396, 404, 414, 425, 438, 448, 455
    ];

    public static ReadOnlySpan<uint> SEED_LEN =>
    [
        5, 4, 5, 5, 5, 8, 8, 7, 6, 2, 4, 4, 6, 7, 5, 7, 3, 8, 2, 6, 2, 10, 3, 4, 6, 5, 6, 4, 5, 4, 3, 6,
        3, 4, 5, 4, 10, 9, 3, 7, 7, 9, 6, 6, 5, 5, 4, 9, 5, 2, 3, 3, 4, 2, 5, 6, 4, 11, 9, 9, 0, 10, 7, 9,
        10, 12, 9, 6, 5
    ];

    /// <summary>Binding power of a binary operator, by token kind; 0 for everything else.</summary>
    public static ReadOnlySpan<byte> PREC =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7,
        7, 7, 7, 8, 8, 8, 8, 9, 9, 9, 10, 10, 11, 11, 11, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 8, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>BinaryOp as a byte, for binary operators and their compound assignments.</summary>
    public static ReadOnlySpan<byte> BINARY =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0, 0, 0, 0, 10, 11, 9, 12,
        13, 14, 15, 16, 17, 18, 19, 6, 7, 8, 0, 1, 2, 3, 4, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 20, 21, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>
    /// What a token starting with a byte is: 1 identifier, 2 digit, 3 space, 4 line end, 5 quote,
    /// 6 beyond ASCII, 0 look closer, 16 and up a token of its own (kind = class - 16).
    /// </summary>
    public static ReadOnlySpan<byte> CLASS =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 4, 3, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        3, 0, 5, 0, 1, 0, 0, 5, 64, 19, 0, 0, 18, 0, 0, 0, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 22, 17, 0, 0, 0, 0,
        0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 65, 0, 20, 0, 1,
        74, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 66, 0, 21, 71, 0,
        6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
        6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
        6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
        6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
    ];
}
