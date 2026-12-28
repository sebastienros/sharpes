using BenchmarkDotNet.Attributes;

namespace SharpES.Benchmarks;

/// <summary>
/// SunSpider benchmark suite (26 scripts), mirroring <c>Jint.Benchmark.SunSpiderBenchmark</c>.
/// Each benchmark invocation runs on a fresh engine/runtime instance to avoid cross-op cache
/// and global-binding drift.
/// </summary>
[MemoryDiagnoser]
public class SunSpiderBenchmarks
{
    private string _code = string.Empty;

    public static IEnumerable<string> FileNames => SuiteRegistry.SunSpiderNames;

    [ParamsSource(nameof(FileNames))]
    public string FileName { get; set; } = "3d-cube";

    [GlobalSetup]
    public void Setup() => _code = SuiteRegistry.GetSunSpider(FileName);

    [Benchmark(Baseline = true)]
    public void Jint_Baseline()
    {
        var engine = SuiteRegistry.CreateJintEngine(withDromaeoPreamble: false);
        engine.Execute(_code, FileName);
    }

    [Benchmark]
    public void V8()
    {
        using var engine = SuiteRegistry.CreateV8Engine(withDromaeoPreamble: false);
        engine.Execute(_code);
    }

    [Benchmark]
    public void SharpES_Interpreter()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(enableJit: false, withDromaeoPreamble: false);
        rt.Evaluate(_code, FileName);
    }

    [Benchmark]
    public void SharpES_MicroJit()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(enableJit: true, withDromaeoPreamble: false);
        rt.Evaluate(_code, FileName);
    }
}
