using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace SharpES.Tests;

/// <summary>
/// Comprehensive tests for SharpES's optional, opt-out Tiered MicroJit compiler:
/// opt-out behavior, native compilation &amp; invocation counters across hot functions and OSR loops,
/// and exact ECMAScript deoptimization/bailout semantics.
/// </summary>
public class MicroJitTests
{
    private static readonly string KernelsDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "benchmarks", "SharpES.Benchmarks", "Kernels"));

    private static string ReadKernel(string name) =>
        File.ReadAllText(Path.Combine(KernelsDir, name + ".js"));

    private static string ToText(JsRuntime rt, JsValue v)
    {
        Assert.True(rt.ToText(v, out string text), $"ToText failed: {rt.FormatUncaught(rt.Exc)}");
        return text;
    }

    [Fact]
    public void DisableJit_CompilesNothing_AndMatchesResult()
    {
        using var rt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        Assert.Null(rt.JitTier);

        JsValue res = rt.Evaluate(ReadKernel("loops"));
        Assert.Equal("63716848", ToText(rt, res));
        Assert.Null(rt.JitTier);
    }

    [Fact]
    public void DisableJit_AlsoDisablesRegineJit()
    {
        const string code = """
            let re = /^[a-z]+-[0-9]+$/i;
            let hits = 0;
            for (let i = 0; i < 200; i++) {
                if (re.test(i % 3 ? 'Item-123' : 'Item-60b')) hits++;
            }
            let redos = /(a+)+b/.test('a'.repeat(60));
            hits + ':' + redos;
            """;

        using var noJitRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        Assert.Equal("133:false", ToText(noJitRt, noJitRt.Evaluate(code)));
        var noJitCache = Assert.IsType<SharpES.Builtins.RegExpBuiltins.RegExpCache>(noJitRt.RegExpCacheState);
        Assert.NotEmpty(noJitCache.Programs);
        foreach (var entry in noJitCache.Programs)
        {
            Assert.True(entry.Engine.DisableIlCompilation);
            Assert.True(entry.Engine.DisableMicroJitCompilation);
            Assert.False(entry.Engine.IsTier1Compiled);
            Assert.False(entry.Engine.IsMicroJitCompiled);
        }

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true });
        Assert.Equal("133:false", ToText(jitRt, jitRt.Evaluate(code)));
        var jitCache = Assert.IsType<SharpES.Builtins.RegExpBuiltins.RegExpCache>(jitRt.RegExpCacheState);
        var hotEntry = Assert.Single(jitCache.Programs, e => e.Pattern == "^[a-z]+-[0-9]+$");
        Assert.False(hotEntry.Engine.DisableIlCompilation);
        Assert.False(hotEntry.Engine.DisableMicroJitCompilation);
        Assert.True(hotEntry.Engine.IsTier1Compiled || hotEntry.Engine.IsMicroJitCompiled);
    }

    [Theory]
    [InlineData("fib", "121393", true, false)]
    [InlineData("loops", "63716848", false, true)]
    [InlineData("double", null, false, true)]
    [InlineData("dense", null, false, true)]
    [InlineData("mono", null, false, true)]
    [InlineData("poly", null, false, true)]
    [InlineData("prototype", "300000", false, true)]
    [InlineData("leaf", "1599488", false, true)]
    [InlineData("closure", null, false, true)]
    public void EnableJit_CompilesAndExecutesHotKernels(
        string kernelName,
        string? expectedExact,
        bool expectFunction,
        bool expectLoop)
    {
        string code = ReadKernel(kernelName);
        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string interpResult = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true });
        Assert.NotNull(jitRt.JitTier);
        string jitResult = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(interpResult, jitResult);
        if (expectedExact is not null)
            Assert.Equal(expectedExact, jitResult);

        var tier = jitRt.JitTier!;
        Assert.True(tier.JitCompiledFunctions + tier.JitCompiledLoops > 0,
            $"Expected MicroJit to compile kernel '{kernelName}', got funcs={tier.JitCompiledFunctions}, loops={tier.JitCompiledLoops}");
        Assert.True(tier.JitInvocations > 0,
            $"Expected MicroJit invocations > 0 for kernel '{kernelName}'");

        if (expectFunction)
            Assert.True(tier.JitCompiledFunctions > 0, $"Expected compiled function for '{kernelName}'");
        if (expectLoop)
            Assert.True(tier.JitCompiledLoops > 0, $"Expected compiled OSR loop for '{kernelName}'");
    }

    [Fact]
    public void HotGeneralFunction_CompilesAndExecutesViaTier1A()
    {
        const string code = """
            function compute(o, a, b) {
                let x = o.x + a;
                let y = o.y - b;
                return (x * 3 + y) ^ a;
            }
            let obj = { x: 10, y: 20 };
            let sum = 0;
            for (let i = 0; i < 200; i++) {
                sum += compute(obj, i & 7, i & 3);
            }
            sum;
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledFunctions > 0, "Expected Tier 1A hot function compilation");
        Assert.True(jitRt.JitTier!.JitInvocations > 0);
    }

    [Fact]
    public void Deopt_IntegerOverflowMidLoop_ProducesExactDouble()
    {
        // i * i overflows signed 32-bit integer at i = 46341 (46341^2 = 2,147,488,281 > 2,147,483,647)
        const string code = """
            (function() {
                let s = 0;
                for (let i = 0; i < 50000; i++) {
                    s += i * i;
                }
                return s;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops > 0);
        Assert.True(jitRt.JitTier!.JitBailouts > 0, "Expected int32 overflow bailout");
    }

    [Fact]
    public void Deopt_ScalarRecursiveOverflow_ProducesExactDouble()
    {
        // fib(47) = 2,971,215,073 > int.MaxValue (2,147,483,647)
        const string code = """
            function grow(n) { return n <= 1 ? 1000000 : grow(n - 1) + grow(n - 1); }
            grow(12);
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal("2048000000", expected);
        Assert.Equal(expected, actual);

        // Now exceed int.MaxValue: grow(13) = 4,096,000,000
        const string overflowCode = """
            function grow(n) { return n <= 1 ? 1000000 : grow(n - 1) + grow(n - 1); }
            grow(13);
            """;
        using var interpRt2 = new JsRuntime(new RuntimeOptions { EnableJit = false });
        using var jitRt2 = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true });
        Assert.Equal(ToText(interpRt2, interpRt2.Evaluate(overflowCode)), ToText(jitRt2, jitRt2.Evaluate(overflowCode)));
        Assert.Equal("4096000000", ToText(jitRt2, jitRt2.Evaluate(overflowCode)));
    }

    [Fact]
    public void Deopt_SignedNegativeZero_PreservedAccurately()
    {
        const string code = """
            (function() {
                let r1 = 1;
                let r2 = 1;
                let r3 = 1;
                for (let i = 0; i < 200; i++) {
                    let a = i === 150 ? -1 : 1;
                    let b = i === 150 ? 0 : 2;
                    r1 = a * b;
                    let c = i === 150 ? 0 : 5;
                    r2 = -c;
                    let d = i === 150 ? -4 : 5;
                    r3 = d % 2;
                    if (i === 150) break;
                }
                return [Object.is(r1, -0), Object.is(r2, -0), Object.is(r3, -0)].join(',');
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal("true,true,true", expected);
        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops > 0);
    }

    [Fact]
    public void Deopt_ShapeMutationAndAccessorMidLoop_RunsGetterSetterAccurately()
    {
        const string code = """
            (function() {
                let o = { x: 1 };
                let getterHits = 0;
                let setterSum = 0;
                let total = 0;
                function run(obj) {
                    let s = 0;
                    for (let i = 0; i < 200; i++) {
                        obj.x = i;
                        s += obj.x;
                    }
                    return s;
                }
                // Warm up & compile OSR loop with plain data property
                total += run(o);
                // Mutate shape: turn `x` into an accessor property!
                let backing = 0;
                Object.defineProperty(o, 'x', {
                    get() { getterHits++; return backing * 2; },
                    set(v) { setterSum += v; backing = v; },
                    configurable: true
                });
                // Re-enter the same JIT-compiled loop with mutated shape -> MUST bail out and invoke getter/setter!
                total += run(o);
                return total + '|' + getterHits + '|' + setterSum;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops > 0);
        Assert.True(jitRt.JitTier!.JitBailouts > 0, "Expected shape guard bailout when property became accessor");
    }

    [Fact]
    public void Deopt_PropertyDeletedMidLoop_FallsBackAccurately()
    {
        const string code = """
            (function() {
                let o = { x: 7, y: 3 };
                function readSum(obj) {
                    let s = 0;
                    for (let i = 0; i < 200; i++) {
                        let v = obj.x;
                        s += (v === undefined ? 1 : v);
                    }
                    return s;
                }
                let a = readSum(o);
                delete o.x;
                let b = readSum(o);
                return a + ',' + b;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal("1400,200", expected);
        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitBailouts > 0);
    }

    [Fact]
    public void Deopt_ArrayHoleAndFreezeMidLoop_TriggersDenseGuardBailout()
    {
        const string code = """
            (function() {
                let a = [1, 2, 3, 4];
                function sumAndBump(arr) {
                    let s = 0;
                    for (let i = 0; i < 200; i++) {
                        let k = i & 3;
                        let v = arr[k];
                        if (v !== undefined) {
                            arr[k] = v + 1;
                            s += arr[k];
                        }
                    }
                    return s;
                }
                let r1 = sumAndBump(a);
                // Introduce a hole!
                delete a[2];
                let r2 = sumAndBump(a);
                // Freeze array (sloppy mode writes must become no-ops!)
                a[2] = 10;
                Object.freeze(a);
                let r3 = sumAndBump(a);
                return r1 + '|' + r2 + '|' + r3 + '|' + a.join(',');
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops > 0);
        Assert.True(jitRt.JitTier!.JitBailouts > 0, "Expected dense array hole/freeze guard bailout");
    }

    [Fact]
    public void Deopt_FrozenArrayStrictMode_ThrowsTypeError()
    {
        const string code = """
            "use strict";
            (function() {
                let a = [1, 2, 3, 4];
                function bump(arr) {
                    for (let i = 0; i < 100; i++) {
                        arr[i & 3] = arr[i & 3] + 1;
                    }
                }
                bump(a);
                Object.freeze(a);
                try {
                    bump(a);
                    return "no-error";
                } catch (e) {
                    return e.name;
                }
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal("TypeError", expected);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Timeout_InfiniteLoopInOsr_TrapsWithRangeError()
    {
        // Warm up the OSR compiler outside the tight timeout budget so cold CLR JIT
        // compilation on busy CI runners cannot expire the timeout before OSR kicks in.
        using (var warmup = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 10 }))
        {
            warmup.Evaluate("let x = 0; for (let i = 0; i < 100; i++) { x = (x + 1) & 1023; }");
        }

        using var rt = new JsRuntime(new RuntimeOptions
        {
            EnableJit = true,
            AllowJitInterpreterFallback = true,
            JitThreshold = 10,
            TimeoutMs = 250
        });

        var ex = Assert.Throws<JsException>(() => rt.Evaluate("let x = 0; while (true) { x = (x + 1) & 1023; }"));
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(rt.JitTier!.JitCompiledLoops > 0, "Expected infinite loop to be OSR-compiled before timing out");
    }

    [Fact]
    public void Dispose_IsIdempotent_AndFreesCompiledModules()
    {
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true });
        JsValue res = rt.Evaluate(ReadKernel("fib"));
        Assert.Equal("121393", ToText(rt, res));
        Assert.True(rt.JitTier!.JitCompiledFunctions > 0);

        rt.Dispose();
        rt.Dispose(); // idempotent
        Assert.Null(rt.JitTier);
    }

    [Fact]
    public void CompiledIr_EmitsValidArm64AndX64MachineCode()
    {
        // Verify that ALL actual SharpES JIT-compiled IR modules lower cleanly to BOTH ARM64 and x64 native machine code!
        using var rt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true });
        foreach (string kernel in new[] { "fib", "loops", "double", "dense", "mono", "poly", "prototype", "leaf", "closure" })
        {
            JsValue res = rt.Evaluate(ReadKernel(kernel));
            Assert.False(res.IsEmpty, $"Kernel '{kernel}' failed");
        }
        // Also exercise cooperative ObjPtr string interop (Latin/Wide) and >4-param Tier 1A stack window IR
        JsValue interopRes = rt.Evaluate("""
            function sum6(a, b, c, d, e, f) { return a + b + c + d + e + f; }
            let s = 'abcdef0123456789'.repeat(10);
            let h = 5381;
            for (let i = 0; i < s.length; i++) h = (h * 33 ^ s.charCodeAt(i)) >>> 0;
            let k = 0;
            for (let i = 0; i < 80; i++) k += sum6(i, 1, 2, 3, 4, 5);
            h + k;
            """);
        Assert.False(interopRes.IsEmpty);

        var tier = rt.JitTier!;
        Assert.True(tier.Modules.Count >= 11, $"Expected >= 11 compiled modules, got {tier.Modules.Count}");

        foreach (CompiledModule mod in tier.Modules)
        {
            if (mod.TryGetIrModule(out IrModule? ir) && ir is not null)
            {
                byte[] arm64 = JitCompiler.EmitArm64MachineCode(ir);
                byte[] x64 = JitCompiler.EmitX64MachineCode(ir);
                Assert.True(arm64.Length > 0, "Expected non-empty ARM64 machine code");
                Assert.True(x64.Length > 0, "Expected non-empty x64 machine code");
            }
            else
            {
                // On NativeJit hosts with RetainIr=false, machine code was already emitted natively!
                Assert.True(mod.MachineCodeBytes > 0);
            }
        }
    }

    [Fact]
    public void Osr_ShortTripLoops_DoNotThrash()
    {
        const string code = """
            (function() {
                let total = 0;
                for (let outer = 0; outer < 300; outer++) {
                    // Static short-trip LOOP_LT (4 iterations)
                    for (let i = 0; i < 4; i++) {
                        total += i;
                    }
                    // Dynamic short-trip while loop (3 iterations)
                    let j = 0;
                    while (j < 3) {
                        total += j;
                        j++;
                    }
                }
                return total;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        // Short-trip while loop should be rejected after sampling instead of accumulating hundreds of OSR invocations.
        Assert.True(jitRt.JitTier!.JitInvocations <= 32,
            $"Expected short-trip loops to avoid runaway OSR invocations, got {jitRt.JitTier!.JitInvocations}");
    }

    [Fact]
    public void Osr_ArrayFillLoop_RejectedWithoutBailoutThrash()
    {
        const string code = """
            (function() {
                let a = [];
                for (let i = 0; i < 500; i++) {
                    a[i] = i * 2 + 1;
                }
                let s = 0;
                for (let i = 0; i < a.length; i++) {
                    s += a[i];
                }
                return s;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.Equal(0, jitRt.JitTier!.JitBailouts);
    }

    [Fact]
    public void Tier1A_NumericLeafFunction_SpecializesAndHandlesTypeChange()
    {
        const string code = """
            function A(i, j) {
                return 1 / ((i + j) * (i + j + 1) / 2 + i + 1);
            }
            let sum = 0;
            for (let i = 0; i < 100; i++) {
                sum += A(i, i + 1);
            }
            // Now pass non-int doubles to trigger unboxed parameter guard bailout & boxed recompile!
            for (let i = 0; i < 50; i++) {
                sum += A(i + 0.5, i + 1.5);
            }
            sum.toFixed(6);
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledFunctions >= 1);
        Assert.True(jitRt.JitTier!.JitInvocations > 100);
    }

    [Theory]
    [InlineData(OptimizationLevel.O0)]
    [InlineData(OptimizationLevel.O1)]
    [InlineData(OptimizationLevel.O2)]
    [InlineData(OptimizationLevel.O3)]
    [InlineData(OptimizationLevel.Os)]
    [InlineData(OptimizationLevel.Oz)]
    public void JitOptimization_AllPresets_MatchInterpreterResults(OptimizationLevel level)
    {
        const string code = """
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            function calc(o, x) { return ((o.a + x) * 3 - o.b) ^ x; }
            let o = { a: 7, b: 2 };
            let sum = 0;
            for (let i = 0; i < 500; i++) {
                o.a = (i & 31) + 1;
                sum += calc(o, i & 7);
            }
            let d = 0.25;
            for (let i = 0; i < 2000; i++) d = 3.75 * d * (1 - d);
            fib(18) + ':' + sum + ':' + d.toFixed(10);
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions
        {
            EnableJit = true,
            AllowJitInterpreterFallback = true,
            JitThreshold = 20,
            JitOptimization = OptimizationOptions.FromLevel(level)
        });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.NotEmpty(jitRt.JitTier!.Modules);
        foreach (CompiledModule mod in jitRt.JitTier!.Modules)
        {
            Assert.Equal(level, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);
        }
    }

    [Fact]
    public async Task JitTiering_ExplicitTiering_PromotesHotFunctionAndLoop()
    {
        const string code = """
            function hotFn(a, b) {
                return (a * 3 + b * 5) ^ (a + 17);
            }
            function hotLoop(n) {
                let s = 0;
                for (let i = 0; i < n; i++) {
                    s += (i * 3) & 255;
                }
                return s;
            }
            let total = 0;
            for (let k = 0; k < 200; k++) {
                total += hotFn(k & 31, k & 15);
                total += hotLoop(120);
            }
            total;
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        // Deterministic synchronous tiering O0/O1 -> O2
        using var syncRt = new JsRuntime(new RuntimeOptions
        {
            EnableJit = true,
            AllowJitInterpreterFallback = true,
            JitThreshold = 10,
            JitTiering = TieringOptions.Default with
            {
                HotThreshold = 16,
                BackgroundCompilation = false
            }
        });
        Assert.Equal(expected, ToText(syncRt, syncRt.Evaluate(code)));
        Assert.NotEmpty(syncRt.JitTier!.Modules);
        if (JitCompiler.IsNativeJitSupported)
        {
            Assert.Contains(syncRt.JitTier!.Modules, m => m.GetFunction(new FuncId(0)).CurrentOptimizationLevel == OptimizationLevel.O2);
        }

        // Asynchronous background tiering with WaitForPendingTierUpsAsync
        using var asyncRt = new JsRuntime(new RuntimeOptions
        {
            EnableJit = true,
            AllowJitInterpreterFallback = true,
            JitThreshold = 10,
            JitTiering = TieringOptions.Default with
            {
                InitialTier = ExecutionTier.O1,
                LoopInitialTier = ExecutionTier.O1,
                TargetOptimization = OptimizationOptions.O2 with { BatchSimd = BatchSimdMode.Disabled },
                HotThreshold = 16,
                BackgroundCompilation = true
            }
        });
        Assert.Equal(expected, ToText(asyncRt, asyncRt.Evaluate(code)));
        await asyncRt.JitTier!.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        if (JitCompiler.IsNativeJitSupported)
        {
            Assert.Contains(asyncRt.JitTier!.Modules, m => m.GetFunction(new FuncId(0)).CurrentOptimizationLevel == OptimizationLevel.O2);
        }
    }

    [Fact]
    public async Task DefaultAdaptivePolicy_UsesDirectO2ForScalarAndLongLoops_AndTiersShortLoopsAndFunctions()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        // 1. Self-recursive scalar function compiles directly at O2 on first call
        using (var rt = new JsRuntime(new RuntimeOptions { EnableJit = true }))
        {
            Assert.Equal("6765", ToText(rt, rt.Evaluate("function fib(n) { return n < 2 ? n : fib(n-1) + fib(n-2); } fib(20);")));
            var mod = Assert.Single(rt.JitTier!.Modules);
            Assert.Equal(OptimizationLevel.O2, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);
        }

        // 2. Long single-entry OSR loop (>= 4096 remaining trips) compiles directly at O2 on first entry
        using (var rt = new JsRuntime(new RuntimeOptions { EnableJit = true }))
        {
            Assert.Equal("49995000", ToText(rt, rt.Evaluate("let s = 0; for (let i = 0; i < 10000; i++) s += i; s;")));
            var mod = Assert.Single(rt.JitTier!.Modules);
            Assert.Equal(OptimizationLevel.O2, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);
        }

        // 3. Tier 1A hot function starts at O1 and promotes asynchronously to O2 after HotThreshold calls
        using (var rt = new JsRuntime(new RuntimeOptions { EnableJit = true, JitThreshold = 10 }))
        {
            rt.Evaluate("""
                function addMix(o, a, b) {
                    let x = o.x + a;
                    let y = o.y - b;
                    return (x * 3 + y) ^ a;
                }
                let obj = { x: 10, y: 20 };
                let s = 0;
                for (let i = 0; i < 20; i++) s += addMix(obj, i & 7, i & 3);
                """);

            var mod = Assert.Single(rt.JitTier!.Modules);
            Assert.Equal(OptimizationLevel.O1, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);

            // Cross HotThreshold (64) to trigger background promotion to O2
            rt.Evaluate("for (let i = 0; i < 100; i++) s += addMix(obj, i & 7, i & 3);");

            await rt.JitTier!.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(OptimizationLevel.O2, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);
        }

        // 4. Shorter OSR loop (< 4096 remaining trips) starts at O1 and promotes asynchronously to O2 once hot
        using (var rt = new JsRuntime(new RuntimeOptions { EnableJit = true, JitThreshold = 10 }))
        {
            rt.Evaluate("""
                let log = [], total = 0;
                function runBatch(reps) {
                    for (let k = 0; k < reps; k++) {
                        log.push(k); // keeps outer loop interpreted so inner OSR loop is re-entered each rep
                        let s = 0;
                        for (let i = 0; i < 100; i++) s += (i * 3) & 255;
                        total += s;
                    }
                }
                runBatch(1);
                """);

            var mod = Assert.Single(rt.JitTier!.Modules);
            Assert.Equal(OptimizationLevel.O1, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);

            rt.Evaluate("runBatch(80);");

            await rt.JitTier!.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(OptimizationLevel.O2, mod.GetFunction(new FuncId(0)).CurrentOptimizationLevel);
        }
    }

    [Fact]
    public void Tier1A_ManyParameters_ReadsStackViaCooperativeObjPtr()
    {
        const string code = """
            function mix7(a, b, c, d, e, f, g) {
                return ((a + b * 3 + c * 5) ^ (d + e * 7)) + (f - g);
            }
            function mixObj6(o, a, b, c, d, e) {
                return o.x + a * 2 + b * 3 + c * 5 + d * 7 + e * 11;
            }
            let obj = { x: 42 };
            let sum = 0;
            for (let i = 0; i < 120; i++) {
                sum += mix7(i, i + 1, i + 2, i + 3, i + 4, i + 5, i + 6);
                sum += mixObj6(obj, i & 7, i & 3, i & 15, i & 1, (i >> 1) & 7);
            }
            // Trigger type-change deopt on >4-param Tier 1A function (double args after int specialization)
            for (let i = 0; i < 30; i++) {
                sum += mix7(i + 0.5, 1.5, 2.5, 3, 4, 5.25, 6.75);
            }
            sum.toFixed(4);
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledFunctions >= 2, $"Expected >= 2 compiled >4-param functions, got {jitRt.JitTier!.JitCompiledFunctions}");
        Assert.True(jitRt.JitTier!.JitInvocations > 100);
    }

    [Fact]
    public void StringInterop_CharCodeAtCharAtAndIndexing_Latin1WideRopeAndOutOfBounds()
    {
        const string code = """
            function hashStr(s) {
                let h = 5381;
                for (let i = 0; i < s.length; i++) {
                    h = (h * 33 ^ s.charCodeAt(i)) >>> 0;
                }
                return h;
            }
            function scanDirect(s) {
                let acc = 0;
                let lastCh = '';
                for (let i = 0; i < s.length; i++) {
                    let c = s[i];
                    let c2 = s.charAt(i);
                    if (c !== c2) return -1;
                    acc += s.charCodeAt(i);
                    lastCh = c2;
                }
                return acc + ':' + lastCh + ':' + s.charCodeAt() + ':' + s.charCodeAt(-1) + ':' + s.charCodeAt(s.length) + ':' + s.charAt(-1) + ':' + s.charAt(s.length) + ':' + s[s.length];
            }
            function readPair(s, i) {
                return s.charCodeAt(i) + s.charCodeAt(i + 1);
            }

            let latin = 'The quick brown fox jumps over the lazy dog 0123456789!'.repeat(4);
            let r1 = hashStr(latin);
            let r2 = scanDirect(latin);

            // Warm Tier 1A string function
            let pairSum = 0;
            for (let i = 0; i < 80; i++) pairSum += readPair(latin, i % 100);

            // Now exercise UTF-16 wide strings (Wide.Items starts null before any wide string exists!)
            let wide = 'abc\u20ACdef\u03A9ghi'.repeat(20);
            let r3 = hashStr(wide);
            let r4 = scanDirect(wide);
            let r5 = readPair(wide, 2); // 'c' + '€' (99 + 8364)

            // Unflattened rope string passed directly into compiled loop and Tier 1A function
            let rope = '';
            for (let i = 0; i < 12; i++) rope += 'chunk_' + i + '|';
            let r6 = hashStr(rope);
            let r7 = readPair(rope, 0);

            [r1, r2, pairSum, r3, r4, r5, r6, r7].join(' / ');
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops >= 2, $"Expected compiled string OSR loops, got {jitRt.JitTier!.JitCompiledLoops}");
        Assert.True(jitRt.JitTier!.JitCompiledFunctions >= 1, $"Expected compiled Tier 1A string function, got {jitRt.JitTier!.JitCompiledFunctions}");
    }

    [Fact]
    public void StringInterop_PrototypeMutation_InvalidatesEpochAndDeopts()
    {
        const string code = """
            function sumCodes(s) {
                let total = 0;
                for (let i = 0; i < s.length; i++) {
                    total += s.charCodeAt(i);
                }
                return total;
            }
            function firstCode(s) {
                return s.charCodeAt(0);
            }
            let s = 'abcdefghij'.repeat(10);
            let beforeLoop = sumCodes(s);
            let beforeFn = 0;
            for (let i = 0; i < 60; i++) beforeFn += firstCode(s);

            String.prototype.charCodeAt = function() { return 7; };

            let afterLoop = sumCodes(s);
            let afterFn = firstCode(s);
            beforeLoop + ':' + beforeFn + ':' + afterLoop + ':' + afterFn;
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.EndsWith(":700:7", actual);
    }

    [Fact]
    public void BitwiseToInt32_LargeDoublesAndUnsignedRightShift_ZeroBailout()
    {
        const string code = """
            (function() {
                let s = 'div|0|card wide active|span|0|size-0|p|null|'.repeat(4);
                let total = 0;
                for (let round = 0; round < 20; round++) {
                    let h = 5381;
                    for (let i = 0; i < s.length; i++) {
                        h = (h * 33 ^ s.charCodeAt(i)) >>> 0;
                    }
                    total = (total + h) | 0;
                }
                let mask = 0xffffffff;
                let m = 0;
                for (let i = 0; i < 200; i++) {
                    let d = (i * 10000000.25) - 50000000.75;
                    m = (m + ((d & mask) ^ (~d))) | 0;
                }
                // Edge cases outside [-2^53, 2^53] and NaN/Infinity must match JS ToInt32 via bailout
                let edges = [NaN, Infinity, -Infinity, 1e20, -1e20];
                let eSum = 0;
                for (let i = 0; i < 60; i++) {
                    let v = i < 55 ? i * 1.5 : edges[i - 55];
                    eSum = (eSum + (v | 0)) | 0;
                }
                return total + ':' + m + ':' + eSum;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops >= 2);
    }

    [Fact]
    public void Osr_CooperativeFuelSlicePause_PreservesStackRegisters()
    {
        // Cross the 50,000-iteration deadline cooperative fuel slice boundary on both heap-free (InvokeWithObject)
        // and heap-using (InvokeWithReadOnlyBytesAndObject) OSR loops.
        const string code = """
            (function() {
                let s = 0;
                for (let i = 0; i < 160000; i++) {
                    s = (s + (i & 15)) | 0;
                }
                let arr = [3, 5, 7, 11];
                let h = 0;
                for (let i = 0; i < 160000; i++) {
                    h = (h + arr[i & 3]) | 0;
                }
                return s + ':' + h;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, TimeoutMs = 30_000 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops >= 2);
        Assert.True(jitRt.JitTier!.JitInvocations >= 6, $"Expected cooperative fuel-slice pause & resume invocations >= 6, got {jitRt.JitTier!.JitInvocations}");
        Assert.Equal(0, jitRt.JitTier!.JitBailouts);
    }

    [Fact]
    public void StringInterop_SingleCharStrictEquality_MatchesInterpreterIncludingNonCharCells()
    {
        const string code = """
            (function() {
                let s = 'AbCdEfGhIjKlMnOpQrStUvWxYz'.repeat(8);
                let hits = 0;
                for (let i = 0; i < s.length; i++) {
                    if (s[i] === 'A') hits += 3;
                    if (s.charAt(i) !== 'Z') hits += 1;
                }
                // Mix CHAR_CELLS strings, multi-char strings, and non-strings in a loop comparing === 'A'
                let mixed = ['A', 'B', 'AA', 65, null, undefined, true, 'A'];
                let mHits = 0;
                for (let i = 0; i < 80; i++) {
                    let v = mixed[i & 7];
                    if (v === 'A') mHits++;
                    if (v !== 'B') mHits += 2;
                }
                return hits + ':' + mHits;
            })();
            """;

        using var interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        string expected = ToText(interpRt, interpRt.Evaluate(code));

        using var jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true, AllowJitInterpreterFallback = true, JitThreshold = 20 });
        string actual = ToText(jitRt, jitRt.Evaluate(code));

        Assert.Equal(expected, actual);
        Assert.True(jitRt.JitTier!.JitCompiledLoops >= 1);
    }
}
