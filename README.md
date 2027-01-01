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
   - Powered by **`MicroJit 0.4.2`** and toggleable via `RuntimeOptions.EnableJit = true/false` (default `true`; opt-out like V8 `--no-opt`), with optional `RuntimeOptions.JitOptimization` (`O0`–`Oz`) and `RuntimeOptions.JitTiering` overrides.
   - Compiles hot recursive functions (Tier 1A) and long exact-count OSR loops directly at `O2`, while shorter/nested OSR loops, string-interop loops, and Tier 1A general functions (up to 16 parameters) use MicroJit's adaptive `O1 → O2` background tiering.
   - Uses MicroJit 0.4.2's zero-reflection managed interop (`ClrObjectLayout`, `JitField.Class` on embedded `ArenaVec<T>` fields, cooperative `IrType.ObjPtr` + `ObjSliceWindow` zero-copy OSR register frames on `Stack.Items`, direct `Latin.Items`/`Wide.Items` string arena reads for `str.length`/`str[i]`/`charCodeAt`/`charAt`, typed `InvokeWithReadOnlySpan<ulong>`/`InvokeWithSpan<ulong>`, and hoisted `CheckBufWindow` heap guards) over SharpES's flat `ulong[]` arena heap with exact instruction-level deopt/bailout.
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

# Run full xUnit v3 MTP v2 unit & differential test suite (212 tests: CoreMemory, Parser/Lazy, Builtins, VM, MicroJit, 26 kernels, 26 SunSpider, 12 Dromaeo)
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

## Measured Performance vs Jint 4.18.2 & V8 (`.NET 11.0.1`, Intel Xeon 2.30 GHz, Linux x64, `Regine 0.3.1`, `MicroJit 0.4.2`, `ClearScript.V8 7.5.1.1`)

