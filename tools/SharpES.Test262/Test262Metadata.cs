namespace SharpES.Test262;

internal sealed class Test262Meta
{
    public string NegativePhase { get; set; } = "";
    public string NegativeType { get; set; } = "";
    public List<string> Flags { get; } = [];
    public List<string> Includes { get; } = [];
    public List<string> Features { get; } = [];

    public static Test262Meta? Parse(string source)
    {
        int start = source.IndexOf("/*---", StringComparison.Ordinal);
        if (start < 0) return null;
        start += 5;
        int end = source.IndexOf("---*/", start, StringComparison.Ordinal);
        if (end < 0) return null;

        var meta = new Test262Meta();
        string yaml = source.Substring(start, end - start);
        string[] lines = yaml.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);

        string section = "";
        int sectionIndent = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i].TrimEnd('\r');
            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ') indent++;
            string line = raw.AsSpan(indent).Trim().ToString();
            if (line.Length == 0 || line[0] == '#') continue;

            if (indent <= sectionIndent)
            {
                section = "";
                sectionIndent = -1;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal) && section.Length > 0)
            {
                string item = Unquote(StripComment(line.AsSpan(2).Trim()));
                if (item.Length > 0) AddListItem(meta, section, item);
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon < 0) continue;

            string key = line.Substring(0, colon).Trim();
            string rest = line.Substring(colon + 1).Trim();

            if (section == "negative" && indent > sectionIndent)
            {
                string val = Unquote(StripComment(rest));
                if (key == "phase") meta.NegativePhase = val;
                else if (key == "type") meta.NegativeType = val;
                continue;
            }

            if (indent == 0)
            {
                if (key == "negative")
                {
                    section = "negative";
                    sectionIndent = indent;
                }
                else if (key is "flags" or "includes" or "features")
                {
                    if (rest.Length == 0 || rest[0] == '#')
                    {
                        section = key;
                        sectionIndent = indent;
                    }
                    else if (rest[0] == '[')
                    {
                        ParseInlineList(rest, meta, key);
                    }
                }
                else
                {
                    section = "";
                    sectionIndent = -1;
                }
            }
        }

        return meta;
    }

    private static void ParseInlineList(string text, Test262Meta meta, string section)
    {
        int open = text.IndexOf('[');
        int close = text.LastIndexOf(']');
        if (open < 0 || close <= open) return;
        string inner = text.Substring(open + 1, close - open - 1);
        foreach (string part in inner.Split(','))
        {
            string item = Unquote(part.Trim());
            if (item.Length > 0) AddListItem(meta, section, item);
        }
    }

    private static void AddListItem(Test262Meta meta, string section, string item)
    {
        switch (section)
        {
            case "flags": meta.Flags.Add(item); break;
            case "includes": meta.Includes.Add(item); break;
            case "features": meta.Features.Add(item); break;
        }
    }

    private static string StripComment(ReadOnlySpan<char> s)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble)
                return s.Slice(0, i).Trim().ToString();
        }
        return s.Trim().ToString();
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s.Substring(1, s.Length - 2);
        return s;
    }
}
