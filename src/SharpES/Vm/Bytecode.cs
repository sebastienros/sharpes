using System.Runtime.CompilerServices;
using SharpES.Ast;
using SharpES.Parser;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

internal struct JumpTarget
{
    public uint Level;
    public uint Tries;
    public uint Label;
    public bool Iteration;
}

internal struct PendingJump
{
    public uint At;
    public uint Target;
    public bool Again;
}

internal struct Place
{
    public uint Op;
    public uint Base;
    public uint Key;
}

internal struct ResourceScope
{
    public uint At;
    public uint Outer;

    public static ResourceScope None => new() { At = NIL, Outer = NIL };
}

internal sealed class BytecodeBuilder
{
    public uint Resource = NIL;
    public ArenaVec<(uint Pc, uint Pos)> CallPositions;
    public ArenaVec<uint> Code;
    public ArenaVec<Site> Sites;
    public ArenaVec<JsValue> Values;
    public uint SharedValues;
    public ArenaVec<(uint ConstSlot, uint NodeId)> Templates;
    public ArenaVec<(uint CodePos, uint ListId)> Records;
    public ArenaVec<(uint TablePos, uint Count)> Switches;
    public ArenaVec<(uint CodePos, uint ScopeId)> EnvShapes;
    public ArenaVec<uint> Envs;
    public int Cleared;
    public uint Outer = NIL;
    public Dictionary<uint, uint> Locals = new();
    public ArenaVec<PendingJump> Jumps;
    public bool Resumable;
    public bool AsyncGen;
    public bool Script;
    public uint Tries;
    public ArenaVec<uint> Optional;
    public ArenaVec<JumpTarget> Loops;
    public ArenaVec<(uint Alias, uint Target)> Aliases;
    public uint Next = 5;
    public uint High = 5;
    public uint Depth;
    public uint Scopes;
    public string Error = "";
    public uint First;
    public uint ConstBase;
    public uint SiteBase;
    public uint Origin;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Reg()
    {
        uint n = Next;
        Next++;
        if (Next > High) High = Next;
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Emit(uint op, uint x, uint y, uint z)
    {
        EmitRaw(op, x, y, (op >= BIN && op < UN) ? JsRuntime.RhsReg(z) : z);
    }

    public void EmitRaw(uint op, uint x, uint y, uint z)
    {
        if (op < 128 && (x | y | z) < 256)
        {
            Code.Push(op | (x << 8) | (y << 16) | (z << 24));
        }
        else
        {
            Code.Push((op >= 128 && op < 256) ? (RARE | 128u | (op << 8)) : (op | 128u));
            Code.Push(x);
            Code.Push(y);
            Code.Push(z);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Here() => Origin + (uint)Code.Count;

    public uint Jump(uint op, uint x)
    {
        Emit(op, x, NIL, 0);
        return (uint)Code.Count - 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Patch(uint at) => Code.Items[(int)at] = Here();

    public void Load(uint r, JsValue v)
    {
        uint n = Constant(v);
        Emit(LOAD, r, n & 255u, n >> 8);
    }

    public uint Constant(JsValue v)
    {
        int n = Values.Count;
        int i = n;
        int floor = (int)SharedValues;
        while (i > floor && n - i < 12)
        {
            i--;
            if (Values.Items[i].Bits == v.Bits) return ConstBase + (uint)i;
        }
        Values.Push(v);
        return ConstBase + (uint)n;
    }

    public uint Site(JsValue name)
    {
        uint n = (uint)Sites.Count;
        Sites.Push(new Site { Key = new JsKey(name.Bits) });
        return n;
    }
}

/// <summary>
/// Full AST to 32-bit compact / wide register bytecode compiler with lazy AST reparsing
/// (direct port of blood-browser bytecode.blood).
/// </summary>
public sealed partial class JsRuntime
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool Compile(uint number)
    {
        FuncInfo info = Funcs.Items[(int)number];
        if (info.Start != NIL) return true;
        Unit unit = Units[(int)info.Unit];
        ParseUndo? again = null;
        if (JsParser.IsAbsent(unit.Tree, info.Index))
        {
            again = JsParser.Reparse(unit.Tree, info.Index);
            if (!again.HasValue) return SyntaxError("Function text changed");
        }

        var b = new BytecodeBuilder
        {
            First = unit.First,
            Origin = (uint)Code.Count,
            ConstBase = (uint)Consts.Count,
            SiteBase = (uint)Sites.Count
        };
        CompileBody(b, unit, info.Index);
        if (b.Error.Length != 0)
        {
            if (again.HasValue) JsParser.Forget(unit.Tree, again.Value);
            return SyntaxError(b.Error);
        }

        for (int i = 0; i < b.Values.Count; i++)
        {
            if (IsUnmade(b.Values.Items[i].Bits))
                b.Values.Items[i] = UnitName(info.Unit, (uint)b.Values.Items[i].Bits);
        }
        for (int i = 0; i < b.Sites.Count; i++)
        {
            if (IsUnmade(b.Sites.Items[i].Key.Bits))
                b.Sites.Items[i].Key = UnitKey(info.Unit, (uint)b.Sites.Items[i].Key.Bits);
        }
        for (int i = 0; i < b.Templates.Count; i++)
        {
            var site = b.Templates.Items[i];
            b.Values.Items[(int)site.ConstSlot] = TemplateObject(info.Unit, site.NodeId);
        }
        for (int i = 0; i < b.Records.Count; i++)
        {
            var rec = b.Records.Items[i];
            b.Code.Items[(int)rec.CodePos] = LiteralShape(info.Unit, rec.ListId);
        }
        for (int i = 0; i < b.Switches.Count; i++)
        {
            var table = b.Switches.Items[i];
            HashCases(b.Code.Items, b.Values.AsReadOnlySpan(), b.ConstBase, table.TablePos, table.Count);
        }
        for (int i = 0; i < b.EnvShapes.Count; i++)
        {
            var env = b.EnvShapes.Items[i];
            b.Code.Items[(int)env.CodePos] = ScopeShape(info.Unit, env.ScopeId);
        }

        AstFunc ast = unit.Tree.Funcs[(int)info.Index];
        KeepFacts(number, ast);
        if (again.HasValue) JsParser.Forget(unit.Tree, again.Value);

        if (ast.SimpleParams && !ast.IsAsync && !ast.IsGenerator && ast.Kind is FuncKind.Normal or FuncKind.Arrow or FuncKind.Method)
        {
            ReadOnlySpan<uint> codeSpan = b.Code.AsReadOnlySpan();
            Funcs.Items[(int)number].Leaf = NumericLeaf(codeSpan, b.Values.AsReadOnlySpan(), b.ConstBase);
            uint prefix = 0;
            while (prefix < 8 && (int)prefix < codeSpan.Length &&
                codeSpan[(int)prefix] == (ARG | ((prefix + 5u) << 8) | (prefix << 16)))
            {
                prefix++;
            }
            Funcs.Items[(int)number].Prefix = (byte)prefix;
            if (Funcs.Items[(int)number].Leaf == 0)
            {
                Funcs.Items[(int)number].Expression = Summarize(codeSpan, prefix, ast.Kind == FuncKind.Arrow, b.SiteBase);
                if (prefix == ast.Arity && Funcs.Items[(int)number].Expression.Op == 0)
                {
                    uint start = b.Here();
                    uint name = ScalarCopy(b, prefix);
                    if (name != NIL)
                    {
                        Funcs.Items[(int)number].SelfName = name;
                        Funcs.Items[(int)number].Scalar = start;
                    }
                }
            }
        }

        Funcs.Items[(int)number].FirstSite = b.SiteBase;
        Funcs.Items[(int)number].Start = b.Origin;
        Funcs.Items[(int)number].End = b.Here();
        Funcs.Items[(int)number].Regs = b.High;

        ChargeMetadata((ulong)b.Code.Count * 4UL + (ulong)b.Sites.Count * 64UL + (ulong)b.Values.Count * 8UL + (ulong)b.CallPositions.Count * 8UL);
        Code.PushRange(b.Code.AsReadOnlySpan());
        CallPositions.PushRange(b.CallPositions.AsReadOnlySpan());
        Sites.PushRange(b.Sites.AsReadOnlySpan());
        Consts.PushRange(b.Values.AsReadOnlySpan());

        ulong freed = RetireSyntax(unit);
        ReleaseSyntax(freed);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint CaseHash(ulong bits)
    {
        uint h = unchecked((uint)(bits ^ (bits >> 32)) * 0x9E37_79B1u);
        return h ^ (h >> 15);
    }

    private static uint CaseSlots(uint n)
    {
        uint size = 8;
        while (size < n * 2) size *= 2;
        return size;
    }

    private static void HashCases(uint[] code, ReadOnlySpan<JsValue> values, uint first, uint at, uint n)
    {
        uint size = CaseSlots(n);
        var cases = new (uint ConstIdx, uint Target)[n];
        for (uint i = 0; i < n; i++) cases[i] = (code[(int)(at + i * 2)], code[(int)(at + i * 2 + 1)]);
        for (uint i = 0; i < size * 2; i++) code[(int)(at + i)] = NIL;
        uint mask = size - 1;
        for (int k = 0; k < cases.Length; k++)
        {
            var x = cases[k];
            ulong bits = values[(int)(x.ConstIdx - first)].Bits;
            uint i = CaseHash(bits) & mask;
            while (code[(int)(at + i * 2)] != NIL && values[(int)(code[(int)(at + i * 2)] - first)].Bits != bits)
                i = (i + 1) & mask;
            if (code[(int)(at + i * 2)] != NIL) continue;
            code[(int)(at + i * 2)] = x.ConstIdx;
            code[(int)(at + i * 2 + 1)] = x.Target;
        }
    }

    private void KeepFacts(uint number, AstFunc ast)
    {
        uint unitIdx = Funcs.Items[(int)number].Unit;
        Unit u = Units[(int)unitIdx];
        AstProgram tree = u.Tree;
        if (ast.Kind == FuncKind.FieldInit)
            Funcs.Items[(int)number].NamesValue = AnonymousNode(tree, ast.Body);
        if (ast.Kind == FuncKind.DerivedConstructor && ast.Scope != NIL)
        {
            ReadOnlySpan<uint> blist = tree.List(tree.Scopes[(int)ast.Scope].Bindings);
            for (int i = 0; i < blist.Length; i++)
            {
                AstBinding bind = tree.Bindings[(int)blist[i]];
                if (bind.Kind == BindKind.This && bind.Captured)
                    Funcs.Items[(int)number].ThisName = bind.Name;
            }
        }
        if (MappedArguments(ast))
        {
            ReadOnlySpan<uint> plist = tree.List(ast.Params);
            var names = new ArenaVec<uint>(plist.Length);
            for (int i = 0; i < plist.Length; i++)
                names.Push(tree.Nodes[(int)plist[i]].A);
            u.SharedParams[Funcs.Items[(int)number].Index] = names;
        }
    }

    internal static ulong RetireSyntax(Unit unit)
    {
        unit.Compiled++;
        if (unit.Compiled != (uint)unit.Tree.Funcs.Count || unit.Tree.IsModule || unit.SyntaxLoan || unit.Reusable)
            return 0;
        return DiscardBody(unit);
    }

    internal static ulong DiscardBody(Unit unit)
    {
        AstProgram tree = unit.Tree;
        ulong freed = (ulong)tree.Nodes.Count * 24UL + (ulong)tree.Lists.Count * 4UL
            + (ulong)tree.Refs.Count * 20UL + (ulong)tree.Nums.Count * 8UL
            + (ulong)tree.Bindings.Count * 20UL + (ulong)tree.Scopes.Count * 24UL
            + (ulong)tree.Spans.Count * 60UL + (ulong)tree.Copies.Count * 8UL;
        tree.Nodes = ArenaVec<AstNode>.Empty;
        tree.Lists = ArenaVec<uint>.Empty;
        tree.Refs = ArenaVec<AstRef>.Empty;
        tree.Nums = ArenaVec<double>.Empty;
        tree.Bindings = ArenaVec<AstBinding>.Empty;
        tree.Scopes = ArenaVec<AstScope>.Empty;
        tree.Spans = ArenaVec<ParseSpan>.Empty;
        tree.Copies = ArenaVec<(uint, uint)>.Empty;
        tree.Names = default;
        return freed;
    }

    private static void CompileBody(BytecodeBuilder b, Unit u, uint index)
    {
        AstProgram tree = u.Tree;
        AstFunc f = tree.Funcs[(int)index];
        b.Resumable = f.IsAsync || f.IsGenerator;
        b.AsyncGen = f.IsAsync && f.IsGenerator;
        b.Script = index == 0;
        if (index == 0)
        {
            if (Materialized(u, 0)) b.Envs.Push(0);
        }
        else if (f.Scope != NIL)
        {
            b.Outer = tree.Scopes[(int)f.Scope].Parent;
        }
        uint reject = NIL;
        if (f.IsAsync && !f.IsGenerator)
        {
            b.Tries++;
            reject = b.Jump(TRY, 0);
        }
        uint scope = index == 0 ? 0u : f.Scope;
        bool module = index == 0 && tree.IsModule;
        if (!module) EnterScope(b, u, scope);
        if (index != 0)
        {
            ReadOnlySpan<uint> paramList = tree.List(f.Params);
            uint i = 0;
            for (int pIdx = 0; pIdx < paramList.Length; pIdx++)
            {
                uint param = paramList[pIdx];
                AstNode n = tree.Nodes[(int)param];
                if (n.Op == AstOp.Ident && b.Locals.TryGetValue(tree.Refs[(int)n.B].Binding, out uint dst))
                {
                    b.Emit(ARG, dst, i, 0);
                    i++;
                    continue;
                }
                uint r = b.Reg();
                b.Emit(n.Op == AstOp.PatRest ? REST : ARG, r, i, 0);
                CompilePattern(b, u, param, r, true);
                b.Next = r;
                i++;
            }
            if (f.HasDirectEval) b.Emit(PARAMETERS_DONE, 1, 0, 0);
            if (f.BodyScope != scope) EnterScope(b, u, f.BodyScope);
        }
        if (!module) Hoist(b, u, index == 0 ? scope : f.BodyScope);
        if (f.IsGenerator)
        {
            uint entry = b.Jump(START_GEN, 0);
            b.Code.Items[(int)(entry + 1)] = b.Next;
            b.Emit(RET, 0, 0, 0);
            b.Patch(entry);
        }
        if (f.ExprBody)
        {
            CompileExpr(b, u, f.Body, 0);
        }
        else
        {
            CompileStatements(b, u, index == 0 ? tree.Body : f.Body);
            if (index != 0 || module) b.Load(0, JsValue.Undefined);
        }
        b.Emit(RET, 0, 0, 0);
        if (reject != NIL)
        {
            b.Patch(reject);
            b.Emit(REJECT_ASYNC, 0, 0, 0);
            b.Emit(RET, 0, 0, 0);
        }
    }

    private static void ClearReg(BytecodeBuilder b, uint r, uint how)
    {
        int n = b.Code.Count;
        if (b.Cleared == n && n > 0)
        {
            uint last = b.Code.Items[n - 1];
            uint count = (last >> 16) & 255u;
            if ((last >> 24) == how && ((last >> 8) & 255u) + count == r && count < 255)
            {
                b.Code.Items[n - 1] = last + 0x1_0000u;
                return;
            }
        }
        if (r > 255)
        {
            b.Load(r, how == 0 ? JsValue.Undefined : JsValue.Empty);
            return;
        }
        b.Emit(CLEAR, r, 1, how);
        b.Cleared = b.Code.Count;
    }

    private static void EnterScope(BytecodeBuilder b, Unit u, uint scope)
    {
        if (scope == NIL) return;
        AstProgram tree = u.Tree;
        AstScope s = tree.Scopes[(int)scope];
        bool isFixed = Addressed(u, scope);
        if (scope != 0 && Materialized(u, scope))
        {
            uint marker = s.Kind == ScopeKind.Function ? 1u
                : s.Kind == ScopeKind.FunctionBody ? 2u
                : s.Kind == ScopeKind.Catch ? 3u : 0u;
            if (isFixed)
            {
                bool lexical = false;
                ReadOnlySpan<uint> blist = tree.List(s.Bindings);
                for (int i = 0; i < blist.Length; i++)
                {
                    AstBinding bind = tree.Bindings[(int)blist[i]];
                    if (bind.Captured && BindingMode(s.Kind, bind.Kind) is 0 or 2)
                        lexical = true;
                }
                b.Emit(ENV, 1, NIL, lexical ? (marker | 128u) : marker);
                b.EnvShapes.Push(((uint)b.Code.Count - 2, scope));
            }
            else
            {
                b.Emit(SCOPE, 1, marker, 0);
            }
            b.Scopes++;
            b.Envs.Push(scope);
        }

        ReadOnlySpan<uint> bindings = tree.List(s.Bindings);
        for (int i = 0; i < bindings.Length; i++)
        {
            uint ix = bindings[i];
            AstBinding binding = tree.Bindings[(int)ix];
            BindKind kind = binding.Kind;
            if (s.Kind == ScopeKind.Eval && !tree.Strict && kind is BindKind.Var or BindKind.Function) continue;
            bool heap = scope == 0 || binding.Captured;
            if (heap && isFixed)
            {
                bool skip = kind switch
                {
                    BindKind.PrivateName or BindKind.This or BindKind.NewTarget or BindKind.Callee or BindKind.FunctionName or BindKind.Arguments => false,
                    BindKind.Var => s.Kind != ScopeKind.FunctionBody,
                    BindKind.Param => tree.Funcs[(int)s.Func].SimpleParams,
                    _ => true
                };
                if (skip) continue;
            }
            if (!heap && kind == BindKind.This && tree.Funcs[(int)s.Func].Kind != FuncKind.DerivedConstructor)
            {
                b.Locals[ix] = 2;
                continue;
            }
            uint r = b.Reg();
            if (!heap)
            {
                b.Locals[ix] = r;
                if (kind == BindKind.Param && tree.Funcs[(int)s.Func].SimpleParams) continue;
            }
            switch (kind)
            {
                case BindKind.PrivateName:
                    b.Emit(PRIVATE_KEY, r, binding.Name, 0);
                    break;
                case BindKind.This:
                    b.Emit(MOV, r, 2, 0);
                    break;
                case BindKind.NewTarget:
                    b.Emit(MOV, r, 4, 0);
                    break;
                case BindKind.Callee:
                case BindKind.FunctionName:
                    b.Emit(MOV, r, 3, 0);
                    break;
                case BindKind.Arguments:
                    b.Emit(TO_ARGS, r, 0, 0);
                    break;
                case BindKind.Var when s.Kind == ScopeKind.FunctionBody:
                    {
                        bool found = false;
                        ReadOnlySpan<uint> parentBindings = tree.List(tree.Scopes[(int)s.Parent].Bindings);
                        for (int j = 0; j < parentBindings.Length; j++)
                        {
                            uint other = parentBindings[j];
                            AstBinding outer = tree.Bindings[(int)other];
                            if (outer.Name != binding.Name || outer.Kind is not (BindKind.Param or BindKind.Arguments)) continue;
                            if (b.Locals.TryGetValue(other, out uint reg))
                            {
                                b.Emit(MOV, r, reg, 0);
                            }
                            else
                            {
                                (uint levels, uint slot) = Address(b, u, other);
                                if (levels != NIL) b.Emit(SCOPED, r, levels, slot);
                                else b.Emit(READ, r, binding.Name, 0);
                            }
                            found = true;
                            break;
                        }
                        if (!found) b.Load(r, JsValue.Undefined);
                        break;
                    }
                case BindKind.Var:
                case BindKind.Function:
                    ClearReg(b, r, 0);
                    break;
                case BindKind.Let:
                case BindKind.Const:
                case BindKind.Class:
                    if (!heap && !binding.Tdz) break;
                    ClearReg(b, r, 1);
                    break;
                default:
                    ClearReg(b, r, 1);
                    break;
            }
            if (heap)
            {
                if (isFixed) b.Emit(SET_SCOPED, r, 1, binding.Slot);
                else b.Emit(DECLARE, r, binding.Name, BindingMode(s.Kind, kind));
                b.Next = r;
            }
        }
    }

    private static void Hoist(BytecodeBuilder b, Unit u, uint scope)
    {
        if (scope == NIL) return;
        AstProgram tree = u.Tree;
        ReadOnlySpan<uint> list = tree.List(tree.Scopes[(int)scope].Hoisted);
        for (int i = 0; i < list.Length; i++)
        {
            AstNode n = tree.Nodes[(int)list[i]];
            uint r = b.Reg();
            b.Emit(CLOSURE, r, b.First + n.A, 0);
            WriteRef(b, u, n.B, r, true);
            b.Next = r;
        }
    }

    private static void LeaveScope(BytecodeBuilder b, Unit u, uint scope)
    {
        if (scope != NIL && scope != 0 && u.Tree.Scopes[(int)scope].Heap)
        {
            b.Emit(LEAVE, 1, 0, 0);
            b.Scopes--;
            b.Envs.Truncate(b.Envs.Count - 1);
        }
    }

    private static void ReadRef(BytecodeBuilder b, Unit u, uint refId, uint dst, bool optional)
    {
        AstRef r = u.Tree.Refs[(int)refId];
        if (b.Locals.TryGetValue(r.Binding, out uint reg))
        {
            if (r.Tdz) b.Emit(CHECK, reg, r.Name, 0);
            if (reg != dst) b.Emit(MOV, dst, reg, 0);
        }
        else
        {
            ReadName(b, u, r, dst, optional);
        }
    }

    private static void WriteRef(BytecodeBuilder b, Unit u, uint refId, uint src, bool init)
    {
        AstRef r = u.Tree.Refs[(int)refId];
        if (b.Locals.TryGetValue(r.Binding, out uint reg))
        {
            if (!init && r.Tdz) b.Emit(CHECK, reg, r.Name, 0);
            BindKind bk = u.Tree.Bindings[(int)r.Binding].Kind;
            if (!init && bk is BindKind.Const or BindKind.Import or BindKind.FunctionName)
                b.Emit(CONST_ERR, reg, r.Name, bk == BindKind.FunctionName ? 1u : 0u);
            else
                b.Emit(MOV, reg, src, 0);
        }
        else
        {
            WriteName(b, u, r, src, init);
        }
    }

    private static Place PlaceOf(BytecodeBuilder b, Unit u, uint id)
    {
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        if (n.Op == AstOp.Ident)
        {
            AstRef r = tree.Refs[(int)n.B];
            if (r.Dynamic || r.Binding == NIL)
            {
                uint at = b.Reg();
                b.Emit(RESOLVE, at, n.A, 0);
                return new Place { Op = READ_AT, Base = at, Key = n.A };
            }
            return new Place { Op = READ, Base = 0, Key = n.B };
        }
        if (n.Op is not (AstOp.Index or AstOp.Member or AstOp.Private))
        {
            b.Error = "Unsupported assignment target";
            return default;
        }
        uint baseReg = b.Reg();
        AstNode obj = tree.Nodes[(int)n.A];
        if (obj.Op == AstOp.Super)
        {
            ReadRef(b, u, obj.A, baseReg, false);
            uint home = b.Reg();
            ReadRef(b, u, obj.B, home, false);
            uint skey = b.Reg();
            if (n.Op == AstOp.Member) b.Load(skey, u.Names[(int)n.B]);
            else CompileExpr(b, u, n.B, skey);
            b.Emit(SUPER_BASE, home, 0, 0);
            return new Place { Op = SUPER_GET, Base = baseReg, Key = skey };
        }
        CompileExpr(b, u, n.A, baseReg);
        if ((n.Flags & AstConst.F_OPTIONAL) != 0)
        {
            uint j = b.Jump(JNULL, baseReg);
            b.Optional.Push(j);
        }
        if (n.Op == AstOp.Member)
        {
            uint key = b.Site(new JsValue(u.Keys[(int)n.B].Bits));
            return new Place { Op = GET, Base = baseReg, Key = key };
        }
        uint keyReg = b.Reg();
        if (n.Op == AstOp.Private) ReadRef(b, u, n.C, keyReg, false);
        else CompileExpr(b, u, n.B, keyReg);
        return new Place { Op = INDEX, Base = baseReg, Key = keyReg };
    }

    private static void ReadPlace(BytecodeBuilder b, Unit u, Place p, uint dst)
    {
        if (p.Op == READ) ReadRef(b, u, p.Key, dst, false);
        else b.Emit(p.Op, dst, p.Base, p.Key);
    }

    private static void WritePlace(BytecodeBuilder b, Unit u, Place p, uint src, bool init)
    {
        if (p.Op == READ) WriteRef(b, u, p.Key, src, init);
        else b.Emit(p.Op + 1, src, p.Base, p.Key);
    }

    private static void CompilePattern(BytecodeBuilder b, Unit u, uint id, uint value, bool init)
    {
        if (b.Error.Length != 0) return;
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        uint saved = b.Next;
        switch (n.Op)
        {
            case AstOp.PatRest:
                CompilePattern(b, u, n.A, value, init);
                break;
            case AstOp.PatDefault:
                {
                    uint j = b.Jump(JDEF, value);
                    CompileExpr(b, u, n.B, value);
                    InferBindingName(b, u, n.A, n.B, value);
                    b.Patch(j);
                    CompilePattern(b, u, n.A, value, init);
                    break;
                }
            case AstOp.PatObject:
                {
                    b.Emit(COERCIBLE, value, 0, 0);
                    uint used = b.Reg();
                    b.Emit(ARRAY, used, 0, 0);
                    ReadOnlySpan<uint> items = tree.List(n.A);
                    for (int i = 0; i < items.Length; i++)
                    {
                        AstNode item = tree.Nodes[(int)items[i]];
                        uint r = b.Reg();
                        if (item.Op == AstOp.PatRest)
                        {
                            b.Emit(UNPACK, r, value, used);
                            CompilePattern(b, u, item.A, r, init);
                        }
                        else
                        {
                            uint k = b.Reg();
                            CompileExpr(b, u, item.A, k);
                            b.Emit(TO_KEY, k, k, 0);
                            b.Emit(APPEND, used, k, 0);
                            AstNode prop = tree.Nodes[(int)item.B];
                            uint target = prop.Op == AstOp.PatDefault ? prop.A : item.B;
                            if (tree.Nodes[(int)target].Op is AstOp.PatArray or AstOp.PatObject)
                            {
                                b.Emit(INDEX, r, value, k);
                                CompilePattern(b, u, item.B, r, init);
                            }
                            else
                            {
                                Place p = PlaceOf(b, u, target);
                                b.Emit(INDEX, r, value, k);
                                if (prop.Op == AstOp.PatDefault)
                                {
                                    uint j = b.Jump(JDEF, r);
                                    CompileExpr(b, u, prop.B, r);
                                    InferBindingName(b, u, target, prop.B, r);
                                    b.Patch(j);
                                }
                                WritePlace(b, u, p, r, init);
                            }
                        }
                        b.Next = r;
                    }
                    break;
                }
            case AstOp.PatArray:
                {
                    uint it = b.Reg();
                    b.Emit(ITER, it, value, 0);
                    uint pending = b.Reg();
                    uint close = IteratorGuard(b, pending);
                    ReadOnlySpan<uint> items = tree.List(n.A);
                    for (int i = 0; i < items.Length; i++)
                    {
                        uint x = items[i];
                        uint r = b.Reg();
                        if (x == NIL)
                        {
                            b.Emit(NEXT, r, it, 3);
                            b.Next = r;
                            continue;
                        }
                        AstNode item = tree.Nodes[(int)x];
                        bool rest = item.Op == AstOp.PatRest;
                        uint target = (rest || item.Op == AstOp.PatDefault) ? item.A : x;
                        AstNode lhs = tree.Nodes[(int)target];
                        if (lhs.Op is AstOp.PatObject or AstOp.PatArray)
                        {
                            b.Emit(NEXT, r, it, rest ? 2u : 1u);
                            CompilePattern(b, u, x, r, init);
                        }
                        else
                        {
                            Place p = PlaceOf(b, u, target);
                            b.Emit(NEXT, r, it, rest ? 2u : 1u);
                            if (item.Op == AstOp.PatDefault)
                            {
                                uint j = b.Jump(JDEF, r);
                                CompileExpr(b, u, item.B, r);
                                InferBindingName(b, u, target, item.B, r);
                                b.Patch(j);
                            }
                            WritePlace(b, u, p, r, init);
                        }
                        b.Next = r;
                    }
                    IteratorCleanup(b, pending, it, close);
                    break;
                }
            default:
                {
                    Place p = PlaceOf(b, u, id);
                    WritePlace(b, u, p, value, init);
                    break;
                }
        }
        b.Next = saved;
    }

    private static uint LogicJump(AstOp op) =>
        op is AstOp.And or AstOp.AssignAnd ? JF
        : op is AstOp.Or or AstOp.AssignOr ? JT
        : JNULL;

    private static uint SkipLogic(BytecodeBuilder b, AstOp op, uint dst)
    {
        uint j = b.Jump(LogicJump(op), dst);
        if (op is AstOp.Coalesce or AstOp.AssignCoalesce)
        {
            uint end = b.Jump(JMP, 0);
            b.Patch(j);
            return end;
        }
        return j;
    }

    private static void CompileExpr(BytecodeBuilder b, Unit u, uint id, uint dst)
    {
        if (b.Error.Length != 0) return;
        if (id == NIL) { b.Load(dst, JsValue.Undefined); return; }
        if (b.Depth >= 384) { b.Error = "Expression nesting limit"; return; }
        b.Depth++;
        uint saved = b.Next;
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        switch (n.Op)
        {
            case AstOp.Num:
                b.Load(dst, JsValue.Num(tree.Nums[(int)n.A]));
                break;
            case AstOp.Str:
                b.Load(dst, u.Names[(int)n.A]);
                break;
            case AstOp.Regex:
                b.Emit(REGEXP_LITERAL, dst, n.A, n.B);
                break;
            case AstOp.BigInt:
                b.Emit(BIG, dst, n.A, 0);
                break;
            case AstOp.True:
                b.Load(dst, JsValue.True);
                break;
            case AstOp.False:
                b.Load(dst, JsValue.False);
                break;
            case AstOp.Null:
                b.Load(dst, JsValue.Null);
                break;
            case AstOp.This:
            case AstOp.NewTarget:
                if ((n.Op == AstOp.NewTarget || tree.InFunction) && n.B != NIL &&
                    tree.Scopes[0].Kind == ScopeKind.Eval && tree.Refs[(int)n.B].Binding == NIL)
                {
                    ReadRef(b, u, n.B, dst, n.Op == AstOp.NewTarget);
                }
                else if (n.B == NIL || tree.Refs[(int)n.B].Binding == NIL)
                {
                    b.Emit(MOV, dst, n.Op == AstOp.This ? 2u : 4u, 0);
                }
                else
                {
                    ReadRef(b, u, n.B, dst, false);
                }
                break;
            case AstOp.Ident:
                ReadRef(b, u, n.B, dst, false);
                break;
            case AstOp.Binary:
                {
                    ArenaVec<uint> outer = LeftSpine(u, id, false);
                    AstNode first = outer.Count == 0 ? n : tree.Nodes[(int)tree.Nodes[(int)outer.Items[outer.Count - 1]].A];
                    uint lhs = BinaryLeft(b, u, first, dst);
                    uint rhs = BinaryRhs(b, u, first.B);
                    b.EmitRaw(BIN + ((uint)first.Flags & 31u), dst, lhs, rhs);
                    int i = outer.Count;
                    while (i != 0)
                    {
                        i--;
                        b.Next = saved;
                        AstNode next = tree.Nodes[(int)outer.Items[i]];
                        uint right = BinaryRhs(b, u, next.B);
                        b.EmitRaw(BIN + ((uint)next.Flags & 31u), dst, dst, right);
                    }
                    break;
                }
            case AstOp.Unary:
                {
                    AstNode arg = tree.Nodes[(int)n.A];
                    uint flag = (uint)n.Flags & 7u;
                    JsValue folded = ConstantValue(u, id);
                    if (!folded.IsEmpty)
                    {
                        b.Load(dst, folded);
                    }
                    else if (flag == 6 && arg.Op is AstOp.Member or AstOp.Index)
                    {
                        uint obj = b.Reg();
                        uint k = b.Reg();
                        if (tree.Nodes[(int)arg.A].Op == AstOp.Super)
                        {
                            ReadRef(b, u, tree.Nodes[(int)arg.A].A, obj, false);
                            if (arg.Op == AstOp.Index) CompileExpr(b, u, arg.B, k);
                            b.Emit(SUPER_BASE, obj, 1, 0);
                        }
                        else
                        {
                            CompileExpr(b, u, arg.A, obj);
                            if (arg.Op == AstOp.Member) b.Load(k, u.Names[(int)arg.B]);
                            else CompileExpr(b, u, arg.B, k);
                            b.Emit(DEL, dst, obj, k);
                        }
                    }
                    else if (flag == 6 && arg.Op == AstOp.Ident)
                    {
                        if (b.Locals.ContainsKey(tree.Refs[(int)arg.B].Binding)) b.Load(dst, JsValue.False);
                        else b.Emit(DEL_NAME, dst, arg.A, 0);
                    }
                    else
                    {
                        uint from = LocalRead(b, u, arg);
                        if (from == NIL)
                        {
                            from = dst;
                            if (flag == 4 && arg.Op == AstOp.Ident) ReadRef(b, u, arg.B, dst, true);
                            else CompileExpr(b, u, n.A, dst);
                        }
                        b.Emit(UN, dst, from, flag);
                    }
                    break;
                }
            case AstOp.Cond:
                {
                    var ends = new ArenaVec<uint>(4);
                    AstNode at = n;
                    while (true)
                    {
                        var other = new ArenaVec<uint>(4);
                        CompileBranch(b, u, at.A, dst, false, ref other);
                        CompileExpr(b, u, at.B, dst);
                        ends.Push(b.Jump(JMP, 0));
                        for (int j = 0; j < other.Count; j++) b.Patch(other.Items[j]);
                        b.Next = saved;
                        if (tree.Nodes[(int)at.C].Op != AstOp.Cond || b.Error.Length != 0) break;
                        at = tree.Nodes[(int)at.C];
                    }
                    CompileExpr(b, u, at.C, dst);
                    for (int j = 0; j < ends.Count; j++) b.Patch(ends.Items[j]);
                    break;
                }
            case AstOp.And:
            case AstOp.Or:
            case AstOp.Coalesce:
                {
                    ArenaVec<uint> outer = LeftSpine(u, id, true);
                    AstNode first = outer.Count == 0 ? n : tree.Nodes[(int)tree.Nodes[(int)outer.Items[outer.Count - 1]].A];
                    CompileExpr(b, u, first.A, dst);
                    uint j = SkipLogic(b, first.Op, dst);
                    CompileExpr(b, u, first.B, dst);
                    b.Patch(j);
                    int i = outer.Count;
                    while (i != 0)
                    {
                        i--;
                        AstNode next = tree.Nodes[(int)outer.Items[i]];
                        uint k = SkipLogic(b, next.Op, dst);
                        CompileExpr(b, u, next.B, dst);
                        b.Patch(k);
                    }
                    break;
                }
            case AstOp.Seq:
                {
                    ReadOnlySpan<uint> seq = tree.List(n.A);
                    for (int i = 0; i < seq.Length; i++) CompileExpr(b, u, seq[i], dst);
                    break;
                }
            case AstOp.Function:
            case AstOp.Arrow:
                b.Emit(CLOSURE, dst, b.First + n.A, 0);
                break;
            case AstOp.Class:
                CompileClass(b, u, n.A, dst, NIL);
                break;
            case AstOp.SuperCall:
                {
                    AstNode sup = tree.Nodes[(int)n.B];
                    uint f = b.Reg();
                    ReadRef(b, u, sup.B, f, false);
                    uint target = b.Reg();
                    ReadRef(b, u, sup.C, target, false);
                    uint args = b.Reg();
                    b.Emit(ARRAY, args, 0, 0);
                    ArrayItems(b, u, n.A, args);
                    b.Emit(SUPER_CALL, dst, f, args);
                    WriteRef(b, u, sup.A, dst, true);
                    b.Emit(INIT_INSTANCE, dst, f, 0);
                    break;
                }
            case AstOp.PrivateIn:
                {
                    uint key = b.Reg();
                    ReadRef(b, u, n.C, key, false);
                    CompileExpr(b, u, n.B, dst);
                    b.Emit(BRAND, dst, key, 1);
                    break;
                }
            case AstOp.Member:
            case AstOp.Index:
            case AstOp.Private:
                {
                    Place p = DirectPlace(b, u, id);
                    ReadPlace(b, u, p, dst);
                    break;
                }
            case AstOp.Chain:
                {
                    int start = b.Optional.Count;
                    CompileExpr(b, u, n.A, dst);
                    uint done = b.Jump(JMP, 0);
                    for (int i = start; i < b.Optional.Count; i++) b.Patch(b.Optional.Items[i]);
                    b.Optional.Truncate(start);
                    b.Load(dst, JsValue.Undefined);
                    b.Patch(done);
                    break;
                }
            case AstOp.Assign:
            case AstOp.AssignOp:
            case AstOp.AssignAnd:
            case AstOp.AssignOr:
            case AstOp.AssignCoalesce:
            case AstOp.Update:
                CompileAssignment(b, u, n, dst);
                break;
            case AstOp.Call:
            case AstOp.New:
            case AstOp.Tagged:
                CompileCallExpr(b, u, n, dst);
                break;
            case AstOp.Object:
            case AstOp.Array:
            case AstOp.Template:
                CompileLiteral(b, u, n, dst);
                break;
            case AstOp.ImportCall:
                {
                    CompileExpr(b, u, n.A, dst);
                    uint options = b.Reg();
                    CompileExpr(b, u, n.B, options);
                    b.Emit(IMPORT_CALL, dst, options, (uint)(n.Flags & (AstConst.F_SOURCE | AstConst.F_DEFER)));
                    break;
                }
            case AstOp.ImportMeta:
                b.Emit(IMPORT_META, dst, 0, 0);
                break;
            case AstOp.Await:
                CompileExpr(b, u, n.A, dst);
                AwaitValue(b, dst);
                break;
            case AstOp.Yield:
            case AstOp.YieldStar:
                YieldExpr(b, u, n, dst);
                break;
            case AstOp.Paren:
                CompileExpr(b, u, n.A, dst);
                break;
            default:
                b.Error = $"Unsupported expression {n.Op}";
                break;
        }
        if (n.Op is AstOp.Call or AstOp.New or AstOp.Member or AstOp.Index or AstOp.Tagged or AstOp.Ident or AstOp.Assign or AstOp.SuperCall)
            b.CallPositions.Push((b.Here(), n.Pos));
        b.Next = saved;
        b.Depth--;
    }

    private static void CompileAssignment(BytecodeBuilder b, Unit u, AstNode n, uint dst)
    {
        AstProgram tree = u.Tree;
        AstOp lhsOp = tree.Nodes[(int)n.A].Op;
        if (lhsOp == AstOp.Call)
        {
            CompileExpr(b, u, n.A, dst);
            b.Emit(RAISE, dst, 1, 0);
            return;
        }
        if (lhsOp is AstOp.PatObject or AstOp.PatArray)
        {
            CompileExpr(b, u, n.B, dst);
            CompilePattern(b, u, n.A, dst, false);
            return;
        }
        Place p = PlaceOf(b, u, n.A);
        if (n.Op == AstOp.Assign)
        {
            CompileExpr(b, u, n.B, dst);
            InferBindingName(b, u, n.A, n.B, dst);
            WritePlace(b, u, p, dst, false);
            return;
        }
        if (p.Op == INDEX || p.Op == SUPER_GET)
        {
            b.Emit(COERCIBLE, p.Base, 0, 0);
            b.Emit(TO_KEY, p.Key, p.Key, 0);
        }
        ReadPlace(b, u, p, dst);
        if (n.Op == AstOp.Update)
        {
            b.Emit(AS_NUM, dst, dst, 0);
            uint next = (n.Flags & AstConst.F_PREFIX) == 0 ? b.Reg() : dst;
            b.Emit(UPDATE, next, dst, (n.Flags & AstConst.F_DEC) == 0 ? 0u : 1u);
            WritePlace(b, u, p, next, false);
        }
        else if (n.Op == AstOp.AssignOp)
        {
            uint rhs = BinaryRhs(b, u, n.B);
            b.EmitRaw(BIN + ((uint)n.Flags & 31u), dst, dst, rhs);
            WritePlace(b, u, p, dst, false);
        }
        else
        {
            uint end = SkipLogic(b, n.Op, dst);
            CompileExpr(b, u, n.B, dst);
            InferBindingName(b, u, n.A, n.B, dst);
            WritePlace(b, u, p, dst, false);
            b.Patch(end);
        }
    }

    private static void CompileCallExpr(BytecodeBuilder b, Unit u, AstNode n, uint dst)
    {
        AstProgram tree = u.Tree;
        uint f = b.Reg();
        uint thisReg = b.Reg();
        AstNode callee = tree.Nodes[(int)n.A];
        bool bare = false;
        if (callee.Op == AstOp.Chain && tree.Nodes[(int)callee.A].Op is AstOp.Member or AstOp.Index or AstOp.Private)
        {
            int start = b.Optional.Count;
            Place p = PlaceOf(b, u, callee.A);
            ReadPlace(b, u, p, f);
            b.Emit(MOV, thisReg, p.Base, 0);
            uint done = b.Jump(JMP, 0);
            for (int i = start; i < b.Optional.Count; i++) b.Patch(b.Optional.Items[i]);
            b.Optional.Truncate(start);
            b.Load(f, JsValue.Undefined);
            b.Load(thisReg, JsValue.Undefined);
            b.Patch(done);
            b.Next = thisReg + 1;
        }
        else if (callee.Op == AstOp.Member && (callee.Flags & AstConst.F_OPTIONAL) == 0 && tree.Nodes[(int)callee.A].Op != AstOp.Super)
        {
            uint receiver = LocalRead(b, u, tree.Nodes[(int)callee.A]);
            uint arg = NIL;
            bool fuse = n.Op == AstOp.Call && (n.Flags & AstConst.F_OPTIONAL) == 0 && thisReg < 256;
            if (fuse)
            {
                ReadOnlySpan<uint> args = tree.List(n.B);
                if (args.Length == 1)
                {
                    arg = LocalRead(b, u, tree.Nodes[(int)args[0]]);
                    fuse = arg < 255;
                }
                else
                {
                    fuse = args.IsEmpty;
                }
            }
            if (!fuse || receiver >= 256)
            {
                CompileExpr(b, u, callee.A, thisReg);
                receiver = thisReg;
            }
            uint key = b.Site(new JsValue(u.Keys[(int)callee.B].Bits));
            if (fuse)
            {
                b.Sites.Items[(int)key].Scratch = (byte)f;
                if (arg != NIL)
                {
                    b.Reg();
                    b.Sites.Items[(int)key].Parameter = (byte)(arg + 1);
                }
                b.Emit(INVOKE, dst, receiver, key);
                return;
            }
            b.Emit(GET, f, thisReg, key);
        }
        else if (callee.Op is AstOp.Member or AstOp.Index or AstOp.Private ||
                 (callee.Op == AstOp.Ident && tree.Refs[(int)callee.B].Dynamic))
        {
            Place p = PlaceOf(b, u, n.A);
            ReadPlace(b, u, p, f);
            b.Emit(p.Op == READ_AT ? WITH_THIS : MOV, thisReg, p.Base, 0);
            b.Next = thisReg + 1;
        }
        else
        {
            CompileExpr(b, u, n.A, f);
            bare = n.Op == AstOp.Call && (n.Flags & AstConst.F_EVAL) == 0;
            if (!bare) b.Load(thisReg, JsValue.Undefined);
        }

        if ((n.Flags & AstConst.F_OPTIONAL) != 0)
        {
            uint j = b.Jump(JNULL, f);
            b.Optional.Push(j);
        }
        if (n.Op == AstOp.Tagged)
        {
            AstNode template = tree.Nodes[(int)n.B];
            uint site = b.Reg();
            b.Templates.Push(((uint)b.Values.Count, n.B));
            b.SharedValues = (uint)b.Values.Count;
            b.Load(site, JsValue.Undefined);
            b.SharedValues++;
            ReadOnlySpan<uint> exprs = tree.List(template.C);
            for (int i = 0; i < exprs.Length; i++)
            {
                uint arg = b.Reg();
                CompileExpr(b, u, exprs[i], arg);
            }
            b.Emit(CALL, dst, f, (uint)exprs.Length + 1);
            return;
        }

        ReadOnlySpan<uint> argList = tree.List(n.B);
        bool spread = false;
        for (int i = 0; i < argList.Length; i++)
        {
            if (tree.Nodes[(int)argList[i]].Op == AstOp.Spread) { spread = true; break; }
        }
        if (spread)
        {
            if (bare) b.Load(thisReg, JsValue.Undefined);
            uint list = b.Reg();
            b.Emit(ARRAY, list, 0, 0);
            ArrayItems(b, u, n.B, list);
            b.Emit(n.Op == AstOp.New ? NEW_LIST : (n.Flags & AstConst.F_EVAL) != 0 ? DIRECT_LIST : CALL_LIST, dst, f, list);
        }
        else
        {
            for (int i = 0; i < argList.Length; i++)
            {
                uint arg = b.Reg();
                CompileExpr(b, u, argList[i], arg);
            }
            uint callOp = n.Op == AstOp.New ? NEW
                : (n.Flags & AstConst.F_EVAL) != 0 ? DIRECT
                : bare ? BARE_CALL : CALL;
            b.Emit(callOp, dst, f, (uint)argList.Length);
        }
    }

    private static void ArrayItems(BytecodeBuilder b, Unit u, uint items, uint dst)
    {
        AstProgram tree = u.Tree;
        uint r = b.Reg();
        ReadOnlySpan<uint> list = tree.List(items);
        for (int i = 0; i < list.Length; i++)
        {
            uint x = list[i];
            if (x == NIL)
            {
                b.Load(r, JsValue.Empty);
                b.Emit(APPEND, dst, r, 0);
                continue;
            }
            AstNode item = tree.Nodes[(int)x];
            bool spread = item.Op == AstOp.Spread;
            CompileExpr(b, u, spread ? item.A : x, r);
            b.Emit(spread ? SPREAD : APPEND, dst, r, 0);
        }
    }

    private static void CompileLiteral(BytecodeBuilder b, Unit u, AstNode n, uint dst)
    {
        AstProgram tree = u.Tree;
        if (n.Op == AstOp.Array)
        {
            ReadOnlySpan<uint> ids = tree.List(n.A);
            bool small = ids.Length <= 16 && b.Next < 100;
            for (int i = 0; i < ids.Length && small; i++)
            {
                if (ids[i] == NIL || tree.Nodes[(int)ids[i]].Op == AstOp.Spread) small = false;
            }
            if (!small)
            {
                b.Emit(ARRAY, dst, 0, 0);
                ArrayItems(b, u, n.A, dst);
                return;
            }
            uint from = b.Next;
            for (int i = 0; i < ids.Length; i++)
            {
                uint r = b.Reg();
                CompileExpr(b, u, ids[i], r);
            }
            b.Emit(ARRAY, dst, (uint)ids.Length, from);
        }
        else if (n.Op == AstOp.Object)
        {
            if (RecordLiteral(b, u, n.A, dst)) return;
            b.Emit(OBJECT, dst, 0, 0);
            uint k = b.Reg();
            uint v = b.Reg();
            ReadOnlySpan<uint> props = tree.List(n.A);
            for (int i = 0; i < props.Length; i++)
            {
                AstNode p = tree.Nodes[(int)props[i]];
                if (p.Op == AstOp.Spread)
                {
                    CompileExpr(b, u, p.A, v);
                    b.Emit(COPY, dst, v, 0);
                    continue;
                }
                CompileExpr(b, u, p.A, k);
                b.Emit(TO_KEY, k, k, 0);
                CompileExpr(b, u, p.B, v);
                if ((p.Flags & (AstConst.F_METHOD | AstConst.F_GETTER | AstConst.F_SETTER)) != 0)
                    b.Emit(HOME, v, dst, k);
                else if (Anonymous(u, p.B) && (p.Flags & AstConst.F_PROTO) == 0)
                    b.Emit(NAME_VALUE, v, k, 1);
                uint op = (p.Flags & AstConst.F_PROTO) != 0 ? PROTO
                    : (p.Flags & AstConst.F_GETTER) != 0 ? ACCESS
                    : (p.Flags & AstConst.F_SETTER) != 0 ? METHOD
                    : DEFINE;
                b.Emit(op, dst, k, v);
            }
        }
        else
        {
            uint r = b.Reg();
            ReadOnlySpan<uint> quasis = tree.List(n.A);
            ReadOnlySpan<uint> exprs = tree.List(n.C);
            b.Load(dst, u.Names[(int)quasis[0]]);
            for (int i = 0; i < exprs.Length; i++)
            {
                CompileExpr(b, u, exprs[i], r);
                b.Emit(TO_TEXT, r, r, 0);
                b.Emit(BIN, dst, dst, r);
                b.Load(r, u.Names[(int)quasis[i + 1]]);
                b.Emit(BIN, dst, dst, r);
            }
        }
    }

    private static bool LooksLikeIndex(Unit u, uint id)
    {
        ReadOnlySpan<byte> t = u.Tree.Str(id);
        return !t.IsEmpty && t.Length <= 10 && t[0] >= '0' && t[0] <= '9';
    }

    private static bool RecordLiteral(BytecodeBuilder b, Unit u, uint list, uint dst)
    {
        AstProgram tree = u.Tree;
        ReadOnlySpan<uint> ids = tree.List(list);
        if (ids.Length == 0 || ids.Length > 32 || (ids.Length > 4 && b.Next > 100)) return false;
        for (int i = 0; i < ids.Length; i++)
        {
            AstNode p = tree.Nodes[(int)ids[i]];
            if (p.Op != AstOp.Prop || (p.Flags & ~AstConst.F_SHORTHAND) != 0) return false;
            AstNode k = tree.Nodes[(int)p.A];
            if (k.Op != AstOp.Str || LooksLikeIndex(u, k.A)) return false;
            if (tree.Nodes[(int)p.B].Op == AstOp.Class) return false;
            for (int j = 0; j < i; j++)
            {
                if (tree.Nodes[(int)tree.Nodes[(int)ids[j]].A].A == k.A) return false;
            }
        }
        uint from = b.Next;
        for (int i = 0; i < ids.Length; i++)
        {
            uint r = b.Reg();
            AstNode p = tree.Nodes[(int)ids[i]];
            CompileExpr(b, u, p.B, r);
            if (Anonymous(u, p.B)) b.Emit(NAME_VALUE, r, tree.Nodes[(int)p.A].A, 0);
        }
        b.Emit(RECORD, dst, NIL, from);
        b.Records.Push(((uint)b.Code.Count - 2, list));
        return true;
    }

    private uint LiteralShape(uint unit, uint list)
    {
        AstProgram tree = Units[(int)unit].Tree;
        ReadOnlySpan<uint> ids = tree.List(list);
        uint shape = RootShape(Proto(P_OBJECT).Ix, CLASS_OBJECT, 0, (uint)Math.Max(4, ids.Length));
        for (int i = 0; i < ids.Length; i++)
        {
            uint key = tree.Nodes[(int)ids[i]].A;
            uint name = tree.Nodes[(int)key].A;
            JsKey k = UnitKey(unit, name);
            shape = ShapeWith(shape, k, PLAIN);
        }
        return shape;
    }

    private static void CompileStatements(BytecodeBuilder b, Unit u, uint list)
    {
        ResourceScope cleanup = ResourceScope.None;
        AstProgram tree = u.Tree;
        ReadOnlySpan<uint> stmts = tree.List(list);
        for (int i = 0; i < stmts.Length; i++)
        {
            uint x = stmts[i];
            AstNode n = tree.Nodes[(int)x];
            if (n.Op == AstOp.VarDecl && n.Flags >= 3 && cleanup.At == NIL)
                cleanup = BeginResources(b);
            CompileStmt(b, u, x);
        }
        EndResources(b, cleanup);
    }

    private static void CompileStmt(BytecodeBuilder b, Unit u, uint id)
    {
        if (id == NIL || b.Error.Length != 0) return;
        if (b.Depth >= 384) { b.Error = "Statement nesting limit"; return; }
        b.Depth++;
        uint saved = b.Next;
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        switch (n.Op)
        {
            case AstOp.ExportDefault:
                {
                    uint r = b.Reg();
                    CompileExpr(b, u, n.A, r);
                    WriteRef(b, u, n.B, r, true);
                    break;
                }
            case AstOp.ExprStmt:
                if (b.Script) CompileExpr(b, u, n.A, 0);
                else CompileEffect(b, u, n.A);
                break;
            case AstOp.Empty:
            case AstOp.Debugger:
                break;
            case AstOp.Block:
                EnterScope(b, u, n.B);
                Hoist(b, u, n.B);
                CompileStatements(b, u, n.A);
                LeaveScope(b, u, n.B);
                break;
            case AstOp.VarDecl:
                {
                    uint r = b.Reg();
                    ReadOnlySpan<uint> decls = tree.List(n.A);
                    for (int i = 0; i < decls.Length; i++)
                    {
                        AstNode d = tree.Nodes[(int)decls[i]];
                        if (n.Flags == 0 && d.B == NIL) continue;
                        AstNode lhs = tree.Nodes[(int)d.A];
                        if (n.Flags < 3 && lhs.Op == AstOp.Ident && !tree.Refs[(int)lhs.B].Dynamic && d.B != NIL &&
                            tree.Nodes[(int)d.B].Op == AstOp.Class && Anonymous(u, d.B))
                        {
                            uint before = b.Next;
                            CompileClass(b, u, tree.Nodes[(int)d.B].A, r, lhs.A);
                            b.Next = before;
                            WriteRef(b, u, lhs.B, r, n.Flags != 0);
                            continue;
                        }
                        if (n.Flags < 3 && lhs.Op == AstOp.Ident && tree.Refs[(int)lhs.B].Dynamic)
                        {
                            Place p = PlaceOf(b, u, d.A);
                            CompileExpr(b, u, d.B, r);
                            InferBindingName(b, u, d.A, d.B, r);
                            WritePlace(b, u, p, r, n.Flags != 0);
                            b.Next = r + 1;
                            continue;
                        }
                        if (n.Flags < 3 && lhs.Op == AstOp.Ident &&
                            b.Locals.TryGetValue(tree.Refs[(int)lhs.B].Binding, out uint local) &&
                            IntoLocal(b, u, d.B, local))
                        {
                            InferBindingName(b, u, d.A, d.B, local);
                            b.Next = r + 1;
                            continue;
                        }
                        CompileExpr(b, u, d.B, r);
                        InferBindingName(b, u, d.A, d.B, r);
                        if (n.Flags >= 3)
                        {
                            if (b.Resource == NIL) { b.Error = "Missing disposal scope"; break; }
                            b.Emit(ACQUIRE, b.Resource, r, n.Flags);
                        }
                        CompilePattern(b, u, d.A, r, n.Flags != 0);
                    }
                    break;
                }
            case AstOp.ClassDecl:
                {
                    uint r = b.Reg();
                    CompileClass(b, u, n.A, r, NIL);
                    WriteRef(b, u, n.B, r, true);
                    break;
                }
            case AstOp.FunctionDecl:
                if (n.C != NIL)
                {
                    uint r = b.Reg();
                    ReadRef(b, u, n.B, r, false);
                    AstRef outside = tree.Refs[(int)n.C];
                    if (!b.Locals.ContainsKey(outside.Binding) && !b.Locals.ContainsKey(tree.Refs[(int)n.B].Binding) &&
                        Address(b, u, outside.Binding).Levels == NIL)
                        b.Emit(WRITE, r, outside.Name, 3);
                    else
                        WriteRef(b, u, n.C, r, false);
                }
                else
                {
                    AssignImplicitArguments(b, u, n);
                }
                break;
            case AstOp.If:
                {
                    var ends = new ArenaVec<uint>(4);
                    AstNode at = n;
                    while (true)
                    {
                        b.Next = saved;
                        uint r = b.Reg();
                        if (b.Script) b.Load(0, JsValue.Undefined);
                        var other = new ArenaVec<uint>(4);
                        CompileBranch(b, u, at.A, r, false, ref other);
                        CompileStmt(b, u, at.B);
                        if (at.C == NIL || b.Error.Length != 0)
                        {
                            for (int j = 0; j < other.Count; j++) b.Patch(other.Items[j]);
                            break;
                        }
                        ends.Push(b.Jump(JMP, 0));
                        for (int j = 0; j < other.Count; j++) b.Patch(other.Items[j]);
                        if (tree.Nodes[(int)at.C].Op == AstOp.If) { at = tree.Nodes[(int)at.C]; continue; }
                        CompileStmt(b, u, at.C);
                        break;
                    }
                    for (int j = 0; j < ends.Count; j++) b.Patch(ends.Items[j]);
                    break;
                }
            case AstOp.Return:
            case AstOp.Throw:
                {
                    uint r = (n.A == NIL || b.AsyncGen) ? NIL : LocalRead(b, u, tree.Nodes[(int)n.A]);
                    if (r == NIL)
                    {
                        r = b.Reg();
                        CompileExpr(b, u, n.A, r);
                    }
                    if (b.AsyncGen && n.Op == AstOp.Return && n.A != NIL) AwaitValue(b, r);
                    b.Emit(n.Op == AstOp.Throw ? RAISE : RET, r, 0, 0);
                    break;
                }
            case AstOp.While:
            case AstOp.DoWhile:
            case AstOp.For:
            case AstOp.ForOf:
            case AstOp.ForIn:
                CompileLoopStmt(b, u, n, NIL);
                break;
            case AstOp.Switch:
                CompileSwitchStmt(b, u, n);
                break;
            case AstOp.Break:
            case AstOp.Continue:
                JumpOut(b, n.A, n.Op == AstOp.Continue);
                break;
            case AstOp.With:
                {
                    uint r = b.Reg();
                    CompileExpr(b, u, n.A, r);
                    b.Emit(DYNAMIC, 1, r, 0);
                    b.Load(0, JsValue.Undefined);
                    b.Scopes++;
                    b.Envs.Push(NIL);
                    CompileStmt(b, u, n.B);
                    b.Emit(LEAVE, 1, 0, 0);
                    b.Scopes--;
                    b.Envs.Truncate(b.Envs.Count - 1);
                    break;
                }
            case AstOp.Try:
                CompileTryStmt(b, u, n);
                break;
            case AstOp.Labeled:
                {
                    int savedLabels = b.Aliases.Count;
                    uint target = n.B;
                    while (tree.Nodes[(int)target].Op == AstOp.Labeled)
                    {
                        b.Aliases.Push((tree.Nodes[(int)target].A, n.A));
                        target = tree.Nodes[(int)target].B;
                    }
                    AstNode item = tree.Nodes[(int)target];
                    if (item.Op is AstOp.While or AstOp.DoWhile or AstOp.For or AstOp.ForOf or AstOp.ForIn)
                    {
                        CompileLoopStmt(b, u, item, n.A);
                    }
                    else
                    {
                        PushTarget(b, n.A, false);
                        CompileStmt(b, u, target);
                        FinishTarget(b);
                    }
                    b.Aliases.Truncate(savedLabels);
                    break;
                }
            default:
                b.Error = $"Unsupported statement {n.Op}";
                break;
        }
        b.Next = saved;
        b.Depth--;
    }

    private static void AssignImplicitArguments(BytecodeBuilder b, Unit u, AstNode n)
    {
        AstProgram tree = u.Tree;
        AstRef r = tree.Refs[(int)n.B];
        if (r.Binding == NIL) return;
        uint scope = tree.Bindings[(int)r.Binding].Scope;
        AstScope s = tree.Scopes[(int)scope];
        if (s.Kind is not (ScopeKind.Block or ScopeKind.Switch)) return;
        AstFunc f = tree.Funcs[(int)s.Func];
        if (f.Strict || !f.UsesArguments || !tree.Str(r.Name).SequenceEqual("arguments"u8)) return;
        uint parent = s.Parent;
        while (parent != NIL)
        {
            ReadOnlySpan<uint> pbinds = tree.List(tree.Scopes[(int)parent].Bindings);
            for (int i = 0; i < pbinds.Length; i++)
            {
                uint ix = pbinds[i];
                AstBinding outer = tree.Bindings[(int)ix];
                if (outer.Name != r.Name) continue;
                if (outer.Kind != BindKind.Arguments) return;
                uint reg = b.Reg();
                ReadRef(b, u, n.B, reg, false);
                (uint levels, uint slot) = Address(b, u, ix);
                if (b.Locals.TryGetValue(ix, out uint dst)) b.Emit(MOV, dst, reg, 0);
                else if (levels != NIL) b.Emit(SET_SCOPED, reg, levels * 2 + 1, slot);
                else b.Emit(WRITE, reg, r.Name, tree.Bindings[(int)r.Binding].Captured ? 3u : 0u);
                return;
            }
            if (parent == f.Scope) break;
            parent = tree.Scopes[(int)parent].Parent;
        }
    }

    private static void CompileTryStmt(BytecodeBuilder b, Unit u, AstNode n)
    {
        uint r = b.Reg();
        if (n.C != NIL)
        {
            for (int i = 0; i < 4; i++) b.Reg();
        }
        uint outer = NIL;
        if (n.C != NIL) { b.Tries++; outer = b.Jump(FINALLY, r); }
        uint handler = NIL;
        if (n.B != NIL) { b.Tries++; handler = b.Jump(TRY, r); }
        b.Load(0, JsValue.Undefined);
        CompileStmt(b, u, n.A);
        if (n.B != NIL)
        {
            b.Tries--;
            b.Emit(END_TRY, 0, 0, 0);
            uint end = b.Jump(JMP, 0);
            b.Patch(handler);
            AstNode c = u.Tree.Nodes[(int)n.B];
            EnterScope(b, u, c.C);
            if (c.A != NIL) CompilePattern(b, u, c.A, r, true);
            b.Load(0, JsValue.Undefined);
            CompileStmt(b, u, c.B);
            LeaveScope(b, u, c.C);
            b.Patch(end);
        }
        if (n.C != NIL)
        {
            b.Tries--;
            b.Emit(END_TRY, 0, 0, 0);
            b.Emit(MOV, r, 0, 0);
            b.Load(r + 1, JsValue.Undefined);
            b.Patch(outer);
            b.Load(0, JsValue.Undefined);
            CompileStmt(b, u, n.C);
            b.Emit(RESUME, r, 0, 0);
        }
    }

    private static void PushTarget(BytecodeBuilder b, uint label, bool iteration) =>
        b.Loops.Push(new JumpTarget { Level = b.Scopes, Tries = b.Tries, Label = label, Iteration = iteration });

    private static void JumpOut(BytecodeBuilder b, uint label, bool again)
    {
        uint actual = label;
        for (int k = 0; k < b.Aliases.Count; k++)
        {
            if (b.Aliases.Items[k].Alias == label) actual = b.Aliases.Items[k].Target;
        }
        int i = b.Loops.Count;
        while (i != 0)
        {
            i--;
            JumpTarget t = b.Loops.Items[i];
            if ((again && !t.Iteration) || (actual != NIL && t.Label != actual)) continue;
            uint count = b.Scopes - t.Level;
            uint saved = b.Reg();
            b.Emit(MOV, saved, 1, 0);
            for (uint j = 0; j < count; j++) b.Emit(LEAVE, saved, 0, 0);
            b.Emit(EXIT, saved, NIL, t.Tries);
            uint at = (uint)b.Code.Count - 2;
            b.Jumps.Push(new PendingJump { At = at, Target = (uint)i, Again = again });
            return;
        }
        b.Error = "Invalid jump";
    }

    private static void PatchJumps(BytecodeBuilder b, bool again)
    {
        int i = 0;
        uint target = (uint)(b.Loops.Count - 1);
        while (i < b.Jumps.Count)
        {
            PendingJump j = b.Jumps.Items[i];
            if (j.Target == target && j.Again == again)
            {
                b.Patch(j.At);
                b.Jumps.SwapRemove(i);
            }
            else
            {
                i++;
            }
        }
    }

    private static void FinishTarget(BytecodeBuilder b)
    {
        PatchJumps(b, false);
        b.Loops.Truncate(b.Loops.Count - 1);
    }

    private static void CompileSwitchStmt(BytecodeBuilder b, Unit u, AstNode n)
    {
        AstProgram tree = u.Tree;
        uint value = b.Reg();
        CompileExpr(b, u, n.A, value);
        b.Load(0, JsValue.Undefined);
        EnterScope(b, u, n.C);
        Hoist(b, u, n.C);
        PushTarget(b, NIL, false);
        var jumps = new ArenaVec<uint>(8);
        var entries = new ArenaVec<uint>(8);
        ReadOnlySpan<uint> arms = tree.List(n.B);
        int ends = 0;
        uint miss = NIL;
        for (int at = 0; at < arms.Length; at++)
        {
            AstNode item = tree.Nodes[(int)arms[at]];
            if (at == ends && miss != NIL) { b.Patch(miss); miss = NIL; }
            if (at >= ends)
            {
                ends = at;
                uint count = 0;
                while (ends < arms.Length && (tree.Nodes[(int)arms[ends]].A == NIL || !ConstantValue(u, tree.Nodes[(int)arms[ends]].A).IsEmpty))
                {
                    if (tree.Nodes[(int)arms[ends]].A != NIL) count++;
                    ends++;
                }
                if (count >= 4)
                {
                    uint size = CaseSlots(count);
                    b.Emit(SWITCH, value, NIL, size - 1);
                    miss = (uint)b.Code.Count - 2;
                    uint table = (uint)b.Code.Count;
                    b.Switches.Push((table, count));
                    for (uint s = 0; s < size * 2; s++) b.Code.Push(NIL);
                    uint k = table;
                    for (int idx = at; idx < ends; idx++)
                    {
                        uint probe = tree.Nodes[(int)arms[idx]].A;
                        if (probe == NIL) { entries.Push(NIL); continue; }
                        JsValue known = ConstantValue(u, probe);
                        b.Code.Items[(int)k] = b.Constant((known.IsDouble && known.AsNum == 0.0) ? JsValue.Int(0) : known);
                        entries.Push(k + 1);
                        k += 2;
                    }
                }
                else
                {
                    if (ends == at) ends++;
                    for (int idx = at; idx < ends; idx++) entries.Push(NIL);
                }
            }
            if (item.A == NIL) { jumps.Push(NIL); continue; }
            uint saved = b.Next;
            uint probeRhs = BinaryRhs(b, u, item.A);
            b.EmitRaw(JFCMP | (15u << 24), value, NIL, probeRhs);
            b.Next = saved;
            jumps.Push((uint)b.Code.Count - 2);
        }
        if (miss != NIL) b.Patch(miss);
        uint other = b.Jump(JMP, 0);
        for (int i = 0; i < arms.Length; i++)
        {
            if (jumps.Items[i] == NIL) { b.Patch(other); other = NIL; }
            else b.Patch(jumps.Items[i]);
            if (entries.Items[i] != NIL) b.Patch(entries.Items[i]);
            CompileStatements(b, u, tree.Nodes[(int)arms[i]].B);
        }
        if (other != NIL) b.Patch(other);
        FinishTarget(b);
        LeaveScope(b, u, n.C);
    }

    private static uint IteratorGuard(BytecodeBuilder b, uint pending)
    {
        for (int i = 0; i < 4; i++) b.Reg();
        b.Tries++;
        return b.Jump(FINALLY, pending);
    }

    private static void IteratorCleanup(BytecodeBuilder b, uint pending, uint it, uint close)
    {
        b.Tries--;
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(MOV, pending, 0, 0);
        b.Load(pending + 1, JsValue.Undefined);
        b.Patch(close);
        b.Emit(CLOSE_ITER, it, pending + 1, 1);
        b.Emit(RESUME, pending, 0, 0);
    }

    private static void CompileLoopStmt(BytecodeBuilder b, Unit u, AstNode n, uint label)
    {
        AstProgram tree = u.Tree;
        if (n.Op == AstOp.ForOf)
        {
            AstNode lhs = tree.Nodes[(int)tree.Nodes[(int)n.A].A];
            if (b.Resumable || (n.Flags & AstConst.F_AWAIT) != 0 || (lhs.Op == AstOp.VarDecl && lhs.Flags >= 3))
            {
                ForAwait(b, u, n, label);
                return;
            }
        }
        ResourceScope cleanup = ResourceScope.None;
        uint scope = n.Op is AstOp.For or AstOp.ForIn or AstOp.ForOf ? n.C : NIL;
        bool iter = n.Op is AstOp.ForIn or AstOp.ForOf;
        EnterScope(b, u, scope);
        uint condReg = b.Reg();
        uint cond = n.A;
        uint body = n.B;
        uint step = NIL;
        uint it = b.Reg();
        uint source = n.Op == AstOp.ForIn ? b.Reg() : condReg;
        if (n.Op == AstOp.For)
        {
            AstNode head = tree.Nodes[(int)n.A];
            if (head.A != NIL)
            {
                if (tree.Nodes[(int)head.A].Op == AstOp.VarDecl)
                {
                    if (tree.Nodes[(int)head.A].Flags >= 3) cleanup = BeginResources(b);
                    CompileStmt(b, u, head.A);
                }
                else
                {
                    CompileExpr(b, u, head.A, condReg);
                }
            }
            if (scope != NIL && tree.Scopes[(int)scope].Heap) b.Emit(REENV, 1, 0, 0);
            cond = head.B;
            step = head.C;
        }
        else if (iter)
        {
            AstNode head = tree.Nodes[(int)n.A];
            if (n.Op == AstOp.ForIn && tree.Nodes[(int)head.A].Op == AstOp.VarDecl && tree.Nodes[(int)head.A].Flags == 0)
                CompileStmt(b, u, head.A);
            CompileExpr(b, u, head.B, source);
            b.Emit(n.Op == AstOp.ForIn ? FOR_KEYS : ITER, it, source, 0);
        }
        else if (n.Op == AstOp.DoWhile)
        {
            body = n.A;
            cond = n.B;
        }
        b.Load(0, JsValue.Undefined);
        uint start = b.Here();
        uint end = NIL;
        var ends = new ArenaVec<uint>(4);
        uint close = NIL;
        uint pending = b.Next;
        if (iter)
        {
            uint target = tree.Nodes[(int)n.A].A;
            AstNode lhs = tree.Nodes[(int)target];
            if (lhs.Op == AstOp.VarDecl) target = tree.Nodes[(int)tree.List(lhs.A)[0]].A;
            uint direct = NIL;
            if (n.Op == AstOp.ForIn)
            {
                AstNode item = tree.Nodes[(int)target];
                if (item.Op == AstOp.Ident)
                    direct = lhs.Op == AstOp.VarDecl ? LocalRead(b, u, item) : MutableLocal(b, u, item);
                b.Emit(ENUM_NEXT, direct == NIL ? condReg : direct, NIL, it);
                end = (uint)b.Code.Count - 2;
            }
            else
            {
                b.Emit(NEXT, condReg, it, 0);
                end = b.Jump(JEMPTY, condReg);
                pending = b.Reg();
                close = IteratorGuard(b, pending);
            }
            if (scope != NIL && tree.Scopes[(int)scope].Heap) b.Emit(REENV, 1, 0, 0);
            if (direct == NIL) CompilePattern(b, u, target, condReg, lhs.Op == AstOp.VarDecl);
        }
        else if (cond != NIL && n.Op != AstOp.DoWhile)
        {
            CompileBranch(b, u, cond, condReg, false, ref ends);
            if (ends.Count == 1) { end = ends.Items[0]; ends.Clear(); }
        }
        PushTarget(b, label, true);
        CompileStmt(b, u, body);
        PatchJumps(b, true);
        if (close != NIL) b.Emit(END_TRY, 0, 0, 0);
        if (!iter && scope != NIL && tree.Scopes[(int)scope].Heap) b.Emit(REENV, 1, 0, 0);
        bool latch = step != NIL && CountedLoop(b, u, step, start, end);
        if (!latch && step != NIL) LoopStep(b, u, step, condReg);
        if (n.Op == AstOp.DoWhile)
        {
            CompileExpr(b, u, cond, condReg);
            b.Emit(JT, condReg, start, 0);
        }
        else if (!latch)
        {
            b.Emit(JMP, 0, start, 0);
        }
        FinishTarget(b);
        if (close != NIL) IteratorCleanup(b, pending, it, close);
        if (end != NIL) b.Patch(end);
        for (int i = 0; i < ends.Count; i++) b.Patch(ends.Items[i]);
        EndResources(b, cleanup);
        LeaveScope(b, u, scope);
    }

    private static void CompileClass(BytecodeBuilder b, Unit u, uint id, uint dst, uint inferred)
    {
        AstProgram tree = u.Tree;
        AstClass cl = tree.Classes[(int)id];
        EnterScope(b, u, cl.Scope);
        uint parent = b.Reg();
        CompileExpr(b, u, cl.Heritage, parent);
        b.Emit(CLASS_NEW, dst, parent, id);
        if (inferred != NIL) b.Emit(NAME_VALUE, dst, inferred, 0);
        uint key = b.Reg();
        for (uint i = cl.FirstMember; i < cl.FirstMember + cl.MemberCount; i++)
        {
            AstMember m = tree.Members[(int)i];
            if (m.Private)
            {
                if (b.Locals.TryGetValue(m.Binding, out uint r))
                {
                    b.Emit(MOV, key, r, 0);
                }
                else
                {
                    (uint levels, uint slot) = Address(b, u, m.Binding);
                    if (levels != NIL) b.Emit(SCOPED, key, levels, slot);
                    else b.Emit(READ, key, m.Key, 0);
                }
            }
            else
            {
                CompileExpr(b, u, m.Key, key);
            }
            b.Emit(CLASS_MEMBER, dst, key, i);
        }
        if (cl.Binding != NIL)
        {
            if (b.Locals.TryGetValue(cl.Binding, out uint r))
            {
                b.Emit(MOV, r, dst, 0);
            }
            else
            {
                (uint levels, uint slot) = Address(b, u, cl.Binding);
                if (levels != NIL) b.Emit(SET_SCOPED, dst, levels * 2 + 1, slot);
                else b.Emit(WRITE, dst, cl.Name, 1);
            }
        }
        b.Emit(CLASS_INIT, dst, 0, 0);
        LeaveScope(b, u, cl.Scope);
    }

    private JsValue TemplateObject(uint unit, uint node)
    {
        AstProgram tree = Units[(int)unit].Tree;
        AstNode n = tree.Nodes[(int)node];
        JsValue raw = NewArray(ReadOnlySpan<JsValue>.Empty);
        JsValue cooked = NewArray(ReadOnlySpan<JsValue>.Empty);
        ReadOnlySpan<uint> cookedList = tree.List(n.A);
        ReadOnlySpan<uint> rawList = tree.List(n.B);
        for (int i = 0; i < cookedList.Length; i++)
        {
            uint r = rawList[i];
            uint c = cookedList[i];
            JsValue text = UnitName(unit, r);
            JsValue value = c == NIL ? JsValue.Undefined : UnitName(unit, c);
            ArrayPush(raw, text);
            ArrayPush(cooked, value);
        }
        DefineFlags(cooked, Sym.RAW, raw, 0);
        StopExtending(raw.Ix); LockElems(raw.Ix, true); Heap.Items[(int)raw.Ix] |= HF_FIXED_LENGTH;
        StopExtending(cooked.Ix); LockElems(cooked.Ix, true); Heap.Items[(int)cooked.Ix] |= HF_FIXED_LENGTH;
        return cooked;
    }

    private static JsValue ConstantValue(Unit u, uint id)
    {
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        return n.Op switch
        {
            AstOp.Num => JsValue.Num(tree.Nums[(int)n.A]),
            AstOp.Str => u.Names[(int)n.A],
            AstOp.True => JsValue.True,
            AstOp.False => JsValue.False,
            AstOp.Null => JsValue.Null,
            AstOp.Unary => tree.Nodes[(int)n.A].Op == AstOp.Num
                ? ((uint)n.Flags & 7u) switch
                {
                    5 => JsValue.Undefined,
                    2 => JsValue.Bool(tree.Nums[(int)tree.Nodes[(int)n.A].A] == 0.0),
                    0 => JsValue.Num(-tree.Nums[(int)tree.Nodes[(int)n.A].A]),
                    _ => JsValue.Empty
                }
                : JsValue.Empty,
            _ => JsValue.Empty
        };
    }

    private static uint LocalRead(BytecodeBuilder b, Unit u, AstNode n)
    {
        if (n.Op is not (AstOp.Ident or AstOp.This) || n.B == NIL) return NIL;
        AstRef r = u.Tree.Refs[(int)n.B];
        if (r.Tdz || r.Dynamic) return NIL;
        return b.Locals.TryGetValue(r.Binding, out uint reg) ? reg : NIL;
    }

    private static bool SimpleRhs(Unit u, uint id) =>
        u.Tree.Nodes[(int)id].Op is AstOp.Ident or AstOp.This || !ConstantValue(u, id).IsEmpty;

    private static ArenaVec<uint> LeftSpine(Unit u, uint id, bool logic)
    {
        var outVec = new ArenaVec<uint>(4);
        AstProgram tree = u.Tree;
        uint at = id;
        while (true)
        {
            uint left = tree.Nodes[(int)at].A;
            if (left == NIL) break;
            AstOp op = tree.Nodes[(int)left].Op;
            if (!(logic ? (op is AstOp.And or AstOp.Or or AstOp.Coalesce) : (op == AstOp.Binary))) break;
            outVec.Push(at);
            at = left;
        }
        return outVec;
    }

    private static uint BinaryRhs(BytecodeBuilder b, Unit u, uint id)
    {
        AstNode n = u.Tree.Nodes[(int)id];
        if (n.Op == AstOp.Num)
        {
            JsValue v = JsValue.Num(u.Tree.Nums[(int)n.A]);
            if (v.IsInt && v.Ix < 0x3FFF_FF80u) return v.Ix + 128u;
        }
        JsValue known = ConstantValue(u, id);
        if (!known.IsEmpty) return RHS_CONST | b.Constant(known);
        uint local = LocalRead(b, u, n);
        if (local != NIL) return RhsReg(local);
        uint r = b.Reg();
        CompileExpr(b, u, id, r);
        return RhsReg(r);
    }

    private static uint BinaryLeft(BytecodeBuilder b, Unit u, AstNode n, uint dst)
    {
        if (SimpleRhs(u, n.B))
        {
            uint r = LocalRead(b, u, u.Tree.Nodes[(int)n.A]);
            if (r != NIL) return r;
        }
        CompileExpr(b, u, n.A, dst);
        return dst;
    }

    private static void CompileBranch(BytecodeBuilder b, Unit u, uint id, uint tmp, bool when, ref ArenaVec<uint> to)
    {
        if (b.Error.Length != 0) return;
        if (b.Depth >= 384) { b.Error = "Expression nesting limit"; return; }
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        uint op = (uint)n.Flags & 31u;
        b.Depth++;
        try
        {
            switch (n.Op)
            {
                case AstOp.Paren:
                    CompileBranch(b, u, n.A, tmp, when, ref to);
                    return;
                case AstOp.Unary when (op & 7u) == 2:
                    CompileBranch(b, u, n.A, tmp, !when, ref to);
                    return;
                case AstOp.And:
                case AstOp.Or:
                    if (b.Depth > 128 && LeftSpine(u, id, true).Count > 64) break;
                    if (when == (n.Op == AstOp.Or))
                    {
                        CompileBranch(b, u, n.A, tmp, when, ref to);
                        CompileBranch(b, u, n.B, tmp, when, ref to);
                    }
                    else
                    {
                        var past = new ArenaVec<uint>(4);
                        CompileBranch(b, u, n.A, tmp, !when, ref past);
                        CompileBranch(b, u, n.B, tmp, when, ref to);
                        for (int j = 0; j < past.Count; j++) b.Patch(past.Items[j]);
                    }
                    return;
                case AstOp.Binary when op >= 12 && op < (when ? 16u : 20u):
                    {
                        uint relation = when ? (op ^ 1u) : op;
                        uint saved = b.Next;
                        uint lhs = BinaryLeft(b, u, n, tmp);
                        uint rhs = (op <= 15 && tree.Nodes[(int)n.B].Op == AstOp.Null) ? NIL : BinaryRhs(b, u, n.B);
                        b.EmitRaw(JFCMP | (relation << 24), lhs, NIL, rhs);
                        b.Next = saved;
                        to.Push((uint)b.Code.Count - 2);
                        return;
                    }
            }
            uint from = LocalRead(b, u, n);
            if (from == NIL) { CompileExpr(b, u, id, tmp); from = tmp; }
            to.Push(b.Jump(when ? JT : JF, from));
        }
        finally
        {
            b.Depth--;
        }
    }

    private static bool IntoLocal(BytecodeBuilder b, Unit u, uint id, uint local)
    {
        if (id == NIL) return false;
        AstNode n = u.Tree.Nodes[(int)id];
        switch (n.Op)
        {
            case AstOp.Num:
            case AstOp.Str:
            case AstOp.True:
            case AstOp.False:
            case AstOp.Null:
            case AstOp.Ident:
            case AstOp.Function:
            case AstOp.Arrow:
            case AstOp.Regex:
            case AstOp.Call:
            case AstOp.New:
                CompileExpr(b, u, id, local);
                return true;
            case AstOp.Member:
            case AstOp.Index:
                if ((n.Flags & AstConst.F_OPTIONAL) != 0 || u.Tree.Nodes[(int)n.A].Op == AstOp.Super) return false;
                CompileExpr(b, u, id, local);
                return true;
            case AstOp.Binary:
                {
                    uint left = b.Reg();
                    uint lhs = BinaryLeft(b, u, n, left);
                    uint rhs = BinaryRhs(b, u, n.B);
                    b.EmitRaw(BIN + ((uint)n.Flags & 31u), local, lhs, rhs);
                    return true;
                }
            case AstOp.Object:
                return RecordLiteral(b, u, n.A, local);
            default:
                return false;
        }
    }

    private static void CompileEffect(BytecodeBuilder b, Unit u, uint id)
    {
        if (b.Error.Length != 0) return;
        if (b.Depth >= 384) { b.Error = "Expression nesting limit"; return; }
        b.Depth++;
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        uint saved = b.Next;
        switch (n.Op)
        {
            case AstOp.Paren:
                CompileEffect(b, u, n.A);
                break;
            case AstOp.Seq:
                {
                    ReadOnlySpan<uint> seq = tree.List(n.A);
                    for (int i = 0; i < seq.Length; i++) CompileEffect(b, u, seq[i]);
                    break;
                }
            case AstOp.Unary when (n.Flags & 7) == 2 || (n.Flags & 7) == 5:
                CompileEffect(b, u, n.A);
                break;
            case AstOp.And:
            case AstOp.Or:
                {
                    var end = new ArenaVec<uint>(4);
                    uint tmp = b.Reg();
                    CompileBranch(b, u, n.A, tmp, n.Op == AstOp.Or, ref end);
                    CompileEffect(b, u, n.B);
                    for (int i = 0; i < end.Count; i++) b.Patch(end.Items[i]);
                    break;
                }
            case AstOp.Cond:
                {
                    var other = new ArenaVec<uint>(4);
                    uint tmp = b.Reg();
                    CompileBranch(b, u, n.A, tmp, false, ref other);
                    CompileEffect(b, u, n.B);
                    uint end = b.Jump(JMP, 0);
                    for (int i = 0; i < other.Count; i++) b.Patch(other.Items[i]);
                    CompileEffect(b, u, n.C);
                    b.Patch(end);
                    break;
                }
            case AstOp.Assign when tree.Nodes[(int)n.A].Op == AstOp.Ident:
                {
                    uint r = MutableLocal(b, u, tree.Nodes[(int)n.A]);
                    if (r != NIL && IntoLocal(b, u, n.B, r)) InferBindingName(b, u, n.A, n.B, r);
                    else CompileExpr(b, u, id, 0);
                    break;
                }
            default:
                if (!Discarded(b, u, id)) CompileExpr(b, u, id, 0);
                break;
        }
        b.Next = saved;
        b.Depth--;
    }

    private static void LoopStep(BytecodeBuilder b, Unit u, uint id, uint tmp)
    {
        AstNode n = u.Tree.Nodes[(int)id];
        if (n.Op == AstOp.Update)
        {
            AstNode arg = u.Tree.Nodes[(int)n.A];
            uint r = MutableLocal(b, u, arg);
            if (r != NIL)
            {
                b.Emit(STEP_LOCAL, r, 0, (n.Flags & AstConst.F_DEC) == 0 ? 0u : 1u);
                return;
            }
        }
        if (b.Script) CompileExpr(b, u, id, tmp);
        else CompileEffect(b, u, id);
    }

    private static bool Anonymous(Unit u, uint value) => AnonymousNode(u.Tree, value);

    private static bool AnonymousNode(AstProgram tree, uint value)
    {
        if (value == NIL) return false;
        AstNode n = tree.Nodes[(int)value];
        return n.Op switch
        {
            AstOp.Class => tree.Classes[(int)n.A].Name == NIL,
            AstOp.Function or AstOp.Arrow => tree.Funcs[(int)n.A].Name == NIL,
            _ => false
        };
    }

    private static void InferBindingName(BytecodeBuilder b, Unit u, uint target, uint value, uint dst)
    {
        AstNode n = u.Tree.Nodes[(int)target];
        if (n.Op == AstOp.Ident && (n.Flags & AstConst.F_PARENED) == 0 && Anonymous(u, value))
            b.Emit(NAME_VALUE, dst, n.A, 0);
    }

    private static void YieldExpr(BytecodeBuilder b, Unit u, AstNode n, uint dst)
    {
        CompileExpr(b, u, n.A, dst);
        uint mode = b.Reg();
        if (n.Op == AstOp.YieldStar)
        {
            uint missing = b.Reg();
            uint it = b.Reg();
            uint done = b.Reg();
            b.Emit(b.AsyncGen ? ASYNC_ITER : ITER, it, dst, 0);
            b.Load(dst, JsValue.Undefined);
            b.Load(mode, JsValue.Undefined);
            uint start = b.Here();
            if (b.AsyncGen)
            {
                b.Emit(ASYNC_DELEGATE, dst, it, mode);
                AwaitValue(b, dst);
                uint normal = b.Jump(JNULL, missing);
                uint close = b.Jump(JF, missing);
                b.Emit(RET, dst, 0, 0);
                b.Patch(close);
                b.Emit(NO_THROW, 0, 0, 0);
                b.Patch(normal);
            }
            else
            {
                b.Emit(DELEGATE, dst, it, mode);
            }
            b.Emit(UNWRAP_ITER, dst, done, b.AsyncGen ? 1u : 0u);
            uint end = b.Jump(JT, done);
            b.Emit(PAUSE_DELEGATE, dst, mode, b.Next);
            b.Emit(JMP, 0, start, 0);
            b.Patch(end);
            uint ok = b.Jump(JF, mode);
            b.Emit(RET, dst, 0, 0);
            b.Patch(ok);
        }
        else
        {
            if (b.AsyncGen) AwaitValue(b, dst);
            b.Emit(PAUSE, dst, mode, b.Next);
            uint ok = b.Jump(JNULL, mode);
            uint ret = b.Jump(JT, mode);
            b.Emit(RAISE, dst, 0, 0);
            b.Patch(ret);
            b.Emit(RET, dst, 0, 0);
            b.Patch(ok);
        }
    }

    private static void AwaitValue(BytecodeBuilder b, uint dst)
    {
        uint mode = b.Reg();
        b.Emit(AWAIT_VALUE, dst, mode, b.Next);
        uint ok = b.Jump(JNULL, mode);
        b.Emit(RAISE, dst, 0, 0);
        b.Patch(ok);
        b.Next = mode;
    }

    private static Place DirectPlace(BytecodeBuilder b, Unit u, uint id)
    {
        AstNode n = u.Tree.Nodes[(int)id];
        if ((n.Flags & AstConst.F_OPTIONAL) == 0 && n.Op is AstOp.Member or AstOp.Index)
        {
            uint obj = LocalRead(b, u, u.Tree.Nodes[(int)n.A]);
            if (obj != NIL)
            {
                if (n.Op == AstOp.Member)
                {
                    uint key = b.Site(new JsValue(u.Keys[(int)n.B].Bits));
                    return new Place { Op = GET, Base = obj, Key = key };
                }
                uint k = LocalRead(b, u, u.Tree.Nodes[(int)n.B]);
                if (k != NIL) return new Place { Op = INDEX, Base = obj, Key = k };
            }
        }
        return PlaceOf(b, u, id);
    }

    private static bool PreservesLocals(Unit u, uint id, uint budget)
    {
        if (SimpleRhs(u, id)) return true;
        if (budget == 0) return false;
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        if (n.Op == AstOp.Member) return PreservesLocals(u, n.A, budget - 1);
        if (n.Op is AstOp.Call or AstOp.New)
        {
            if ((n.Flags & AstConst.F_EVAL) != 0 || !PreservesLocals(u, n.A, budget - 1)) return false;
            ReadOnlySpan<uint> args = tree.List(n.B);
            for (int i = 0; i < args.Length; i++)
                if (!PreservesLocals(u, args[i], budget - 1)) return false;
            return true;
        }
        if (n.Op is AstOp.Binary or AstOp.Index)
            return PreservesLocals(u, n.A, budget - 1) && PreservesLocals(u, n.B, budget - 1);
        return false;
    }

    private static uint MutableLocal(BytecodeBuilder b, Unit u, AstNode arg)
    {
        uint r = LocalRead(b, u, arg);
        if (r != NIL && u.Tree.Bindings[(int)u.Tree.Refs[(int)arg.B].Binding].Kind is BindKind.Let or BindKind.Var or BindKind.Param or BindKind.CatchParam)
            return r;
        return NIL;
    }

    private static bool Discarded(BytecodeBuilder b, Unit u, uint id)
    {
        AstProgram tree = u.Tree;
        AstNode n = tree.Nodes[(int)id];
        if (n.Op is AstOp.AssignOp or AstOp.Update)
        {
            uint r = MutableLocal(b, u, tree.Nodes[(int)n.A]);
            if (r == NIL) return false;
            if (n.Op == AstOp.Update)
            {
                b.Emit(STEP_LOCAL, r, 0, (n.Flags & AstConst.F_DEC) == 0 ? 0u : 1u);
                return true;
            }
            if (!PreservesLocals(u, n.B, 5)) return false;
            uint rhs = BinaryRhs(b, u, n.B);
            b.EmitRaw(BIN + ((uint)n.Flags & 31u), r, r, rhs);
            return true;
        }
        if (n.Op == AstOp.Assign && tree.Nodes[(int)n.A].Op is AstOp.Member or AstOp.Index && PreservesLocals(u, n.B, 5))
        {
            Place p = DirectPlace(b, u, n.A);
            uint src = LocalRead(b, u, tree.Nodes[(int)n.B]);
            if (src == NIL)
            {
                src = b.Reg();
                CompileExpr(b, u, n.B, src);
            }
            WritePlace(b, u, p, src, false);
            return true;
        }
        return false;
    }

    private static bool CountedLoop(BytecodeBuilder b, Unit u, uint step, uint start, uint end)
    {
        uint i = start - b.Origin;
        if (end == NIL || end != i + 2 || b.Code.Items[(int)i] != (JFCMP | (16u << 24) | 128u)) return false;
        AstNode n = u.Tree.Nodes[(int)step];
        if (n.Op != AstOp.Update || (n.Flags & AstConst.F_DEC) != 0) return false;
        uint r = MutableLocal(b, u, u.Tree.Nodes[(int)n.A]);
        if (r == NIL || r != b.Code.Items[(int)(i + 1)]) return false;
        uint rhs = b.Code.Items[(int)(i + 3)];
        b.Emit(LOOP_LT, r, start + 4, rhs);
        return true;
    }

    private static void ForAwait(BytecodeBuilder b, Unit u, AstNode n, uint label)
    {
        AstProgram tree = u.Tree;
        EnterScope(b, u, n.C);
        AstNode head = tree.Nodes[(int)n.A];
        uint value = b.Reg();
        uint it = b.Reg();
        uint done = b.Reg();
        uint r = b.Reg();
        for (int i = 0; i < 4; i++) b.Reg();
        CompileExpr(b, u, head.B, value);
        bool isAsync = (n.Flags & AstConst.F_AWAIT) != 0;
        b.Emit(isAsync ? ASYNC_ITER : ITER, it, value, 0);
        b.Load(0, JsValue.Undefined);
        uint start = b.Here();
        uint end;
        if (isAsync)
        {
            b.Emit(ASYNC_NEXT, value, it, 0);
            AwaitValue(b, value);
            b.Emit(UNWRAP_ITER, value, done, 2);
            end = b.Jump(JT, done);
        }
        else
        {
            b.Emit(NEXT, value, it, 0);
            end = b.Jump(JEMPTY, value);
        }
        uint close = b.Jump(FINALLY, r);
        b.Tries++;
        if (n.C != NIL && tree.Scopes[(int)n.C].Heap) b.Emit(REENV, 1, 0, 0);
        uint target = head.A;
        AstNode lhs = tree.Nodes[(int)target];
        if (lhs.Op == AstOp.VarDecl) target = tree.Nodes[(int)tree.List(lhs.A)[0]].A;
        PushTarget(b, label, true);
        ResourceScope cleanup = ResourceScope.None;
        if (lhs.Op == AstOp.VarDecl && lhs.Flags >= 3)
        {
            cleanup = BeginResources(b);
            b.Emit(ACQUIRE, b.Resource, value, lhs.Flags);
        }
        CompilePattern(b, u, target, value, lhs.Op == AstOp.VarDecl);
        CompileStmt(b, u, n.B);
        EndResources(b, cleanup);
        PatchJumps(b, true);
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(JMP, 0, start, 0);
        FinishTarget(b);
        b.Tries--;
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(MOV, r, 0, 0);
        b.Load(r + 1, JsValue.Undefined);
        b.Patch(close);
        uint failed = b.Jump(TRY, value);
        if (isAsync)
        {
            b.Emit(ASYNC_CLOSE, value, it, 0);
            uint absent = b.Jump(JEMPTY, value);
            AwaitValue(b, value);
            b.Emit(CHECK_RESULT, value, 0, 0);
            b.Patch(absent);
        }
        else
        {
            b.Emit(CLOSE_ITER, it, 0, 0);
        }
        b.Emit(END_TRY, 0, 0, 0);
        uint resume = b.Jump(JMP, 0);
        b.Patch(failed);
        b.Load(done, JsValue.False);
        b.Emit(BIN + 14, done, done, r + 1);
        uint preserve = b.Jump(JT, done);
        b.Emit(RAISE, value, 0, 0);
        b.Patch(preserve);
        b.Patch(resume);
        b.Emit(RESUME, r, 0, 0);
        b.Patch(end);
        LeaveScope(b, u, n.C);
    }

    private static ResourceScope BeginResources(BytecodeBuilder b)
    {
        uint outer = b.Resource;
        uint head = b.Reg();
        b.Resource = head;
        b.Load(head, JsValue.Undefined);
        uint flag = b.Reg();
        b.Load(flag, JsValue.False);
        uint r = b.Reg();
        for (int i = 0; i < 4; i++) b.Reg();
        b.Tries++;
        return new ResourceScope { At = b.Jump(FINALLY, r), Outer = outer };
    }

    private static void EndResources(BytecodeBuilder b, ResourceScope cleanup)
    {
        if (cleanup.At == NIL) return;
        uint head = b.Resource;
        uint r = head + 2;
        b.Tries--;
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(MOV, r, 0, 0);
        b.Load(r + 1, JsValue.Undefined);
        b.Patch(cleanup.At);
        uint value = b.Reg();
        uint start = b.Here();
        uint failed = b.Jump(TRY, value);
        b.Emit(DISPOSE_NEXT, value, head, 0);
        uint done = b.Jump(JEMPTY, value);
        AwaitValue(b, value);
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(JMP, 0, start, 0);
        b.Patch(failed);
        b.Emit(SUPPRESS, r, value, 0);
        b.Emit(JMP, 0, start, 0);
        b.Patch(done);
        b.Emit(END_TRY, 0, 0, 0);
        b.Emit(RESUME, r, 0, 0);
        b.Resource = cleanup.Outer;
        b.Next = head;
    }
}
