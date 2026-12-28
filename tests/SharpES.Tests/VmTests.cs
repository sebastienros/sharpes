using System.Diagnostics;
using SharpES;
using SharpES.Ast;
using SharpES.Parser;
using Xunit;
using static SharpES.Constants;

namespace SharpES.Tests;

public class VmTests
{
    /// <summary>
    /// Creates a <see cref="JsRuntime"/> wired with VM hooks, Class/Generator dispatchers,
    /// and minimal test-only iterator/eval/symbol intrinsics so full JS programs can be tested
    /// independently of Wave 3 Builtins integration.
    /// </summary>
    private static JsRuntime CreateRuntime()
    {
        var rt = new JsRuntime();
        rt.WireVmHooks();
        rt.InstallClass();
        rt.InstallGenerators();
        InstallMinimalTestSupport(rt);
        return rt;
    }

    private static void InstallMinimalTestSupport(JsRuntime rt)
    {
        // Minimal eval global + F_EVAL intrinsic for testing direct/indirect eval
        uint testMod = rt.AddMod(new NativeMod(TestNativeDispatch));
        JsValue evalFn = rt.NewNative(testMod, 0, "eval", 1);
        rt.SetIntrinsic(F_EVAL, evalFn);
        rt.DefineGlobal("eval", evalFn);

        // Minimal Symbol.iterator / Symbol.dispose / Symbol.asyncDispose on global Symbol object
        JsValue symObj = rt.NewObject();
        rt.DefineFlags(symObj, rt.Key("iterator"), new JsValue(Sym.AT_ITERATOR.Bits), 0);
        rt.DefineFlags(symObj, rt.Key("asyncIterator"), new JsValue(Sym.AT_ASYNC_ITERATOR.Bits), 0);
        rt.DefineFlags(symObj, rt.Key("dispose"), new JsValue(Sym.AT_DISPOSE.Bits), 0);
        rt.DefineFlags(symObj, rt.Key("asyncDispose"), new JsValue(Sym.AT_ASYNC_DISPOSE.Bits), 0);
        rt.DefineGlobal("Symbol", symObj);

        // Minimal Array.prototype[Symbol.iterator] & ArrayIterator.prototype.next
        JsValue arrIterNext = rt.NewNative(testMod, 2, "next", 0);
        rt.SetIntrinsic(F_ARRAY_ITERATOR_NEXT, arrIterNext);
        rt.DefineFlags(rt.Proto(P_ARRAY_ITERATOR), Sym.NEXT, arrIterNext, HIDDEN);

        JsValue arrValues = rt.NewNative(testMod, 1, "values", 0);
        rt.SetIntrinsic(F_ARRAY_VALUES, arrValues);
        rt.DefineFlags(rt.Proto(P_ARRAY), Sym.AT_ITERATOR, arrValues, HIDDEN);

        // Minimal Iterator.prototype[Symbol.iterator] returning `this` (for generators)
        JsValue selfIter = rt.NewNative(testMod, 3, "[Symbol.iterator]", 0);
        rt.DefineFlags(rt.Proto(P_ITERATOR), Sym.AT_ITERATOR, selfIter, HIDDEN);
        rt.DefineFlags(rt.Proto(P_ASYNC_ITERATOR), Sym.AT_ASYNC_ITERATOR, selfIter, HIDDEN);

        // Minimal Function.prototype.call & .apply
        JsValue fnCall = rt.NewNative(testMod, 4, "call", 1);
        JsValue fnApply = rt.NewNative(testMod, 5, "apply", 2);
        rt.SetIntrinsic(F_FUNCTION_CALL, fnCall);
        rt.SetIntrinsic(F_FUNCTION_APPLY, fnApply);
        rt.DefineFlags(rt.Proto(P_FUNCTION), Sym.CALL, fnCall, HIDDEN);
        rt.DefineFlags(rt.Proto(P_FUNCTION), Sym.APPLY, fnApply, HIDDEN);

        // Minimal Function constructor
        JsValue fnCtor = rt.NewCtor(testMod, 6, "Function", 1, rt.Proto(P_FUNCTION));
        rt.DefineGlobal("Function", fnCtor);

        // Minimal Promise.resolve / Promise.reject / Promise.prototype.then for async tests
        JsValue promProto = rt.Proto(P_PROMISE);
        JsValue promThen = rt.NewNative(testMod, 7, "then", 2);
        rt.DefineFlags(promProto, Sym.THEN, promThen, HIDDEN);
        JsValue promCtor = rt.NewCtor(testMod, 8, "Promise", 1, promProto);
        JsValue promResolve = rt.NewNative(testMod, 9, "resolve", 1);
        JsValue promReject = rt.NewNative(testMod, 10, "reject", 1);
        rt.DefineFlags(promCtor, Sym.RESOLVE, promResolve, HIDDEN);
        rt.DefineFlags(promCtor, Sym.REJECT, promReject, HIDDEN);
        rt.SetIntrinsic(F_PROMISE, promCtor);
        rt.DefineGlobal("Promise", promCtor);

        // Minimal iterator hooks (when Wave 3 IteratorBuiltins is not yet wired)
        if (rt.IterateHook is null)
        {
            rt.IterateHook = static (r, v) =>
            {
                JsValue f = r.VmGetMethod(v, Sym.AT_ITERATOR);
                if (f.IsEmpty) return (false, default);
                if (f.IsUndefined) { r.TypeError("Value is not iterable"); return (false, default); }
                JsValue obj = (v.IsObject && f == r.Proto(F_ARRAY_VALUES))
                    ? r.NewStateObject(r.Proto(P_ARRAY_ITERATOR), STATE_ARRAY_ITERATOR, [v, JsValue.Int(0), JsValue.Raw(3)])
                    : r.VmCall(f, v, ReadOnlySpan<JsValue>.Empty);
                if (obj.IsEmpty) return (false, default);
                if (!obj.IsObject) { r.TypeError("Iterator is not an object"); return (false, default); }
                JsValue next = r.VmGet(obj, Sym.NEXT);
                if (next.IsEmpty) return (false, default);
                return (true, new JsIter(obj, next));
            };
        }
        if (rt.StepHook is null)
        {
            rt.StepHook = static (r, it) =>
            {
                JsValue o = r.VmCall(it.Next, it.Object, ReadOnlySpan<JsValue>.Empty);
                if (o.IsEmpty) return (false, JsValue.Undefined, true);
                if (!o.IsObject) { r.TypeError("Iterator result is not an object"); return (false, JsValue.Undefined, true); }
                JsValue done = r.VmGet(o, Sym.DONE);
                if (done.IsEmpty) return (false, JsValue.Undefined, true);
                if (r.Truthy(done)) return (true, JsValue.Undefined, true);
                JsValue val = r.VmGet(o, Sym.VALUE);
                if (val.IsEmpty) return (false, JsValue.Undefined, true);
                return (true, val, false);
            };
        }
        if (rt.CloseIterHook is null)
        {
            rt.CloseIterHook = static (r, it) =>
            {
                JsValue f = r.VmGetMethod(it.Object, Sym.RETURN);
                if (f.IsEmpty) return false;
                if (f.IsUndefined) return true;
                JsValue res = r.VmCall(f, it.Object, ReadOnlySpan<JsValue>.Empty);
                if (res.IsEmpty) return false;
                if (!res.IsObject) return r.TypeError("Iterator return must produce an object");
                return true;
            };
        }
        if (rt.AppendRestHook is null)
        {
            rt.AppendRestHook = static (r, arr, it) =>
            {
                while (true)
                {
                    if (!r.Step(it, out JsValue val, out bool done)) return false;
                    if (done) return true;
                    r.ArrayPush(arr, val);
                }
            };
        }
        if (rt.AsyncIterateHook is null)
        {
            rt.AsyncIterateHook = static (r, v) =>
            {
                JsValue f = r.VmGetMethod(v, Sym.AT_ASYNC_ITERATOR);
                if (f.IsEmpty) return (false, default);
                if (f.IsUndefined)
                {
                    if (!r.Iterate(v, out JsIter syncIt)) return (false, default);
                    return (true, syncIt);
                }
                JsValue obj = r.VmCall(f, v, ReadOnlySpan<JsValue>.Empty);
                if (obj.IsEmpty) return (false, default);
                if (!obj.IsObject) { r.TypeError("Async iterator is not an object"); return (false, default); }
                JsValue next = r.VmGet(obj, Sym.NEXT);
                if (next.IsEmpty) return (false, default);
                return (true, new JsIter(obj, next));
            };
        }
    }

