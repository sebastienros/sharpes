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
   - `RegExp` + `String.prototype` regex methods + early syntax validation powered by **`Regine 0.1.1`** (SIMD prefilters, Tier-1 IL JIT, linear-time Lazy DFA/PikeVM ReDoS fallback, inline `lastIndex` slot, lazy Annex B statics, SIMD Latin-1 widening + single-conversion `@@match`/`@@replace`/`@@split` fast paths).
   - `Object`, `Function`, `Boolean`, `Symbol`, `Error` (+ 8 subclasses & stack traces), `Proxy`, `Reflect`, `Array` (+ dense fast paths & Powersort/TimSort), `Iterator` (+ ES2025 iterator helpers), `Map`, `Set` (+ ES2025 set ops), `WeakMap`, `WeakSet`, `WeakRef`, `FinalizationRegistry`, `Promise` (+ microtask queue), `Number`, `Math` (+ fdlibm `expm1`, `sumPrecise`, `f16round`), `BigInt`, `String` (+ full Unicode SpecialCasing, Greek Final Sigma, NFC `localeCompare`), `JSON`, `Date`, `ArrayBuffer`, `SharedArrayBuffer`, `DataView`, all 12 `TypedArray`s (`Int8Array`..`Float64Array`/`BigInt64Array`/`BigUint64Array`/`Float16Array`), `Atomics`, `DisposableStack`, `AsyncDisposableStack`, multi-realm support (`CreateRealm`), classes/private fields, generators, async/await, and `eval`.
6. **Optional Opt-Out Tiered JIT via `MicroJit` (`src/SharpES/Jit/`)**
   - Toggleable via `RuntimeOptions.EnableJit = true/false` (default `true`; opt-out like V8 `--no-opt`).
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

# Quick side-by-side comparisons vs Jint 4.18.2 (fresh realm per eval)
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick            # 26 blood-browser kernels
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-sunspider  # 26 SunSpider scripts
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-dromaeo    # 12 Dromaeo scripts (classic + modern)
dotnet run --project benchmarks/SharpES.Benchmarks/SharpES.Benchmarks.csproj -c Release -- --quick-all        # all three suites

# BenchmarkDotNet 0.16.0-preview.2 suites ([MemoryDiagnoser] vs Jint 4.18.2)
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

## Measured Performance vs Jint 4.18.2 (`.NET 11.0.0`, Apple M4 Pro, Arm64)

### 1. SunSpider (26 scripts, `--quick-sunspider`, fresh realm, median of 5)

- **Total time (26/26 OK)**: **523.86 ms** (SharpES Interpreter) vs **991.99 ms** (Jint 4.18.2) — **1.89x faster total / 2.04x geometric mean**.
- **Total managed allocation**: **215.28 MB** (SharpES) vs **456.20 MB** (Jint) — **53% less allocation**.
- Standouts vs Jint: `controlflow-recursive` **8.68x**, `access-fannkuch` **5.14x**, `string-fasta` **3.94x**, `bitops-3bit-bits-in-byte` **3.59x**, `access-nsieve` **3.39x**, `math-cordic` **3.29x**, `access-nbody` **3.26x** (100x less alloc), `3d-cube` **3.17x**, `crypto-sha1` **3.07x**, `crypto-md5` **2.93x**, `access-binary-trees` **2.51x**, `math-spectral-norm` **2.40x**, `crypto-aes` **2.28x**, `string-base64` **2.24x**, `3d-raytrace` **2.21x**, `string-tagcloud` **2.09x**, `bitops-bits-in-byte` **2.08x**, `3d-morph` **1.63x**, `string-validate-input` **1.56x**, `string-unpack-code` **1.32x**, `date-format-xparb` **1.26x**.

### 2. Dromaeo (12 scripts: classic + `-modern`, BenchmarkDotNet `0.16.0-preview.2`, `[MemoryDiagnoser]`)

