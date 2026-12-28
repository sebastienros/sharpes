using System.Runtime.CompilerServices;
using System.Text;
using SharpES.Ast;
using SharpES.Parser;
using Xunit;

namespace SharpES.Tests;

public class ParserTests
{
    private static AstProgram Script(string text, ParseOptions options = default) =>
        JsParser.Parse(text, ParseGoal.Script, options);

    private static bool Rejects(string text, ParseGoal goal = ParseGoal.Script, ParseOptions options = default)
    {
        try
        {
            JsParser.Parse(text, goal, options);
            return false;
        }
        catch (ParseSyntaxException)
        {
            return true;
        }
    }

    // -- Ported from parser_tests.blood -----------------------------------------------------------

    [Fact]
    public void HoistsFunctionsCapturesLexicalsAndRecordsTdz()
    {
        AstProgram a = Script("f(); let x = 1; function f(){return () => x}");
        Assert.Equal(3, a.Funcs.Count);
        Assert.Equal(3, a.List(a.Body).Length);
        Assert.Equal(1, a.List(a.Scopes[0].Hoisted).Length);
        Assert.Equal(a.Refs[2].Binding, a.Refs[0].Binding);
        Assert.True(a.Refs[3].Tdz);
        Assert.True(a.Bindings[a.Refs[3].Binding].Captured);
    }

    [Fact]
    public void OrdinaryStatementsPatternsTemplatesAndAsi()
    {
        AstProgram p = Script(
            "async function f(a, {x=2}){outer:for(let i=0;i<a;i++){if (x) continue outer; else break} try {return await /a/.test(x)} catch(e){throw e} finally {debugger}}");
        Assert.Equal(2u, p.Funcs[1].Arity);
        Assert.True(p.Funcs[1].IsAsync);

        AstProgram a = Script("var g = ({a},...rest)=>a + rest[0]; function h(){return\n1}");
        Assert.Equal(1u, a.Funcs[1].Arity);
        Assert.Equal(AstConst.NIL, a.Nodes[a.List(a.Funcs[2].Body)[0]].A);

        Assert.True(Rejects("throw\n1"));
        Assert.True(Rejects("function f(x,x){'use strict'}"));
        Assert.True(Rejects("const x;"));
        Assert.True(Rejects("a: {continue a}"));
        Assert.True(Rejects("let x; {var x}"));
    }

    [Fact]
    public void ClassMembersAndPrivateScopes()
    {
        AstProgram p = Script(
            "class A extends B { #x; constructor(){super()} get x(){return this.#x} static {this.y = 1} }");
        Assert.Equal(3u, p.Classes[0].MemberCount);
        Assert.Equal(FuncKind.DerivedConstructor, p.Funcs[p.Classes[0].Constructor].Kind);
        Assert.True(p.Bindings[p.Members[0].Binding].Captured);

        Assert.True(Rejects("class A { #x; static #x; }"));
        Assert.True(Rejects("obj.#y"));
        Assert.True(Rejects("class A { x = arguments }"));
        Assert.True(Rejects("/a/uv"));
    }

    [Fact]
    public void ModuleTablesAttributesAndTopLevelAwait()
    {
        AstProgram p = JsParser.Parse(
            "import {x as y} from 'm' with {b:'1',a:'2'}; export * from 'm' with {a:'2',b:'1'}; export {y}; export const {z}=await import('z'); export default z",
            ParseGoal.Module);
        Assert.True(p.HasTopAwait);
        Assert.Equal(1, p.Requests.Count);
        Assert.Equal(4, p.Exports.Count);
        Assert.Equal(0u, p.Exports[1].Module);
        Assert.NotEqual(AstConst.NIL, p.Exports[2].Binding);
    }

    [Fact]
    public void LookaheadAndAsiAcrossUnicodeSeparators()
    {
        AstProgram a = Script("function f(){ return\u2028x } if(false) let\nx=1; class A{ get\n*g(){} static { arguments: ; } }");
        Assert.Equal(3, a.Members.Count);
        Assert.True(Rejects("while(1) L: function f(){}"));
        Assert.True(Rejects("switch(x){case 1: using r = f()}"));
        Assert.True(Rejects("var a\u2E2F"));

        AstProgram b = Script(@"var \u2118a\u0300; async function f(){for await(async of xs);}");
        Assert.True(b.Funcs[1].IsAsync);
        Assert.True(Rejects("/(/"));
    }

