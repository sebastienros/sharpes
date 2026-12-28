using System.Text.Unicode;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal sealed partial class Parser
{
    private uint ModuleItem()
    {
        uint pos = Tok.From;
        if (Tok.Kind == K_IMPORT)
        {
            Token t = Peek();
            if (Failed) return AstConst.NIL;
            if (t.Kind != T_LPAREN && t.Kind != T_DOT)
            {
                if (!ImportDecl()) return AstConst.NIL;
                return Add(AstOp.Empty, 0, 0, 0, 0, pos);
            }
        }
        if (Tok.Kind != K_EXPORT) return Statement(true);
        if (!NextToken()) return AstConst.NIL;
        if (Eat(K_DEFAULT))
        {
            uint node;
            uint local = N_DEFAULT_BINDING;
            if (Tok.Kind == K_CLASS)
            {
                node = ClassDecl(true);
                if (Failed) return AstConst.NIL;
            }
            else if (Tok.Kind == K_FUNCTION || AsyncFunction())
            {
                if (Failed) return AstConst.NIL;
                uint at = Tok.From;
                bool isAsync = Tok.Kind != K_FUNCTION;
                if (isAsync && !NextToken()) return AstConst.NIL;
                node = FunctionDeclaration(isAsync, at, true);
                if (Failed) return AstConst.NIL;
            }
            else
            {
                if (Failed) return AstConst.NIL;
                uint b = DeclareLexical(local, BindKind.Const, pos, false);
                if (Failed) return AstConst.NIL;
                uint r = AddRef(local);
                Refs[r].Decl = true;
                Refs[r].Write = true;
                uint e = Assign();
                if (Failed) return AstConst.NIL;
                if (!Semicolon()) return AstConst.NIL;
                Binds[b].Init = RefCount();
                node = Add(AstOp.ExportDefault, 0, e, r, 0, pos);
            }
            AstNode value = Nodes[node];
            if (value.Op == AstOp.ExportDefault) value = Nodes[value.A];
            if (value.Op is AstOp.Function or AstOp.Arrow && Funcs[value.A].Name == AstConst.NIL)
                Funcs[value.A].Name = N_DEFAULT;
            if (value.Op is AstOp.Class or AstOp.ClassDecl && Classes[value.A].Name == AstConst.NIL)
                Classes[value.A].Name = N_DEFAULT;
            local = Refs[Nodes[node].B].Name;
            AddLocalExport(local, N_DEFAULT, pos);
            return node;
        }
        else if (Failed) return AstConst.NIL;

        if (Eat(T_MUL))
        {
            uint name = AstConst.NIL;
            if (AtWord(N_AS))
            {
                if (!NextToken()) return AstConst.NIL;
                name = ModuleName();
                if (Failed) return AstConst.NIL;
            }
            uint req = Request(true, 0);
            if (Failed) return AstConst.NIL;
            Exports.Push(new ExportEntry
            {
                Name = name,
                Binding = AstConst.NIL,
                Module = req,
                ImportName = AstConst.NIL,
                Whole = true,
                Pos = pos,
            });
            return Add(AstOp.Empty, 0, 0, 0, 0, pos);
        }
        else if (Failed) return AstConst.NIL;

        if (Eat(T_LBRACE))
        {
            int first = Exports.Count;
            uint invalid = AstConst.NIL;
            while (Tok.Kind != T_RBRACE)
            {
                uint at = Tok.From;
                if (Tok.Kind != T_NAME) invalid = at;
                uint local = ModuleName();
                if (Failed) return AstConst.NIL;
                uint name = local;
                if (AtWord(N_AS))
                {
                    if (!NextToken()) return AstConst.NIL;
                    name = ModuleName();
                    if (Failed) return AstConst.NIL;
                }
                Exports.Push(new ExportEntry
                {
                    Name = name,
                    Binding = AstConst.NIL,
                    Module = AstConst.NIL,
                    ImportName = local,
                    Whole = false,
                    Pos = at,
                });
                bool more = Eat(T_COMMA);
                if (Failed) return AstConst.NIL;
                if (!more) break;
            }
            if (!NextToken()) return AstConst.NIL;
            if (AtWord(N_FROM))
            {
                uint req = Request(true, 0);
                if (Failed) return AstConst.NIL;
                for (int i = first; i < Exports.Count; i++) Exports[i].Module = req;
            }
            else
            {
                if (invalid != AstConst.NIL) { Fault(invalid, "Expected a local binding name"); return AstConst.NIL; }
                if (!Semicolon()) return AstConst.NIL;
                for (int i = first; i < Exports.Count; i++)
                {
                    ExportEntry x = Exports[i];
                    LocalExports.Push(new LocalExport { Entry = (uint)i, Local = x.ImportName, Pos = x.Pos });
                }
            }
            return Add(AstOp.Empty, 0, 0, 0, 0, pos);
        }
        else if (Failed) return AstConst.NIL;

        uint firstRef = RefCount();
        if (Tok.Kind != K_FUNCTION && Tok.Kind != K_CLASS && !AsyncFunction())
        {
            if (Failed) return AstConst.NIL;
            uint d = DeclStart(false);
            if (Failed) return AstConst.NIL;
            if (d > 2) { Unexpected(); return AstConst.NIL; }
        }
        if (Failed) return AstConst.NIL;
        uint s = Statement(true);
        if (Failed) return AstConst.NIL;
        for (int i = (int)firstRef; i < Refs.Count; i++)
        {
            AstRef r = Refs[i];
            if (r.Decl && r.Scope == UNCLAIMED) AddLocalExport(r.Name, r.Name, pos);
        }
        return s;
    }

    private bool AsyncFunction()
    {
        if (!AtWord(N_ASYNC)) return false;
        Token t = Peek();
        if (Failed) return false;
        return !t.Nl && t.Kind == K_FUNCTION;
    }

    private void AddLocalExport(uint local, uint name, uint pos)
    {
        LocalExports.Push(new LocalExport { Entry = (uint)Exports.Count, Local = local, Pos = pos });
        Exports.Push(new ExportEntry
        {
            Name = name,
            Binding = AstConst.NIL,
            Module = AstConst.NIL,
            ImportName = AstConst.NIL,
            Whole = false,
            Pos = pos,
        });
    }

    private bool ResolveExports()
    {
        var seen = new HashSet<uint>(Exports.Count);
        for (int i = 0; i < Exports.Count; i++)
        {
            ExportEntry e = Exports[i];
            if (e.Name != AstConst.NIL && !seen.Add(e.Name))
                return Fault(e.Pos, "Duplicate export");
        }
        var imports = new Dictionary<uint, uint>(Imports.Count);
        for (int i = 0; i < Imports.Count; i++) imports[Imports[i].Binding] = (uint)i;
        for (int i = 0; i < LocalExports.Count; i++)
        {
            LocalExport x = LocalExports[i];
            uint b = Names.Info[x.Local].Bind;
            if (b == AstConst.NIL) return Fault(x.Pos, "Exported binding is not declared");
            int at = (int)x.Entry;
            if (imports.TryGetValue(b, out uint j))
            {
                ImportEntry link = Imports[j];
                Exports[at].Module = link.Module;
                Exports[at].ImportName = link.Name;
                Exports[at].Whole = link.Whole;
            }
            else
            {
                Exports[at].Binding = b;
                Exports[at].ImportName = AstConst.NIL;
            }
        }
        return true;
    }

    private uint ModuleName()
    {
        if (!IsWord(Tok.Kind) && Tok.Kind != T_STR) { Unexpected(); return AstConst.NIL; }
        uint name = Word();
        if (Tok.Kind == T_STR && !Utf8.IsValid(NameBytes(name)))
        {
            Fault(Tok.From, "Unpaired surrogate in module name");
            return AstConst.NIL;
        }
        if (!NextToken()) return AstConst.NIL;
        return name;
    }

    private bool ImportDecl()
    {
        if (!NextToken()) return false;
        int first = Imports.Count;
        bool bare = Tok.Kind == T_STR;
        bool more = !bare;
        ushort phase = 0;
        if (Tok.Kind == T_NAME)
        {
            Token local = Tok;
            bool source = AtWord(N_SOURCE);
            bool deferred = AtWord(N_DEFER);
            if (!NextToken()) return false;
            if (deferred && Tok.Kind == T_MUL)
            {
                phase = AstConst.F_DEFER;
            }
            else if (source && Tok.Kind == T_NAME && (!AtWord(N_FROM) || Peek().Kind == T_NAME))
            {
                if (Failed) return false;
                phase = AstConst.F_SOURCE;
                if (!ImportBinding(AstConst.NIL, Tok)) return false;
                if (!NextToken()) return false;
                more = false;
            }
            else
            {
                if (Failed) return false;
                if (!ImportBinding(N_DEFAULT, local)) return false;
                more = Eat(T_COMMA);
                if (Failed) return false;
            }
        }
        if (more)
        {
            if (Eat(T_MUL))
            {
                if (!AtWord(N_AS)) return Unexpected();
                if (!NextToken()) return false;
                if (!ImportBinding(AstConst.NIL, Tok)) return false;
                if (!NextToken()) return false;
            }
            else if (Failed) return false;
            else
            {
                if (!Expect(T_LBRACE)) return false;
                while (Tok.Kind != T_RBRACE)
                {
                    Token tok = Tok;
                    uint name = ModuleName();
                    if (Failed) return false;
                    if (AtWord(N_AS))
                    {
                        if (!NextToken()) return false;
                        tok = Tok;
                        if (!NextToken()) return false;
                    }
                    if (!ImportBinding(name, tok)) return false;
                    bool hasComma = Eat(T_COMMA);
                    if (Failed) return false;
                    if (!hasComma) break;
                }
                if (!NextToken()) return false;
            }
        }
        uint req = Request(!bare, phase);
        if (Failed) return false;
        for (int i = first; i < Imports.Count; i++) Imports[i].Module = req;
        return true;
    }

    private bool ImportBinding(uint name, Token tok)
    {
        if (tok.Kind != T_NAME) return Fault(tok.From, "Expected local import name");
        if (tok.Val < N_SPECIAL_END && !CheckName(tok.Val, tok.From, true)) return false;
        uint binding = DeclareLexical(tok.Val, BindKind.Import, tok.From, false);
        if (Failed) return false;
        Binds[binding].Init = AstConst.NIL - 1;
        Imports.Push(new ImportEntry
        {
            Module = AstConst.NIL,
            Name = name,
            Binding = binding,
            Whole = name == AstConst.NIL,
            Pos = tok.From,
        });
        return true;
    }

    private uint Request(bool from, ushort phase)
    {
        if (from)
        {
            if (!AtWord(N_FROM)) { Unexpected(); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
        }
        if (Tok.Kind != T_STR) { Unexpected(); return AstConst.NIL; }
        uint specifier = Tok.Val;
        if (!NextToken()) return AstConst.NIL;
        int @base = Tmp.Count;
        if (Tok.Kind == K_WITH)
        {
            if (!NextToken()) return AstConst.NIL;
            if (!Expect(T_LBRACE)) return AstConst.NIL;
            while (Tok.Kind != T_RBRACE)
            {
                if (!IsWord(Tok.Kind) && Tok.Kind != T_STR) { Unexpected(); return AstConst.NIL; }
                uint key = Word();
                uint pos = Tok.From;
                if (!NextToken()) return AstConst.NIL;
                if (!Expect(T_COLON)) return AstConst.NIL;
                if (Tok.Kind != T_STR) { Unexpected(); return AstConst.NIL; }
                int i = Tmp.Count;
                Tmp.Push(key);
                Tmp.Push(Tok.Val);
                while (i > @base)
                {
                    uint prev = Tmp[i - 2];
                    if (key == prev) { Fault(pos, "Duplicate import attribute"); return AstConst.NIL; }
                    if (!Before(NameBytes(key), NameBytes(prev))) break;
                    Tmp[i] = prev;
                    Tmp[i + 1] = Tmp[i - 1];
                    i -= 2;
                }
                Tmp[i] = key;
                Tmp[i + 1] = Tok.Val;
                if (!NextToken()) return AstConst.NIL;
                bool more = Eat(T_COMMA);
                if (Failed) return AstConst.NIL;
                if (!more) break;
            }
            if (!NextToken()) return AstConst.NIL;
        }
        if (!Semicolon()) return AstConst.NIL;
        int attrLen = Tmp.Count - @base;
        for (int i = 0; i < Requests.Count; i++)
        {
            ImportRequest r = Requests[i];
            if (r.Phase != phase || r.Specifier != specifier) continue;
            int j = (int)r.Attributes;
            if ((int)Lists[j] != attrLen) continue;
            bool same = true;
            for (int k = 0; k < attrLen; k++)
            {
                if (Lists[j + 1 + k] != Tmp[@base + k]) { same = false; break; }
            }
            if (same)
            {
                Tmp.Truncate(@base);
                return (uint)i;
            }
        }
        uint attributes = ListFrom(@base);
        uint id = (uint)Requests.Count;
        Requests.Push(new ImportRequest { Specifier = specifier, Attributes = attributes, Phase = phase });
        return id;
    }

    private static bool Before(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceCompareTo(b) < 0;
}