    private static bool TestNativeDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        switch (id)
        {
            case 0: // indirect eval
                {
                    JsValue arg = rt.Arg(a, 0);
                    if (!arg.IsString) { rt.Ret = arg; return true; }
                    byte[] src = rt.ToWtf8(arg);
                    JsValue res = rt.VmEvaluateString(src, rt.Realms.Items[(int)rt.Realm].Lexical, rt.Global(), default);
                    if (res.IsEmpty) return false;
                    rt.Ret = res;
                    return true;
                }
            case 1: // Array.prototype.values
                {
                    JsValue o = rt.ToObject(rt.This(a));
                    if (o.IsEmpty) return false;
                    rt.Ret = rt.NewStateObject(rt.Proto(P_ARRAY_ITERATOR), STATE_ARRAY_ITERATOR, [o, JsValue.Int(0), JsValue.Raw(3)]);
                    return true;
                }
            case 2: // ArrayIterator.prototype.next
                {
                    JsValue it = rt.This(a);
                    if (!rt.IsState(it, STATE_ARRAY_ITERATOR)) return rt.TypeError("Not an Array Iterator");
                    JsValue arr = rt.Hidden(it, 1);
                    if (arr.IsUndefined) { rt.Ret = rt.IterResult(JsValue.Undefined, true); return true; }
                    uint idx = (uint)rt.Hidden(it, 2).AsInt;
                    if (!rt.LengthOf(arr, out ulong len)) return false;
                    if (idx >= len)
                    {
                        rt.SetHidden(it, 1, JsValue.Undefined);
                        rt.Ret = rt.IterResult(JsValue.Undefined, true);
                        return true;
                    }
                    rt.SetHidden(it, 2, JsValue.UInt(idx + 1));
                    JsValue val = rt.VmGet(arr, JsKey.Index(idx));
                    if (val.IsEmpty) return false;
                    rt.Ret = rt.IterResult(val, false);
                    return true;
                }
            case 3: // [Symbol.iterator] returning this
                rt.Ret = rt.This(a);
                return true;
            case 4: // Function.prototype.call
                {
                    JsValue fn = rt.This(a);
                    JsValue thisArg = rt.Arg(a, 0);
                    int n = argc > 0 ? (int)argc - 1 : 0;
                    JsValue[] args = n == 0 ? Array.Empty<JsValue>() : rt.Stack.Items.AsSpan((int)(baseReg + 1), n).ToArray();
                    JsValue res = rt.VmCall(fn, thisArg, args);
                    if (res.IsEmpty) return false;
                    rt.Ret = res;
                    return true;
                }
            case 5: // Function.prototype.apply
                {
                    JsValue fn = rt.This(a);
                    JsValue thisArg = rt.Arg(a, 0);
                    JsValue list = rt.Arg(a, 1);
                    ArenaVec<JsValue> args = ArenaVec<JsValue>.Empty;
                    if (!list.IsNullish)
                    {
                        if (!list.IsObject) return rt.TypeError("CreateListFromArrayLike called on non-object");
                        if (!rt.Elements(list, out args)) return false;
                    }
                    JsValue res = rt.VmCall(fn, thisArg, args.AsReadOnlySpan());
                    if (res.IsEmpty) return false;
                    rt.Ret = res;
                    return true;
                }
            case 6: // Function constructor
                {
                    JsValue f = rt.VmDynamicFunction(P_FUNCTION, a);
                    if (f.IsEmpty) return false;
                    rt.Ret = f;
                    return true;
                }
            case 7: // Promise.prototype.then
                {
                    JsValue p = rt.This(a);
                    JsValue child = rt.VmNewPromise();
                    rt.VmReactPromise(p, rt.Arg(a, 0), rt.Arg(a, 1), child);
                    rt.Ret = child;
                    return true;
                }
            case 8: // Promise constructor
                return rt.TypeError("Minimal test Promise ctor");
            case 9: // Promise.resolve
                {
                    JsValue p = rt.VmPromiseOf(rt.Arg(a, 0));
                    if (p.IsEmpty) return false;
                    rt.Ret = p;
                    return true;
                }
            case 10: // Promise.reject
                {
                    JsValue p = rt.VmNewPromise();
                    rt.VmRejectPromise(p, rt.Arg(a, 0));
                    rt.Ret = p;
                    return true;
                }
            default:
                rt.Ret = JsValue.Undefined;
                return true;
        }
    }

    // -- 1. Arithmetic, Bitwise, Comparisons, Strings, BigInt -------------------------------------

    [Fact]
    public void ArithmeticBitwiseAndComparisons()
    {
        var rt = CreateRuntime();
        Assert.Equal(42, rt.Evaluate("6 * 7").AsInt);
        Assert.Equal(1024, rt.Evaluate("2 ** 10").AsInt);
        Assert.Equal(2.5, rt.Evaluate("5 / 2").AsNum);
        Assert.Equal(1, rt.Evaluate("7 % 3").AsInt);
        Assert.Equal(12, rt.Evaluate("(3 << 2) | (8 >> 1) ^ 4").AsInt);
        Assert.Equal(2147483647, rt.Evaluate("-1 >>> 1").AsInt);
        Assert.Equal(JsValue.True, rt.Evaluate("1 == '1' && 1 !== '1' && null == undefined && null !== undefined"));
        Assert.Equal("hello world 42", rt.ToUtf8(rt.Evaluate("`hello ${'world'} ${40 + 2}`")));
        Assert.Equal("300000000000000000000", rt.ToUtf8(rt.Evaluate("(100000000000000000000n + 200000000000000000000n) + ''")));
    }

    // -- 2. Counted Loops (LOOP_LT, STEP_LOCAL, JFCMP), While, Do-While, Labels -------------------

    [Fact]
    public void CountedLoopsAndLabels()
    {
        var rt = CreateRuntime();
        JsValue sum = rt.Evaluate(@"
            function sumTo(n) {
                let s = 0;
                for (let i = 0; i < n; i++) {
                    s += i;
                }
                return s;
            }
            sumTo(1000);
        ");
        Assert.Equal(499500, sum.AsInt);

        JsValue labeled = rt.Evaluate(@"
            let total = 0;
            outer: for (let i = 0; i < 5; i++) {
                let j = 0;
                while (j < 5) {
                    j++;
                    if (j === 3) continue outer;
                    if (i === 3 && j === 2) break outer;
                    total++;
                }
            }
            total;
        ");
        Assert.Equal(7, labeled.AsInt);

        JsValue dowhile = rt.Evaluate(@"
            let k = 0, acc = 1;
            do { acc *= 2; k++; } while (k < 6);
            acc;
        ");
        Assert.Equal(64, dowhile.AsInt);
    }

    // -- 3. Recursive Functions & Scalar Side-Stream VM (fib(25)) ---------------------------------

    [Fact]
    public void FibonacciExercisesScalarRun()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            function fib(n) {
                if (n < 2) return n;
                return fib(n - 1) + fib(n - 2);
            }
            fib(25);
        ");
        Assert.Equal(75025, res.AsInt);

        // Verify scalar_copy compiled a scalar side-stream for fib
        bool hasScalar = false;
        for (int i = 0; i < rt.Funcs.Count; i++)
        {
            if (rt.Funcs.Items[i].Scalar != 0) { hasScalar = true; break; }
        }
        Assert.True(hasScalar, "Expected fib(n) to compile a scalar side-stream");
    }

    // -- 4. Closures, SCOPED/SET_SCOPED, Per-Iteration Let Bindings, TDZ, TOP NameIC --------------

    [Fact]
    public void ClosuresLexicalScopesAndTdz()
    {
        var rt = CreateRuntime();
        JsValue counter = rt.Evaluate(@"
            function makeCounter(start) {
                let n = start;
                return {
                    inc(d) { n += d; return n; },
                    get() { return n; }
                };
            }
            const c = makeCounter(10);
            c.inc(5);
            c.inc(7);
            c.get();
        ");
        Assert.Equal(22, counter.AsInt);

        // Per-iteration `let` closure capture (REENV / CopyScope)
        JsValue loopClosures = rt.Evaluate(@"
            let fns = [];
            for (let i = 0; i < 5; i++) {
                fns[i] = () => i * i;
            }
            fns[0]() + fns[1]() + fns[2]() + fns[3]() + fns[4]();
        ");
        Assert.Equal(30, loopClosures.AsInt);

        // TDZ throws ReferenceError
        var tdzEx = Assert.Throws<JsException>(() => rt.Evaluate("function f() { return x; let x = 1; } f();"));
        Assert.Contains("initialization", tdzEx.Message);

        // Const assignment throws TypeError
        var constEx = Assert.Throws<JsException>(() => rt.Evaluate("const c2 = 1; c2 = 2;"));
        Assert.Contains("constant", constEx.Message);

        // TOP / SET_TOP NameIC repeated global reads & writes
        JsValue topRes = rt.Evaluate(@"
            var g = 0;
            function bump() { g = g + 1; return g; }
            for (let i = 0; i < 100; i++) bump();
            g;
        ");
        Assert.Equal(100, topRes.AsInt);
    }

    // -- 5. Objects, RECORD, Monomorphic/Polymorphic ICs, Prototype Watching, Getters/Setters -----

    [Fact]
    public void ObjectsInlineCachesPrototypeInvalidationAndAccessors()
    {
        var rt = CreateRuntime();
        // Monomorphic & polymorphic GET/PUT, RECORD literals, INVOKE method fusion
        JsValue icRes = rt.Evaluate(@"
            function readX(o) { return o.x; }
            let a = { x: 1, y: 2 };
            let b = { y: 10, x: 20 };
            let c = { z: 1, y: 2, x: 30 };
            let d = { w: 0, x: 40 };
            let sum = 0;
            for (let i = 0; i < 10; i++) {
                sum += readX(a) + readX(b) + readX(c) + readX(d);
            }
            sum;
        ");
        Assert.Equal(910, icRes.AsInt);

        // Prototype chain watching & Epoch invalidation
        JsValue protoRes = rt.Evaluate(@"
            function P() {}
            P.prototype.val = 10;
            function getVal(o) { return o.val; }
            let inst = new P();
            let first = getVal(inst) + getVal(inst);
            P.prototype.val = 25;
            let second = getVal(inst);
            delete P.prototype.val;
            let third = getVal(inst) === undefined ? 100 : 0;
            first + second + third;
        ");
        Assert.Equal(145, protoRes.AsInt);

        // Getters, setters, InlineExpr projection, optional chaining, logical assignments
        JsValue accRes = rt.Evaluate(@"
            let box = {
                _v: 5,
                get v() { return this._v; },
                set v(x) { this._v = x * 2; }
            };
            let r1 = box.v + box.v;
            box.v = 11;
            let r2 = box.v;
            let opt = null;
            let r3 = (opt?.a?.b ?? 7);
            let flags = { a: 0, b: null };
            flags.a ||= 3;
            flags.b ??= 4;
            r1 + r2 + r3 + flags.a + flags.b;
        ");
        Assert.Equal(46, accRes.AsInt);
    }

    // -- 6. Arrays, Dense INDEX/SETINDEX, for-in (ENUM_NEXT+INDEX), switch Hash Table -------------

    [Fact]
    public void ArraysForInAndSwitchHashTable()
    {
        var rt = CreateRuntime();
        JsValue arrRes = rt.Evaluate(@"
            let a = [1, 2, 3, 4, 5];
            let s = 0;
            for (let i = 0; i < a.length; i++) {
                a[i] = a[i] * 3;
                s += a[i];
            }
            s;
        ");
        Assert.Equal(45, arrRes.AsInt);

        // for-in exercising ENUM_NEXT + INDEX fusion
        JsValue forInRes = rt.Evaluate(@"
            let obj = { a: 10, b: 20, c: 30, d: 40 };
            let total = 0;
            for (let k in obj) {
                total += obj[k];
            }
            total;
        ");
        Assert.Equal(100, forInRes.AsInt);

        // switch with >= 4 constant cases (triggers SWITCH hash table!) + default + fallthrough
        JsValue switchRes = rt.Evaluate(@"
            function classify(x) {
                switch (x) {
                    case 1: return 10;
                    case 2: return 20;
                    case 3:
                    case 4: return 34;
                    case 'five': return 50;
                    case 6: return 60;
                    default: return -1;
                }
            }
            classify(1) + classify(2) + classify(3) + classify(4) + classify('five') + classify(6) + classify(99);
        ");
        Assert.Equal(10 + 20 + 34 + 34 + 50 + 60 - 1, switchRes.AsInt);
    }

    // -- 7. Try / Catch / Finally & Zero-CLR-Exception Unwinding Performance ----------------------

    [Fact]
    public void TryCatchFinallyAndHighVolumeUnwinding()
    {
        var rt = CreateRuntime();
        JsValue flow = rt.Evaluate(@"
            let log = '';
            function testFinally() {
                try {
                    log += 'a';
                    throw 123;
                } catch (e) {
                    log += 'b' + e;
                    return 99;
                } finally {
                    log += 'c';
                }
            }
            let r = testFinally();
            log + ':' + r;
        ");
        Assert.Equal("ab123c:99", rt.ToUtf8(flow));

        // 40,000-iteration throw/catch loop verifying zero-CLR-exception unwinding speed
        var sw = Stopwatch.StartNew();
        JsValue catchCount = rt.Evaluate(@"
            function inner(i) { throw i; }
            function run() {
                let sum = 0;
                for (let i = 0; i < 40000; i++) {
                    try {
                        inner(i);
                    } catch (e) {
                        sum += e;
                    }
                }
                return sum;
            }
            run();
        ");
        sw.Stop();
        Assert.Equal(799980000.0, catchCount.AsNum);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Zero-CLR-exception unwinding took too long: {sw.ElapsedMilliseconds}ms");
    }

    // -- 8. Classes, extends, super(), super.prop, Private Members, Static Blocks, Auto-Accessors -

    [Fact]
    public void ClassesInheritanceSuperPrivateAndStaticBlocks()
    {
        var rt = CreateRuntime();
        JsValue clsRes = rt.Evaluate(@"
            class Animal {
                #secret = 100;
                static count = 0;
                static {
                    this.count = 1;
                }
                constructor(name) {
                    this.name = name;
                    Animal.count++;
                }
                speak() { return this.name + ':' + this.#secret; }
                hasSecret(o) { return #secret in o; }
                #double(v) { return v * 2; }
                callPrivate(v) { return this.#double(v); }
            }
            class Dog extends Animal {
                accessor energy = 5;
                constructor(name, bark) {
                    super(name);
                    this.bark = bark;
                }
                speak() {
                    return super.speak() + '!' + this.bark;
                }
            }
            let d = new Dog('Rex', 'woof');
            let e1 = d.energy;
            d.energy = 12;
            let e2 = d.energy;
            d.speak() + '|' + d.hasSecret(d) + '|' + d.hasSecret({}) + '|' + d.callPrivate(7) + '|' + Animal.count + '|' + e1 + '|' + e2;
        ");
        Assert.Equal("Rex:100!woof|true|false|14|2|5|12", rt.ToUtf8(clsRes));

        // Private member missing throws TypeError
        Assert.Throws<JsException>(() => rt.Evaluate(@"
            class A { #x = 1; read(o) { return o.#x; } }
            new A().read({});
        "));

        // Derived constructor without super() throws ReferenceError
        Assert.Throws<JsException>(() => rt.Evaluate(@"
            class Base {}
            class Sub extends Base { constructor() {} }
            new Sub();
        "));
    }

    // -- 9. Generators (function*, yield, next/return/throw, yield*) ------------------------------

    [Fact]
    public void GeneratorsYieldAndYieldStar()
    {
        var rt = CreateRuntime();
        JsValue genRes = rt.Evaluate(@"
            function* inner() {
                yield 10;
                yield 20;
                return 30;
            }
            function* outer() {
                let a = yield 1;
                let b = yield* inner();
                let c = yield a + b;
                return c;
            }
            let g = outer();
            let r1 = g.next();
            let r2 = g.next(5);
            let r3 = g.next();
            let r4 = g.next();
            let r5 = g.next(99);
            r1.value + ',' + r2.value + ',' + r3.value + ',' + r4.value + ',' + r5.value + ',' + r5.done;
        ");
        Assert.Equal("1,10,20,35,99,true", rt.ToUtf8(genRes));

        // Generator throw & return
        JsValue genCtrl = rt.Evaluate(@"
            function* gen2() {
                try {
                    yield 'a';
                    yield 'b';
                } catch (e) {
                    yield 'caught:' + e;
                } finally {
                    log += 'fin';
                }
            }
            var log = '';
            let g2 = gen2();
            let x = g2.next().value;
            let y = g2.throw('boom').value;
            let z = g2.return('done');
            x + '|' + y + '|' + z.value + '|' + z.done + '|' + log;
        ");
        Assert.Equal("a|caught:boom|done|true|fin", rt.ToUtf8(genCtrl));
    }

    // -- 10. Async Functions, Await, and Async Generators -----------------------------------------

    [Fact]
    public void AsyncAwaitAndAsyncGenerators()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            var out = 0;
            async function compute(x) {
                let a = await x;
                let b = await Promise.resolve(a + 10);
                let c = 0;
                try {
                    await Promise.reject(7);
                } catch (e) {
                    c = e;
                }
                return b + c;
            }
            compute(25).then(v => { out = v; });
            out;
        ");
        // Evaluate drains microtask jobs after EvalScript completes!
        JsValue finalOut = rt.Evaluate("out;");
        Assert.Equal(42, finalOut.AsInt);

        JsValue asyncGenOut = rt.Evaluate(@"
            var sum = 0;
            async function* agen() {
                yield await Promise.resolve(10);
                yield await Promise.resolve(20);
                yield 12;
            }
            async function consume() {
                for await (let v of agen()) {
                    sum += v;
                }
            }
            consume();
        ");
        Assert.Equal(42, rt.Evaluate("sum;").AsInt);
    }

    // -- 11. Explicit Resource Management (`using`) -----------------------------------------------

    [Fact]
    public void ExplicitResourceManagementUsing()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            let order = '';
            function makeRes(name) {
                return { [Symbol.dispose]() { order += name; } };
            }
            {
                using a = makeRes('A');
                using b = makeRes('B');
                order += 'body:';
            }
            order;
        ");
        Assert.Equal("body:BA", rt.ToUtf8(res));
    }

    // -- 12. Destructuring, Rest/Spread, Default Params, Mapped & Unmapped Arguments --------------

    [Fact]
    public void DestructuringRestSpreadAndArguments()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            let [a, , b = 99, ...rest] = [1, 2, undefined, 4, 5];
            let { x, y: z = 10, ...objRest } = { x: 3, k: 7, m: 8 };
            let merged = [...[a, b], ...rest];
            let copy = { x, ...objRest };
            function sumAll(first, ...others) {
                let s = first;
                for (let v of others) s += v;
                return s;
            }
            sumAll(...merged) + z + copy.k + copy.m;
        ");
        Assert.Equal(1 + 99 + 4 + 5 + 10 + 7 + 8, res.AsInt);

        // Sloppy mapped arguments vs strict unmapped arguments
        JsValue argRes = rt.Evaluate(@"
            function sloppy(a, b) {
                arguments[0] = 42;
                b = 100;
                return a + arguments[1];
            }
            function strictFn(a, b) {
                'use strict';
                arguments[0] = 42;
                b = 100;
                return a + arguments[1];
            }
            sloppy(1, 2) * 1000 + strictFn(1, 2);
        ");
        Assert.Equal(142 * 1000 + 3, argRes.AsInt);
    }

    // -- 13. Direct & Indirect Eval, Dynamic Function Constructor ---------------------------------

    [Fact]
    public void DirectAndIndirectEvalAndDynamicFunction()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            var gv = 100;
            function testDirect() {
                let local = 17;
                let r1 = eval('local + 5');
                eval('var leaked = 20;');
                return r1 + leaked;
            }
            function testIndirect() {
                let gv = 1;
                return (0, eval)('gv');
            }
            function testStrictEval() {
                'use strict';
                eval('var hidden = 5;');
                return typeof hidden;
            }
            const add = new Function('a', 'b', 'return a + b;');
            testDirect() + testIndirect() + add(3, 4) + ':' + testStrictEval();
        ");
        Assert.Equal("149:undefined", rt.ToUtf8(res));
    }

    // -- 14. Strict Tail Calls --------------------------------------------------------------------

    [Fact]
    public void StrictTailCallOptimization()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            'use strict';
            function countdown(n, acc) {
                if (n === 0) return acc;
                return countdown(n - 1, acc + 1);
            }
            countdown(25000, 0);
        ");
        Assert.Equal(25000, res.AsInt);
    }

    // -- 15. Aggressive Lazy Parsing, Lazy Reparse Compilation, & HF_LAZY Closure Properties ------

    [Fact]
    public void LazyParsingReparseAndLazyFunctionProperties()
    {
        var rt = CreateRuntime();
        // Make body > 120 bytes so parser skips it lazily (KEEP_BELOW = 120)
        string padding = string.Concat(Enumerable.Range(0, 12).Select(i => $"let _pad{i} = {i} + 2; "));
        string src = $@"
            function bigLazy(a, b, c) {{
                {padding}
                return a * 100 + b * 10 + c;
            }}
            bigLazy.name + ':' + bigLazy.length + ':' + bigLazy(1, 2, 3);
        ";
        JsValue res = rt.Evaluate(src);
        Assert.Equal("bigLazy:3:123", rt.ToUtf8(res));
    }

    // -- 16. ForwardCall (.call / .apply), InlineExpr, NumericLeaf, With, Finally Control Flow ---

    [Fact]
    public void ForwardCallInlineExprAndControlFlow()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            function add3(a, b, c) { return this.base + a + b + c; }
            let ctx = { base: 100 };
            let r1 = add3.call(ctx, 1, 2, 3);
            let r2 = add3.apply(ctx, [10, 20, 30]);

            // InlineExpr projection (getter/field/closure/index)
            let p = { x: 7, arr: [11, 22, 33] };
            function getX() { return this.x; }
            function getArr(i) { return this.arr[i]; }
            let r3 = getX.call(p) + getX.call(p) + getArr.call(p, 1) + getArr.call(p, 2);

            // NumericLeaf callback
            const mul2 = (a, b) => a * b;
            let r4 = mul2(6, 7);

            // with statement
            let scopeObj = { k: 55 };
            let r5 = 0;
            with (scopeObj) { r5 = k; }

            // try / finally with break inside loop
            let finLog = '';
            for (let i = 0; i < 3; i++) {
                try {
                    finLog += i;
                    if (i === 1) break;
                } finally {
                    finLog += 'F';
                }
            }
            r1 + ':' + r2 + ':' + r3 + ':' + r4 + ':' + r5 + ':' + finLog;
        ");
        Assert.Equal("106:160:69:42:55:0F1F", rt.ToUtf8(res));
    }

    // -- 17. Derived Class Arrow super() & Private Accessors --------------------------------------

    [Fact]
    public void DerivedClassArrowSuperAndPrivateAccessors()
    {
        var rt = CreateRuntime();
        JsValue res = rt.Evaluate(@"
            class Base {
                constructor(v) { this.v = v; }
            }
            class Child extends Base {
                #val = 0;
                get #x() { return this.#val + 1; }
                set #x(n) { this.#val = n * 10; }
                constructor(v) {
                    const init = () => super(v);
                    init();
                    this.#x = 4;
                }
                read() { return this.v + this.#x; }
            }
            new Child(100).read();
        ");
        Assert.Equal(141, res.AsInt);
    }
}
