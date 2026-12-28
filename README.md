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

*(Rank colors per row, fastest → slowest: 🟢 1st · 🟡 2nd · 🟠 3rd · 🔴 4th · ⚫ 5th. Both `SharpES` and `V8` are measured with their default JIT enabled alongside `SharpES (no JIT)` (`EnableJit = false`) and `V8 (no JIT)` (`V8GlobalFlags.DisableJITCompilation`). ClearScript V8 allocates its JS heap natively outside the CLR GC, so managed allocation comparisons are shown between SharpES and Jint; fresh-realm benchmarks construct and dispose a fresh `V8ScriptEngine` per eval, matching Jint's `EngineComparisonBenchmark`.)*

### 1. SunSpider (26 scripts, `--quick-sunspider`, fresh realm, median of 5)

- **Total time (26/26 OK)**: 🟢 **343.87 ms** (`V8`) · 🟡 **820.96 ms** (`V8 (no JIT)`) · 🟠 **1,931.96 ms** (`SharpES (no JIT)`) · 🔴 **1,987.28 ms** (`SharpES`) · ⚫ **3,745.67 ms** (`Jint 4.18.2`) — SharpES is **1.88x faster total / 2.20x geomean vs Jint** (0.17x total / 0.21x geomean vs V8).
- **Total managed allocation**: **229.74 MB** (`SharpES`) vs **455.92 MB** (`Jint`) — **50% less allocation**.
- Standouts (`SharpES` vs `Jint`): `controlflow-recursive` **35.80x** (**1.70x faster than V8**), `access-nsieve` **5.18x**, `access-fannkuch` **4.46x**, `access-binary-trees` **3.91x**, `bitops-bits-in-byte` **3.38x**, `bitops-3bit-bits-in-byte` **3.25x**, `math-cordic` **3.20x**, `crypto-sha1` **3.07x**, `crypto-md5` **2.77x**, `access-nbody` **2.71x** (40x less alloc), `string-fasta` **2.55x**, `3d-raytrace` **2.47x**, `3d-cube` **2.17x**, `math-spectral-norm` **2.17x**, `3d-morph` **2.04x**, `string-base64` **1.94x**, `string-tagcloud` **1.82x**, `crypto-aes` **1.73x**, `regexp-dna` **1.60x**, `string-unpack-code` **1.53x**, `string-validate-input` **1.52x**, `date-format-xparb` **1.14x**.

### 2. Dromaeo (12 scripts: classic + `-modern`, BenchmarkDotNet `0.16.0-preview.2`, `[MemoryDiagnoser]`, `ShortRun`)

| Script | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `dromaeo-3d-cube` | 🔴 13.405 ms | 🟡 9.477 ms | 🟠 12.992 ms | ⚫ 26.230 ms | 🟢 **8.563 ms** | 0.51x | 0.36x | **1,754.3 KB** | 6,835.0 KB |
| `dromaeo-3d-cube-modern` | 🟠 12.993 ms | 🟡 9.438 ms | 🔴 13.216 ms | ⚫ 26.587 ms | 🟢 **8.367 ms** | 0.49x | 0.35x | **1,680.5 KB** | 6,858.8 KB |
| `dromaeo-core-eval` | 🟢 **5.043 ms** | ⚫ 21.730 ms | 🔴 21.003 ms | 🟠 13.767 ms | 🟡 13.105 ms | 0.37x | **1.58x** | **370.0 KB** | 2,564.0 KB |
| `dromaeo-core-eval-modern` | 🟢 **5.037 ms** | 🔴 20.285 ms | ⚫ 21.017 ms | 🟠 13.094 ms | 🟡 12.248 ms | 0.38x | **1.55x** | **368.5 KB** | 2,562.6 KB |
| `dromaeo-object-array` | 🟡 31.195 ms | ⚫ 60.213 ms | 🔴 56.057 ms | 🟢 **27.115 ms** | 🟠 33.887 ms | **1.15x** | **2.22x** | 9,169.1 KB | **8,473.1 KB** |
| `dromaeo-object-array-modern` | 🟠 40.473 ms | ⚫ 61.011 ms | 🔴 60.706 ms | 🟡 26.231 ms | 🟢 **25.794 ms** | **1.54x** | **2.33x** | 9,169.3 KB | **8,473.5 KB** |
| `dromaeo-object-regexp` | 🟢 **126.808 ms** | 🔴 276.865 ms | ⚫ 572.913 ms | 🟡 131.679 ms | 🟠 136.205 ms | 0.96x | **2.10x** | **64,099.0 KB** | 92,068.1 KB |
| `dromaeo-object-regexp-modern` | 🟠 143.467 ms | 🔴 280.530 ms | ⚫ 578.794 ms | 🟡 139.238 ms | 🟢 **135.003 ms** | **1.03x** | **2.01x** | **63,815.3 KB** | 92,871.9 KB |
| `dromaeo-object-string` | ⚫ 66.808 ms | 🟢 **29.233 ms** | 🟡 33.108 ms | 🔴 58.387 ms | 🟠 51.680 ms | **1.14x** | 0.50x | 21,641.2 KB | **13,340.9 KB** |
| `dromaeo-object-string-modern` | ⚫ 94.913 ms | 🟡 32.424 ms | 🟢 **31.626 ms** | 🔴 53.498 ms | 🟠 50.707 ms | **1.77x** | 0.61x | 21,513.4 KB | **13,080.8 KB** |
| `dromaeo-string-base64` | ⚫ 44.085 ms | 🟢 **11.497 ms** | 🟡 17.330 ms | 🔴 22.182 ms | 🟠 21.601 ms | **1.99x** | 0.52x | **1,726.9 KB** | 2,750.3 KB |
| `dromaeo-string-base64-modern` | ⚫ 46.866 ms | 🟢 **13.693 ms** | 🟡 17.589 ms | 🔴 22.245 ms | 🟠 21.440 ms | **2.11x** | 0.62x | **1,729.1 KB** | 2,749.3 KB |
| **Total (12/12)** | 🟠 **631.09 ms** | 🔴 **826.40 ms** | ⚫ **1,436.35 ms** | 🟡 **560.25 ms** | 🟢 **518.60 ms** | **1.13x** *(0.95x geomean)* | **1.48x** *(0.97x geomean)* | — | — |

### 3. `blood-browser` Kernels — BenchmarkDotNet `0.16.0-preview.2` Warm Persistent Realm (`WarmKernelBenchmarks`, `ShortRun`)

| Kernel | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `fib` | ⚫ 185.758 ms | 🟢 **2.980 ms** | 🔴 20.077 ms | 🟡 3.943 ms | 🟠 17.977 ms | **47.11x** | 0.76x | 23,568 B | **0 B** |
| `loops` | ⚫ 70.632 ms | 🟡 2.667 ms | 🟠 15.957 ms | 🟢 **2.394 ms** | 🔴 33.950 ms | **29.50x** | **1.11x** | 80 B | **0 B** |
| `mono` | ⚫ 54.541 ms | 🟢 **2.117 ms** | 🟠 10.047 ms | 🟡 3.195 ms | 🔴 14.655 ms | **17.07x** | 0.66x | 7,672,512 B | **0 B** |
| `regex` *(Regine 0.3.1)* | ⚫ 14.681 ms | 🟢 **2.088 ms** | 🔴 8.777 ms | 🟠 7.386 ms | 🟡 7.219 ms | **1.99x** | 0.28x | **248 B** | 2,072 B |
| `json` | 🟠 4.605 ms | 🟢 **2.091 ms** | 🟡 2.128 ms | ⚫ 6.699 ms | 🔴 6.563 ms | 0.69x | 0.31x | 1,533,554 B | **1,401,901 B** |

- **Cold 26-kernel fresh-realm eval (`--quick`)**: 🟢 **279.72 ms** (`V8`) · 🟡 **374.08 ms** (`SharpES`) · 🟠 **378.32 ms** (`V8 (no JIT)`) · 🔴 **411.67 ms** (`SharpES (no JIT)`) · ⚫ **1,218.03 ms** (`Jint 4.18.2`) — SharpES is **3.26x total / 3.21x geomean vs Jint** and **0.75x total / 0.98x geomean vs V8** (58.72 MB vs 107.71 MB managed alloc).

### 4. Hot Compute & Property Kernels (Cold Fresh Realm, `--quick`, Linux x64)

| Kernel | Jint 4.18.2 (ms) | V8 (ms) | V8 (no JIT) (ms) | SharpES (ms) | SharpES (no JIT) (ms) | JIT Speedup | SharpES vs Jint | SharpES vs V8 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `double` | ⚫ 54.44 | 🟡 5.07 | 🟠 16.61 | 🟢 **1.52** | 🔴 19.86 | **13.07x** | **35.82x** | **3.34x** |
| `loops` | ⚫ 64.58 | 🟡 5.49 | 🟠 19.79 | 🟢 **3.05** | 🔴 32.79 | **10.75x** | **21.17x** | **1.80x** |
| `leaf` | ⚫ 55.17 | 🟡 4.25 | 🟠 8.78 | 🟢 **2.15** | 🔴 14.17 | **6.59x** | **25.66x** | **1.98x** |
| `mono` | ⚫ 53.58 | 🟡 4.79 | 🟠 13.21 | 🟢 **3.73** | 🔴 15.74 | **4.22x** | **14.36x** | **1.28x** |
| `fib` | ⚫ 194.38 | 🟡 7.24 | 🔴 22.79 | 🟢 **4.59** | 🟠 17.86 | **3.89x** | **42.35x** | **1.58x** |
| `poly` | ⚫ 39.27 | 🟢 **5.65** | 🟠 14.16 | 🟡 6.00 | 🔴 21.41 | **3.57x** | **6.55x** | 0.94x |
| `closure` | ⚫ 27.81 | 🟡 4.77 | 🟠 5.94 | 🟢 **1.94** | 🔴 6.39 | **3.29x** | **14.34x** | **2.46x** |
| `prototype` | ⚫ 48.87 | 🟡 4.45 | 🔴 10.37 | 🟢 **2.88** | 🟠 8.65 | **3.00x** | **16.97x** | **1.55x** |
| `dense` | ⚫ 76.20 | 🟢 **6.03** | 🟠 17.37 | 🟡 7.84 | 🔴 22.01 | **2.81x** | **9.72x** | 0.77x |

*(With `MicroJit 0.3.2`, native execution works across Linux, Windows, and macOS — including Apple Silicon CoreCLR via `mach_vm_remap` dual-mapping and Hardened Runtime capability probing via `JitCompiler.IsNativeJitSupported`; see [`DEVIATIONS.md`](DEVIATIONS.md#2-optional-opt-out-tiered-jit-sebastienrosmicrojit).)*
