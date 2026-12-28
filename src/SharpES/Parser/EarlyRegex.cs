using System.Text;
using SharpES.Ast;

namespace SharpES.Parser;

internal sealed partial class Parser
{
    /// <summary>
    /// Early regex literal syntax validation using Regine.RegExp
    /// (deviation from blood-browser's early_regex.blood which called js.regexp.check).
    /// </summary>
    private bool CheckRegex(RegexToken r)
    {
        int len = (int)Names.Strs[(int)r.Pattern].Len;
        char[]? rented = null;
        Span<char> units = len <= 256 ? stackalloc char[256] : (rented = new char[len]);
        int count = 0;
        int i = (int)r.From + 1;
        int end = i + len;
        while (i < end)
        {
            Decoded d = Decode(Src, i);
            if (d.Ch < 0x10000u)
            {
                units[count++] = (char)d.Ch;
            }
            else
            {
                uint v = d.Ch - 0x10000u;
                units[count++] = (char)(0xD800u + (v >> 10));
                units[count++] = (char)(0xDC00u + (v & 1023u));
            }
            i += d.Len;
        }
        string pattern = new string(units[..count]);
        string flags = Encoding.UTF8.GetString(NameBytes(r.Flags));
        try
        {
            _ = new Regine.RegExp(pattern, flags);
            return true;
        }
        catch (Regine.RegExpSyntaxException ex)
        {
            Fault(r.From, $"Invalid regular expression: {ex.Message}");
            return false;
        }
    }
}
