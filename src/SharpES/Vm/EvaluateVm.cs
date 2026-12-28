using SharpES.Ast;
using SharpES.Parser;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Direct and indirect `eval`, `EvaluateTree`, `EvalBindings`, and global declaration validation
/// (direct port of blood-browser evaluate.blood).
/// </summary>
public sealed partial class JsRuntime
{
    internal JsValue DirectEval(JsValue arg, Frame frame)
    {
        if (!arg.IsString) return arg;
        byte[] source = ToWtf8(arg);
        JsValue env = Stack.Items[(int)(frame.Base + 1)];
        FuncInfo info = Funcs.Items[(int)frame.Func];
        uint index = info.Index;
        AstProgram outerTree = Units[(int)info.Unit].Tree;
        while (index != 0 && outerTree.Funcs[(int)index].Kind == FuncKind.Arrow)
        {
            uint parent = outerTree.Funcs[(int)index].Parent;
            if (parent == NIL) { index = 0; break; }
            index = parent;
        }
        FuncKind kind = index == 0 ? outerTree.OuterKind : outerTree.Funcs[(int)index].Kind;
        bool inFunction = index != 0 || outerTree.InFunction;
        List<string>? privateNames = null;
        JsValue scope = env;
        while (ClassOf(scope) == CLASS_ENV)
        {
            uint shape = ShapeOf(scope.Ix);
            uint count = Shapes.Items[(int)shape].Count;
            for (uint i = 0; i < count; i++)
            {
                Prop prop = PropAt(shape, i);
                if (prop.Key == 0) continue;
                JsValue v = Val(SlotAt(scope.Ix, shape, prop.Slot));
                if (v.IsSymbol && (Heap.Items[(int)v.Ix] & HF_PRIVATE) != 0)
                {
                    privateNames ??= new List<string>();
                    privateNames.Add(KeyText(new JsKey(prop.Key)));
                }
            }
            scope = Hidden(scope, 0);
        }
        var options = new ParseOptions
        {
            Direct = true,
            Strict = info.Strict,
            NewTarget = inFunction,
            SuperProperty = kind != FuncKind.Normal,
            SuperCall = kind == FuncKind.DerivedConstructor,
            NoArguments = kind is FuncKind.FieldInit or FuncKind.StaticBlock,
            PrivateNames = privateNames?.ToArray()
        };
        JsValue receiver = Stack.Items[(int)(frame.Base + 2)];
        return VmEvaluateString(source, env, receiver, options, inFunction ? kind : null);
    }

    internal JsValue VmEvaluateString(ReadOnlySpan<byte> source, JsValue env, JsValue receiver, ParseOptions options, FuncKind? within = null)
    {
        options.WebCompat = true;
        AstProgram tree;
        try
        {
            tree = JsParser.Parse(source, ParseGoal.Eval, options);
        }
        catch (ParseSyntaxException ex)
        {
            return SyntaxErrorVal(ex.Message);
        }
        if (within.HasValue)
        {
            tree.InFunction = true;
            tree.OuterKind = within.Value;
        }
        return EvaluateTree(tree, env, receiver);
    }

    internal JsValue EvaluateTree(AstProgram tree, JsValue env, JsValue receiver)
    {
        ReadOnlySpan<uint> body = tree.List(tree.Body);
        if (body.IsEmpty) return JsValue.Undefined;

        // Standalone RegExp literal fast path
        if (body.Length == 1)
        {
            AstNode st = tree.Nodes[(int)body[0]];
            if (st.Op == AstOp.ExprStmt)
            {
                AstNode item = tree.Nodes[(int)st.A];
                if (item.Op == AstOp.Regex)
                {
                    JsValue pattern = StrWtf8(tree.Str(item.A));
                    JsValue flags = StrWtf8(tree.Str(item.B));
                    return RegexpLiteral(pattern, flags);
                }
            }
        }

        uint first = LinkUnit(tree, "<eval>");
        uint unit = Funcs.Items[(int)first].Unit;
        bool strict = Units[(int)unit].Tree.Strict;
        if (!strict && !EvalBindings(env, unit)) return JsValue.Empty;
        JsValue scope = NewObjectWith(JsValue.Null, CLASS_ENV, 3);
        SetHidden(scope, 0, env);
        if (strict) SetHidden(scope, 2, JsValue.Raw(2));
        JsValue f = Closure(first, scope);
        return VmCallOpen(f, receiver, ReadOnlySpan<JsValue>.Empty);
    }

