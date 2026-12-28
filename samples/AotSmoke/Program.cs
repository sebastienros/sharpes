// Copyright (c) Sébastien Ros. Licensed under the MIT license.

using SharpES;

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "ok  " : "FAIL")} {name}");
    if (!condition)
    {
        failures++;
    }
}

using (var interp = new JsRuntime(new RuntimeOptions { EnableJit = false }))
{
    JsValue res = interp.Evaluate("""
        class Counter {
            #n = 0;
            inc(by = 1) { this.#n += by; return this.#n; }
        }
        const c = new Counter();
        c.inc(10) + c.inc(32);
        """);
    Check(!res.IsEmpty && res.AsInt == 52, "interpreter: class + private field");

    JsValue re = interp.Evaluate("'hello 2026 world 11'.replace(/\\d+/g, m => '[' + m + ']')");
    Check(!re.IsEmpty && interp.ToClrString(re) == "hello [2026] world [11]", "interpreter: RegExp replace (Regine)");

    JsValue col = interp.Evaluate("""
        const m = new Map([['a', 1], ['b', 2]]);
        const ta = new Int32Array([3, 4, 5]);
        let total = 0;
        for (const v of m.values()) total += v;
        for (const v of ta) total += v;
        total;
        """);
    Check(!col.IsEmpty && col.AsInt == 15, "interpreter: Map + Int32Array + iterators");

    JsValue json = interp.Evaluate("const o = JSON.parse('{\"k\":[1,2,3]}'); o.k.reduce((a, b) => a + b, 0);");
    Check(!json.IsEmpty && json.AsInt == 6, "interpreter: JSON.parse + reduce");
}

using (var jit = new JsRuntime(new RuntimeOptions { EnableJit = true }))
{
    JsValue fib = jit.Evaluate("function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } fib(22);");
    Check(!fib.IsEmpty && fib.AsInt == 17711, "jit: recursive fib(22)");

    JsValue osr = jit.Evaluate("let s = 0; for (let i = 0; i < 50000; i++) s += (i & 7); s;");
    Check(!osr.IsEmpty && osr.AsNum == 175000.0, "jit: OSR hot loop");
}

Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} check(s) failed");
return failures == 0 ? 0 : 1;
