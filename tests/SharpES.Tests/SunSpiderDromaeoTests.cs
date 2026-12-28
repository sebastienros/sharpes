using Xunit;

namespace SharpES.Tests;

/// <summary>
/// Verification suite running all 26 SunSpider and 12 Dromaeo JavaScript benchmark scripts
/// cleanly in SharpES without throwing.
/// </summary>
public class SunSpiderDromaeoTests
{
    private const string DromaeoPreamble = """
        var startTest = function () { };
        var test = function (name, fn) { fn(); };
        var endTest = function () { };
        var prep = function (fn) { fn(); };
        """;

    private static readonly string SunSpiderDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "benchmarks", "SharpES.Benchmarks", "SunSpider"));

    private static readonly string DromaeoDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "benchmarks", "SharpES.Benchmarks", "Dromaeo"));

    public static IEnumerable<object[]> SunSpiderScripts()
    {
        foreach (string file in Directory.GetFiles(SunSpiderDir, "*.js").OrderBy(f => f, StringComparer.Ordinal))
            yield return [Path.GetFileNameWithoutExtension(file)];
    }

    public static IEnumerable<object[]> DromaeoScripts()
    {
        foreach (string file in Directory.GetFiles(DromaeoDir, "*.js").OrderBy(f => f, StringComparer.Ordinal))
            yield return [Path.GetFileNameWithoutExtension(file)];
    }

    private static JsRuntime CreateRuntime(bool withDromaeoPreamble)
    {
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = false });
        uint mod = rt.AddMod(new NativeMod(static (r, id, baseReg, argc) =>
        {
            r.Ret = JsValue.Undefined;
            return true;
        }));
        rt.DefineGlobal("log", rt.NewNative(mod, 0, "log", 1));
        rt.DefineGlobal("assert", rt.NewNative(mod, 1, "assert", 1));

        if (withDromaeoPreamble)
            rt.Evaluate(DromaeoPreamble, "<dromaeo-preamble>");

        return rt;
    }

    [Fact]
    public void SuitesContainExpectedScriptCounts()
    {
        Assert.Equal(26, Directory.GetFiles(SunSpiderDir, "*.js").Length);
        Assert.Equal(12, Directory.GetFiles(DromaeoDir, "*.js").Length);
    }

    [Theory]
    [MemberData(nameof(SunSpiderScripts))]
    public void SunSpider_RunsCleanly(string scriptName)
    {
        string code = File.ReadAllText(Path.Combine(SunSpiderDir, scriptName + ".js"));
        using var rt = CreateRuntime(withDromaeoPreamble: false);
        rt.Evaluate(code, scriptName + ".js");
    }

    [Theory]
    [MemberData(nameof(DromaeoScripts))]
    public void Dromaeo_RunsCleanly(string scriptName)
    {
        string code = File.ReadAllText(Path.Combine(DromaeoDir, scriptName + ".js"));
        using var rt = CreateRuntime(withDromaeoPreamble: true);
        rt.Evaluate(code, scriptName + ".js");
    }
}
