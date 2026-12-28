# SharpES — Sharp EcmaScript Engine for .NET 11

**SharpES** is a direct C# (`.NET 11.0`) port of the JavaScript engine from [`context-dot-dev/blood-browser`](https://github.com/context-dot-dev/blood-browser) (`pkg/engine/js`), preserving its exact data structures and optimizations while integrating [`sebastienros/regine`](https://github.com/sebastienros/regine) for ECMAScript regular expressions and an optional, opt-out tiered JIT powered by [`sebastienros/microjit`](https://github.com/sebastienros/microjit).

The solution uses **Central Package Management** (`Directory.Packages.props`), **xUnit v3 on Microsoft.Testing.Platform v2** (`xunit.v3.mtp-v2` + `global.json`), **BenchmarkDotNet `0.16.0-preview.2`**, and includes a multi-process **Test262** conformance runner (`tools/SharpES.Test262`).

## Core Architecture

1. **Arena-Based Memory Architecture (`src/SharpES/Core/`)**
   - Flat `ulong[]` heap arena (`Heap`), cells addressed by even-word `uint` indices (cell `0` = sentinel empty list), 64-bit cell headers (`kind`/`class`/`HF_*` flags/word size), bump allocation + 33 small size-class free-lists + free runs, cooperative mark-and-sweep GC with ephemeron `WeakMap`/`WeakRef` handling, `FinalizationRegistry` cleanup queuing, and overlapping-substring text compaction.
   - Out-of-line flat `byte[]` (`Latin`) and `ushort[]` (`Wide`) string storage with in-place append fast path, lazy-flattened ropes (`HF_ROPE`), and an open-addressed atom table swept on GC.
   - Hidden classes (`Shape`), shared `PropTable` prefixes with branch forking, dictionary shapes (`SF_DICT`) with `Renew`/`Squeeze`, and `HF_WATCHED`/`Epoch` prototype-chain invalidation.
2. **Compact 64-Bit NaN-Boxed Value Representation (`JsValue`, `JsKey`, `Sym`)**
   - IEEE-754 doubles stored directly with canonical quiet NaN (`0x7FF8_0000_0000_0000`), leaving top 16-bit tags `0xFFF9..0xFFFF` for `Int32`, specials (`undefined`, `null`, `false`, `true`, `EMPTY`), `Object`, `String`, `Symbol`, `BigInt`, and internal `Cell` indices.
   - Fixed pre-allocated cells for `EMPTY_STRING` (cell `2`), 256 single-char Latin-1 strings (`4..514`), 116 well-known property names (`Sym.LENGTH..Sym.SLICE`, `516..746`), and 15 well-known symbols (`748..776`).
3. **Specialized Register Bytecode Execution (`src/SharpES/Vm/`)**
   - 32-bit compact register bytecode with wide (`op | 128`) and rare (`126`) forms, non-recursive JS call frames on a shared `JsValue[]` stack, and zero-CLR-exception JS unwinding (`rt.Exc` + `Handlers`).
   - 4-way polymorphic + primary monomorphic `InlineOffset` property inline caches (`Site` with `[InlineArray(4)]`), `NameIC` (`TOP`/`SET_TOP`), direct lexical addressing (`SCOPED`/`SET_SCOPED`), and specialized fast paths: `LOOP_LT`, `STEP_LOCAL`, `JFCMP`, `BARE_CALL`, `INVOKE`, `RECORD`, `SWITCH` hash table, `ENUM_NEXT`+`INDEX` fusion, `NEXT` array-iterator fast path, `InlineExpr`, `NumericLeaf`, `ScalarRun` integer side-stream VM, `QuickNative`, `ForwardCall`, and strict proper tail calls.
4. **Aggressive Lazy Evaluation (`src/SharpES/Parser/`, `src/SharpES/Vm/`)**
   - Flat 20-byte AST nodes (`AstProgram`) with single-pass reverse-linked scope resolution, SIMD identifier/comment/string lexing (`Vector128<byte>` / `Vector256<byte>`), and lazy function syntax dropping (`Settle`/`Reparse`/`Forget`/`Shed`, `KEEP_BELOW = 120`, stepping over inner functions by `ParseSpan`).
   - Lazy function bytecode compilation on first invocation, lazy `HF_LAZY` function properties (`length`, `name`, `prototype`), `UNMADE` lazy unit string/key interning, lazy rope flattening, and lazy RegExp literal compilation.
