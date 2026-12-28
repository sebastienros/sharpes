using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal sealed partial class Parser
{
    private uint Statement(bool decl)
    {
        if (!Deeper()) return AstConst.NIL;
        uint s = StatementInner(decl);
        Depth -= 1;
        return s;
    }

    private uint StatementInner(bool decl)
    {
        uint pos = Tok.From;
        byte k = Tok.Kind;
        if (k == T_LBRACE) return Block();
        if (k == K_IF) return IfStmt();
        if (k == K_FOR) return ForStmt();
        if (k == K_SWITCH) return SwitchStmt();
        if (k == K_TRY) return TryStmt();
        if (k == K_FUNCTION || k == K_CLASS)
        {
            if (!decl) { Unexpected(); return AstConst.NIL; }
            if (k == K_FUNCTION) return FunctionDeclaration(false, pos, false);
            return ClassDecl(false);
        }
        if (k == T_NAME)
        {
            if (AtWord(N_ASYNC))
            {
                Token t = Peek();
                if (Failed) return AstConst.NIL;
                if (t.Kind == K_FUNCTION && !t.Nl)
                {
                    if (!decl) { Unexpected(); return AstConst.NIL; }
                    if (!NextToken()) return AstConst.NIL;
                    return FunctionDeclaration(true, pos, false);
                }
            }
            byte c = Src[At];
            if (c == (byte)':' || ((c <= 32 || c >= 128 || c == (byte)'/' || c == (byte)'<') && Peek().Kind == T_COLON))
            {
                if (Failed) return AstConst.NIL;
                return Labeled(decl);
            }
            if (Failed) return AstConst.NIL;
        }
        if (k == K_VAR || k == K_CONST || k == T_NAME)
        {
            uint d = DeclStart(false);
            if (Failed) return AstConst.NIL;
            if (!decl && d == 1 && Peek().Kind != T_LBRACK)
            {
                if (Failed) return AstConst.NIL;
                d = AstConst.NIL;
            }
            if (Failed) return AstConst.NIL;
            if (d != AstConst.NIL)
            {
                if (!decl && d != 0) { Unexpected(); return AstConst.NIL; }
                uint node = Variables(d, false);
                if (Failed) return AstConst.NIL;
                if (!Semicolon()) return AstConst.NIL;
                return node;
            }
        }
        if (k == K_RETURN || k == K_THROW)
        {
            if (k == K_RETURN && !Cx.CanReturn) { Fault(pos, "Illegal return statement"); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
            uint arg = AstConst.NIL;
            if (k == K_THROW && Tok.Nl) { Fault(Tok.From, "Line break after throw"); return AstConst.NIL; }
            if (k == K_THROW || (!Tok.Nl && Tok.Kind != T_SEMI && Tok.Kind != T_EOF && Tok.Kind != T_RBRACE))
            {
                arg = Expression();
                if (Failed) return AstConst.NIL;
            }
            if (!Semicolon()) return AstConst.NIL;
            return Add(k == K_THROW ? AstOp.Throw : AstOp.Return, 0, arg, 0, 0, pos);
        }
        if (k == K_BREAK || k == K_CONTINUE) return Jump();
        if (k == T_SEMI || k == K_DEBUGGER)
        {
            if (!NextToken()) return AstConst.NIL;
            if (k == K_DEBUGGER && !Semicolon()) return AstConst.NIL;
            return Add(k == T_SEMI ? AstOp.Empty : AstOp.Debugger, 0, 0, 0, 0, pos);
        }
        if (k == K_WHILE || k == K_DO)
        {
            if (!NextToken()) return AstConst.NIL;
            if (k == K_DO)
            {
                uint dbody = LoopBody();
                if (Failed) return AstConst.NIL;
                if (!Expect(K_WHILE)) return AstConst.NIL;
                uint dcond = Condition();
                if (Failed) return AstConst.NIL;
                Eat(T_SEMI);
                if (Failed) return AstConst.NIL;
                return Add(AstOp.DoWhile, 0, dbody, dcond, 0, pos);
            }
            uint cond = Condition();
            if (Failed) return AstConst.NIL;
            uint body = LoopBody();
            if (Failed) return AstConst.NIL;
            return Add(AstOp.While, 0, cond, body, 0, pos);
        }
        if (k == K_WITH)
        {
            if (Cx.Strict) { Fault(pos, "Strict mode code may not include a with statement"); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
            uint obj = Condition();
            if (Failed) return AstConst.NIL;
            uint sid = OpenNewScope(ScopeKind.With);
            uint body = Statement(false);
            if (Failed) return AstConst.NIL;
            CloseScope();
            return Add(AstOp.With, 0, obj, body, sid, pos);
        }
        uint e = Expression();
        if (Failed) return AstConst.NIL;
        if (!Semicolon()) return AstConst.NIL;
        return Add(AstOp.ExprStmt, 0, e, 0, 0, pos);
    }

    private uint Condition()
    {
        if (!Expect(T_LPAREN)) return AstConst.NIL;
        uint test = Expression();
        if (Failed) return AstConst.NIL;
        if (!Expect(T_RPAREN)) return AstConst.NIL;
        return test;
    }

    private uint Block()
    {
        uint pos = Tok.From;
        if (!Expect(T_LBRACE)) return AstConst.NIL;
        uint sid = OpenNewScope(ScopeKind.Block);
        uint list = Statements(false);
        if (Failed) return AstConst.NIL;
        if (!NextToken()) return AstConst.NIL;
        if (!CloseScope()) sid = AstConst.NIL;
        return Add(AstOp.Block, 0, list, sid, 0, pos);
    }

    private uint Statements(bool cases)
    {
        int @base = Tmp.Count;
        while (Tok.Kind != T_RBRACE)
        {
            if (cases && (Tok.Kind == K_DEFAULT || Tok.Kind == K_CASE)) break;
            uint s = Statement(true);
            if (Failed) return AstConst.NIL;
            Tmp.Push(s);
        }
        return ListFrom(@base);
    }

    /// <summary>Annex B: a function directly under an if behaves as if enclosed in braces.</summary>
    private uint Branch()
    {
        if (Tok.Kind != K_FUNCTION || Cx.Strict) return Statement(false);
        uint pos = Tok.From;
        if (Peek().Kind == T_MUL) { Unexpected(); return AstConst.NIL; }
        if (Failed) return AstConst.NIL;
        uint sid = OpenNewScope(ScopeKind.Block);
        uint s = FunctionDeclaration(false, pos, false);
        if (Failed) return AstConst.NIL;
        CloseScope();
        int @base = Tmp.Count;
        Tmp.Push(s);
        uint list = ListFrom(@base);
        return Add(AstOp.Block, 0, list, sid, 0, pos);
    }

    private uint IfStmt()
    {
        uint root = AstConst.NIL;
        uint prev = AstConst.NIL;
        while (true)
        {
            uint pos = Tok.From;
            if (!NextToken()) return AstConst.NIL;
            uint test = Condition();
            if (Failed) return AstConst.NIL;
            uint yes = Branch();
            if (Failed) return AstConst.NIL;
            uint node = Add(AstOp.If, 0, test, yes, AstConst.NIL, pos);
            if (prev == AstConst.NIL) root = node;
            else Nodes[prev].C = node;
            bool hasElse = Eat(K_ELSE);
            if (Failed) return AstConst.NIL;
            if (!hasElse) break;
            if (Tok.Kind != K_IF)
            {
                uint no = Branch();
                if (Failed) return AstConst.NIL;
                Nodes[node].C = no;
                break;
            }
            prev = node;
        }
        return root;
    }

    private uint Labeled(bool decl)
    {
        int @base = Labels.Count;
        int tmp = Tmp.Count;
        while (true)
        {
            if (!Deeper()) return AstConst.NIL;
            uint name = Tok.Val;
            uint pos = Tok.From;
            if (name < N_EVAL && !CheckName(name, pos, false)) return AstConst.NIL;
            for (int i = (int)Cx.Labels; i < Labels.Count; i++)
            {
                if (Labels[i].Name == name) { Fault(pos, "Duplicate label"); return AstConst.NIL; }
            }
            Labels.Push(new Label { Name = name, IsLoop = false });
            Tmp.Push(pos);
            if (!NextToken()) return AstConst.NIL;
            if (!NextToken()) return AstConst.NIL;
            if (Tok.Kind != T_NAME || Peek().Kind != T_COLON) break;
            if (Failed) return AstConst.NIL;
        }
        if (Failed) return AstConst.NIL;
        if (Tok.Kind == K_FOR || Tok.Kind == K_WHILE || Tok.Kind == K_DO)
        {
            for (int i = @base; i < Labels.Count; i++) Labels[i].IsLoop = true;
        }
        uint body;
        if (decl && Tok.Kind == K_FUNCTION && !Cx.Strict && Peek().Kind != T_MUL)
        {
            if (Failed) return AstConst.NIL;
            body = FunctionDeclaration(false, Tok.From, false);
        }
        else
        {
            if (Failed) return AstConst.NIL;
            body = Statement(false);
        }
        if (Failed) return AstConst.NIL;
        while (Labels.Count > @base)
        {
            int i = Labels.Count - 1;
            uint name = Labels[i].Name;
            Labels.Truncate(i);
            body = Add(AstOp.Labeled, 0, name, body, 0, Tmp[tmp + (i - @base)]);
            Depth -= 1;
        }
        Tmp.Truncate(tmp);
        return body;
    }

    private uint Jump()
    {
        bool brk = Tok.Kind == K_BREAK;
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        uint name = AstConst.NIL;
        if (Tok.Kind == T_NAME && !Tok.Nl)
        {
            name = Tok.Val;
            if (name < N_EVAL && !CheckName(name, Tok.From, false)) return AstConst.NIL;
            bool found = false;
            for (int i = (int)Cx.Labels; i < Labels.Count; i++)
            {
                Label label = Labels[i];
                if (label.Name == name && (brk || label.IsLoop)) found = true;
            }
            if (!found) { Fault(Tok.From, "Invalid jump label"); return AstConst.NIL; }
            if (!NextToken()) return AstConst.NIL;
        }
        else if (!Cx.InLoop && !(brk && Cx.InSwitch))
        {
            Fault(pos, "Illegal break or continue statement");
            return AstConst.NIL;
        }
        if (!Semicolon()) return AstConst.NIL;
        return Add(brk ? AstOp.Break : AstOp.Continue, 0, name, 0, 0, pos);
    }

    private uint SwitchStmt()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        uint value = Condition();
        if (Failed) return AstConst.NIL;
        if (!Expect(T_LBRACE)) return AstConst.NIL;
        uint sid = OpenNewScope(ScopeKind.Switch);
        bool saved = Cx.InSwitch;
        Cx.InSwitch = true;
        bool seen = false;
        int @base = Tmp.Count;
        while (Tok.Kind != T_RBRACE)
        {
            uint at = Tok.From;
            uint test = AstConst.NIL;
            if (Eat(K_DEFAULT))
            {
                if (seen) { Cx.InSwitch = saved; Fault(at, "Duplicate default clause"); return AstConst.NIL; }
                seen = true;
            }
            else if (Failed) { Cx.InSwitch = saved; return AstConst.NIL; }
            else
            {
                if (!Expect(K_CASE)) { Cx.InSwitch = saved; return AstConst.NIL; }
                test = Expression();
                if (Failed) { Cx.InSwitch = saved; return AstConst.NIL; }
            }
            if (!Expect(T_COLON)) { Cx.InSwitch = saved; return AstConst.NIL; }
            uint body = Statements(true);
            if (Failed) { Cx.InSwitch = saved; return AstConst.NIL; }
            uint arm = Add(AstOp.Case, 0, test, body, 0, at);
            Tmp.Push(arm);
        }
        if (!NextToken()) { Cx.InSwitch = saved; return AstConst.NIL; }
        Cx.InSwitch = saved;
        if (!CloseScope()) sid = AstConst.NIL;
        uint list = ListFrom(@base);
        return Add(AstOp.Switch, 0, value, list, sid, pos);
    }

    private uint TryStmt()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        uint body = Block();
        if (Failed) return AstConst.NIL;
        uint handler = AstConst.NIL;
        uint cleanup = AstConst.NIL;
        uint at = Tok.From;
        if (Eat(K_CATCH))
        {
            uint param = AstConst.NIL;
            uint sid = AstConst.NIL;
            if (Eat(T_LPAREN))
            {
                sid = OpenNewScope(ScopeKind.Catch);
                int first = Bindings.Count;
                param = BindingTarget(B_CATCH);
                if (Failed) return AstConst.NIL;
                if (Nodes[param].Op != AstOp.Ident)
                {
                    for (int b = first; b < Bindings.Count; b++)
                    {
                        if (Bindings[b].Scope == sid) Binds[b].Mark = 1;
                    }
                    Initialized(first, Bindings.Count);
                }
                if (!Expect(T_RPAREN)) return AstConst.NIL;
            }
            else if (Failed) return AstConst.NIL;
            uint bNode = Block();
            if (Failed) return AstConst.NIL;
            if (sid != AstConst.NIL) CloseScope();
            handler = Add(AstOp.Catch, 0, param, bNode, sid, at);
        }
        else if (Failed) return AstConst.NIL;
        if (Eat(K_FINALLY))
        {
            cleanup = Block();
            if (Failed) return AstConst.NIL;
        }
        else if (Failed) return AstConst.NIL;
        if (handler == AstConst.NIL && cleanup == AstConst.NIL)
        {
            Fault(pos, "Missing catch or finally after try");
            return AstConst.NIL;
        }
        return Add(AstOp.Try, 0, body, handler, cleanup, pos);
    }

    /// <summary>Returns the DeclKind tag (0..4), or AstConst.NIL for an expression.</summary>
    private uint DeclStart(bool head)
    {
        if (Tok.Kind == K_VAR) return 0;
        if (Tok.Kind == K_CONST) return 2;
        if (AtWord(N_LET))
        {
            Token t = Peek();
            if (Failed) return AstConst.NIL;
            if (t.Kind == T_NAME || t.Kind == T_LBRACE || t.Kind == T_LBRACK) return 1;
        }
        bool awaited = AtWord(N_AWAIT) && Cx.IsAsync;
        if (awaited || AtWord(N_USING))
        {
            Token save = Tok;
            int at = At;
            uint oct = OctalAt;
            if (awaited && !NextToken())
            {
                Tok = save; At = at; OctalAt = oct;
                return AstConst.NIL;
            }
            bool ok = false;
            if (AtWord(N_USING) && (!awaited || !Tok.Nl))
            {
                if (!NextToken())
                {
                    Tok = save; At = at; OctalAt = oct;
                    return AstConst.NIL;
                }
                ok = !Tok.Nl && Tok.Kind == T_NAME;
                if (ok && head && AtWord(N_OF))
                {
                    Token t = Peek();
                    if (Failed) { Tok = save; At = at; OctalAt = oct; return AstConst.NIL; }
                    ok = t.Kind == T_ASSIGN || (awaited && t.Kind == T_NAME && t.Val == N_OF);
                }
            }
            Tok = save;
            At = at;
            OctalAt = oct;
            if (ok) return awaited ? 4u : 3u;
        }
        return AstConst.NIL;
    }

    private uint Variables(uint d, bool head)
    {
        uint pos = Tok.From;
        if (d >= 3 && !head && ((Cx.Scope == 0 && !IsModule) || Scopes[Cx.Scope].Kind == ScopeKind.Switch))
        {
            Fault(pos, "using requires a block or module");
            return AstConst.NIL;
        }
        if (d == 4)
        {
            if (Cx.Func == 0) HasTopAwait = true;
            if (!NextToken()) return AstConst.NIL;
        }
        if (!NextToken()) return AstConst.NIL;
        int @base = Tmp.Count;
        byte kind = d == 0 ? B_VAR : d == 1 ? B_LET : B_CONST;
        while (true)
        {
            uint at = Tok.From;
            int first = Bindings.Count;
            if (d >= 3 && Tok.Kind != T_NAME) { Unexpected(); return AstConst.NIL; }
            uint pat = BindingTarget(kind);
            if (Failed) return AstConst.NIL;
            uint init = AstConst.NIL;
            if (Eat(T_ASSIGN))
            {
                init = Assign();
                if (Failed) return AstConst.NIL;
            }
            else if (Failed) return AstConst.NIL;
            else if (!head || (Tok.Kind != K_IN && !AtWord(N_OF)))
            {
                if (d >= 2 || Nodes[pat].Op != AstOp.Ident)
                {
                    Fault(at, "Missing initializer in declaration");
                    return AstConst.NIL;
                }
                if (d == 0) Refs[Nodes[pat].B].Write = false;
            }
            if (d != 0) Initialized(first, Bindings.Count);
            uint item = Add(AstOp.Declarator, 0, pat, init, 0, at);
            Tmp.Push(item);
            bool more = Eat(T_COMMA);
            if (Failed) return AstConst.NIL;
            if (!more) break;
        }
        uint l = ListFrom(@base);
        return Add(AstOp.VarDecl, (ushort)d, l, 0, 0, pos);
    }

    private uint LoopBody()
    {
        bool saved = Cx.InLoop;
        Cx.InLoop = true;
        uint s = Statement(false);
        Cx.InLoop = saved;
        return s;
    }

    private uint ForStmt()
    {
        uint pos = Tok.From;
        if (!NextToken()) return AstConst.NIL;
        bool awaited = AtWord(N_AWAIT) && Cx.IsAsync;
        if (awaited)
        {
            if (Cx.Func == 0) HasTopAwait = true;
            if (!NextToken()) return AstConst.NIL;
        }
        if (!Expect(T_LPAREN)) return AstConst.NIL;
        uint at = Tok.From;
        bool startsLet = AtWord(N_LET);
        bool startsAsync = AtWord(N_ASYNC);
        uint d = DeclStart(true);
        if (Failed) return AstConst.NIL;
        int first = Bindings.Count;
        uint sid = AstConst.NIL;
        uint init = AstConst.NIL;
        Cx.NoIn = true;
        if (d != AstConst.NIL)
        {
            if (d != 0) sid = OpenNewScope(ScopeKind.For);
            init = Variables(d, true);
            if (Failed) { Cx.NoIn = false; return AstConst.NIL; }
        }
        else if (Tok.Kind != T_SEMI)
        {
            init = AssignOrPattern();
            if (Failed) { Cx.NoIn = false; return AstConst.NIL; }
            if (Tok.Kind == T_COMMA)
            {
                if (CoverErr != AstConst.NIL) { Cx.NoIn = false; CoverFault(); return AstConst.NIL; }
                init = Sequence(init);
                if (Failed) { Cx.NoIn = false; return AstConst.NIL; }
            }
        }
        Cx.NoIn = false;
        bool of = AtWord(N_OF);
        if (awaited && !of) { Unexpected(); return AstConst.NIL; }
        AstOp op = AstOp.For;
        uint h;
        if (of || Tok.Kind == K_IN)
        {
            if (init == AstConst.NIL) { Unexpected(); return AstConst.NIL; }
            op = of ? AstOp.ForOf : AstOp.ForIn;
            AstNode n = Nodes[init];
            if (d != AstConst.NIL)
            {
                if (Lists[n.A] != 1 || (!of && d >= 3)) { Unexpected(); return AstConst.NIL; }
                AstNode item = Nodes[Lists[n.A + 1]];
                if (item.B != AstConst.NIL && (of || d != 0 || Cx.Strict || Nodes[item.A].Op != AstOp.Ident))
                {
                    Fault(at, "Initializer not allowed in for-in/of declaration");
                    return AstConst.NIL;
                }
            }
            else
            {
                if (of && (startsLet || (startsAsync && !awaited && n.Op == AstOp.Ident)))
                {
                    Unexpected();
                    return AstConst.NIL;
                }
                if (n.Op == AstOp.Array || n.Op == AstOp.Object)
                {
                    if (!ToPattern(init, B_ASSIGN)) return AstConst.NIL;
                    CoverErr = AstConst.NIL;
                }
                else
                {
                    if (!SimpleTarget(init, "Invalid for-in/of target")) return AstConst.NIL;
                }
            }
            if (!NextToken()) return AstConst.NIL;
            uint rhs = of ? Assign() : Expression();
            if (Failed) return AstConst.NIL;
            if (sid != AstConst.NIL) Initialized(first, Bindings.Count);
            h = Add(AstOp.ForInHead, 0, init, rhs, 0, at);
        }
        else
        {
            if (CoverErr != AstConst.NIL) { CoverFault(); return AstConst.NIL; }
            if (!Expect(T_SEMI)) return AstConst.NIL;
            uint test = AstConst.NIL;
            uint step = AstConst.NIL;
            if (Tok.Kind != T_SEMI)
            {
                test = Expression();
                if (Failed) return AstConst.NIL;
            }
            if (!Expect(T_SEMI)) return AstConst.NIL;
            if (Tok.Kind != T_RPAREN)
            {
                step = Expression();
                if (Failed) return AstConst.NIL;
            }
            h = Add(AstOp.ForHead, 0, init, test, step, at);
        }
        if (!Expect(T_RPAREN)) return AstConst.NIL;
        uint body = LoopBody();
        if (Failed) return AstConst.NIL;
        if (sid != AstConst.NIL && !CloseScope()) sid = AstConst.NIL;
        return Add(op, awaited ? AstConst.F_AWAIT : (ushort)0, h, body, sid, pos);
    }
}
