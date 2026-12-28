using BenchmarkDotNet.Attributes;
using Jint;
using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;
using JintJsNumber = Jint.Native.JsNumber;
using JintJsValue = Jint.Native.JsValue;

namespace SharpES.Benchmarks;

[MemoryDiagnoser]
public abstract class KernelBenchmarkBase
{
    protected string Code = string.Empty;

    protected void LoadKernel(string name) => Code = KernelRegistry.Get(name);

    [Benchmark(Baseline = true)]
    public int Jint()
    {
        var engine = new Engine();
        JintJsValue val = engine.Evaluate(Code);
        return (int)val.Type;
    }

    [Benchmark]
    public int V8()
    {
        using var engine = new V8ScriptEngine();
        object? val = engine.Evaluate(Code);
        return ToIntToken(val);
    }

    [Benchmark]
    public int SharpES_Interpreter()
    {
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        try
        {
            JsValue val = rt.Evaluate(Code);
            return val.IsInt ? val.AsInt : (int)val.Bits;
        }
        finally
        {
            TryDispose(rt);
        }
    }

    [Benchmark]
    public int SharpES_MicroJit()
    {
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = true });
        try
        {
            JsValue val = rt.Evaluate(Code);
            return val.IsInt ? val.AsInt : (int)val.Bits;
        }
        finally
        {
            TryDispose(rt);
        }
    }

    internal static void TryDispose(object? obj) => (obj as IDisposable)?.Dispose();

    internal static int ToIntToken(object? val) => val switch
    {
        int i => i,
        double d => (int)d,
        bool b => b ? 1 : 0,
        string s => s.Length,
        null => 0,
        _ => 1
    };
}

public class ComputeBenchmarks : KernelBenchmarkBase
{
    [Params("fib", "loops", "double", "leaf", "catch", "closure")]
    public string Kernel { get; set; } = "fib";

    [GlobalSetup]
    public void Setup() => LoadKernel(Kernel);
}

public class ObjectShapeBenchmarks : KernelBenchmarkBase
{
    [Params("mono", "poly", "prototype", "classes", "for-in", "gc")]
    public string Kernel { get; set; } = "mono";

    [GlobalSetup]
    public void Setup() => LoadKernel(Kernel);
}

public class ArrayCollectionBenchmarks : KernelBenchmarkBase
{
    [Params("dense", "arrays", "sort", "queue", "for-of", "copy-within", "map", "byte-search", "typed-set")]
    public string Kernel { get; set; } = "dense";

    [GlobalSetup]
    public void Setup() => LoadKernel(Kernel);
}

public class TextRegExpJsonBenchmarks : KernelBenchmarkBase
{
    [Params("strings", "rope", "regex", "json", "bundle")]
    public string Kernel { get; set; } = "strings";

    [GlobalSetup]
    public void Setup() => LoadKernel(Kernel);
}

public class AllKernelsBenchmark : KernelBenchmarkBase
{
    public static IEnumerable<string> KernelNames => KernelRegistry.AllNames;

    [ParamsSource(nameof(KernelNames))]
    public string Kernel { get; set; } = "fib";

    [GlobalSetup]
    public void Setup() => LoadKernel(Kernel);
}

/// <summary>
/// Measures warm repeated invocation of pre-compiled hot JS functions in a single persistent realm,
/// complementing the cold fresh-realm suites above.
/// </summary>
[MemoryDiagnoser]
public class WarmKernelBenchmarks
{
    private readonly record struct WarmSpec(string Source, string FuncName, int? IntArg);

