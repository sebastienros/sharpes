using System.Diagnostics;
using System.Globalization;
using BenchmarkDotNet.Running;
using Jint;
using Jint.Runtime;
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

            if (string.Equals(cmd, "--quick", StringComparison.OrdinalIgnoreCase))
                return RunQuick(filter);

            if (string.Equals(cmd, "--quick-sunspider", StringComparison.OrdinalIgnoreCase))
                return RunQuickSuite("SunSpider", SuiteRegistry.SunSpiderNames, SuiteRegistry.GetSunSpider, withDromaeoPreamble: false, filter);

            if (string.Equals(cmd, "--quick-dromaeo", StringComparison.OrdinalIgnoreCase))
                return RunQuickSuite("Dromaeo", SuiteRegistry.DromaeoNames, SuiteRegistry.GetDromaeo, withDromaeoPreamble: true, filter);

            if (string.Equals(cmd, "--quick-all", StringComparison.OrdinalIgnoreCase))
            {
                int rc1 = RunQuick(filter);
                Console.WriteLine();
                int rc2 = RunQuickSuite("SunSpider", SuiteRegistry.SunSpiderNames, SuiteRegistry.GetSunSpider, withDromaeoPreamble: false, filter);
                Console.WriteLine();
                int rc3 = RunQuickSuite("Dromaeo", SuiteRegistry.DromaeoNames, SuiteRegistry.GetDromaeo, withDromaeoPreamble: true, filter);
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

    private static int RunQuick(string[] filter)
    {
        const int WarmupRuns = 2;
        const int TimedRuns = 5;

        string[] kernels = filter.Length == 0
            ? KernelRegistry.AllNames
            : KernelRegistry.AllNames
                .Where(k => filter.Any(f => k.Contains(f, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

        if (kernels.Length == 0)
        {
            Console.Error.WriteLine($"No kernels matched filter: {string.Join(", ", filter)}");
            return 1;
        }

        Console.WriteLine($"# SharpES vs Jint (4.18.2) — Quick Benchmark ({kernels.Length} kernels, fresh realm, {WarmupRuns} warmup + {TimedRuns} timed median)");
        Console.WriteLine();
        Console.WriteLine("Speedup ratios are `Jint / SharpES` (>1.00x = SharpES faster, <1.00x = SharpES slower).");
        Console.WriteLine();
        Console.WriteLine("| Kernel | Jint (ms) | SharpES Interp (ms) | SharpES JIT (ms) | Interp vs Jint | JIT vs Jint | Jint Alloc | Interp Alloc | JIT Alloc | Match |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: |");

        double sumLogInterpRatio = 0;
        double sumLogJitRatio = 0;
        int ratioCount = 0;
        double totalJintMs = 0;
        double totalInterpMs = 0;
        double totalJitMs = 0;
        long totalJintAlloc = 0;
        long totalInterpAlloc = 0;
        long totalJitAlloc = 0;

        var issues = new List<string>();

        foreach (string name in kernels)
        {
            string code = KernelRegistry.Get(name);

            RunStats jint = Measure(WarmupRuns, TimedRuns, () => EvalJint(code));
            RunStats interp = Measure(WarmupRuns, TimedRuns, () => EvalSharpES(code, enableJit: false));
            RunStats jit = Measure(WarmupRuns, TimedRuns, () => EvalSharpES(code, enableJit: true));

            string match;
            if (jint.Error is not null || interp.Error is not null || jit.Error is not null)
            {
                match = "ERR";
                if (jint.Error is not null) issues.Add($"- `{name}` Jint error: {jint.Error}");
                if (interp.Error is not null) issues.Add($"- `{name}` SharpES Interp error: {interp.Error}");
                if (jit.Error is not null) issues.Add($"- `{name}` SharpES JIT error: {jit.Error}");
            }
            else if (string.Equals(jint.Result, interp.Result, StringComparison.Ordinal) &&
                     string.Equals(jint.Result, jit.Result, StringComparison.Ordinal))
            {
                match = "OK";
            }
            else
            {
                match = "MISMATCH";
                issues.Add($"- `{name}` result mismatch: Jint=`{jint.Result}`, Interp=`{interp.Result}`, JIT=`{jit.Result}`");
            }

            string interpRatioStr = "-";
            string jitRatioStr = "-";
            if (jint.Error is null && interp.Error is null && jit.Error is null &&
                interp.MedianMs > 0 && jit.MedianMs > 0 && jint.MedianMs > 0)
            {
                double interpRatio = jint.MedianMs / interp.MedianMs;
                double jitRatio = jint.MedianMs / jit.MedianMs;
                interpRatioStr = $"{interpRatio.ToString("0.00", CultureInfo.InvariantCulture)}x";
                jitRatioStr = $"{jitRatio.ToString("0.00", CultureInfo.InvariantCulture)}x";

                sumLogInterpRatio += Math.Log(interpRatio);
                sumLogJitRatio += Math.Log(jitRatio);
                ratioCount++;

                totalJintMs += jint.MedianMs;
                totalInterpMs += interp.MedianMs;
                totalJitMs += jit.MedianMs;
                totalJintAlloc += jint.MedianAllocBytes;
                totalInterpAlloc += interp.MedianAllocBytes;
                totalJitAlloc += jit.MedianAllocBytes;
            }

            Console.WriteLine(
                $"| `{name}` | {FormatMs(jint)} | {FormatMs(interp)} | {FormatMs(jit)} | {interpRatioStr} | {jitRatioStr} | {FormatBytes(jint)} | {FormatBytes(interp)} | {FormatBytes(jit)} | {match} |");
        }

        if (ratioCount > 0)
        {
            double geoInterp = Math.Exp(sumLogInterpRatio / ratioCount);
            double geoJit = Math.Exp(sumLogJitRatio / ratioCount);
            double totalInterpRatio = totalJintMs / totalInterpMs;
            double totalJitRatio = totalJintMs / totalJitMs;

            Console.WriteLine(
                $"| **Geomean ({ratioCount})** | - | - | - | **{geoInterp.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{geoJit.ToString("0.00", CultureInfo.InvariantCulture)}x** | - | - | - | - |");
            Console.WriteLine(
                $"| **Total ({ratioCount})** | **{totalJintMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalInterpMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalJitMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalInterpRatio.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{totalJitRatio.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{FormatBytesValue(totalJintAlloc)}** | **{FormatBytesValue(totalInterpAlloc)}** | **{FormatBytesValue(totalJitAlloc)}** | - |");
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
        Console.WriteLine($"All {kernels.Length} kernels produced identical results across Jint, SharpES Interpreter, and SharpES MicroJit.");
        return 0;
    }

    private static int RunQuickSuite(
        string suiteName,
        string[] allNames,
        Func<string, string> loader,
        bool withDromaeoPreamble,
        string[] filter)
    {
        const int WarmupRuns = 2;
        const int TimedRuns = 5;

        string[] scripts = filter.Length == 0
            ? allNames
            : allNames
                .Where(k => filter.Any(f => k.Contains(f, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

        if (scripts.Length == 0)
        {
            Console.Error.WriteLine($"No {suiteName} scripts matched filter: {string.Join(", ", filter)}");
            return 1;
        }

        Console.WriteLine($"# SharpES vs Jint (4.18.2) — {suiteName} Quick Benchmark ({scripts.Length} scripts, fresh realm, {WarmupRuns} warmup + {TimedRuns} timed median)");
        Console.WriteLine();
        Console.WriteLine("Speedup ratios are `Jint / SharpES` (>1.00x = SharpES faster, <1.00x = SharpES slower).");
        Console.WriteLine();
        Console.WriteLine("| Script | SharpES (ms) | Jint (ms) | Speedup | SharpES Alloc | Jint Alloc | Status |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | --- |");

        double sumLogRatio = 0;
        int okCount = 0;
        double totalSharpMs = 0;
        double totalJintMs = 0;
        long totalSharpAlloc = 0;
        long totalJintAlloc = 0;

        var errors = new List<(string Script, string Engine, string Summary, string Detail)>();

        foreach (string name in scripts)
        {
            string code = loader(name);

            RunStats jint = Measure(WarmupRuns, TimedRuns, () => ExecSuiteJint(code, name, withDromaeoPreamble));
            RunStats sharp = Measure(WarmupRuns, TimedRuns, () => ExecSuiteSharpES(code, name, enableJit: false, withDromaeoPreamble));

            string status;
            string ratioStr = "-";
            if (sharp.Error is not null || jint.Error is not null)
            {
                if (sharp.Error is not null && jint.Error is not null)
                {
                    status = $"ERR (both)";
                }
                else if (sharp.Error is not null)
                {
                    status = $"SharpES ERR: {SanitizeCell(sharp.Error)}";
                }
                else
                {
                    status = $"Jint ERR: {SanitizeCell(jint.Error!)}";
                }

                if (sharp.Error is not null)
                    errors.Add((name, "SharpES_Interpreter", sharp.Error, sharp.ErrorDetail ?? sharp.Error));
                if (jint.Error is not null)
                    errors.Add((name, "Jint", jint.Error, jint.ErrorDetail ?? jint.Error));
            }
            else
            {
                status = "OK";
                if (sharp.MedianMs > 0 && jint.MedianMs > 0)
                {
                    double ratio = jint.MedianMs / sharp.MedianMs;
                    ratioStr = $"{ratio.ToString("0.00", CultureInfo.InvariantCulture)}x";
                    sumLogRatio += Math.Log(ratio);
                    okCount++;

                    totalSharpMs += sharp.MedianMs;
                    totalJintMs += jint.MedianMs;
                    totalSharpAlloc += sharp.MedianAllocBytes;
                    totalJintAlloc += jint.MedianAllocBytes;
                }
            }

            Console.WriteLine(
                $"| `{name}` | {FormatMs(sharp)} | {FormatMs(jint)} | {ratioStr} | {FormatBytes(sharp)} | {FormatBytes(jint)} | {status} |");
            Console.Out.Flush();
        }

        if (okCount > 0)
        {
            double geomean = Math.Exp(sumLogRatio / okCount);
            double totalRatio = totalJintMs / totalSharpMs;

            Console.WriteLine(
                $"| **Geomean ({okCount}/{scripts.Length})** | - | - | **{geomean.ToString("0.00", CultureInfo.InvariantCulture)}x** | - | - | - |");
            Console.WriteLine(
                $"| **Total ({okCount}/{scripts.Length})** | **{totalSharpMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalJintMs.ToString("0.00", CultureInfo.InvariantCulture)}** | **{totalRatio.ToString("0.00", CultureInfo.InvariantCulture)}x** | **{FormatBytesValue(totalSharpAlloc)}** | **{FormatBytesValue(totalJintAlloc)}** | - |");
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
        Console.WriteLine($"All {scripts.Length} {suiteName} scripts completed cleanly on both SharpES Interpreter and Jint.");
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

    private static (double ElapsedMs, long AllocBytes, string Result) ExecSuiteSharpES(
        string code,
        string name,
        bool enableJit,
        bool withDromaeoPreamble)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using var rt = SuiteRegistry.CreateSharpEsRuntime(enableJit, withDromaeoPreamble);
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