5. **ECMAScript Built-ins & RegExp via `Regine` (`src/SharpES/Builtins/`)**
   - `RegExp` + `String.prototype` regex methods + early syntax validation powered by **`Regine 0.3.1`** (SIMD prefilters, 3-tier execution across Tier-0 Irregexp bytecode, Tier-1 native `MicroJit`, and Tier-2 `DynamicMethod` IL JIT, plus linear-time Lazy DFA/PikeVM ReDoS fallback, inline `lastIndex` slot, lazy Annex B statics, SIMD Latin-1 widening + single-conversion `@@match`/`@@replace`/`@@split` fast paths).
   - `Object`, `Function`, `Boolean`, `Symbol`, `Error` (+ 8 subclasses & stack traces), `Proxy`, `Reflect`, `Array` (+ dense fast paths & Powersort/TimSort), `Iterator` (+ ES2025 iterator helpers), `Map`, `Set` (+ ES2025 set ops), `WeakMap`, `WeakSet`, `WeakRef`, `FinalizationRegistry`, `Promise` (+ microtask queue), `Number`, `Math` (+ fdlibm `expm1`, `sumPrecise`, `f16round`), `BigInt`, `String` (+ full Unicode SpecialCasing, Greek Final Sigma, NFC `localeCompare`), `JSON`, `Date`, `ArrayBuffer`, `SharedArrayBuffer`, `DataView`, all 12 `TypedArray`s (`Int8Array`..`Float64Array`/`BigInt64Array`/`BigUint64Array`/`Float16Array`), `Atomics`, `DisposableStack`, `AsyncDisposableStack`, multi-realm support (`CreateRealm`), classes/private fields, generators, async/await, and `eval`.
6. **Optional Opt-Out Tiered JIT via `MicroJit` (`src/SharpES/Jit/`)**
   - Powered by **`MicroJit 0.3.2`** and toggleable via `RuntimeOptions.EnableJit = true/false` (default `true`; opt-out like V8 `--no-opt`).
   - Compiles hot recursive functions (Tier 1A) and hot loops via OSR (Tier 1B) directly over SharpES's flat `ulong[]` arena heap (`BufferId(0)`) with shape guards, dense-array guards, and exact instruction-level deopt/bailout.
   - Fully NativeAOT-compatible (`PublishAot=true`, zero AOT/trimming warnings).

See [`DEVIATIONS.md`](DEVIATIONS.md) for every justified deviation from `blood-browser` and [`CONFORMANCE.md`](CONFORMANCE.md) for the full Test262 conformance report.

---

## Quick Start

```csharp
using SharpES;

// Default: interpreter + optional MicroJit tiered JIT
using var rt = new JsRuntime(new RuntimeOptions { EnableJit = true });
JsValue result = rt.Evaluate("function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } fib(26);");
Console.WriteLine(result.AsInt); // 121393

// Pure blood-browser interpreter port (JIT opted out)
using var interp = new JsRuntime(new RuntimeOptions { EnableJit = false });
JsValue val = interp.Evaluate("[1, 2, 3].map(x => x * 10).join(',')");
Console.WriteLine(interp.ToClrString(val)); // 10,20,30
```

---

## Build, Test, Conformance & Benchmarks