    [Fact]
    public void ModuleImportPhasesAndAttributeNewlines()
    {
        AstProgram p = JsParser.Parse(
            "import source from from 'x'; import defer * as y from 'x'; import 'x'\nwith {}; import.source('x'); import.defer('x')",
            ParseGoal.Module);
        Assert.Equal(3, p.Requests.Count);
        Assert.Equal(AstConst.F_SOURCE, p.Requests[0].Phase);
        Assert.Equal(AstConst.F_DEFER, p.Requests[1].Phase);
        Assert.True(Rejects("new import.defer('x')"));
    }

    [Fact]
    public void DefaultParameterReferencesPrecedeBodyBindings()
    {
        AstProgram a = Script("let f = function g(x = g, y = arguments) {var g; let arguments; return g}");
        Assert.Equal(BindKind.FunctionName, a.Bindings[a.Refs[2].Binding].Kind);
        Assert.Equal(BindKind.Arguments, a.Bindings[a.Refs[4].Binding].Kind);
        Assert.Equal(a.Refs[5].Binding, a.Refs[7].Binding);
        Assert.NotEqual(a.Refs[5].Binding, a.Refs[2].Binding);

        AstProgram b = Script("function f(x = () => y) { var y = 1; return x }");
        Assert.NotEqual(b.Funcs[1].BodyScope, b.Funcs[1].Scope);
        Assert.Equal(AstConst.NIL, b.Refs[2].Binding);

        Assert.True(Rejects("function f(x) {{var x; let x}}"));
        Assert.True(Rejects("function f() {} {var f; const f = 1}"));
    }

    [Fact]
    public void ArrowParameterCapturesEvalAndWith()
    {
        AstProgram a = Script("function f(){this; return (x=this)=>x}");
        Assert.Equal(a.Refs[3].Binding, a.Refs[1].Binding);
        Assert.True(a.Bindings[a.Refs[1].Binding].Captured);

        AstProgram b = Script("let y; function f(){(x=eval(''))=>x; return y}");
        Assert.Equal(0u, b.Refs[b.Refs.Count - 1].Binding);
        Assert.True(b.Bindings[0].Captured);

        AstProgram c = Script("function h(){with (obj) return this.x + y}");
        Assert.False(c.Refs[2].Dynamic);
        Assert.True(c.Refs[3].Dynamic);

        AstProgram d = Script("const f = (a=async()=>await g())=>a; function await(){'use strict'}");
        Assert.Equal(4, d.Funcs.Count);

        var opts = new ParseOptions { Direct = true, PrivateNames = ["#x"] };
        AstProgram e = JsParser.Parse("obj.#x", ParseGoal.Eval, opts);
        Assert.Equal(AstConst.NIL, e.Refs[1].Binding);
        Assert.True(Rejects("obj.#y", ParseGoal.Eval, new ParseOptions { Direct = true }));
    }

    [Fact]
    public void CatchHoistingAndAnnexB()
    {
        AstProgram a = Script("try {} catch(x) { var x = 1 } x;");
        Assert.Equal(a.Refs[1].Binding, a.Refs[0].Binding);
        Assert.NotEqual(a.Refs[2].Binding, a.Refs[0].Binding);

        AstProgram b = Script("{function f() { return f }} f();");
        AstNode inner = b.Nodes[b.List(b.Nodes[b.List(b.Body)[0]].A)[0]];
        Assert.NotEqual(AstConst.NIL, inner.C);
        Assert.Equal(b.Refs[2].Binding, b.Refs[inner.C].Binding);
        Assert.Equal(b.Refs[inner.B].Binding, b.Refs[1].Binding);
        Assert.NotEqual(b.Refs[2].Binding, b.Refs[1].Binding);

        AstProgram c = Script("function f(){return f}");
        Assert.Equal(c.Refs[1].Binding, c.Refs[0].Binding);
    }

