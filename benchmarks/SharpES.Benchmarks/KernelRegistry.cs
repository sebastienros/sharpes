using System.Collections.ObjectModel;
using System.Reflection;

namespace SharpES.Benchmarks;

public static class KernelRegistry
{
    public static readonly string[] ComputeKernels =
    [
        "fib", "loops", "double", "leaf", "catch", "closure"
    ];

    public static readonly string[] ObjectShapeKernels =
    [
        "mono", "poly", "prototype", "classes", "for-in", "gc"
    ];

    public static readonly string[] ArrayCollectionKernels =
    [
        "dense", "arrays", "sort", "queue", "for-of", "copy-within", "map", "byte-search", "typed-set"
    ];

    public static readonly string[] TextRegExpJsonKernels =
    [
        "strings", "rope", "regex", "json", "bundle"
    ];

    public static readonly string[] AllNames =
    [
        "arrays",
        "bundle",
        "byte-search",
        "catch",
        "classes",
        "closure",
        "copy-within",
        "dense",
        "double",
        "fib",
        "for-in",
        "for-of",
        "gc",
        "json",
        "leaf",
        "loops",
        "map",
        "mono",
        "poly",
        "prototype",
        "queue",
        "regex",
        "rope",
        "sort",
        "strings",
        "typed-set"
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sources = new(LoadAll);

    public static IReadOnlyDictionary<string, string> All => Sources.Value;

    public static string Get(string name)
    {
        if (Sources.Value.TryGetValue(name, out string? source))
            return source;
        throw new KeyNotFoundException($"Unknown JS benchmark kernel '{name}'.");
    }

    private static IReadOnlyDictionary<string, string> LoadAll()
    {
        var dict = new Dictionary<string, string>(AllNames.Length, StringComparer.Ordinal);
        string? kernelsDir = FindKernelsDirectory();

        if (kernelsDir is not null)
        {
            foreach (string file in Directory.EnumerateFiles(kernelsDir, "*.js"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                dict[name] = File.ReadAllText(file);
            }
        }

        // Fallback to embedded resources (important when BenchmarkDotNet runs generated child projects)
        if (dict.Count < AllNames.Length)
        {
            Assembly asm = typeof(KernelRegistry).Assembly;
            foreach (string resName in asm.GetManifestResourceNames())
            {
                if (!resName.EndsWith(".js", StringComparison.Ordinal))
                    continue;
                int marker = resName.IndexOf(".Kernels.", StringComparison.Ordinal);
                if (marker < 0)
                    continue;
                string fileName = resName[(marker + ".Kernels.".Length)..];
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

        foreach (string required in AllNames)
        {
            if (!dict.ContainsKey(required))
            {
                throw new FileNotFoundException(
                    $"Failed to load JS benchmark kernel '{required}.js' from disk or embedded resources.");
            }
        }

        return new ReadOnlyDictionary<string, string>(dict);
    }

    private static string? FindKernelsDirectory()
    {
        string[] roots = [AppContext.BaseDirectory, Environment.CurrentDirectory];
        foreach (string root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;
            var dir = new DirectoryInfo(root);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "Kernels");
                if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, "fib.js")))
                    return direct;

                string nested = Path.Combine(dir.FullName, "benchmarks", "SharpES.Benchmarks", "Kernels");
                if (Directory.Exists(nested) && File.Exists(Path.Combine(nested, "fib.js")))
                    return nested;

                dir = dir.Parent;
            }
        }
        return null;
    }
}