```bash
# Build all projects (net11.0, Central Package Management via Directory.Packages.props)
dotnet build SharpES.slnx -c Release

# Run full xUnit v3 MTP v2 unit & differential test suite (194 tests: CoreMemory, Parser/Lazy, Builtins, VM, MicroJit, 26 kernels, 26 SunSpider, 12 Dromaeo)
dotnet test --solution SharpES.slnx -c Release

# Quick side-by-side comparisons vs Jint 4.18.2 and V8 (ClearScript 7.5.1.1, fresh realm per eval)
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick            # 26 blood-browser kernels
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-sunspider  # 26 SunSpider scripts
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-dromaeo    # 12 Dromaeo scripts (classic + modern)
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-all        # all three suites

# BenchmarkDotNet 0.16.0-preview.2 suites ([MemoryDiagnoser] vs Jint 4.18.2 and V8 / ClearScript 7.5.1.1)
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --bdn --filter "*WarmKernelBenchmarks*" --job short
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --bdn --filter "*SunSpiderBenchmarks*" --job short
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --bdn --filter "*DromaeoBenchmarks*" --job short

# Test262 conformance runner (pinned commit 3bdf15a6)
./tools/SharpES.Test262/bin/Release/net11.0/SharpES.Test262 --suite <path-to-test262> --full --jobs 12 --batch 64 --report test262.json
```

---

## Test262 Conformance (`tc39/test262` @ `3bdf15a6`)

- **In-scope ECMAScript**: **85,843 / 86,167 (99.62%)** across all 6 trees (`54,111` files / `103,970` total variants, excluding intentionally omitted `Temporal`, `intl402`, `ShadowRealm`, and ES Modules).
- **56 of 64 `built-ins/*` directories at 100.00%**, including `Object` (`6,809/6,809`), `Array` (`6,139/6,139`), `TypedArray` (`2,890/2,890`), `String` (`2,473/2,473`), `Promise` (`1,466/1,466`), `Iterator` (`1,446/1,446`), `DataView` (`1,120/1,120`), `Function` (`893/893`), `Set` (`766/766`), `Number` (`680/680`), `Math` (`654/654`), `Map` (`410/410`), `JSON` (`332/332`), and `annexB/built-ins` (`458/458`).
- **`built-ins/RegExp`** (`Regine 0.1.1`): **3,776 / 3,792 (99.58%)** — all 16 failures are the Stage 2 `regexp-buffer-boundaries` proposal unimplemented in both `blood-browser` and `Regine 0.1.1`.
- **Zero unattributed SharpES-specific failures** across `language/`, `built-ins/`, `annexB/`, and `harness/` — every remaining in-scope failure (`Atomics` 238, decorators 34, `buffer-boundaries` 16, Annex B call-LHS 7, `Error.stack` delete 2, `staging/sm` 27) traces directly to upstream `blood-browser` / `Regine` or runner resource limits. See [`CONFORMANCE.md`](CONFORMANCE.md).

---

## Measured Performance vs Jint 4.18.2 & V8 (`.NET 11.0.1`, Intel Xeon 2.30 GHz, Linux x64, `Regine 0.3.1`, `MicroJit 0.3.2`, `ClearScript.V8 7.5.1.1`)