    [Fact]
    public void FunctionBodyIsTextInsideFunction()
    {
        AstProgram a = JsParser.Parse("return () => this || new.target || arguments", ParseGoal.FunctionBody);
        Assert.True(a.Funcs[0].UsesThis && a.Funcs[0].UsesArguments);
        Assert.Equal(AstOp.Return, a.Nodes[a.List(a.Body)[0]].Op);
        Assert.True(Rejects("return x"));
        Assert.True(Rejects("class C extends B { constructor(){new super()} }"));

        AstProgram b = Script("async () => 1");
        Assert.True(b.Refs.IsEmpty);
    }

    [Fact]
    public void OperatorsRawCookedTemplatesNumericFormsAndSourcePositions()
    {
        AstProgram a = Script("#!js\n<!-- comment\nlet v = 0xff_ffn; tag`\\u{ZZ}${1.25e2}ok`; a / b / c; x ??= obj?.x");
        Assert.Equal(125.0, a.Nums[0]);
        ReadOnlySpan<uint> list = a.List(a.Body);
        Assert.Equal(4, list.Length);

        AstNode tag = a.Nodes[a.Nodes[list[1]].A];
        AstNode tpl = a.Nodes[tag.B];
        Assert.Equal(AstConst.NIL, a.List(tpl.A)[0]);
        Assert.Equal(@"\u{ZZ}", Encoding.UTF8.GetString(a.Str(a.List(tpl.B)[0])));

        AstNode div = a.Nodes[a.Nodes[list[2]].A];
        Assert.Equal(AstOp.Binary, div.Op);
        Assert.Equal(AstOp.Binary, a.Nodes[div.A].Op);
        Assert.Equal((byte)'/', a.Text()[(int)div.Pos]);
        Assert.Equal(AstOp.AssignCoalesce, a.Nodes[a.Nodes[list[3]].A].Op);

        Assert.True(Rejects("x && y ?? z"));
        Assert.True(Rejects("new x?.y"));
        Assert.True(Rejects("x?.y = 1"));
        Assert.True(Rejects("let x = 1__2"));
        Assert.True(Rejects("let a = 0x_10"));
        Assert.True(Rejects(@"`\8`"));
    }

    [Fact]
    public void CompactNodesAndResolvedStores()
    {
        Assert.Equal(20, Unsafe.SizeOf<AstNode>());
        AstProgram a = Script("let x; function f(){x ||= 2;}");
        Assert.True(a.Bindings[0].Assigned);
        Assert.True(a.Bindings[0].Captured);
        Assert.False(a.Refs[0].Tdz);
        Assert.True(a.Refs[2].Tdz);
        Assert.True(a.Refs[2].Write);
    }

