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

    [GlobalSetup(Targets = [nameof(Jint), nameof(V8), nameof(SharpES), nameof(SharpES_NoJit)])]
    public void Setup() => _code = SuiteRegistry.GetSunSpider(FileName);

    [GlobalSetup(Target = nameof(V8_NoJit))]
    public void SetupV8NoJit()
    {
        SuiteRegistry.EnableV8NoJit();
        _code = SuiteRegistry.GetSunSpider(FileName);
    }

    [Benchmark(Baseline = true)]
    public void Jint()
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

    [Benchmark(Description = "V8 (no JIT)")]
    public void V8_NoJit()
    {
        using var engine = SuiteRegistry.CreateV8Engine(withDromaeoPreamble: false);
        engine.Execute(_code);
    }

    [Benchmark]
    public void SharpES()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(withDromaeoPreamble: false, enableJit: true);
        rt.Evaluate(_code, FileName);
    }

    [Benchmark(Description = "SharpES (no JIT)")]
    public void SharpES_NoJit()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(withDromaeoPreamble: false, enableJit: false);
        rt.Evaluate(_code, FileName);
    }
}
