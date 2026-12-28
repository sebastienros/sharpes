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

    [GlobalSetup(Targets = [nameof(Jint), nameof(V8), nameof(SharpES), nameof(SharpES_NoJit)])]
    public void Setup() => _code = SuiteRegistry.GetDromaeo(FileName);

    [GlobalSetup(Target = nameof(V8_NoJit))]
    public void SetupV8NoJit()
    {
        SuiteRegistry.EnableV8NoJit();
        _code = SuiteRegistry.GetDromaeo(FileName);
    }

    [Benchmark(Baseline = true)]
    public void Jint()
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

    [Benchmark(Description = "V8 (no JIT)")]
    public void V8_NoJit()
    {
        using var engine = SuiteRegistry.CreateV8Engine(withDromaeoPreamble: true);
        engine.Execute(_code);
    }

    [Benchmark]
    public void SharpES()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(withDromaeoPreamble: true, enableJit: true);
        rt.Evaluate(_code, FileName);
    }

    [Benchmark(Description = "SharpES (no JIT)")]
    public void SharpES_NoJit()
    {
        using var rt = SuiteRegistry.CreateSharpEsRuntime(withDromaeoPreamble: true, enableJit: false);
        rt.Evaluate(_code, FileName);
    }
}