    private static readonly Dictionary<string, WarmSpec> Specs = new(StringComparer.Ordinal)
    {
        ["fib"] = new(
            "function fib(n) { return n < 2 ? n : fib(n-1) + fib(n-2) }",
            "fib",
            26),
        ["loops"] = new(
            """
            function loops() {
              let s = 0;
              for (let i=0; i<500; i++)
                for (let j=0; j<1000; j++) s += (j ^ i) & 255;
              return s;
            }
            """,
            "loops",
            null),
        ["mono"] = new(
            """
            function mono() {
              let o = {x:0}, s = 0;
              for (let i=0; i<250000; i++) { o.x = i; s += o.x & 31 }
              return s;
            }
            """,
            "mono",
            null),
        ["regex"] = new(
            """
            function regex() {
              let re = /^[a-z]+-[0-9]+$/i, s = 0;
              for (let i=0; i<30000; i++) if (re.test(i%3 ? 'Item-123' : 'Item-60b')) s++;
              return s;
            }
            """,
            "regex",
            null),
        ["json"] = new(
            """
            function json() {
              let a = [];
              for (let i=0; i<3000; i++) a.push({id:i,name:"item"+i,active:i%2===0});
              let s = JSON.stringify(a);
              return s.length + ':' + JSON.parse(s)[2001].name;
            }
            """,
            "json",
            null),
    };

    private Engine _jintEngine = null!;
    private JintJsValue _jintFn = null!;
    private JintJsValue[] _jintArgs = [];

    private V8ScriptEngine _v8Engine = null!;
    private ScriptObject _v8Fn = null!;
    private object[] _v8Args = [];

    private JsRuntime _interpRt = null!;
    private JsValue _interpFn;

    private JsRuntime _jitRt = null!;
    private JsValue _jitFn;

    private JsValue[] _sharpArgs = [];

    [Params("fib", "loops", "mono", "regex", "json")]
    public string Kernel { get; set; } = "fib";

    [GlobalSetup]
    public void Setup()
    {
        WarmSpec spec = Specs[Kernel];

        _jintEngine = new Engine();
        _jintEngine.Execute(spec.Source);
        _jintFn = _jintEngine.GetValue(spec.FuncName);
        _jintArgs = spec.IntArg.HasValue ? [JintJsNumber.Create(spec.IntArg.Value)] : [];

        _v8Engine = new V8ScriptEngine();
        _v8Engine.Execute(spec.Source);
        _v8Fn = (ScriptObject)_v8Engine.Evaluate(spec.FuncName);
        _v8Args = spec.IntArg.HasValue ? [spec.IntArg.Value] : [];

        _sharpArgs = spec.IntArg.HasValue ? [JsValue.Int(spec.IntArg.Value)] : [];

        _interpRt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        _interpRt.Evaluate(spec.Source);
        _interpFn = _interpRt.Get(_interpRt.Global(), _interpRt.Key(spec.FuncName));

        _jitRt = new JsRuntime(new RuntimeOptions { EnableJit = true });
        _jitRt.Evaluate(spec.Source);
        _jitFn = _jitRt.Get(_jitRt.Global(), _jitRt.Key(spec.FuncName));

        // Prime once in setup so compilation/ICs/JIT have initialized cleanly before measurement
        _jintEngine.Call(_jintFn, _jintArgs);
        _v8Fn.InvokeAsFunction(_v8Args);
        _interpRt.InvokeFunction(_interpFn, JsValue.Undefined, _sharpArgs);
        _jitRt.InvokeFunction(_jitFn, JsValue.Undefined, _sharpArgs);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _v8Fn?.Dispose();
        _v8Engine?.Dispose();
        KernelBenchmarkBase.TryDispose(_interpRt);
        KernelBenchmarkBase.TryDispose(_jitRt);
    }

    [Benchmark(Baseline = true)]
    public int Jint()
    {
        JintJsValue val = _jintEngine.Call(_jintFn, _jintArgs);
        return (int)val.Type;
    }

    [Benchmark]
    public int V8()
    {
        object? val = _v8Fn.InvokeAsFunction(_v8Args);
        return KernelBenchmarkBase.ToIntToken(val);
    }

    [Benchmark]
    public int SharpES_Interpreter()
    {
        JsValue val = _interpRt.InvokeFunction(_interpFn, JsValue.Undefined, _sharpArgs);
        return val.IsInt ? val.AsInt : (int)val.Bits;
    }

    [Benchmark]
    public int SharpES_MicroJit()
    {
        JsValue val = _jitRt.InvokeFunction(_jitFn, JsValue.Undefined, _sharpArgs);
        return val.IsInt ? val.AsInt : (int)val.Bits;
    }
}