    [Fact]
    public void IncreasingPrecedenceNestedInParenthesesCountsTowardStackLimit()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 2000; i++) sb.Append("1||1&&1|1^1&1==1<1<<1+1*1**(");
        sb.Append('1');
        for (int i = 0; i < 2000; i++) sb.Append(')');
        var ex = Assert.Throws<ParseSyntaxException>(() => Script(sb.ToString()));
        Assert.Equal("Source is nested too deeply", ex.Message);
    }

    [Fact]
    public void SeededNameTableMatchesFreshHashing()
    {
        // Parse an empty lazy script so Names table is retained directly from Seed().
        AstProgram p = Script("", new ParseOptions { Lazy = true });
        Assert.Equal(69, p.Strs.Count);
        Assert.Equal(69, p.Names.Info.Count);

        // Verify every seeded string round-trips and matches its slot hash/word.
        string[] expected =
        [
            "break", "case", "catch", "class", "const", "continue", "debugger", "default",
            "delete", "do", "else", "enum", "export", "extends", "false", "finally",
            "for", "function", "if", "import", "in", "instanceof", "new", "null",
            "return", "super", "switch", "this", "throw", "true", "try", "typeof",
            "var", "void", "while", "with", "implements", "interface", "let", "package",
            "private", "protected", "public", "static", "yield", "await", "eval", "arguments",
            "async", "of", "get", "set", "from", "as", "using", "target",
            "meta", "constructor", "prototype", "__proto__", "", "new.target", "%callee", "*default*",
            "use strict", "#constructor", "undefined", "source", "defer"
        ];
        Assert.Equal(expected.Length, p.Strs.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], Encoding.UTF8.GetString(p.Str((uint)i)));
            byte[] bytes = Encoding.UTF8.GetBytes(expected[i]);
            ulong word = 0;
            for (int b = 0; b < Math.Min(8, bytes.Length); b++) word |= (ulong)bytes[b] << (b * 8);
            Assert.Equal(word, p.Names.Info[i].Word);
        }
    }

    // -- Ported from parser_lazy_tests.blood ------------------------------------------------------

    private const string HARD = """
        'use strict'; let top = 1;
        function plain(a, b = () => top, {c, d: [e, ...f]} = {}) { var x = 1; let y = () => x + a; { function inner() { return y } } return inner }
        const arrows = [x => x + 1, (x, y = function () { return top }) => ({ x, y }), async (z = class { m() { return z } }) => { await z; for (const q of z) (() => q)() }, async w => w];
        class Base { static #n = 1; #p = () => this.#q(); #q() { return Base.#n } static { this.k = () => Base } get v() { return this.#p } set v(x) { top = x } static async *g(a) { yield* a; yield await a } }
        class Derived extends Base { constructor(...r) { const f = () => super(...r); f(); this.t = () => this } ['comp' + (() => top)()]() { return super.v } field = function () {}; static other = 5 }
        function* gen(n) { try { yield n; label: for (var i = 0; i < n; i++) { switch (i) { case 1: let z = i; yield () => z; break label; default: { const z = 2; yield () => z } } } } catch ({ message }) { yield () => message } finally { top++ } }
        const object = { method(a) { return () => a }, get g() { return 't' + /re[/]x/g.source }, async *ag() { }, set s(v) { top = v / 2 / 1 }, key: function named() { return named }, arrow: () => { return { a: 1 } } };
        """;

    private const string LOOSE = """
        var before = typeof f1;
        function outer(p) { with (p) { var w = function () { return q } } if (p) { function f1() { return f2() } } else function f2() { return arguments[0] }
            switch (p) { case 1: function f3() { return f1 } } try { f3 } catch (f4) { { function f4() { } } } return eval('p') + (function (a, a) { arguments[1] = 2; return a })(1, 2) }
        function dflt(a = eval('1'), b = () => a) { var a; return function () { return a + b() } }
        """;

    private static void VerifyLazyEachFunction(string src, ParseGoal goal = ParseGoal.Script)
    {
        AstProgram full = JsParser.Parse(src, goal, default);
        AstProgram t = JsParser.Parse(src, goal, new ParseOptions { Lazy = true });

        Assert.Equal(full.Funcs.Count, t.Funcs.Count);
        Assert.True(t.Refs.AsReadOnlySpan().SequenceEqual(full.Refs.AsReadOnlySpan()));
        Assert.True(t.Bindings.AsReadOnlySpan().SequenceEqual(full.Bindings.AsReadOnlySpan()));
        if (full.Funcs.Count > 1 && src.Length > 200)
            Assert.True(t.Nodes.Count <= full.Nodes.Count);

        ulong freed = JsParser.Shed(t);
        Assert.True(freed > 0 || full.Nodes.Count == 0);
        Assert.False(t.IsWhole);

        AstScope[] scopes = t.Scopes.AsReadOnlySpan().ToArray();
        for (uint f = 1; f < (uint)t.Funcs.Count; f++)
        {
            Assert.True(JsParser.IsAbsent(t, f));
            ParseUndo? back = JsParser.Reparse(t, f);
            Assert.NotNull(back);

            AstFunc a = t.Funcs[f];
            AstFunc b = full.Funcs[f];
            Assert.Equal(full.List(b.Params).Length, t.List(a.Params).Length);
            if (a.ExprBody)
            {
                AstNode x = t.Nodes[a.Body];
                AstNode y = full.Nodes[b.Body];
                Assert.Equal(y.Op, x.Op);
                Assert.Equal(y.Pos, x.Pos);
            }
            else
            {
                Assert.Equal(full.List(b.Body).Length, t.List(a.Body).Length);
            }
            Assert.Equal(b.Scope, a.Scope);
            Assert.Equal(b.BodyScope, a.BodyScope);
            Assert.Equal(b.To, a.To);
            Assert.True(t.List(t.Scopes[a.Scope].Bindings).SequenceEqual(full.List(full.Scopes[b.Scope].Bindings)));

            JsParser.Forget(t, back.Value);
            Assert.True(t.Nodes.IsEmpty);
            Assert.Equal(1, t.Lists.Count);
            Assert.True(t.Scopes.AsReadOnlySpan().SequenceEqual(scopes));
        }
        Assert.True(t.Refs.AsReadOnlySpan().SequenceEqual(full.Refs.AsReadOnlySpan()));
        Assert.True(t.Bindings.AsReadOnlySpan().SequenceEqual(full.Bindings.AsReadOnlySpan()));
    }

    [Fact]
    public void LazyEachFunctionSyntaxComesBackAloneAndLeavesNothingBehind()
    {
        VerifyLazyEachFunction(HARD);
        VerifyLazyEachFunction(LOOSE);
    }

    // -- Ported from parser_arena_tests.blood -----------------------------------------------------

    [Fact]
    public void DenseScriptKeepsRemainingLazySyntaxWithoutDoublingArena()
    {
        var sb = new StringBuilder("(function(){");
        for (int i = 0; i < 12000; i++)
        {
            sb.Append($"function f{i}(a,b){{let y=(a+b)*2;return y>0?y-1:y+1}}");
        }
        sb.Append(" return f11999(1,2); })();");
        AstProgram tree = Script(sb.ToString());
        Assert.Equal(12002, tree.Funcs.Count);
        Assert.True(tree.Nodes.Capacity < tree.Nodes.Count * 3 / 2);
    }

    // -- Benchmark Kernels & Complex ECMAScript Coverage ------------------------------------------

    [Fact]
    public void ParsesAll26BloodBrowserBenchmarkKernelsFullAndLazy()
    {
        string? dir = AppContext.BaseDirectory;
        string? kernelsDir = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "benchmarks", "SharpES.Benchmarks", "Kernels");
            if (Directory.Exists(candidate))
            {
                kernelsDir = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(kernelsDir);

        string[] files = Directory.GetFiles(kernelsDir!, "*.js");
        Assert.Equal(26, files.Length);
        foreach (string file in files)
        {
            string src = File.ReadAllText(file);
            VerifyLazyEachFunction(src);
        }
    }

    [Fact]
    public void ComplexModernJsConstructsAndLazyRoundtrip()
    {
        const string code = """
            export class Store {
                accessor count = 0;
                #items = [];
                static #instances = 0;
                static { Store.#instances++; }
                constructor(initial = []) {
                    this.#items = [...initial];
                }
                get size() { return this.#items.length; }
                set size(v) { this.#items.length = v; }
                async *stream(filter = x => x != null) {
                    for await (const { id, value = 42, ...rest } of this.#items) {
                        if (filter(id)) yield { id, value, rest, tag: `item-${id}` };
                    }
                }
                hasPrivate(o) { return (#items in o && o?.#items?.[0]) ?? null; }
            }
            export const calc = (a, b = 1_000_000n) => {
                let x = 0b1010_0101 + 0o77_7 + 0xFF_00 + 1.5e-3 + .25;
                x ||= 1;
                x &&= 2;
                x ??= 3;
                const re = /(?<word>\p{L}+)\s+\k<word>/gu;
                return { x, b, re, a };
            };
            export default async function main() {
                using r = { [Symbol.dispose]() {} };
                await using ar = { async [Symbol.asyncDispose]() {} };
                return calc(1);
            }
            """;
        VerifyLazyEachFunction(code, ParseGoal.Module);
    }

    [Fact]
    public void CoverGrammarProtoOctalsAndLongIdentifierTableGrowth()
    {
        // Duplicate __proto__ is illegal in object literal, allowed in destructuring target.
        Assert.True(Rejects("({ __proto__: 1, __proto__: 2 })"));
        Assert.NotNull(Script("({ __proto__: a, __proto__: b } = obj)"));
        // Shorthand initializer illegal in object literal, allowed in destructuring target.
        Assert.True(Rejects("({ a = 1 })"));
        Assert.NotNull(Script("({ a = 1 } = obj)"));

        // Octal numbers & escapes: allowed in sloppy, rejected in strict.
        AstProgram sloppy = Script("var a = 017, b = 089, c = '\\012\\8\\9';");
        Assert.Equal(15.0, sloppy.Nums[0]);
        Assert.Equal(89.0, sloppy.Nums[1]);
        Assert.True(Rejects("'use strict'; var a = 017;"));
        Assert.True(Rejects("'use strict'; var s = '\\012';"));
        Assert.True(Rejects("function f() { '\\01'; 'use strict'; }"));

        // Exercise NamesGrow with >200 distinct long (>8 byte) identifiers + UTF-8 span overload.
        var sb = new StringBuilder();
        for (int i = 0; i < 300; i++)
            sb.Append($"let longIdentifierName_{i:D4} = longIdentifierName_{i:D4};\n");
        byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
        AstProgram grown = JsParser.Parse(utf8.AsSpan(), ParseGoal.Script, new ParseOptions { Lazy = true });
        Assert.Equal(300, grown.Bindings.Count);
        Assert.Equal(600, grown.Refs.Count);
        Assert.True(JsParser.Shed(grown) > 0);
        Assert.Equal(0UL, JsParser.Shed(grown)); // idempotent second Shed
    }

    [Fact]
    public void Wtf8LoneSurrogatesAndUnicodeEscapes()
    {
        // Unpaired surrogates in string literals and template literals are valid in JS scripts.
        string src = "const s = '\uD800\uDC00\\uD800'; const t = `\uD800`; const \\u{1F600}_bad = 1;";
        Assert.True(Rejects(src)); // emoji is not ID_Start

        AstProgram ok = Script("const s = '\uD800'; const p = '\\uD83D\\uDE00'; const \u03B2\u200C\u200D = 1;");
        Assert.Equal(3, ok.List(ok.Body).Length);

        // Unpaired surrogate in module export name must be rejected.
        Assert.True(Rejects("const x = 1; export { x as '\\uD800' };", ParseGoal.Module));
    }

    [Fact]
    public void EarlyRegexValidationViaRegine()
    {
        Assert.NotNull(Script("/[a-z]+\\d{1,3}/gimsuy"));
        Assert.NotNull(Script("/(?<name>foo)\\k<name>/u"));
        Assert.NotNull(Script("/[[a-z]--[m-z]]/v"));
        Assert.True(Rejects("/[unterminated/"));
        Assert.True(Rejects("/a/gg"));
        Assert.True(Rejects("/a/z"));
        Assert.True(Rejects("/(?<a)foo/"));
        Assert.True(Rejects("/\\p{InvalidProp}/u"));
    }

    [Fact]
    public void DynamicFunctionAndWebCompatOptions()
    {
        // WebCompat allows Call() = value in sloppy scripts for non-logical assignment.
        Assert.True(Rejects("foo() = 1"));
        Assert.NotNull(Script("foo() = 1", new ParseOptions { WebCompat = true }));
        Assert.True(Rejects("foo() ||= 1", ParseGoal.Script, new ParseOptions { WebCompat = true }));

        // DynamicParamsEnd check
        string dyn = "(function anonymous(a, b\n) {\nreturn a + b;\n})";
        int endParen = dyn.IndexOf(')');
        Assert.NotNull(Script(dyn, new ParseOptions { DynamicParamsEnd = endParen }));
        Assert.True(Rejects("(function anonymous(a){})()\nfunction x(\n) {\nreturn 1;\n}", ParseGoal.Script, new ParseOptions { DynamicParamsEnd = 38 }));
    }
}