    internal bool EvalBindings(JsValue env, uint unit)
    {
        JsValue global = Global();
        JsValue vars = env;
        while (ClassOf(vars) == CLASS_ENV)
        {
            ulong mode = Hidden(vars, 2).Bits;
            if (mode == 1 || mode == 2) break;
            vars = Hidden(vars, 0);
        }
        bool onGlobal = !vars.IsObject;
        JsValue target = onGlobal ? global : vars;
        var declarations = new ArenaVec<(JsKey Key, bool IsFunc)>(8);
        AstProgram tree = Units[(int)unit].Tree;
        ReadOnlySpan<uint> bindings = tree.List(tree.Scopes[0].Bindings);
        for (int i = 0; i < bindings.Length; i++)
        {
            AstBinding bind = tree.Bindings[(int)bindings[i]];
            if (bind.Kind is not (BindKind.Var or BindKind.Function)) continue;
            JsKey key = UnitKey(unit, bind.Name);
            bool func = bind.Kind == BindKind.Function;
            JsValue outer = env;
            while (ClassOf(outer) == CLASS_ENV)
            {
                if (Hidden(outer, 2).Bits != 3)
                {
                    if (!GetOwn(outer.Ix, key, out Desc? od)) return false;
                    if (od.HasValue && (outer != vars || Hidden(outer, 2).Bits == 1 || (od.Value.Flags & ENUMERABLE) == 0))
                        return Redeclared(key);
                }
                if (outer == vars) break;
                outer = Hidden(outer, 0);
            }
            if (!GetOwn(target.Ix, key, out Desc? td)) return false;
            if (td.HasValue)
            {
                if (!func || !onGlobal) continue;
                if ((td.Value.Flags & CONFIGURABLE) == 0)
                {
                    if ((td.Value.Flags & (WRITABLE | ENUMERABLE)) != (WRITABLE | ENUMERABLE))
                        return TypeError("Cannot declare function");
                    continue;
                }
            }
            else
            {
                if (!IsExtensible(target.Ix, out bool ext)) return false;
                if (!ext) return TypeError("Cannot declare variable");
            }
            declarations.Push((key, func));
        }
        for (int i = 0; i < declarations.Count; i++)
            DefineFlags(target, declarations.Items[i].Key, JsValue.Undefined, PLAIN);
        return true;
    }

    internal bool Redeclared(JsKey key)
    {
        string name = KeyText(key);
        return SyntaxError($"Identifier '{name}' has already been declared");
    }

    internal bool CheckGlobalDeclarations(uint unit)
    {
        AstProgram tree = Units[(int)unit].Tree;
        AstScope scope = tree.Scopes[0];
        if (scope.Kind != ScopeKind.Script) return true;
        JsValue global = Global();
        JsValue lexical = Realms.Items[(int)Realm].Lexical;
        HashSet<ulong>? functions = null;
        ReadOnlySpan<uint> hoisted = tree.List(scope.Hoisted);
        if (hoisted.Length > 0)
        {
            functions = new HashSet<ulong>(hoisted.Length);
            for (int i = 0; i < hoisted.Length; i++)
            {
                uint node = hoisted[i];
                uint refId = tree.Nodes[(int)node].B;
                uint name = tree.Refs[(int)refId].Name;
                functions.Add(UnitKey(unit, name).Bits);
            }
        }
        ReadOnlySpan<uint> bindings = tree.List(scope.Bindings);
        for (int i = 0; i < bindings.Length; i++)
        {
            AstBinding bind = tree.Bindings[(int)bindings[i]];
            JsKey key = UnitKey(unit, bind.Name);
            if (FindProp(ShapeOf(lexical.Ix), key) != NIL) return Redeclared(key);
            bool variable = bind.Kind is BindKind.Var or BindKind.Function;
            if (!GetOwn(global.Ix, key, out Desc? d)) return false;
            if (d.HasValue)
            {
                if ((d.Value.Flags & CONFIGURABLE) == 0)
                {
                    if (!variable) return Redeclared(key);
                    if (functions is not null && functions.Contains(key.Bits) && (d.Value.Flags & (WRITABLE | ENUMERABLE)) != (WRITABLE | ENUMERABLE))
                        return TypeError("Cannot declare global function");
                }
            }
            else if (variable)
            {
                if (!IsExtensible(global.Ix, out bool ext)) return false;
                if (!ext) return TypeError("Global object is not extensible");
            }
        }
        if (functions is not null)
        {
            foreach (ulong bits in functions)
            {
                var k = new JsKey(bits);
                if (!GetOwn(global.Ix, k, out Desc? d)) return false;
                if (d.HasValue && (d.Value.Flags & CONFIGURABLE) != 0)
                    DefineFlags(global, k, JsValue.Undefined, WRITABLE | ENUMERABLE);
            }
        }
        return true;
    }
}