| Script | Jint 4.18.2 Mean | SharpES Mean | Speedup | Jint Alloc | SharpES Alloc | Alloc Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `dromaeo-3d-cube` | 3.652 ms | **1.679 ms** | **2.18x** | 1,754.5 KB | **1,567.7 KB** | **0.89x** |
| `dromaeo-3d-cube-modern` | 3.586 ms | **1.649 ms** | **2.17x** | 1,680.7 KB | **1,595.1 KB** | **0.95x** |
| `dromaeo-core-eval` | **1.372 ms** | 2.666 ms | 0.51x | **370.1 KB** | 2,502.1 KB | 6.76x |
| `dromaeo-core-eval-modern` | **1.287 ms** | 2.729 ms | 0.47x | **368.6 KB** | 2,500.7 KB | 6.78x |
| `dromaeo-object-array` | 7.976 ms | **5.156 ms** | **1.55x** | 9,169.0 KB | **8,453.5 KB** | **0.92x** |
| `dromaeo-object-array-modern` | 10.533 ms | **4.998 ms** | **2.11x** | 9,169.5 KB | **8,453.9 KB** | **0.92x** |
| `dromaeo-object-regexp` | **34.090 ms** | 34.742 ms | 0.98x | **64,022.9 KB** | 92,374.0 KB | 1.44x |
| `dromaeo-object-regexp-modern` | 36.488 ms | **34.365 ms** | **1.06x** | **63,851.1 KB** | 92,681.9 KB | 1.45x |
| `dromaeo-object-string` | 22.348 ms | **13.720 ms** | **1.63x** | 21,682.8 KB | **12,451.8 KB** | **0.57x** |
| `dromaeo-object-string-modern` | 27.890 ms | **12.918 ms** | **2.16x** | 21,481.1 KB | **12,474.7 KB** | **0.58x** |
| `dromaeo-string-base64` | 10.804 ms | **4.933 ms** | **2.19x** | **1,727.1 KB** | 2,737.1 KB | 1.58x |
| `dromaeo-string-base64-modern` | 11.555 ms | **5.026 ms** | **2.30x** | **1,729.2 KB** | 2,736.1 KB | 1.58x |
| **Total (12/12)** | **171.58 ms** | **124.58 ms** | **1.38x** *(1.47x geomean)* | — | — | — |

### 3. `blood-browser` Kernels — BenchmarkDotNet `0.16.0-preview.2` Warm Persistent Realm (`WarmKernelBenchmarks`, `ShortRun`)

| Kernel | Jint 4.18.2 Mean | SharpES Mean | Speedup | Jint Alloc | SharpES Alloc | Alloc Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `fib` | 42.419 ms | **3.590 ms** | **11.82x** | 23,568 B | **0 B** | **0.00x** |
| `mono` | 12.855 ms | **2.815 ms** | **4.57x** | 7,672,512 B | **0 B** | **0.00x** |
| `loops` | 15.105 ms | **4.549 ms** | **3.32x** | 80 B | **0 B** | **0.00x** |
| `regex` *(Regine)* | 3.496 ms | **1.497 ms** | **2.34x** | 248 B | **24 B** | **0.10x** |
| `json` | 1.180 ms | 1.425 ms | 0.83x | 1,533,522 B | **1,401,935 B** | **0.91x** |

- **Cold 26-kernel fresh-realm eval (`--quick`)**: **117.18 ms** (SharpES) vs **383.61 ms** (Jint 4.18.2) — **3.27x total / 2.36x geomean**, 57.40 MB vs 108.81 MB alloc.

### 4. NativeAOT (`osx-arm64`) — Native ARM64 `MicroJit` vs SharpES Interpreter (Cold Fresh Realm)

| Kernel | SharpES Interp (ms) | SharpES Native ARM64 MicroJit (ms) | JIT Speedup over Interp |
| --- | ---: | ---: | ---: |
| `loops` | 6.28 | **2.00** | **3.14x** |
| `leaf` | 2.54 | **1.01** | **2.52x** |
| `double` | 5.25 | **2.15** | **2.45x** |
| `closure` | 1.25 | **0.62** | **2.02x** |
| `mono` | 3.53 | **1.90** | **1.86x** |
| `poly` | 5.28 | **2.96** | **1.78x** |
| `prototype` | 2.24 | **1.40** | **1.60x** |
| `fib` | 3.95 | **2.52** | **1.57x** |
| `dense` | 4.64 | **3.70** | **1.26x** |

*(Note: on macOS ARM64 CoreCLR, an upstream `MicroJit 0.2.0` `MAP_JIT` write-protection constraint prevents native slab writes from RyuJIT-compiled managed code; see [`DEVIATIONS.md`](DEVIATIONS.md#2-optional-opt-out-tiered-jit-sebastienrosmicrojit).)*