*(Rank colors per row, fastest → slowest: 🟢 1st · 🟡 2nd · 🟠 3rd · 🔴 4th · ⚫ 5th. Both `SharpES` and `V8` are measured with their default JIT enabled alongside `SharpES (no JIT)` (`EnableJit = false`, which disables both SharpES's MicroJit tier and Regine's MicroJit/IL JIT tiers) and `V8 (no JIT)` (`V8GlobalFlags.DisableJITCompilation`). ClearScript V8 allocates its JS heap natively outside the CLR GC, so managed allocation comparisons are shown between SharpES and Jint; fresh-realm benchmarks construct and dispose a fresh `V8ScriptEngine` per eval, matching Jint's `EngineComparisonBenchmark`.)*

### 1. SunSpider (26 scripts, `--quick-sunspider`, fresh realm, median of 5)

- **Total time (26/26 OK)**: 🟢 **363.32 ms** (`V8`) · 🟡 **851.08 ms** (`V8 (no JIT)`) · 🟠 **2,017.51 ms** (`SharpES`) · 🔴 **2,044.62 ms** (`SharpES (no JIT)`) · ⚫ **3,773.44 ms** (`Jint 4.18.2`) — SharpES is **1.87x faster total / 2.20x geomean vs Jint** (0.18x total / 0.22x geomean vs V8), and **27 ms faster overall with JIT enabled**.
- **Total managed allocation**: **222.19 MB** (`SharpES`) vs **456.21 MB** (`Jint`) — **51% less allocation**.
- Standouts (`SharpES` vs `Jint`): `controlflow-recursive` **43.59x** (**2.39x faster than V8**), `access-binary-trees` **4.14x**, `access-nsieve` **3.91x** (**1.47x over no-JIT**), `bitops-bits-in-byte` **3.60x** (**1.77x over no-JIT**), `math-spectral-norm` **3.44x** (**1.37x over no-JIT**), `access-fannkuch` **3.41x**, `access-nbody` **3.30x** (92x less alloc), `bitops-3bit-bits-in-byte` **3.26x**, `math-cordic` **3.23x**, `crypto-sha1` **3.11x**, `crypto-md5` **2.95x**, `string-fasta` **2.68x**, `3d-morph` **2.45x**, `3d-raytrace` **2.39x**, `string-tagcloud` **2.04x**, `crypto-aes` **1.79x**, `string-unpack-code` **1.68x**, `string-base64` **1.64x**, `string-validate-input` **1.48x**, `regexp-dna` **1.41x** (**1.24x over no-JIT**), `3d-cube` **1.34x**.

### 2. Dromaeo (12 scripts: classic + `-modern`, BenchmarkDotNet `0.16.0-preview.2`, `[MemoryDiagnoser]`, `ShortRun`)

| Script | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `dromaeo-3d-cube` | 🔴 13.421 ms | 🟡 10.905 ms | ⚫ 15.475 ms | 🟠 11.676 ms | 🟢 **9.484 ms** | **1.15x** | 0.93x | **1,754.3 KB** | 1,963.0 KB |
| `dromaeo-3d-cube-modern` | 🔴 14.002 ms | 🟠 11.253 ms | ⚫ 21.097 ms | 🟡 10.832 ms | 🟢 **9.602 ms** | **1.29x** | **1.04x** | **1,680.5 KB** | 1,986.8 KB |
| `dromaeo-core-eval` | 🟢 **4.993 ms** | 🔴 21.339 ms | ⚫ 21.398 ms | 🟠 13.984 ms | 🟡 13.917 ms | 0.36x | **1.53x** | **369.9 KB** | 2,585.7 KB |
| `dromaeo-core-eval-modern` | 🟢 **4.961 ms** | 🔴 21.824 ms | ⚫ 21.920 ms | 🟡 12.937 ms | 🟠 13.537 ms | 0.38x | **1.69x** | **368.5 KB** | 2,584.3 KB |
| `dromaeo-object-array` | 🟠 33.183 ms | ⚫ 71.514 ms | 🔴 64.625 ms | 🟢 **27.685 ms** | 🟡 29.389 ms | **1.20x** | **2.58x** | 9,168.8 KB | **8,476.2 KB** |
| `dromaeo-object-array-modern` | 🟠 45.959 ms | ⚫ 64.370 ms | 🔴 58.023 ms | 🟢 **28.463 ms** | 🟡 29.259 ms | **1.61x** | **2.26x** | 9,169.3 KB | **8,476.6 KB** |
| `dromaeo-object-regexp` | 🟡 141.50 ms | 🔴 286.96 ms | ⚫ 607.61 ms | 🟠 141.52 ms | 🟢 **137.42 ms** | 1.00x | **2.03x** | **64,079.4 KB** | 92,752.7 KB |
| `dromaeo-object-regexp-modern` | 🟠 147.80 ms | 🔴 304.57 ms | ⚫ 583.43 ms | 🟡 144.99 ms | 🟢 **141.00 ms** | **1.02x** | **2.10x** | **63,963.0 KB** | 92,435.2 KB |
| `dromaeo-object-string` | ⚫ 75.91 ms | 🟢 **35.49 ms** | 🟡 37.09 ms | 🟠 53.11 ms | 🔴 54.45 ms | **1.43x** | 0.67x | 21,675.9 KB | **13,248.4 KB** |
| `dromaeo-object-string-modern` | ⚫ 96.70 ms | 🟡 35.18 ms | 🟢 **32.11 ms** | 🟠 48.63 ms | 🔴 51.38 ms | **1.99x** | 0.72x | 21,467.2 KB | **13,066.6 KB** |
| `dromaeo-string-base64` | ⚫ 43.16 ms | 🟢 **14.06 ms** | 🟡 19.64 ms | 🔴 26.98 ms | 🟠 22.17 ms | **1.60x** | 0.52x | **1,726.9 KB** | 3,472.1 KB |
| `dromaeo-string-base64-modern` | ⚫ 45.49 ms | 🟢 **13.10 ms** | 🟡 18.45 ms | 🟠 25.72 ms | 🔴 36.80 ms | **1.77x** | 0.51x | **1,729.1 KB** | 3,461.8 KB |
| **Total (12/12)** | 🟠 **667.06 ms** | 🔴 **890.56 ms** | ⚫ **1,500.86 ms** | 🟢 **546.53 ms** | 🟡 **548.41 ms** | **1.22x** *(1.10x geomean)* | **1.63x** *(1.19x geomean)* | — | — |

### 3. `blood-browser` Kernels — BenchmarkDotNet `0.16.0-preview.2` Warm Persistent Realm (`WarmKernelBenchmarks`, `ShortRun`)

| Kernel | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `fib` | ⚫ 167.025 ms | 🟡 2.923 ms | 🔴 19.916 ms | 🟢 **2.729 ms** | 🟠 17.755 ms | **61.20x** | **1.07x** | 23,568 B | **0 B** |
| `loops` | ⚫ 72.954 ms | 🟡 2.892 ms | 🟠 15.834 ms | 🟢 **1.793 ms** | 🔴 28.043 ms | **40.69x** | **1.61x** | 80 B | **64 B** |
| `mono` | ⚫ 56.275 ms | 🟢 **2.107 ms** | 🟠 10.470 ms | 🟡 2.756 ms | 🔴 18.709 ms | **20.42x** | 0.76x | 7,672,512 B | **32 B** |
| `regex` *(Regine 0.3.1)* | ⚫ 14.704 ms | 🟢 **3.244 ms** | 🔴 9.353 ms | 🟡 7.505 ms | 🟠 8.859 ms | **1.96x** | 0.43x | **248 B** | 2,072 B |
| `json` | 🟠 4.716 ms | 🟡 2.064 ms | 🟢 **2.049 ms** | ⚫ 6.885 ms | 🔴 6.728 ms | 0.68x | 0.30x | 1,533,527 B | **1,401,901 B** |

- **Cold 26-kernel fresh-realm eval (`--quick`)**: 🟢 **286.53 ms** (`SharpES`) · 🟡 **293.34 ms** (`V8`) · 🟠 **400.82 ms** (`V8 (no JIT)`) · 🔴 **428.69 ms** (`SharpES (no JIT)`) · ⚫ **1,180.73 ms** (`Jint 4.18.2`) — SharpES is **4.12x total / 3.39x geomean vs Jint**, **1.02x total / 1.12x geomean vs V8**, and **1.50x faster than `SharpES (no JIT)`** (58.47 MB vs 107.71 MB managed alloc).

### 4. Hot Compute & Property Kernels (Cold Fresh Realm, `--quick`, Linux x64)

| Kernel | Jint 4.18.2 (ms) | V8 (ms) | V8 (no JIT) (ms) | SharpES (ms) | SharpES (no JIT) (ms) | JIT Speedup | SharpES vs Jint | SharpES vs V8 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `loops` | ⚫ 66.20 | 🟡 5.82 | 🟠 19.81 | 🟢 **2.57** | 🔴 25.60 | **9.96x** | **25.72x** | **2.26x** |
| `double` | ⚫ 56.43 | 🟡 5.99 | 🟠 17.31 | 🟢 **2.15** | 🔴 18.30 | **8.51x** | **26.26x** | **2.79x** |
| `poly` | ⚫ 39.24 | 🟡 8.02 | 🟠 14.88 | 🟢 **4.99** | 🔴 24.68 | **4.95x** | **7.86x** | **1.61x** |
| `mono` | ⚫ 61.02 | 🟡 5.65 | 🟠 13.80 | 🟢 **3.88** | 🔴 18.89 | **4.87x** | **15.72x** | **1.46x** |
| `fib` | ⚫ 169.93 | 🟡 6.72 | 🔴 24.19 | 🟢 **3.77** | 🟠 17.85 | **4.73x** | **45.13x** | **1.79x** |
| `leaf` | ⚫ 55.22 | 🟡 5.04 | 🟠 9.08 | 🟢 **2.54** | 🔴 10.15 | **4.00x** | **21.71x** | **1.98x** |
| `dense` | ⚫ 75.56 | 🟢 **5.78** | 🟠 16.92 | 🟡 6.42 | 🔴 23.60 | **3.68x** | **11.77x** | 0.90x |
| `prototype` | ⚫ 51.22 | 🟡 4.72 | 🔴 11.11 | 🟢 **2.89** | 🟠 8.67 | **3.00x** | **17.71x** | **1.63x** |
| `closure` | ⚫ 27.84 | 🟡 5.11 | 🔴 11.69 | 🟢 **3.48** | 🟠 6.61 | **1.90x** | **8.00x** | **1.47x** |

*(With `MicroJit 0.4.2`, native execution works across Linux, Windows, and macOS — including Apple Silicon CoreCLR via `mach_vm_remap` dual-mapping and Hardened Runtime capability probing via `JitCompiler.IsNativeJitSupported`; see [`DEVIATIONS.md`](DEVIATIONS.md#2-optional-opt-out-tiered-jit-sebastienrosmicrojit).)*
