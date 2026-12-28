using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SharpES.Test262;

public static class Program
{
    private static readonly HashSet<string> BloodDefaultSkipFeatures = new(StringComparer.Ordinal)
    {
        "SharedArrayBuffer",
        "Atomics",
        "Atomics.waitAsync",
        "source-phase-imports",
        "import-defer"
    };

    private static readonly HashSet<string> SharpEsOmittedFeatures = new(StringComparer.Ordinal)
    {
        "Temporal",
        "ShadowRealm",
        "SharedArrayBuffer",
        "Atomics",
        "Atomics.waitAsync",
        "source-phase-imports",
        "import-defer",
        "import-attributes",
        "json-modules",
        "decorators",
        "Intl.DateTimeFormat-dayPeriod",
        "Intl.DateTimeFormat-extend-timezonename",
        "Intl.DateTimeFormat-formatRange",
        "Intl.DateTimeFormat-fractionalSecondDigits",
        "Intl.DisplayNames",
        "Intl.DisplayNames-v2",
        "Intl.DurationFormat",
        "Intl.Era-monthcode",
        "Intl.ListFormat",
        "Intl.Locale",
        "Intl.Locale-info",
        "Intl.NumberFormat-v3",
        "Intl.RelativeTimeFormat",
        "Intl.Segmenter",
        "Intl-normative-optional",
        "intl-normative-optional"
    };

