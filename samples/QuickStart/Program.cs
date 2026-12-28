// Copyright (c) Sébastien Ros. Licensed under the MIT license.

// The consumer sample: exercises SharpES with both the optional MicroJit tiered JIT and the pure interpreter,
// run against the project or, with -p:SharpESPackageVersion=<version>, against the packed SharpES package.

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

using (var rt = new JsRuntime(new RuntimeOptions { EnableJit = true }))
{
    JsValue fib = rt.Evaluate("function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } fib(20);");
    Check(!fib.IsEmpty && fib.AsInt == 6765, "jit: recursive fib(20)");

    JsValue sum = rt.Evaluate("let s = 0; for (let i = 1; i <= 10000; i++) s += i; s;");
    Check(!sum.IsEmpty && sum.AsNum == 50005000.0, "jit: OSR loop sum");
}

using (var interp = new JsRuntime(new RuntimeOptions { EnableJit = false }))
{
    JsValue arr = interp.Evaluate("[1, 2, 3].map(x => x * 10).join(',')");
    Check(!arr.IsEmpty && interp.ToClrString(arr) == "10,20,30", "interpreter: Array.map + join");

    JsValue re = interp.Evaluate("'foo-123-bar-456'.match(/\\d+/g).join(':')");
    Check(!re.IsEmpty && interp.ToClrString(re) == "123:456", "interpreter: RegExp (Regine)");

    JsValue json = interp.Evaluate("JSON.stringify({ a: 1, b: [true, null, 'ok'] })");
    Check(!json.IsEmpty && interp.ToClrString(json) == "{\"a\":1,\"b\":[true,null,\"ok\"]}", "interpreter: JSON.stringify");
}

Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} check(s) failed");
return failures == 0 ? 0 : 1;
