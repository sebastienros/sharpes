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

*(Rank colors per row, fastest → slowest: 🟢 1st · 🟡 2nd · 🟠 3rd · 🔴 4th · ⚫ 5th. Both `SharpES` and `V8` are measured with their default JIT enabled alongside `SharpES (no JIT)` (`EnableJit = false`, which disables both SharpES's MicroJit tier and Regine's MicroJit/IL JIT tiers) and `V8 (no JIT)` (`V8GlobalFlags.DisableJITCompilation`). ClearScript V8 allocates its JS heap natively outside the CLR GC, so managed allocation comparisons are shown between SharpES and Jint; fresh-realm benchmarks construct and dispose a fresh `V8ScriptEngine` per eval, matching Jint's `EngineComparisonBenchmark`.)*

### 1. SunSpider (26 scripts, `--quick-sunspider`, fresh realm, median of 5)

- **Total time (26/26 OK)**: 🟢 **348.21 ms** (`V8`) · 🟡 **830.47 ms** (`V8 (no JIT)`) · 🟠 **1,968.59 ms** (`SharpES`) · 🔴 **2,054.85 ms** (`SharpES (no JIT)`) · ⚫ **3,737.46 ms** (`Jint 4.18.2`) — SharpES is **1.90x faster total / 2.25x geomean vs Jint** (0.18x total / 0.22x geomean vs V8), and **86 ms faster overall with JIT enabled**.
- **Total managed allocation**: **218.71 MB** (`SharpES`) vs **455.93 MB** (`Jint`) — **52% less allocation**.
- Standouts (`SharpES` vs `Jint`): `controlflow-recursive` **34.61x** (**1.70x faster than V8**), `access-nsieve` **3.88x**, `access-binary-trees` **3.79x**, `bitops-bits-in-byte` **3.59x** (**1.77x over no-JIT**), `math-spectral-norm` **3.57x** (**1.34x over no-JIT**), `access-fannkuch` **3.51x**, `math-cordic` **3.46x**, `crypto-sha1` **3.22x**, `crypto-md5` **3.19x**, `bitops-3bit-bits-in-byte` **3.11x**, `access-nbody` **2.85x** (92x less alloc), `string-fasta` **2.53x**, `3d-cube` **2.49x** (**1.09x over no-JIT**), `3d-raytrace` **2.35x**, `3d-morph` **2.16x**, `string-base64` **1.91x**, `string-tagcloud` **1.86x**, `crypto-aes` **1.83x**, `regexp-dna` **1.62x** (**1.68x over no-JIT**), `string-unpack-code` **1.52x**, `string-validate-input` **1.48x**.

### 2. Dromaeo (12 scripts: classic + `-modern`, BenchmarkDotNet `0.16.0-preview.2`, `[MemoryDiagnoser]`, `ShortRun`)

| Script | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `dromaeo-3d-cube` | 🔴 13.566 ms | 🟠 11.882 ms | ⚫ 15.327 ms | 🟡 10.676 ms | 🟢 **9.570 ms** | **1.27x** | **1.11x** | **1,754.3 KB** | 2,014.2 KB |
| `dromaeo-3d-cube-modern` | 🔴 13.430 ms | 🟠 10.674 ms | ⚫ 14.358 ms | 🟡 10.391 ms | 🟢 **9.347 ms** | **1.29x** | **1.03x** | **1,680.5 KB** | 2,038.0 KB |
| `dromaeo-core-eval` | 🟢 **4.947 ms** | ⚫ 22.307 ms | 🔴 22.145 ms | 🟠 14.204 ms | 🟡 13.718 ms | 0.35x | **1.57x** | **370.0 KB** | 2,582.9 KB |
| `dromaeo-core-eval-modern` | 🟢 **5.123 ms** | 🔴 21.896 ms | ⚫ 22.697 ms | 🟡 12.797 ms | 🟠 13.015 ms | 0.40x | **1.71x** | **368.5 KB** | 2,581.4 KB |
| `dromaeo-object-array` | 🟠 30.841 ms | ⚫ 64.402 ms | 🔴 58.666 ms | 🟢 **29.227 ms** | 🟡 29.245 ms | **1.06x** | **2.20x** | 9,169.2 KB | **8,475.5 KB** |
| `dromaeo-object-array-modern` | 🟠 48.297 ms | ⚫ 66.763 ms | 🔴 62.492 ms | 🟢 **27.938 ms** | 🟡 28.119 ms | **1.73x** | **2.39x** | 9,169.3 KB | **8,475.9 KB** |
| `dromaeo-object-regexp` | 🟢 **134.43 ms** | 🔴 286.79 ms | ⚫ 567.15 ms | 🟠 143.08 ms | 🟡 140.91 ms | 0.94x | **2.00x** | **64,064.2 KB** | 92,258.3 KB |
| `dromaeo-object-regexp-modern` | 🟠 143.14 ms | 🔴 287.95 ms | ⚫ 597.04 ms | 🟡 135.15 ms | 🟢 **134.25 ms** | **1.06x** | **2.13x** | **63,878.3 KB** | 92,586.8 KB |
| `dromaeo-object-string` | ⚫ 66.83 ms | 🟢 **32.23 ms** | 🟡 34.99 ms | 🔴 61.43 ms | 🟠 54.68 ms | **1.09x** | 0.52x | 21,641.8 KB | **12,512.4 KB** |
| `dromaeo-object-string-modern` | ⚫ 94.11 ms | 🟡 34.44 ms | 🟢 **33.70 ms** | 🟠 52.72 ms | 🔴 53.00 ms | **1.79x** | 0.65x | 21,502.6 KB | **12,511.7 KB** |
| `dromaeo-string-base64` | ⚫ 42.21 ms | 🟢 **13.81 ms** | 🟡 20.20 ms | 🔴 27.95 ms | 🟠 23.40 ms | **1.51x** | 0.49x | **1,726.9 KB** | 2,768.6 KB |
| `dromaeo-string-base64-modern` | ⚫ 45.56 ms | 🟢 **14.95 ms** | 🟡 19.96 ms | 🔴 22.12 ms | 🟠 22.10 ms | **2.06x** | 0.68x | **1,729.1 KB** | 2,767.6 KB |
| **Total (12/12)** | 🟠 **642.48 ms** | 🔴 **868.09 ms** | ⚫ **1,468.73 ms** | 🟡 **547.68 ms** | 🟢 **531.35 ms** | **1.17x** *(1.08x geomean)* | **1.59x** *(1.19x geomean)* | — | — |

### 3. `blood-browser` Kernels — BenchmarkDotNet `0.16.0-preview.2` Warm Persistent Realm (`WarmKernelBenchmarks`, `ShortRun`)

| Kernel | Jint 4.18.2 | V8 | V8 (no JIT) | SharpES | SharpES (no JIT) | SharpES vs Jint | SharpES vs V8 | Jint Alloc | SharpES Alloc |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `fib` | ⚫ 166.665 ms | 🟢 **2.967 ms** | 🔴 20.273 ms | 🟡 3.867 ms | 🟠 17.659 ms | **43.10x** | 0.77x | 23,568 B | **0 B** |
| `loops` | ⚫ 67.933 ms | 🟡 2.742 ms | 🟠 15.960 ms | 🟢 **2.446 ms** | 🔴 26.241 ms | **27.77x** | **1.12x** | 80 B | **0 B** |
| `mono` | ⚫ 55.658 ms | 🟢 **2.044 ms** | 🟠 10.057 ms | 🟡 3.460 ms | 🔴 19.172 ms | **16.09x** | 0.59x | 7,672,512 B | **0 B** |
| `regex` *(Regine 0.3.1)* | ⚫ 15.073 ms | 🟢 **2.052 ms** | 🔴 9.931 ms | 🟡 7.631 ms | 🟠 9.021 ms | **1.98x** | 0.27x | **248 B** | 2,072 B |
| `json` | 🟠 4.667 ms | 🟢 **2.034 ms** | 🟡 2.111 ms | 🔴 6.639 ms | ⚫ 6.904 ms | 0.70x | 0.31x | 1,533,527 B | **1,401,901 B** |

- **Cold 26-kernel fresh-realm eval (`--quick`)**: 🟢 **290.31 ms** (`SharpES`) · 🟡 **290.72 ms** (`V8`) · 🟠 **421.92 ms** (`SharpES (no JIT)`) · 🔴 **441.13 ms** (`V8 (no JIT)`) · ⚫ **1,135.18 ms** (`Jint 4.18.2`) — SharpES is **3.91x total / 3.35x geomean vs Jint**, **1.00x total / 1.15x geomean vs V8**, and **1.45x faster than `SharpES (no JIT)`** (58.58 MB vs 107.71 MB managed alloc).

### 4. Hot Compute & Property Kernels (Cold Fresh Realm, `--quick`, Linux x64)

| Kernel | Jint 4.18.2 (ms) | V8 (ms) | V8 (no JIT) (ms) | SharpES (ms) | SharpES (no JIT) (ms) | JIT Speedup | SharpES vs Jint | SharpES vs V8 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `double` | ⚫ 45.39 | 🟡 5.00 | 🟠 18.40 | 🟢 **1.68** | 🔴 20.60 | **12.26x** | **27.02x** | **2.98x** |
| `loops` | ⚫ 64.11 | 🟡 6.98 | 🟠 20.00 | 🟢 **3.45** | 🔴 26.60 | **7.71x** | **18.58x** | **2.02x** |
| `mono` | ⚫ 56.49 | 🟡 5.38 | 🟠 13.55 | 🟢 **4.25** | 🔴 18.86 | **4.44x** | **13.29x** | **1.27x** |
| `leaf` | ⚫ 60.53 | 🟡 4.52 | 🟠 9.59 | 🟢 **2.32** | 🔴 10.10 | **4.35x** | **26.09x** | **1.95x** |
| `fib` | ⚫ 169.45 | 🟡 7.53 | 🔴 24.45 | 🟢 **4.58** | 🟠 18.03 | **3.94x** | **37.00x** | **1.64x** |
| `poly` | ⚫ 38.25 | 🟢 **6.21** | 🟠 14.53 | 🟡 6.35 | 🔴 23.28 | **3.67x** | **6.02x** | 0.98x |
| `prototype` | ⚫ 51.73 | 🟡 4.58 | 🔴 10.44 | 🟢 **2.91** | 🟠 9.16 | **3.15x** | **17.78x** | **1.57x** |
| `dense` | ⚫ 72.41 | 🟢 **5.74** | 🔴 32.09 | 🟡 7.90 | 🟠 24.58 | **3.11x** | **9.17x** | 0.73x |
| `closure` | ⚫ 26.74 | 🟡 5.63 | 🔴 7.41 | 🟢 **2.04** | 🟠 6.06 | **2.97x** | **13.11x** | **2.76x** |

*(With `MicroJit 0.3.2`, native execution works across Linux, Windows, and macOS — including Apple Silicon CoreCLR via `mach_vm_remap` dual-mapping and Hardened Runtime capability probing via `JitCompiler.IsNativeJitSupported`; see [`DEVIATIONS.md`](DEVIATIONS.md#2-optional-opt-out-tiered-jit-sebastienrosmicrojit).)*