    public static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--worker")
        {
            string manifest = args[1];
            long wTimeoutMs = 1000;
            ulong wHeapLimit = 67_108_864UL;
            bool wEnableJit = false;
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--timeout-ms" && i + 1 < args.Length) wTimeoutMs = long.Parse(args[++i]);
                else if (args[i] == "--heap-limit" && i + 1 < args.Length) wHeapLimit = ulong.Parse(args[++i]);
                else if (args[i] == "--jit") wEnableJit = true;
            }
            return Test262Executor.RunWorker(manifest, wTimeoutMs, wHeapLimit, wEnableJit);
        }

        string? suiteDir = null;
        string? reportPath = null;
        var paths = new List<string>();
        bool full = false;
        bool coreScope = false;
        bool enableJit = false;
        int jobs = Math.Max(1, Environment.ProcessorCount);
        int batchSize = 64;
        long timeoutMs = 1000;
        ulong heapLimit = 67_108_864UL;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--suite" && i + 1 < args.Length) suiteDir = args[++i];
            else if (a == "--report" && i + 1 < args.Length) reportPath = args[++i];
            else if (a == "--jobs" && i + 1 < args.Length) jobs = int.Parse(args[++i]);
            else if (a == "--batch" && i + 1 < args.Length) batchSize = int.Parse(args[++i]);
            else if (a == "--timeout-ms" && i + 1 < args.Length) timeoutMs = long.Parse(args[++i]);
            else if (a == "--heap-limit" && i + 1 < args.Length) heapLimit = ulong.Parse(args[++i]);
            else if (a == "--full") full = true;
            else if (a == "--core-scope") coreScope = true;
            else if (a == "--jit") enableJit = true;
            else if (!a.StartsWith('-')) paths.Add(a);
        }

        if (string.IsNullOrEmpty(suiteDir) || !Directory.Exists(Path.Combine(suiteDir, "test")))
        {
            Console.Error.WriteLine("Usage: SharpES.Test262 --suite <path-to-test262> [--full|--core-scope] [--jobs N] [--batch N] [--timeout-ms MS] [--report out.json] [paths...]");
            return 2;
        }

        if (paths.Count == 0)
            paths.AddRange(full ? ["."] : ["language", "built-ins"]);

        string testRoot = Path.GetFullPath(Path.Combine(suiteDir, "test"));
        string harnessRoot = Path.GetFullPath(Path.Combine(suiteDir, "harness"));

        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (string p in paths)
        {
            string target = p == "." ? testRoot : Path.Combine(testRoot, p);
            if (File.Exists(target))
                files.Add(Path.GetFullPath(target));
            else if (Directory.Exists(target))
            {
                foreach (string f in Directory.EnumerateFiles(target, "*.js", SearchOption.AllDirectories))
                    files.Add(Path.GetFullPath(f));
            }
            else
            {
                Console.Error.WriteLine($"No such path under test262/test: {p}");
                return 2;
            }
        }

        var selected = files
            .Where(f => !f.EndsWith("_FIXTURE.js", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var dirCounts = new Dictionary<string, DirCounts>(StringComparer.Ordinal);
        var skippedByReason = new Dictionary<string, int>(StringComparer.Ordinal);
        var cases = new List<TestCase>(selected.Count * 2);

        void Record(string relPath, string state)
        {
            string cur = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? "";
            while (true)
            {
                string key = cur.Length == 0 ? "." : cur;
                if (!dirCounts.TryGetValue(key, out DirCounts? dc))
                {
                    dc = new DirCounts();
                    dirCounts[key] = dc;
                }
                if (state == "pass") dc.Pass++;
                else if (state == "fail") dc.Fail++;
                else dc.Skip++;

                if (cur.Length == 0) break;
                int slash = cur.LastIndexOf('/');
                cur = slash >= 0 ? cur.Substring(0, slash) : "";
            }
        }

        foreach (string f in selected)
        {
            string rel = Path.GetRelativePath(testRoot, f).Replace('\\', '/');
            string content = File.ReadAllText(f, Encoding.UTF8);
            Test262Meta? meta = Test262Meta.Parse(content);
            if (meta is null) continue;

            string[] modes;
            if (meta.Flags.Contains("module")) modes = ["module"];
            else if (meta.Flags.Contains("onlyStrict")) modes = ["strict"];
            else if (meta.Flags.Contains("noStrict") || meta.Flags.Contains("raw")) modes = ["sloppy"];
            else modes = ["sloppy", "strict"];

            var harness = new List<string>();
            if (!meta.Flags.Contains("raw"))
            {
                harness.Add(Path.Combine(harnessRoot, "sta.js"));
                harness.Add(Path.Combine(harnessRoot, "assert.js"));
            }
            if (meta.Flags.Contains("async"))
                harness.Add(Path.Combine(harnessRoot, "doneprintHandle.js"));
            foreach (string inc in meta.Includes)
                harness.Add(Path.Combine(harnessRoot, inc));

            bool isAsync = meta.Flags.Contains("async");
            string[] harnessArr = harness.ToArray();
            string[] featArr = meta.Features.ToArray();

            foreach (string mode in modes)
            {
                if (!full)
                {
                    string? skipReason = null;
                    if (coreScope)
                    {
                        if (mode == "module") skipReason = "es-module";
                        else if (rel.StartsWith("intl402/", StringComparison.Ordinal) ||
                                 rel.StartsWith("built-ins/Temporal/", StringComparison.Ordinal) ||
                                 rel.StartsWith("built-ins/ShadowRealm/", StringComparison.Ordinal) ||
                                 rel.StartsWith("built-ins/Atomics/", StringComparison.Ordinal) ||
                                 rel.StartsWith("built-ins/SharedArrayBuffer/", StringComparison.Ordinal))
                            skipReason = rel.Split('/')[0] + "/" + rel.Split('/')[1];
                        else
                        {
                            foreach (string feat in featArr)
                            {
                                if (SharpEsOmittedFeatures.Contains(feat) || feat.StartsWith("Intl.", StringComparison.Ordinal))
                                {
                                    skipReason = feat;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (string feat in featArr)
                        {
                            if (BloodDefaultSkipFeatures.Contains(feat))
                            {
                                skipReason = feat;
                                break;
                            }
                        }
                    }

                    if (skipReason is not null)
                    {
                        skippedByReason[skipReason] = skippedByReason.GetValueOrDefault(skipReason) + 1;
                        Record(rel, "skip");
                        continue;
                    }
                }

                cases.Add(new TestCase(rel, f, mode, meta.NegativePhase, meta.NegativeType, isAsync, harnessArr, featArr));
            }
        }

        Console.WriteLine($"Discovered {selected.Count:N0} files -> {cases.Count:N0} runnable variants (jobs={jobs}, batch={batchSize}, timeout={timeoutMs}ms, jit={enableJit})");

        var chunks = new List<List<TestCase>>();
        for (int i = 0; i < cases.Count; i += batchSize)
            chunks.Add(cases.GetRange(i, Math.Min(batchSize, cases.Count - i)));

        string selfExe = Environment.ProcessPath!;
        string selfDll = typeof(Program).Assembly.Location;
        bool isDotnetHost = Path.GetFileNameWithoutExtension(selfExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

        var allResults = new ConcurrentBag<CaseResult>();
        int completedCases = 0;
        var sw = Stopwatch.StartNew();

        Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = jobs }, chunk =>
        {
            var results = RunBatchWithSupervisor(chunk, selfExe, selfDll, isDotnetHost, timeoutMs, heapLimit, enableJit);
            foreach (CaseResult r in results)
                allResults.Add(r);
            int done = Interlocked.Add(ref completedCases, results.Count);
            if (done % 5000 < results.Count || done == cases.Count)
                Console.WriteLine($"  Progress: {done:N0}/{cases.Count:N0} ({100.0 * done / Math.Max(1, cases.Count):F1}%) [{sw.Elapsed.TotalSeconds:F1}s]");
        });

        sw.Stop();

        var failures = new List<object[]>();
        foreach (CaseResult r in allResults)
        {
            bool pass = r.Status == "pass";
            Record(r.RelPath, pass ? "pass" : "fail");
            if (!pass)
            {
                string msg = r.Status.Length > 400 ? r.Status.Substring(0, 400) : r.Status;
                failures.Add([r.RelPath, r.Mode, msg, r.ElapsedNs]);
            }
        }

        failures.Sort((a, b) =>
        {
            int c = string.Compare((string)a[0], (string)b[0], StringComparison.Ordinal);
            return c != 0 ? c : string.Compare((string)a[1], (string)b[1], StringComparison.Ordinal);
        });

        if (!string.IsNullOrEmpty(reportPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            var reportObj = new
            {
                full,
                coreScope,
                paths,
                elapsedMs = (long)sw.Elapsed.TotalMilliseconds,
                directories = dirCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(
                    kv => kv.Key,
                    kv => new { pass = kv.Value.Pass, fail = kv.Value.Fail, skip = kv.Value.Skip }),
                skipped = skippedByReason.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
                failures
            };
            File.WriteAllText(reportPath, JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }

        Console.WriteLine();
        Console.WriteLine($"Finished in {sw.Elapsed.TotalSeconds:F2}s:");
        foreach (var kv in dirCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            int depth = kv.Key == "." ? 0 : kv.Key.Count(c => c == '/') + 1;
            if (depth <= 2 || paths.Contains(kv.Key))
            {
                int total = kv.Value.Pass + kv.Value.Fail;
                double pct = total > 0 ? 100.0 * kv.Value.Pass / total : 100.0;
                Console.WriteLine($"  {kv.Key,-42} {kv.Value.Pass,7:N0}/{total,-7:N0} ({pct,6:F2}%)  fail={kv.Value.Fail,-6:N0} skip={kv.Value.Skip}");
            }
        }

        return failures.Count > 0 ? 1 : 0;
    }

    private static List<CaseResult> RunBatchWithSupervisor(
        List<TestCase> initialCases,
        string selfExe,
        string selfDll,
        bool isDotnetHost,
        long timeoutMs,
        ulong heapLimit,
        bool enableJit)
    {
        var results = new List<CaseResult>(initialCases.Count);
        int idx = 0;
        string workFile = Path.Combine(Path.GetTempPath(), $"sharpes_262_{Guid.NewGuid():N}.tsv");
        try
        {
            while (idx < initialCases.Count)
            {
                int remaining = initialCases.Count - idx;
                using (var sw = new StreamWriter(workFile, false, new UTF8Encoding(false)))
                {
                    for (int i = idx; i < initialCases.Count; i++)
                    {
                        TestCase c = initialCases[i];
                        sw.Write(c.FullPath);
                        sw.Write('\t');
                        sw.Write(c.Mode);
                        sw.Write('\t');
                        sw.Write(c.Phase);
                        sw.Write('\t');
                        sw.Write(c.Expected);
                        sw.Write('\t');
                        sw.Write(c.IsAsync ? "async" : "sync");
                        foreach (string h in c.HarnessPaths)
                        {
                            sw.Write('\t');
                            sw.Write(h);
                        }
                        sw.WriteLine();
                    }
                }

                var psi = new ProcessStartInfo
                {
                    FileName = selfExe,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                if (isDotnetHost) psi.ArgumentList.Add(selfDll);
                psi.ArgumentList.Add("--worker");
                psi.ArgumentList.Add(workFile);
                psi.ArgumentList.Add("--timeout-ms");
                psi.ArgumentList.Add(timeoutMs.ToString());
                psi.ArgumentList.Add("--heap-limit");
                psi.ArgumentList.Add(heapLimit.ToString());
                if (enableJit) psi.ArgumentList.Add("--jit");

                using var proc = Process.Start(psi)!;
                var stdoutLines = new List<string>();
                var stderrSb = new StringBuilder();
                var outTask = Task.Run(() =>
                {
                    while (proc.StandardOutput.ReadLine() is { } line)
                        stdoutLines.Add(line);
                });
                var errTask = Task.Run(() =>
                {
                    string err = proc.StandardError.ReadToEnd();
                    stderrSb.Append(err);
                });

                int procTimeoutMs = (int)Math.Min(int.MaxValue, 5000L + remaining * Math.Max(1500L, timeoutMs + 500L));
                bool exited = proc.WaitForExit(procTimeoutMs);
                string failureReason;
                if (!exited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    failureReason = "worker-timeout";
                }
                else
                {
                    string errText = stderrSb.ToString().Trim();
                    if (errText.Length > 240) errText = errText.Substring(0, 240);
                    failureReason = $"exit {proc.ExitCode}: {errText}";
                }

                Task.WaitAll([outTask, errTask], 2000);

                foreach (string line in stdoutLines)
                {
                    if (idx >= initialCases.Count) break;
                    int tab = line.IndexOf('\t');
                    if (tab < 0) break;
                    if (!long.TryParse(line.AsSpan(0, tab), out long ns)) break;
                    string? status;
                    try { status = JsonSerializer.Deserialize<string>(line.AsSpan(tab + 1)); }
                    catch { break; }
                    if (status is null) break;

                    TestCase c = initialCases[idx++];
                    results.Add(new CaseResult { RelPath = c.RelPath, Mode = c.Mode, Status = status, ElapsedNs = ns });
                }

                if (idx < initialCases.Count)
                {
                    TestCase failed = initialCases[idx++];
                    results.Add(new CaseResult { RelPath = failed.RelPath, Mode = failed.Mode, Status = failureReason, ElapsedNs = 0 });
                }
            }
        }
        finally
        {
            try { File.Delete(workFile); } catch { }
        }
        return results;
    }

    private sealed class DirCounts
    {
        public int Pass;
        public int Fail;
        public int Skip;
    }
}