*(Rank colors per row, fastest → slowest: 🟢 1st · 🟡 2nd · 🟠 3rd in 4-engine tables · 🔴 slowest. ClearScript V8 allocates its JS heap natively outside the CLR GC, so managed allocation comparisons are shown between SharpES and Jint; fresh-realm benchmarks construct and dispose a fresh `V8ScriptEngine` per eval, matching Jint's `EngineComparisonBenchmark`.)*

### 1. SunSpider (26 scripts, `--quick-sunspider`, fresh realm, median of 5)

- **Total time (26/26 OK)**: 🟡 **1,889.06 ms** (SharpES Interpreter) vs 🔴 **3,691.54 ms** (Jint 4.18.2) vs 🟢 **323.72 ms** (V8) — **1.95x faster total / 2.11x geomean vs Jint** (0.17x total / 0.19x geomean vs V8).
- **Total managed allocation**: **215.23 MB** (SharpES) vs **455.92 MB** (Jint) — **53% less allocation**.
- Standouts vs Jint: `controlflow-recursive` **8.29x**, `access-fannkuch` **4.29x**, `access-binary-trees` **4.06x**, `math-cordic` **3.69x**, `bitops-3bit-bits-in-byte` **3.59x**, `crypto-sha1` **3.29x**, `crypto-md5` **3.00x**, `math-spectral-norm` **2.96x**, `access-nbody` **2.87x** (99x less alloc), `access-nsieve` **2.82x**, `3d-raytrace` **2.81x**, `string-fasta` **2.46x**, `3d-cube` **2.32x**, `bitops-bits-in-byte` **2.22x**, `3d-morph` **2.14x**, `string-base64` **1.97x**, `crypto-aes` **1.92x**, `string-tagcloud` **1.76x**, `string-validate-input` **1.73x**, `string-unpack-code` **1.52x**, `regexp-dna` **1.33x**, `date-format-xparb` **1.24x**, `bitops-nsieve-bits` **1.04x**.

### 2. Dromaeo (12 scripts: classic + `-modern`, BenchmarkDotNet `0.16.0-preview.2`, `[MemoryDiagnoser]`, `ShortRun`)

| Script | Jint 4.18.2 Mean | V8 Mean | SharpES Interp Mean | vs Jint | vs V8 | Jint Alloc | SharpES Alloc | Alloc Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `dromaeo-3d-cube` | 🔴 13.051 ms | 🟡 10.208 ms | 🟢 **8.507 ms** | **1.53x** | **1.20x** | 1,754.3 KB | **1,567.6 KB** | **0.89x** |
| `dromaeo-3d-cube-modern` | 🔴 13.236 ms | 🟡 9.657 ms | 🟢 **8.424 ms** | **1.57x** | **1.15x** | 1,680.5 KB | **1,595.1 KB** | **0.95x** |
| `dromaeo-core-eval` | 🟢 **6.815 ms** | 🔴 22.973 ms | 🟡 13.431 ms | 0.51x | **1.71x** | **369.9 KB** | 2,502.1 KB | 6.76x |
| `dromaeo-core-eval-modern` | 🟢 **4.997 ms** | 🔴 20.809 ms | 🟡 12.124 ms | 0.41x | **1.72x** | **368.5 KB** | 2,500.7 KB | 6.79x |
| `dromaeo-object-array` | 🟡 30.386 ms | 🔴 61.601 ms | 🟢 **29.047 ms** | **1.05x** | **2.12x** | 9,168.8 KB | **8,453.5 KB** | **0.92x** |
| `dromaeo-object-array-modern` | 🟡 58.906 ms | 🔴 61.186 ms | 🟢 **26.663 ms** | **2.21x** | **2.29x** | 9,169.3 KB | **8,453.9 KB** | **0.92x** |
| `dromaeo-object-regexp` | 🟢 **131.922 ms** | 🔴 279.812 ms | 🟡 136.076 ms | 0.97x | **2.06x** | **63,995.1 KB** | 92,649.1 KB | 1.45x |
| `dromaeo-object-regexp-modern` | 🟡 222.066 ms | 🔴 273.202 ms | 🟢 **136.580 ms** | **1.63x** | **2.00x** | **63,857.2 KB** | 92,497.6 KB | 1.45x |
| `dromaeo-object-string` | 🔴 66.382 ms | 🟢 **28.771 ms** | 🟡 53.461 ms | **1.24x** | 0.54x | 21,677.7 KB | **12,452.6 KB** | **0.57x** |
| `dromaeo-object-string-modern` | 🔴 92.452 ms | 🟢 **31.200 ms** | 🟡 51.311 ms | **1.80x** | 0.61x | 21,440.7 KB | **12,451.6 KB** | **0.58x** |
| `dromaeo-string-base64` | 🔴 43.033 ms | 🟢 **11.552 ms** | 🟡 22.268 ms | **1.93x** | 0.52x | **1,726.9 KB** | 2,737.0 KB | 1.58x |
| `dromaeo-string-base64-modern` | 🔴 43.281 ms | 🟢 **12.707 ms** | 🟡 20.789 ms | **2.08x** | 0.61x | **1,729.1 KB** | 2,736.1 KB | 1.58x |
| **Total (12/12)** | 🟡 **726.53 ms** | 🔴 **823.68 ms** | 🟢 **518.68 ms** | **1.40x** *(1.26x geomean)* | **1.59x** *(1.19x geomean)* | — | — | — |

### 3. `blood-browser` Kernels — BenchmarkDotNet `0.16.0-preview.2` Warm Persistent Realm (`WarmKernelBenchmarks`, `ShortRun`)

| Kernel | Jint 4.18.2 Mean | V8 Mean | SharpES Interp Mean | SharpES MicroJit Mean | JIT vs Jint | JIT vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `fib` | 🔴 185.145 ms | 🟢 **2.925 ms** | 🟠 20.245 ms | 🟡 4.109 ms | **45.06x** | 0.71x | 23,568 B | **0 B** |
| `loops` | 🔴 70.504 ms | 🟡 2.630 ms | 🟠 25.152 ms | 🟢 **2.353 ms** | **29.96x** | **1.12x** | 80 B | **0 B** |
| `mono` | 🔴 54.157 ms | 🟢 **2.078 ms** | 🟠 14.222 ms | 🟡 3.733 ms | **14.51x** | 0.56x | 7,672,512 B | **0 B** |
| `regex` *(Regine 0.3.1)* | 🔴 14.761 ms | 🟢 **1.995 ms** | 🟡 7.319 ms | 🟠 7.646 ms | **1.93x** *(2.02x Interp)* | 0.26x | **248 B** | 2,072 B |
| `json` | 🟡 4.444 ms | 🟢 **2.019 ms** | 🔴 7.065 ms | 🟠 6.476 ms | 0.69x | 0.31x | 1,533,507 B | **1,401,896 B** |

- **Cold 26-kernel fresh-realm eval (`--quick`)**: 🟡 **308.99 ms** (SharpES MicroJit) / 🟠 **465.35 ms** (SharpES Interpreter) vs 🔴 **1,189.13 ms** (Jint 4.18.2) vs 🟢 **270.67 ms** (V8) — **3.85x total / 3.45x geomean vs Jint** and **0.88x total / 1.05x geomean vs V8** (58.73 MB / 57.54 MB vs 107.71 MB managed alloc).

### 4. Native `MicroJit 0.3.2` vs SharpES Interpreter, Jint & V8 (Cold Fresh Realm, `--quick`, Linux x64)

| Kernel | Jint 4.18.2 (ms) | SharpES Interp (ms) | SharpES Native x64 MicroJit (ms) | V8 (ms) | JIT vs Interp | JIT vs Jint | JIT vs V8 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `double` | 🔴 53.96 | 🟠 17.31 | 🟢 **1.47** | 🟡 5.12 | **11.78x** | **36.71x** | **3.48x** |
| `loops` | 🔴 62.09 | 🟠 25.56 | 🟢 **3.33** | 🟡 5.62 | **7.68x** | **18.65x** | **1.69x** |
| `leaf` | 🔴 54.06 | 🟠 13.13 | 🟢 **2.04** | 🟡 4.71 | **6.44x** | **26.50x** | **2.31x** |
| `fib` | 🔴 185.11 | 🟠 17.83 | 🟢 **4.34** | 🟡 6.55 | **4.11x** | **42.65x** | **1.51x** |
| `mono` | 🔴 53.71 | 🟠 15.26 | 🟢 **3.75** | 🟡 4.67 | **4.07x** | **14.32x** | **1.25x** |
| `poly` | 🔴 38.86 | 🟠 22.27 | 🟡 5.89 | 🟢 **5.33** | **3.78x** | **6.60x** | 0.90x |
| `prototype` | 🔴 50.71 | 🟠 8.51 | 🟢 **2.84** | 🟡 4.18 | **3.00x** | **17.86x** | **1.47x** |
| `dense` | 🔴 72.36 | 🟠 20.82 | 🟡 7.67 | 🟢 **5.67** | **2.71x** | **9.43x** | 0.74x |
| `closure` | 🔴 26.29 | 🟠 6.19 | 🟢 **2.52** | 🟡 4.52 | **2.46x** | **10.43x** | **1.79x** |

*(With `MicroJit 0.3.2`, native execution works across Linux, Windows, and macOS — including Apple Silicon CoreCLR via `mach_vm_remap` dual-mapping and Hardened Runtime capability probing via `JitCompiler.IsNativeJitSupported`; see [`DEVIATIONS.md`](DEVIATIONS.md#2-optional-opt-out-tiered-jit-sebastienrosmicrojit).)*
