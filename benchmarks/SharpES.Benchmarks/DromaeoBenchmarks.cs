using BenchmarkDotNet.Attributes;

namespace SharpES.Benchmarks;

/// <summary>
/// Dromaeo benchmark suite (12 scripts: 6 classic + 6 modern), mirroring <c>Jint.Benchmark.DromaeoBenchmark</c>.
/// Each benchmark invocation runs on a fresh engine/runtime initialized with the Dromaeo harness preamble.
/// </summary>
[MemoryDiagnoser]
public class DromaeoBenchmarks
{
    private string _code = string.Empty;

    public static IEnumerable<string> FileNames => SuiteRegistry.DromaeoNames;

    [ParamsSource(nameof(FileNames))]
    public string FileName { get; set; } = "dromaeo-3d-cube";

    [GlobalSetup]
    public void Setup() => _code = SuiteRegistry.GetDromaeo(FileName);

    [Benchmark(Baseline = true)]
    public void Jint_Baseline()
    {
        var engine = SuiteRegistry.CreateJintEngine(withDromaeoPreamble: true);
        engine.Execute(_code, FileName);
    }

    [Benchmark]
    public void V8()
    {
        using var engine = SuiteRegistry.CreateV8Engine(withDromaeoPreamble: true);
        engine.Execute(_code);
    }

    [Benchmark]
    public void SharpES_Interpreter()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(enableJit: false, withDromaeoPreamble: true);
        rt.Evaluate(_code, FileName);
    }

    [Benchmark]
    public void SharpES_MicroJit()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(enableJit: true, withDromaeoPreamble: true);
        rt.Evaluate(_code, FileName);
    }
}
