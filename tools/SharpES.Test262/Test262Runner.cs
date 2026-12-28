using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SharpES.Ast;
using SharpES.Parser;
using static SharpES.Constants;

namespace SharpES.Test262;

internal readonly record struct TestCase(
    string RelPath,
    string FullPath,
    string Mode,
    string Phase,
    string Expected,
    bool IsAsync,
    string[] HarnessPaths,
    string[] Features);

internal sealed class CaseResult
{
    public required string RelPath { get; init; }
    public required string Mode { get; init; }
    public required string Status { get; init; }
    public long ElapsedNs { get; init; }
}

internal static class Test262Executor
{
    private static readonly ConcurrentDictionary<string, string> HarnessCache = new();

    private static string ReadHarness(string path) =>
        HarnessCache.GetOrAdd(path, static p => File.ReadAllText(p, Encoding.UTF8));

    public static int RunWorker(string manifestPath, long timeoutMs, ulong heapLimit, bool enableJit)
    {
        string[] lines = File.ReadAllLines(manifestPath, Encoding.UTF8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            string[] parts = line.Split('\t');
            if (parts.Length < 5) return 2;

            long t0 = Stopwatch.GetTimestamp();
            string status;
            try
            {
                status = RunCase(parts, timeoutMs, heapLimit, enableJit);
            }
            catch (Exception ex)
            {
                status = $"clr-exception: {ex.GetType().Name}: {ex.Message} | {ex.StackTrace}";
            }
            long elapsedNs = (long)((Stopwatch.GetTimestamp() - t0) * (1_000_000_000.0 / Stopwatch.Frequency));
            stdout.Write(elapsedNs);
            stdout.Write('\t');
            stdout.WriteLine(JsonSerializer.Serialize(status));
        }

        return 0;
    }

    public static string RunCase(string[] parts, long timeoutMs, ulong heapLimit, bool enableJit)
    {
        string file = parts[0];
        string mode = parts[1];
        string phase = parts[2];
        string expected = parts[3];
        bool isAsync = parts[4] == "async";

        string rawSrc = File.ReadAllText(file, Encoding.UTF8);
        string src = mode == "strict" ? "\"use strict\";\n" + rawSrc : rawSrc;
        ParseGoal goal = mode == "module" ? ParseGoal.Module : ParseGoal.Script;

        AstProgram tree;
        try
        {
            tree = JsParser.Parse(src, goal, new ParseOptions { Lazy = true, WebCompat = false });
        }
        catch (ParseSyntaxException ex)
        {
            if ((phase == "parse" || phase == "early") && expected == "SyntaxError")
                return "pass";
            return $"parse: {ex.Message}";
        }

        if (phase == "parse" || phase == "early")
            return "expected early error";

        if (mode == "module")
            return "unsupported: es-module-execution";

        using var rt = new JsRuntime(new RuntimeOptions
        {
            EnableJit = enableJit,
            HeapLimit = heapLimit,
            TimeoutMs = 0
        });

        uint printMod = rt.AddMod(new NativeMod(PrintMod));
        JsValue printer = rt.NewNativeWith(printMod, 0, "print", 1, [JsValue.Undefined]);
        rt.DefineGlobal("print", printer);

        InstallHarness(rt);

        rt.SetHeapLimit(heapLimit);
        rt.SetTimeoutMs(timeoutMs);

        for (int i = 5; i < parts.Length; i++)
        {
            string hPath = parts[i];
            if (string.IsNullOrEmpty(hPath)) continue;
            string hSrc = ReadHarness(hPath);
            JsValue hr = rt.EvalScript(hSrc, hPath);
            if (hr.IsEmpty)
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                return $"harness: {rt.FormatUncaught(err)}";
            }
        }

        JsValue expectedCtor = JsValue.Undefined;
        if (expected.Length > 0)
        {
            JsValue c = rt.GetStr(rt.Global(), expected);
            if (!c.IsEmpty) expectedCtor = c;
            else rt.ClearException();
        }

        JsValue val = rt.EvalProgram(tree, file);
        bool threw = val.IsEmpty;
        if (!threw)
        {
            if (!rt.DrainJobs())
                threw = true;
        }

        if (threw)
        {
            JsValue err = rt.Exc;
            rt.ClearException();
            if (rt.Terminated) return "limit";
            if (phase == "runtime" && err.IsObject && expectedCtor.IsObject)
            {
                JsValue actual = rt.Get(err, Sym.CONSTRUCTOR);
                if (actual.IsEmpty) rt.ClearException();
                else if (actual == expectedCtor) return "pass";
            }
            return $"throw: {rt.FormatUncaught(err)}";
        }

        if (phase.Length > 0)
            return $"expected {phase} {expected}";

        if (isAsync)
        {
            JsValue done = rt.Hidden(printer, 2);
            if (!done.IsString) return "async incomplete";
            string status = rt.ToUtf8(done);
            if (status != "Test262:AsyncTestComplete") return $"async: {status}";
        }

        return "pass";
    }

    private static bool PrintMod(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue text = rt.Arg(a, 0);
        JsValue callee = rt.Callee(a);
        JsValue previous = rt.Hidden(callee, 2);
        if (!previous.IsString || !rt.ToUtf8(previous).StartsWith("Test262:AsyncTestFailure:", StringComparison.Ordinal))
            rt.SetHidden(callee, 2, text);
        rt.Ret = JsValue.Undefined;
        return true;
    }

    private static bool DetachMod(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue buffer = rt.Arg(new JsArgs(baseReg, argc), 0);
        if (!rt.DetachArrayBuffer(buffer)) return false;
        rt.Ret = JsValue.Null;
        return true;
    }

    private static JsValue InstallHarness(JsRuntime rt)
    {
        JsValue host = rt.NewObject();
        uint detachMod = rt.AddMod(new NativeMod(DetachMod));
        uint apiMod = rt.AddMod(new NativeMod(HarnessMod));
        rt.Install(host, detachMod, [new Def("detachArrayBuffer", 0, 1)]);
        rt.Install(host, apiMod,
        [
            new Def("createRealm", 0, 0),
            new Def("evalScript", 1, 1),
            new Def("gc", 2, 0, DefKind.Method, safe: true)
        ]);
        rt.Define(host, Sym.GLOBAL, rt.Global());

        JsValue proto = rt.NewObject();
        JsValue source = rt.NewCtor(apiMod, 3, "AbstractModuleSource", 0, proto);
        rt.Define(host, rt.Key("AbstractModuleSource"), source);

        JsValue dda = rt.NewObjectWith(rt.Proto(P_OBJECT), CLASS_HOST_ALL, 2);
        rt.SetHidden(dda, 0, JsValue.Raw(0));
        rt.Define(host, rt.Key("IsHTMLDDA"), dda);

        rt.DefineGlobal("$262", host);
        return host;
    }

    private static bool HarnessMod(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        if (id == 3)
            return rt.TypeError("Abstract module source");

        if (id == 2)
        {
            if (rt.NoGc == 0) rt.Collect();
            rt.Ret = JsValue.Undefined;
            return true;
        }

        if (id == 0) // createRealm
        {
            if (!rt.NewRealm(out uint realmIndex)) return false;
            uint previous = rt.Realm;
            rt.Realm = realmIndex;
            rt.Ret = InstallHarness(rt);
            rt.Realm = previous;
            return true;
        }

        // id == 1: evalScript
        JsValue srcVal = rt.Arg(new JsArgs(baseReg, argc), 0);
        if (!rt.ToText(srcVal, out string text)) return false;
        JsValue res = rt.EvalScript(text, "<evalScript>");
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }
}
