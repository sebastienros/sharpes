using System.Collections.ObjectModel;
using System.Reflection;
using Jint;
using Microsoft.ClearScript.V8;

namespace SharpES.Benchmarks;

public static class SuiteRegistry
{
    public const string DromaeoPreamble = """
        var startTest = function () { };
        var test = function (name, fn) { fn(); };
        var endTest = function () { };
        var prep = function (fn) { fn(); };
        """;

    private const string V8HarnessGlobals = """
        var log = function () { };
        var assert = function () { };
        """;

    public static readonly string[] SunSpiderNames =
    [
        "3d-cube",
        "3d-morph",
        "3d-raytrace",
        "access-binary-trees",
        "access-fannkuch",
        "access-nbody",
        "access-nsieve",
        "bitops-3bit-bits-in-byte",
        "bitops-bits-in-byte",
        "bitops-bitwise-and",
        "bitops-nsieve-bits",
        "controlflow-recursive",
        "crypto-aes",
        "crypto-md5",
        "crypto-sha1",
        "date-format-tofte",
        "date-format-xparb",
        "math-cordic",
        "math-partial-sums",
        "math-spectral-norm",
        "regexp-dna",
        "string-base64",
        "string-fasta",
        "string-tagcloud",
        "string-unpack-code",
        "string-validate-input"
    ];

    public static readonly string[] DromaeoNames =
    [
        "dromaeo-3d-cube",
        "dromaeo-3d-cube-modern",
        "dromaeo-core-eval",
        "dromaeo-core-eval-modern",
        "dromaeo-object-array",
        "dromaeo-object-array-modern",
        "dromaeo-object-regexp",
        "dromaeo-object-regexp-modern",
        "dromaeo-object-string",
        "dromaeo-object-string-modern",
        "dromaeo-string-base64",
        "dromaeo-string-base64-modern"
    ];

    private static readonly Action<object> NoOpLog = static _ => { };
    private static readonly Action<bool> NoOpAssert = static _ => { };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> SunSpiderSources =
        new(() => LoadSuite("SunSpider", SunSpiderNames, "3d-cube.js"));

    private static readonly Lazy<IReadOnlyDictionary<string, string>> DromaeoSources =
        new(() => LoadSuite("Dromaeo", DromaeoNames, "dromaeo-3d-cube.js"));

    public static IReadOnlyDictionary<string, string> SunSpiderAll => SunSpiderSources.Value;
    public static IReadOnlyDictionary<string, string> DromaeoAll => DromaeoSources.Value;

    public static string GetSunSpider(string name)
    {
        if (SunSpiderSources.Value.TryGetValue(name, out string? source))
            return source;
        throw new KeyNotFoundException($"Unknown SunSpider script '{name}'.");
    }

    public static string GetDromaeo(string name)
    {
        if (DromaeoSources.Value.TryGetValue(name, out string? source))
            return source;
        throw new KeyNotFoundException($"Unknown Dromaeo script '{name}'.");
    }

    public static Engine CreateJintEngine(bool withDromaeoPreamble = false)
    {
        var engine = new Engine()
            .SetValue("log", NoOpLog)
            .SetValue("assert", NoOpAssert);

        if (withDromaeoPreamble)
            engine.Execute(DromaeoPreamble);

        return engine;
    }

    public static void EnableV8NoJit()
    {
        V8Settings.GlobalFlags |= V8GlobalFlags.DisableJITCompilation;
    }

    public static V8ScriptEngine CreateV8Engine(bool withDromaeoPreamble = false)
    {
        // A fresh V8ScriptEngine is a fresh V8 isolate + context; callers must dispose it
        // because the isolate lives on the native heap.
        var engine = new V8ScriptEngine();
        engine.Execute(withDromaeoPreamble ? V8HarnessGlobals + "\n" + DromaeoPreamble : V8HarnessGlobals);
        return engine;
    }

    public static JsRuntime CreateSharpEsRuntime(bool withDromaeoPreamble = false, bool enableJit = true)
    {
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = enableJit });
        InstallHarnessGlobals(rt);
        if (withDromaeoPreamble)
            rt.Evaluate(DromaeoPreamble, "<dromaeo-preamble>");
        return rt;
    }

    public static void InstallHarnessGlobals(JsRuntime rt)
    {
        uint mod = rt.AddMod(new NativeMod(HarnessNoOpDispatch));
        rt.DefineGlobal("log", rt.NewNative(mod, 0, "log", 1));
        rt.DefineGlobal("assert", rt.NewNative(mod, 1, "assert", 1));
    }

    private static bool HarnessNoOpDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        rt.Ret = JsValue.Undefined;
        return true;
    }

    private static IReadOnlyDictionary<string, string> LoadSuite(
        string folderName,
        string[] requiredNames,
        string sentinelFile)
    {
        var dict = new Dictionary<string, string>(requiredNames.Length, StringComparer.Ordinal);
        string? suiteDir = FindSuiteDirectory(folderName, sentinelFile);

        if (suiteDir is not null)
        {
            foreach (string file in Directory.EnumerateFiles(suiteDir, "*.js"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                dict[name] = File.ReadAllText(file);
            }
        }

        // Fallback to embedded resources (important when BenchmarkDotNet runs generated child projects)
        if (dict.Count < requiredNames.Length)
        {
            string marker = $".{folderName}.";
            Assembly asm = typeof(SuiteRegistry).Assembly;
            foreach (string resName in asm.GetManifestResourceNames())
            {
                if (!resName.EndsWith(".js", StringComparison.Ordinal))
                    continue;
                int idx = resName.IndexOf(marker, StringComparison.Ordinal);
                if (idx < 0)
                    continue;
                string fileName = resName[(idx + marker.Length)..];
                string name = fileName[..^3];
                if (dict.ContainsKey(name))
                    continue;
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null)
                    continue;
                using var reader = new StreamReader(stream);
                dict[name] = reader.ReadToEnd();
            }
        }

        foreach (string required in requiredNames)
        {
            if (!dict.ContainsKey(required))
            {
                throw new FileNotFoundException(
                    $"Failed to load {folderName} benchmark script '{required}.js' from disk or embedded resources.");
            }
        }

        return new ReadOnlyDictionary<string, string>(dict);
    }

    private static string? FindSuiteDirectory(string folderName, string sentinelFile)
    {
        string[] roots = [AppContext.BaseDirectory, Environment.CurrentDirectory];
        foreach (string root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;
            var dir = new DirectoryInfo(root);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, folderName);
                if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, sentinelFile)))
                    return direct;

                string nested = Path.Combine(dir.FullName, "benchmarks", "SharpES.Benchmarks", folderName);
                if (Directory.Exists(nested) && File.Exists(Path.Combine(nested, sentinelFile)))
                    return nested;

                dir = dir.Parent;
            }
        }
        return null;
    }
}
