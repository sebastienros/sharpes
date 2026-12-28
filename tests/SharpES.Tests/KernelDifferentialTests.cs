using Jint;
using Xunit;

namespace SharpES.Tests;

/// <summary>
/// Differential correctness suite running all 26 blood-browser JS benchmark kernels
/// on SharpES (both Interpreter and MicroJit modes) and asserting exact result parity with Jint.
/// </summary>
public class KernelDifferentialTests
{
    private static readonly string KernelsDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "benchmarks", "SharpES.Benchmarks", "Kernels"));

    public static IEnumerable<object[]> KernelNames()
    {
        foreach (string file in Directory.GetFiles(KernelsDir, "*.js").OrderBy(f => f, StringComparer.Ordinal))
            yield return [Path.GetFileNameWithoutExtension(file)];
    }

    private static string EvalJint(string code)
    {
        var engine = new Engine();
        var v = engine.Evaluate(code);
        return v.ToString();
    }

    private static string EvalSharpEs(string code, bool enableJit)
    {
        using var rt = new JsRuntime(new RuntimeOptions { EnableJit = enableJit, AllowJitInterpreterFallback = enableJit });
        JsValue res = rt.Evaluate(code);
        Assert.True(rt.ToText(res, out string text), $"Failed to convert result to string: {rt.FormatUncaught(rt.Exc)}");
        return text;
    }

    [Theory]
    [MemberData(nameof(KernelNames))]
    public void Kernel_MatchesJint_Interpreter(string kernelName)
    {
        string code = File.ReadAllText(Path.Combine(KernelsDir, kernelName + ".js"));
        string expected = EvalJint(code);
        string actual = EvalSharpEs(code, enableJit: false);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(KernelNames))]
    public void Kernel_MatchesJint_MicroJit(string kernelName)
    {
        string code = File.ReadAllText(Path.Combine(KernelsDir, kernelName + ".js"));
        string expected = EvalJint(code);
        string actual = EvalSharpEs(code, enableJit: true);
        Assert.Equal(expected, actual);
    }
}
