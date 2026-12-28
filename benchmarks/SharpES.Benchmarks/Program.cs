using System.Diagnostics;
using System.Globalization;
using BenchmarkDotNet.Running;
using Jint;
using Jint.Runtime;
using Microsoft.ClearScript.V8;
using JintJsValue = Jint.Native.JsValue;

namespace SharpES.Benchmarks;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            string cmd = args[0];
            string[] filter = args.Length > 1 ? args[1..] : [];

            if (string.Equals(cmd, "--v8-nojit-worker", StringComparison.OrdinalIgnoreCase))
                return RunV8NoJitWorker(filter);

            if (string.Equals(cmd, "--quick", StringComparison.OrdinalIgnoreCase))
                return RunQuick(filter);

            if (string.Equals(cmd, "--quick-sunspider", StringComparison.OrdinalIgnoreCase))
                return RunQuickSuite("SunSpider", "sunspider", SuiteRegistry.SunSpiderNames, SuiteRegistry.GetSunSpider, withDromaeoPreamble: false, filter);

            if (string.Equals(cmd, "--quick-dromaeo", StringComparison.OrdinalIgnoreCase))
                return RunQuickSuite("Dromaeo", "dromaeo", SuiteRegistry.DromaeoNames, SuiteRegistry.GetDromaeo, withDromaeoPreamble: true, filter);

            if (string.Equals(cmd, "--quick-all", StringComparison.OrdinalIgnoreCase))
            {
                int rc1 = RunQuick(filter);
                Console.WriteLine();
                int rc2 = RunQuickSuite("SunSpider", "sunspider", SuiteRegistry.SunSpiderNames, SuiteRegistry.GetSunSpider, withDromaeoPreamble: false, filter);
                Console.WriteLine();
                int rc3 = RunQuickSuite("Dromaeo", "dromaeo", SuiteRegistry.DromaeoNames, SuiteRegistry.GetDromaeo, withDromaeoPreamble: true, filter);
                return rc1 != 0 || rc2 != 0 || rc3 != 0 ? 1 : 0;
            }
        }

        string[] bdnArgs = args.Length > 0 && string.Equals(args[0], "--bdn", StringComparison.OrdinalIgnoreCase)
            ? args[1..]
            : args;

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(bdnArgs);
        return 0;
    }

    private readonly record struct RunStats(
        double MedianMs,
        long MedianAllocBytes,
        string? Result,
        string? Error,
        string? ErrorDetail);

    private const int QuickWarmupRuns = 2;
    private const int QuickTimedRuns = 5;

    private static int RunV8NoJitWorker(string[] args)
    {
        if (args.Length == 0)
            return 1;

        SuiteRegistry.EnableV8NoJit();
        string suite = args[0];
        string[] filter = args.Length > 1 ? args[1..] : [];

        if (string.Equals(suite, "kernels", StringComparison.OrdinalIgnoreCase))
        {
            string[] kernels = FilterNames(KernelRegistry.AllNames, filter);
            foreach (string name in kernels)
            {
                string code = KernelRegistry.Get(name);
                RunStats stats = Measure(QuickWarmupRuns, QuickTimedRuns, () => EvalV8(code));
                WriteWorkerLine(name, stats);
            }
            return 0;
        }

        bool isDromaeo = string.Equals(suite, "dromaeo", StringComparison.OrdinalIgnoreCase);
        string[] allNames = isDromaeo ? SuiteRegistry.DromaeoNames : SuiteRegistry.SunSpiderNames;
        Func<string, string> loader = isDromaeo ? SuiteRegistry.GetDromaeo : SuiteRegistry.GetSunSpider;
        foreach (string name in FilterNames(allNames, filter))
        {
            string code = loader(name);
            RunStats stats = Measure(QuickWarmupRuns, QuickTimedRuns, () => ExecSuiteV8(code, isDromaeo));
            WriteWorkerLine(name, stats);
        }
        return 0;
    }

    private static void WriteWorkerLine(string name, RunStats stats)
    {
        string resB64 = stats.Result is null ? "" : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(stats.Result));
        string errB64 = stats.Error is null ? "" : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(stats.Error));
        Console.WriteLine(string.Join('\t',
            name,
            stats.MedianMs.ToString("R", CultureInfo.InvariantCulture),
            stats.MedianAllocBytes.ToString(CultureInfo.InvariantCulture),
            resB64,
            errB64));
    }

    private static Dictionary<string, RunStats> MeasureV8NoJitInChildProcess(string suite, string[] filter)
    {
        string exe = Environment.ProcessPath!;
        string entryAsm = typeof(Program).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        // When launched via `dotnet SharpES.Benchmarks.dll`, forward the assembly path first.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(entryAsm);

        psi.ArgumentList.Add("--v8-nojit-worker");
        psi.ArgumentList.Add(suite);
        foreach (string f in filter)
            psi.ArgumentList.Add(f);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start V8 (no JIT) worker process.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"V8 (no JIT) worker exited with code {proc.ExitCode}: {stderr}");

        var map = new Dictionary<string, RunStats>(StringComparer.Ordinal);
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length < 5) continue;
            string name = parts[0];
            double ms = double.Parse(parts[1], CultureInfo.InvariantCulture);
            long alloc = long.Parse(parts[2], CultureInfo.InvariantCulture);
            string? res = parts[3].Length == 0 ? null : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
            string? err = parts[4].Length == 0 ? null : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[4]));
            map[name] = new RunStats(ms, alloc, res, err, err);
        }
        return map;
    }

    private static string[] FilterNames(string[] allNames, string[] filter) =>
        filter.Length == 0
            ? allNames
            : allNames.Where(k => filter.Any(f => k.Contains(f, StringComparison.OrdinalIgnoreCase))).ToArray();

    private static int RunQuick(string[] filter)
    {
        string[] kernels = FilterNames(KernelRegistry.AllNames, filter);
        if (kernels.Length == 0)
        {
            Console.Error.WriteLine($"No kernels matched filter: {string.Join(", ", filter)}");
            return 1;
        }

        Dictionary<string, RunStats> v8NoJitMap = MeasureV8NoJitInChildProcess("kernels", filter);

        Console.WriteLine($"# SharpES vs Jint (4.18.2) vs V8 — Quick Benchmark ({kernels.Length} kernels, fresh realm, {QuickWarmupRuns} warmup + {QuickTimedRuns} timed median)");
        Console.WriteLine();
        Console.WriteLine("Speedup ratios are `Baseline / SharpES` (>1.00x = SharpES faster, <1.00x = SharpES slower).");
        Console.WriteLine();
        Console.WriteLine("| Kernel | Jint (ms) | V8 (ms) | V8 (no JIT) (ms) | SharpES (ms) | SharpES (no JIT) (ms) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc | Match |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: |");

        double sumLogVsJint = 0;
        double sumLogVsV8 = 0;
        int ratioCount = 0;
        double totalJintMs = 0;
        double totalV8Ms = 0;
        double totalV8NoJitMs = 0;
        double totalSharpMs = 0;
        double totalSharpNoJitMs = 0;
        long totalJintAlloc = 0;
        long totalSharpAlloc = 0;

        var issues = new List<string>();

        foreach (string name in kernels)
        {
            string code = KernelRegistry.Get(name);

            RunStats jint = Measure(QuickWarmupRuns, QuickTimedRuns, () => EvalJint(code));
            RunStats v8 = Measure(QuickWarmupRuns, QuickTimedRuns, () => EvalV8(code));
            RunStats v8NoJit = v8NoJitMap[name];
            var (sharp, sharpNoJit) = MeasurePair(
                QuickWarmupRuns,
                QuickTimedRuns,
                () => EvalSharpES(code, enableJit: true),
                () => EvalSharpES(code, enableJit: false));

            string match;
            if (jint.Error is not null || v8.Error is not null || v8NoJit.Error is not null || sharp.Error is not null || sharpNoJit.Error is not null)
            {
                match = "ERR";
                if (jint.Error is not null) issues.Add($"- `{name}` Jint error: {jint.Error}");
                if (v8.Error is not null) issues.Add($"- `{name}` V8 error: {v8.Error}");
                if (v8NoJit.Error is not null) issues.Add($"- `{name}` V8 (no JIT) error: {v8NoJit.Error}");
                if (sharp.Error is not null) issues.Add($"- `{name}` SharpES error: {sharp.Error}");
                if (sharpNoJit.Error is not null) issues.Add($"- `{name}` SharpES (no JIT) error: {sharpNoJit.Error}");
            }
            else if (string.Equals(jint.Result, v8.Result, StringComparison.Ordinal) &&
                     string.Equals(jint.Result, v8NoJit.Result, StringComparison.Ordinal) &&
                     string.Equals(jint.Result, sharp.Result, StringComparison.Ordinal) &&
                     string.Equals(jint.Result, sharpNoJit.Result, StringComparison.Ordinal))
            {
                match = "OK";
            }
            else
            {
                match = "MISMATCH";
                issues.Add($"- `{name}` result mismatch: Jint=`{jint.Result}`, V8=`{v8.Result}`, V8(noJIT)=`{v8NoJit.Result}`, SharpES=`{sharp.Result}`, SharpES(noJIT)=`{sharpNoJit.Result}`");
            }

            string vsJintStr = "-";
            string vsV8Str = "-";
            if (match == "OK" && sharp.MedianMs > 0 && jint.MedianMs > 0 && v8.MedianMs > 0)
            {
                double vsJint = jint.MedianMs / sharp.MedianMs;
                double vsV8 = v8.MedianMs / sharp.MedianMs;
                vsJintStr = $"{vsJint.ToString("0.00", CultureInfo.InvariantCulture)}x";
                vsV8Str = $"{vsV8.ToString("0.00", CultureInfo.InvariantCulture)}x";

                sumLogVsJint += Math.Log(vsJint);
                sumLogVsV8 += Math.Log(vsV8);
                ratioCount++;

                totalJintMs += jint.MedianMs;
                totalV8Ms += v8.MedianMs;
                totalV8NoJitMs += v8NoJit.MedianMs;
                totalSharpMs += sharp.MedianMs;
                totalSharpNoJitMs += sharpNoJit.MedianMs;
                totalJintAlloc += jint.MedianAllocBytes;
                totalSharpAlloc += sharp.MedianAllocBytes;
            }

            Console.WriteLine(
                $"| `{name}` | {FormatMs(jint)} | {FormatMs(v8)} | {FormatMs(v8NoJit)} | {FormatMs(sharp)} | {FormatMs(sharpNoJit)} | {vsJintStr} | {vsV8Str} | {FormatBytes(jint)} | {FormatBytes(sharp)} | {match} |");
        }

        if (ratioCount > 0)
        {
            double geoJint = Math.Exp(sumLogVsJint / ratioCount);
            double geoV8 = Math.Exp(sumLogVsV8 / ratioCount);
            double totalVsJint = totalJintMs / totalSharpMs;
            double totalVsV8 = totalV8Ms / totalSharpMs;

            Console.WriteLine(
                $"| **Geomean ({ratioCount})** | - | - | - | - | - | **{geoJint.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{geoV8.ToString("0.00", CultureInfo.InvariantCulture)}x** | - | - | - |");
            Console.WriteLine(
                $"| **Total ({ratioCount})** | **{totalJintMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalV8Ms.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalV8NoJitMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalSharpMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalSharpNoJitMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalVsJint.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{totalVsV8.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{FormatBytesValue(totalJintAlloc)}** | **{FormatBytesValue(totalSharpAlloc)}** | - |");
        }

        if (issues.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("### Verification Issues");
            foreach (string issue in issues)
                Console.WriteLine(issue);
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"All {kernels.Length} kernels produced identical results across Jint, V8, V8 (no JIT), SharpES, and SharpES (no JIT).");
        return 0;
    }

    private static int RunQuickSuite(
        string suiteName,
        string workerSuiteKey,
        string[] allNames,
        Func<string, string> loader,
        bool withDromaeoPreamble,
        string[] filter)
    {
        string[] scripts = FilterNames(allNames, filter);
        if (scripts.Length == 0)
        {
            Console.Error.WriteLine($"No {suiteName} scripts matched filter: {string.Join(", ", filter)}");
            return 1;
        }

        Dictionary<string, RunStats> v8NoJitMap = MeasureV8NoJitInChildProcess(workerSuiteKey, filter);

        Console.WriteLine($"# SharpES vs Jint (4.18.2) vs V8 — {suiteName} Quick Benchmark ({scripts.Length} scripts, fresh realm, {QuickWarmupRuns} warmup + {QuickTimedRuns} timed median)");
        Console.WriteLine();
        Console.WriteLine("Speedup ratios are `Baseline / SharpES` (>1.00x = SharpES faster, <1.00x = SharpES slower).");
        Console.WriteLine();
        Console.WriteLine("| Script | Jint (ms) | V8 (ms) | V8 (no JIT) (ms) | SharpES (ms) | SharpES (no JIT) (ms) | SharpES vs Jint | SharpES vs V8 | SharpES Alloc | Jint Alloc | Status |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");

        double sumLogJintRatio = 0;
        double sumLogV8Ratio = 0;
        int okCount = 0;
        double totalSharpMs = 0;
        double totalSharpNoJitMs = 0;
        double totalJintMs = 0;
        double totalV8Ms = 0;
        double totalV8NoJitMs = 0;
        long totalSharpAlloc = 0;
        long totalJintAlloc = 0;

        var errors = new List<(string Script, string Engine, string Summary, string Detail)>();

        foreach (string name in scripts)
        {
            string code = loader(name);

            RunStats jint = Measure(QuickWarmupRuns, QuickTimedRuns, () => ExecSuiteJint(code, name, withDromaeoPreamble));
            RunStats v8 = Measure(QuickWarmupRuns, QuickTimedRuns, () => ExecSuiteV8(code, withDromaeoPreamble));
            RunStats v8NoJit = v8NoJitMap[name];
            var (sharp, sharpNoJit) = MeasurePair(
                QuickWarmupRuns,
                QuickTimedRuns,
                () => ExecSuiteSharpES(code, name, enableJit: true, withDromaeoPreamble),
                () => ExecSuiteSharpES(code, name, enableJit: false, withDromaeoPreamble));

            string status;
            string jintRatioStr = "-";
            string v8RatioStr = "-";
            if (sharp.Error is not null || sharpNoJit.Error is not null || jint.Error is not null || v8.Error is not null || v8NoJit.Error is not null)
            {
                var failedEngines = new List<string>(5);
                if (sharp.Error is not null)
                {
                    failedEngines.Add($"SharpES: {SanitizeCell(sharp.Error)}");
                    errors.Add((name, "SharpES", sharp.Error, sharp.ErrorDetail ?? sharp.Error));
                }
                if (sharpNoJit.Error is not null)
                {
                    failedEngines.Add($"SharpES (no JIT): {SanitizeCell(sharpNoJit.Error)}");
                    errors.Add((name, "SharpES (no JIT)", sharpNoJit.Error, sharpNoJit.ErrorDetail ?? sharpNoJit.Error));
                }
                if (jint.Error is not null)
                {
                    failedEngines.Add($"Jint: {SanitizeCell(jint.Error)}");
                    errors.Add((name, "Jint", jint.Error, jint.ErrorDetail ?? jint.Error));
                }
                if (v8.Error is not null)
                {
                    failedEngines.Add($"V8: {SanitizeCell(v8.Error)}");
                    errors.Add((name, "V8", v8.Error, v8.ErrorDetail ?? v8.Error));
                }
                if (v8NoJit.Error is not null)
                {
                    failedEngines.Add($"V8 (no JIT): {SanitizeCell(v8NoJit.Error)}");
                    errors.Add((name, "V8 (no JIT)", v8NoJit.Error, v8NoJit.ErrorDetail ?? v8NoJit.Error));
                }
                status = "ERR (" + string.Join("; ", failedEngines) + ")";
            }
            else
            {
                status = "OK";
                if (sharp.MedianMs > 0 && jint.MedianMs > 0 && v8.MedianMs > 0)
                {
                    double jintRatio = jint.MedianMs / sharp.MedianMs;
                    double v8Ratio = v8.MedianMs / sharp.MedianMs;
                    jintRatioStr = $"{jintRatio.ToString("0.00", CultureInfo.InvariantCulture)}x";
                    v8RatioStr = $"{v8Ratio.ToString("0.00", CultureInfo.InvariantCulture)}x";
                    sumLogJintRatio += Math.Log(jintRatio);
                    sumLogV8Ratio += Math.Log(v8Ratio);
                    okCount++;

                    totalSharpMs += sharp.MedianMs;
                    totalSharpNoJitMs += sharpNoJit.MedianMs;
                    totalJintMs += jint.MedianMs;
                    totalV8Ms += v8.MedianMs;
                    totalV8NoJitMs += v8NoJit.MedianMs;
                    totalSharpAlloc += sharp.MedianAllocBytes;
                    totalJintAlloc += jint.MedianAllocBytes;
                }
            }

            Console.WriteLine(
                $"| `{name}` | {FormatMs(jint)} | {FormatMs(v8)} | {FormatMs(v8NoJit)} | {FormatMs(sharp)} | {FormatMs(sharpNoJit)} | {jintRatioStr} | {v8RatioStr} | {FormatBytes(sharp)} | {FormatBytes(jint)} | {status} |");
            Console.Out.Flush();
        }

        if (okCount > 0)
        {
            double geomeanJint = Math.Exp(sumLogJintRatio / okCount);
            double geomeanV8 = Math.Exp(sumLogV8Ratio / okCount);
            double totalJintRatio = totalJintMs / totalSharpMs;
            double totalV8Ratio = totalV8Ms / totalSharpMs;

            Console.WriteLine(
                $"| **Geomean ({okCount}/{scripts.Length})** | - | - | - | - | - | **{geomeanJint.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{geomeanV8.ToString("0.00", CultureInfo.InvariantCulture)}x** | - | - | - |");
            Console.WriteLine(
                $"| **Total ({okCount}/{scripts.Length})** | **{totalJintMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalV8Ms.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalV8NoJitMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalSharpMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalSharpNoJitMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalJintRatio.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{totalV8Ratio.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{FormatBytesValue(totalSharpAlloc)}** | **{FormatBytesValue(totalJintAlloc)}** | - |");
        }

        if (errors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"### {suiteName} Errors ({errors.Count})");
            foreach (var (script, engine, summary, detail) in errors)
            {
                Console.WriteLine($"- `{script}` ({engine}): {summary}");
                Console.WriteLine("```");
                Console.WriteLine(detail);
                Console.WriteLine("```");
            }
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"All {scripts.Length} {suiteName} scripts completed cleanly on Jint, V8, V8 (no JIT), SharpES, and SharpES (no JIT).");
        return 0;
    }

    private static (double ElapsedMs, long AllocBytes, string Result) EvalJint(string code)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var engine = new Engine();
        JintJsValue val = engine.Evaluate(code);
        long end = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        string result = TypeConverter.ToString(val);
        double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
        return (elapsedMs, allocAfter - allocBefore, result);
    }

    private static (double ElapsedMs, long AllocBytes, string Result) EvalV8(string code)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using var engine = new V8ScriptEngine();
        object? val = engine.Evaluate(code);
        long end = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        engine.Script.__sharpes_res = val;
        string result = (string)engine.Evaluate("String(__sharpes_res)");
        double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
        return (elapsedMs, allocAfter - allocBefore, result);
    }

    private static (double ElapsedMs, long AllocBytes, string Result) EvalSharpES(string code, bool enableJit)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var rt = new JsRuntime(new RuntimeOptions { EnableJit = enableJit });
        try
        {
            JsValue val = rt.Evaluate(code);
            long end = Stopwatch.GetTimestamp();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            string result = rt.ToUtf8(rt.ToString(val));
            double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
            return (elapsedMs, allocAfter - allocBefore, result);
        }
        finally
        {
            KernelBenchmarkBase.TryDispose(rt);
        }
    }

    private static (double ElapsedMs, long AllocBytes, string Result) ExecSuiteJint(
        string code,
        string name,
        bool withDromaeoPreamble)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var engine = SuiteRegistry.CreateJintEngine(withDromaeoPreamble);
        engine.Execute(code, name);
        long end = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
        return (elapsedMs, allocAfter - allocBefore, string.Empty);
    }

    private static (double ElapsedMs, long AllocBytes, string Result) ExecSuiteV8(
        string code,
        bool withDromaeoPreamble)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using var engine = SuiteRegistry.CreateV8Engine(withDromaeoPreamble);
        engine.Execute(code);
        long end = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
        return (elapsedMs, allocAfter - allocBefore, string.Empty);
    }

    private static (double ElapsedMs, long AllocBytes, string Result) ExecSuiteSharpES(
        string code,
        string name,
        bool enableJit,
        bool withDromaeoPreamble)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using var rt = SuiteRegistry.CreateSharpEsRuntime(withDromaeoPreamble, enableJit);
        rt.Evaluate(code, name);
        long end = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double elapsedMs = (end - start) * 1000.0 / Stopwatch.Frequency;
        return (elapsedMs, allocAfter - allocBefore, string.Empty);
    }

    private static RunStats Measure(int warmupRuns, int timedRuns, Func<(double ElapsedMs, long AllocBytes, string Result)> run)
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            string? expectedResult = null;
            for (int i = 0; i < warmupRuns; i++)
            {
                var (_, _, res) = run();
                expectedResult ??= res;
            }

            double[] times = new double[timedRuns];
            long[] allocs = new long[timedRuns];

            for (int i = 0; i < timedRuns; i++)
            {
                var (ms, bytes, res) = run();
                times[i] = ms;
                allocs[i] = bytes;
                expectedResult ??= res;
            }

            Array.Sort(times);
            Array.Sort(allocs);
            int mid = timedRuns / 2;
            return new RunStats(times[mid], allocs[mid], expectedResult, null, null);
        }
        catch (Exception ex)
        {
            string firstLine = ex.Message.Split('\n', '\r')[0].Trim();
            return new RunStats(0, 0, null, $"{ex.GetType().Name}: {firstLine}", ex.ToString());
        }
    }

    private static (RunStats First, RunStats Second) MeasurePair(
        int warmupRuns,
        int timedRuns,
        Func<(double ElapsedMs, long AllocBytes, string Result)> runFirst,
        Func<(double ElapsedMs, long AllocBytes, string Result)> runSecond)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Warm up both variants interleaved so .NET Tiered PGO promotes shared runtime methods
        // before either variant is timed, avoiding ordering bias on the first variant.
        string? res1 = null, res2 = null;
        string? err1 = null, err1Detail = null, err2 = null, err2Detail = null;
        for (int i = 0; i < warmupRuns; i++)
        {
            if (err1 is null)
            {
                try { var (_, _, r) = runFirst(); res1 ??= r; }
                catch (Exception ex) { err1 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err1Detail = ex.ToString(); }
            }
            if (err2 is null)
            {
                try { var (_, _, r) = runSecond(); res2 ??= r; }
                catch (Exception ex) { err2 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err2Detail = ex.ToString(); }
            }
        }

        // Let background Tier-1 JIT finish promoting hot methods triggered during warmup.
        Thread.Sleep(50);

        double[] t1 = new double[timedRuns], t2 = new double[timedRuns];
        long[] a1 = new long[timedRuns], a2 = new long[timedRuns];
        for (int i = 0; i < timedRuns; i++)
        {
            bool firstFirst = (i & 1) == 0;
            if (firstFirst)
            {
                if (err1 is null)
                {
                    try { var (ms, b, r) = runFirst(); t1[i] = ms; a1[i] = b; res1 ??= r; }
                    catch (Exception ex) { err1 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err1Detail = ex.ToString(); }
                }
                if (err2 is null)
                {
                    try { var (ms, b, r) = runSecond(); t2[i] = ms; a2[i] = b; res2 ??= r; }
                    catch (Exception ex) { err2 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err2Detail = ex.ToString(); }
                }
            }
            else
            {
                if (err2 is null)
                {
                    try { var (ms, b, r) = runSecond(); t2[i] = ms; a2[i] = b; res2 ??= r; }
                    catch (Exception ex) { err2 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err2Detail = ex.ToString(); }
                }
                if (err1 is null)
                {
                    try { var (ms, b, r) = runFirst(); t1[i] = ms; a1[i] = b; res1 ??= r; }
                    catch (Exception ex) { err1 = $"{ex.GetType().Name}: {ex.Message.Split('\n', '\r')[0].Trim()}"; err1Detail = ex.ToString(); }
                }
            }
        }

        int mid = timedRuns / 2;
        RunStats s1;
        if (err1 is not null) s1 = new RunStats(0, 0, null, err1, err1Detail);
        else { Array.Sort(t1); Array.Sort(a1); s1 = new RunStats(t1[mid], a1[mid], res1, null, null); }

        RunStats s2;
        if (err2 is not null) s2 = new RunStats(0, 0, null, err2, err2Detail);
        else { Array.Sort(t2); Array.Sort(a2); s2 = new RunStats(t2[mid], a2[mid], res2, null, null); }

        return (s1, s2);
    }

    private static string SanitizeCell(string s)
    {
        string clean = s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        return clean.Length > 80 ? clean[..77] + "..." : clean;
    }

    private static string FormatMs(RunStats stats) =>
        stats.Error is not null ? "ERR" : stats.MedianMs.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatBytes(RunStats stats) =>
        stats.Error is not null ? "-" : FormatBytesValue(stats.MedianAllocBytes);

    private static string FormatBytesValue(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{(bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture)} GB";
        if (bytes >= 1024L * 1024L)
            return $"{(bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture)} MB";
        if (bytes >= 1024L)
            return $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KB";
        return $"{bytes} B";
    }
}
