# Deviations from `blood-browser` (`pkg/engine/js`)

**SharpES** is a direct C# (`.NET 11.0`) port of the JavaScript engine from [`context-dot-dev/blood-browser`](https://github.com/context-dot-dev/blood-browser) (`pkg/engine/js`).

The core architecture is preserved **faithfully**:
- **Arena-based memory architecture**: Flat `ulong[]` heap (`Heap`), even-word cell addressing (`uint` indices, cell `0` sentinel empty list, 64-bit header word with kind/class/flags/size), bump allocator + 33 small free-lists + free runs, mark-and-sweep GC with ephemeron `WeakMap`/`WeakRef` handling and overlapping-substring text compaction, flat `byte[]` (`Latin`) and `ushort[]` (`Wide`) string arenas + lazy-flattened ropes, and flat 20-byte AST nodes (`AstProgram`).
- **Compact 64-bit NaN-boxed value representation**: Identical `JsValue` & `JsKey` bit encoding (`0x7FF8_0000_0000_0000` canonical NaN, tags `0xFFF9..0xFFFF`), plus identical fixed pre-allocated cells (`2` = `EMPTY_STRING`, `4..514` = 256 1-char Latin-1 strings, `516..746` = 116 `Sym.NAMES`, `748..776` = 15 well-known `Sym.SYMBOLS`).
- **Specialized register bytecode execution**: Identical 32-bit compact/wide/rare instruction encoding, register window layout (`0..4` frame slots, contiguous `ARG` prefix), non-recursive JS call stack, 4-way polymorphic + monomorphic `InlineOffset` `Site` caches with `HF_WATCHED`/`Epoch` prototype invalidation, `NameIC` (`TOP`/`SET_TOP`), direct lexical addressing (`SCOPED`/`SET_SCOPED`), `LOOP_LT`, `STEP_LOCAL`, `JFCMP`, `BARE_CALL`, `INVOKE`, `RECORD`, `SWITCH` hash table, `ENUM_NEXT`+`INDEX` fusion, `NEXT` array-iterator fast path, `InlineExpr`, `NumericLeaf`, `ScalarRun` integer side-stream VM, `QuickNative`, `ForwardCall`, and strict tail-call reuse.
- **Aggressive lazy evaluation**: `Settle`/`Reparse`/`Forget`/`Shed` lazy AST dropping (`KEEP_BELOW = 120`, inner function `ParseSpan` skipping), lazy function bytecode compilation, `HF_LAZY` function property materialization (`length`/`name`/`prototype`), `UNMADE` lazy unit string/key interning, lazy rope flattening, and lazy RegExp literal compilation.

Every deliberate deviation from the Blood source is documented below with its `.NET` engineering justification.

---

## 1. Regular Expression Engine (`sebastienros/regine` replacing `js.regexp`)

- **Blood implementation**: Custom 10-file regex engine (`regexp.blood`, `regexp_parse.blood`, `regexp_compile.blood`, `regexp_exec.blood`, `regexp_scan.blood`, `regexp_unicode.blood`, `regexp_data.blood`, ~3,970 LOC) invoked by `early_regex.blood` and `regexp_native.blood`.
- **SharpES implementation**: Integrates [`sebastienros/regine`](https://github.com/sebastienros/regine) (`Regine 0.3.1`) in [EarlyRegex.cs](src/SharpES/Parser/EarlyRegex.cs) and [RegExpBuiltins.cs](src/SharpES/Builtins/RegExpBuiltins.cs).
- **Justification**:
  1. Explicitly requested by the project specification.
  2. `Regine` provides full ES2025 + ES2024 `/v` (`unicodeSets`) + Annex B compliance, SIMD prefilters, 3-tier automatic tier-up (Tier-0 Irregexp bytecode, Tier-1 native `MicroJit` x64/ARM64 baseline JIT, Tier-2 `DynamicMethod` IL optimizing JIT), and an automatic $O(m \cdot n)$ Lazy DFA / PikeVM ReDoS fallback — avoiding ~4,000 lines of duplicated regex machinery while beating V8 on cold and hot workloads.
  3. Preserves blood-browser's exact `CLASS_REGEXP` 4-hidden-slot cell layout (`source`, `flags`, cache ticket seal, creating realm `F_REGEXP`) and lazy literal compilation (`CreateLiteral`), while adding three .NET-friendly fast paths:
     - **1 inline slot on `CLASS_REGEXP`** (`RootShape(..., CLASS_REGEXP, 4, 1)`): stores `lastIndex` inline at `o + 6` instead of allocating a separate overflow `KIND_LIST` cell for every `RegExp` instance, enabling a shape+epoch+realm-guarded `IsPlainRegExpExec` fast path in `RegExp.prototype.test`.
     - **Lazy Annex B `RegExp.$1..$9` / `lastMatch` / `leftContext` / `rightContext` statics**: stores raw match offsets in `RegExpCache` (rooting only the input string in `REGEXP_STATICS` slot 0) and materializes substring cells only if a script actually reads a legacy static property.
     - **Single-conversion `@@match` / `@@replace` / `@@split` fast paths (`IsPlainRegExpForSymbol`)**: guarded by `Epoch`, `Realm`, writable `lastIndex`, unmodified `exec`/`flags`/flag-getters/`constructor`/`@@species`, and primitive `limit`/replacement checks. Widens Latin-1 input once via SIMD `Vector128.Widen` (cached across consecutive calls on the same string when `GcCount` is unchanged), reuses `ItemsScratch`, short-circuits empty-pattern `/(?:)/` splits, and runs `Regine.RegExp.TryMatch` directly without allocating per-match JS arrays — passing **3,776/3,792 (99.58%)** of Test262 `built-ins/RegExp` (measured on `Regine 0.1.1`; 100% of implemented features, with all 16 remaining from the unimplemented Stage 2 `regexp-buffer-boundaries` proposal also unimplemented in `blood-browser`) while speeding up SunSpider `string-unpack-code` by 35x, `string-tagcloud` by 24x, and `regexp-dna` by 14x.

---

## 2. Optional Opt-Out Tiered JIT (`sebastienros/microjit`)

- **Blood implementation**: Pure interpreter + `ScalarRun` integer side-stream bytecode VM (no native machine-code JIT).
- **SharpES implementation**: Optional, opt-out Tiered JIT (`RuntimeOptions.EnableJit = true/false`, default `true`) in [`src/SharpES/Jit/`](src/SharpES/Jit/) powered by [`sebastienros/microjit`](https://github.com/sebastienros/microjit) (`MicroJit 0.4.2`), with `JsRuntime : IDisposable` to release executable slabs, configurable `RuntimeOptions.JitOptimization` / `RuntimeOptions.JitTiering`, and zero-reflection managed layout probing ([`RuntimeInteropLayout`](src/SharpES/Jit/RuntimeInteropLayout.cs) via `ClrObjectLayout.GetArrayLayout<T>()` and `JitField.Class` on embedded `ArenaVec<T>` fields).
  - **Tier 1A (Hot Functions)**: Compiles self-recursive integer scalar functions (`fib`) directly at `O2` to unboxed `I64` + native `CallLocalI64` recursion, plus hot leaf/property/closure/string functions up to 16 parameters (starting at `O1` with asynchronous background promotion to `O2` via MicroJit `TieringOptions`) with live parameter and straight-line `I32`/`F64` specialization, persistent `ExecutionHandle`s (`InvokeI64` when heap-free, `InvokeWithReadOnlySpan<ulong>`/`InvokeWithSpan<ulong>` for <= 4 scalar inputs, cooperative `InvokeWithObject`/`InvokeWithReadOnlyBytesAndObject`/`InvokeWithBytesAndObject` + hoisted `ObjSliceWindow` over `Stack.Items` for > 4 parameters or direct string arena reads), and a zero-overhead `FuncInfo.JitState` fast-skip byte for rejected functions.
  - **Tier 1B (Hot Loop OSR)**: Compiles hot loops (`LOOP_LT` / backward jumps after `Options.JitThreshold` iterations) directly against SharpES's managed register stack (`Stack.Items` via cooperative `IrType.ObjPtr` + hoisted `ObjSliceWindow`, eliminating any `KIND_RAW` heap transfer cell or C# copy loops), flat `ulong[]` arena heap (`BufferId(0)` passed read-only or writable only when needed, with hoisted `CheckBufWindow` guards on headers and read-modify-write slots), and string arenas (`Latin.Items` `byte[]` and lazy `Wide.Items` `ushort[]` for `str.length`, `str[i]`, `charCodeAt`, and `charAt`). Compiles long exact-count loops (`remainingTrips >= 4096`) and compact unbounded loops directly at `O2` while starting shorter/nested/string loops at `O1` with adaptive `O1 → O2` background tiering, using flat PC-indexed state/hit arrays (zero dictionary lookups), unboxed `I32`/`F64` locals, ECMAScript `ToInt32` double conversion for bitwise ops, monomorphic/4-way polymorphic shape guards, dense `CLASS_ARRAY` guards with live pre-checks against array-fill/non-array/sparse loops, static and dynamic trip-count profitability guards, inlined `Leaf`/`InlineExpr`/`charCodeAt`/`charAt` calls, and exact instruction-level bailout/deopt.
- **Justification**:
  1. Explicitly requested as a bonus opt-out feature (like V8 `--no-opt`). Setting `RuntimeOptions.EnableJit = false` disables all JIT profiling, compilation, and invocation across both SharpES's MicroJit tier and Regine's MicroJit/`DynamicMethod` IL tiers (`DisableIlCompilation = true`, `DisableMicroJitCompilation = true`), exercising pure interpreted execution with zero JIT code generation.
  2. **Host native capability gating (`JitCompiler.IsNativeJitSupported`)**: Starting with `MicroJit 0.3.2` (and enhanced in `0.4.2` with zero-reflection cooperative interop), native x64/ARM64 machine-code execution works across Linux, Windows, and macOS (including macOS Apple Silicon CoreCLR via `mach_vm_remap` dual-mapping and Hardened Runtime `CS_ENFORCEMENT` probing), delivering **1.90x–9.96x** speedups over SharpES's interpreter across cold JIT-compiled kernels on Linux x64 and **15.64x** in warm loops (**61.20x** vs Jint and **1.07x** faster than V8 on warm `fib`). SharpES compiles with `JitBackendKind.Auto` and gates `MicroJitTier` initialization on `JitCompiler.IsNativeJitSupported || Options.AllowJitInterpreterFallback` so hosts where native executable memory is unavailable stay on the faster SharpES register VM in production, while `MicroJitTests` sets `AllowJitInterpreterFallback = true` to verify full IR compilation, OSR, deopt, and `EmitArm64MachineCode`/`EmitX64MachineCode` parity everywhere.

---

## 3. Zero-Allocation Error Propagation (`Exc` + Sentinel Returns vs Blood `fails { Throw }`)

- **Blood implementation**: Functions declare `fails { Throw }` (and parser functions declare `fails { Bad }`), which Blood compiles as zero-cost tagged return values without stack unwinding.
- **SharpES implementation**:
  - Inside the VM and built-ins: fallible `JsValue`-returning methods return `JsValue.Empty` (a sentinel never visible to JS scripts) after storing the thrown value in `rt.Exc`; non-`JsValue` fallible methods return `bool` (`false` on throw) with `out` parameters. `UnwindFrames` catches JS exceptions via the explicit `Handlers` stack with **zero CLR exceptions thrown or allocated**. Only the public host entry point `JsRuntime.Evaluate(...)` throws a managed `JsException` if an exception escapes uncaught.
  - Inside the parser: `Parser` records `Failed` + `ErrMsg`/`ErrPos` flags internally instead of throwing on speculative cover-grammar failures, throwing `ParseSyntaxException` only at the top-level `JsParser.Parse` boundary.
- **Justification**: Throwing a CLR `Exception` triggers OS/CLR stack unwinding and object allocation (~2–5 µs per throw), which would destroy performance on exception-heavy JS workloads (such as `catch.js` with 5,000 throws, where SharpES runs **2.24x faster** and allocates **25x less** than Jint — 335 KB vs 8.28 MB).

---

## 4. Arena Containers, Inline Struct Arrays & Power-of-2 Heap Alignment

- **Blood implementation**: `Vec<T>` with value-type elements mutated in-place (`rt.shapes[s].flags |= ...`), fixed-size arrays in structs (`shapes: [u32; 4]`), and `REGION = 32768`-word heap growth.
- **SharpES implementation**:
  - Custom value-type `ArenaVec<T>` wrapping a raw `T[]` with `ref T this[int/uint]` indexers ([ArenaVec.cs](src/SharpES/Core/ArenaVec.cs)).
  - `[InlineArray(4)] public struct UInt4` for `Site.Shapes` and `Site.Slots` ([Runtime.cs](src/SharpES/Core/Runtime.cs)).
  - `JsRuntime` is a `sealed partial class` (replacing Blood's `mut rt: Runtime` linear struct) while all arena entries (`JsValue`, `JsKey`, `AstNode`, `Shape`, `Prop`, `Site`, `Frame`, `Handler`, `FuncInfo`, `NameIC`, `Desc`, etc.) remain flat blittable/compact structs.
  - `Heap` initializes `Bump = 2, BumpEnd = 8192` and aligns `AllocSlow` growth to exact power-of-2 / `REGION` boundaries rather than `end + 32768`; `ArenaVec.Resize` skips redundant `Array.Clear` when `Grow` just allocated a CLR-zeroed array.
  - `LatinRoom`/`WideRoom` use exact `EnsureCapacity(Count + n)` instead of Blood's `reserve(max(n, len + 4096))` (which stacked with `ArenaVec.Grow`'s doubling caused triple-growth).
- **Justification**:
  1. `.NET`'s `List<T>` indexer returns copies by value (preventing in-place struct mutation like `Shapes[s].Flags |= SF_CACHED`) and adds an extra object header + indirection on every hot-loop access. `ArenaVec<T>` exposes `Items` directly so `Dispatch` caches `ulong[]`/`JsValue[]`/`uint[]` in CPU registers.
  2. In Blood, `Vec` reserves raw OS memory without strict power-of-2 rounding; in .NET `ArenaVec`, cell 0's 2-word sentinel caused naive `end + 32768` growth to hit `2^k + 2` words on every grow, triggering an extra 2× managed array reallocation + copy on every single `REGION` boundary. Aligning `target` to power-of-2 boundaries halved managed heap allocations across allocation-heavy kernels.

---

## 5. Standalone Engine Decoupled from Browser Host (`web.Host`)

- **Blood implementation**: `pkg/engine/js` lives inside a browser engine and calls into `web.*` (`web.Host`, `web.node_projection`, `web.worlds`, `web.mark_trees`, `web.drop_wrappers`, `web.csp_eval`, `web.eval_code`, `web.lazy_global`, `web.Cause`, `web.SyncHook`). It also bundles browser-specific modules (`window_copy`, `script_cache`, `frame_program`, `checkpoint`, `trade`, `web_data`, `rejection_summary`) and optional large subsystems (`wasm*`, `intl*`, `temporal*`, `shadowrealm`, browser ES module fetcher).
- **SharpES implementation**:
  - Standalone ECMAScript engine with zero browser/DOM dependency.
  - Preserves extensibility via optional host callbacks on `JsRuntime`: `ExoticMod` (`CLASS_HOST_EXOTIC`/`CLASS_HOST_ALL`), `HostTraceFn`, and `HostFreeFn`.
  - Omitted browser-host modules and the optional `WebAssembly`, `Intl`, `Temporal`, `ShadowRealm`, and network ES module loader subsystems (keeping clean AST/parser support for ES modules and `ImportSourceHook` for future module-loader wiring).
- **Justification**: SharpES targets standalone .NET embedding (comparable to Jint), where browser DOM/CDP/network/WASM host coupling does not exist and would add significant startup memory and complexity without serving standalone JS execution.

---

## 6. Unicode Tables, Normalization, Casing & Substring Search (`Regine.Unicode` + .NET BCL vs `pkg/unorm`)

- **Blood implementation**: Custom `pkg/unorm` (`unidata.blood`, `normalize.blood`, `case.blood`, `properties.blood`) and custom `find.blood` linear substring scanner.
- **SharpES implementation**:
  - Lexer `ID_Start` / `ID_Continue`: uses `Regine.Unicode.UnicodeData.IsIdentifierStart` / `IsIdentifierPart` (V8 14.6-verified Unicode 17.0 tables already embedded in the `Regine` dependency).
  - `String.prototype.normalize`: uses `.NET string.Normalize(NormalizationForm.*)` split around lone surrogates so unmatched surrogates remain intact per ECMAScript WTF-16 semantics.
  - `String.prototype.toLowerCase`/`toUpperCase`/`toLocaleLowerCase`/`toLocaleUpperCase`: uses `.NET CultureInfo.InvariantCulture.TextInfo` / `CultureInfo.GetCultureInfo(tag)` layered with the full 102-entry Unicode unconditional `SpecialCasing` uppercase map (`ß -> SS`, ligatures, Greek/Armenian expansions, `U+0131 -> I`), `U+0130 -> i\u0307`, and context-sensitive Greek Final Sigma (`Case_Ignorable` including `U+180E`). `String.prototype.localeCompare` uses surrogate-preserving NFC canonical equivalence. Passes **2,473/2,473 (100.00%)** of Test262 `built-ins/String` and all 65,536 BMP mappings in `staging/sm/String/string-upper-lower-mapping.js`.
  - String search (`indexOf`, `lastIndexOf`, `includes`, `startsWith`, `endsWith`) and `TypedArray` byte search/copy: uses `.NET MemoryExtensions.IndexOf` / `LastIndexOf` (hardware NEON/AVX2 SIMD) and `Buffer.BlockCopy` / `Array.Copy`.
  - Lexer SIMD scans (`IdentEnd`, `LineEnd`, `SkipBlockComment`, `StringLit`, `ReadTemplatePart`) use `.NET System.Runtime.Intrinsics.Vector128<byte>` / `Vector256<byte>` (`Vector128.Shuffle` compiles directly to ARM64 `TBL` / x64 `PSHUFB`, matching Blood's `std.simd.u8x16.swizzle`).
- **Justification**: Reusing `.NET 11` hardware-accelerated BCL primitives and `Regine`'s already-loaded Unicode 17.0 tables eliminates thousands of lines of duplicate Unicode data tables while delivering equal or superior SIMD throughput.

---

## 7. Numeric Formatting/Parsing, `Float16`, Math & `BigInt`

- **Blood implementation**: Custom ~2,400-line software implementations (`num.blood`, `num_math.blood`, `num_pow.blood`) because Blood's early stdlib lacked full IEEE-754 dtoa/libm, plus a hex-string bridge to `std.bigint` in `bigint.blood`.
- **SharpES implementation**:
  - `Number::toString` (base 10) uses `.NET`'s Dragonbox shortest round-trip (`double.ToString("G", CultureInfo.InvariantCulture)`) with exact ECMAScript `Number::toString` exponent/decimal layout (`JsNum.ToText`); float literal parsing uses `.NET`'s Eisel-Lemire exact IEEE-754 `double.TryParse(ReadOnlySpan<byte>, ...)`.
  - `Math` functions use hardware-backed `System.Math` / `System.MathF` with exact ECMAScript edge-case guards (e.g., `Math.pow(1, Infinity) === NaN`, `Math.pow(x, 0) === 1`, `-0` handling), while porting `blood-browser`'s exact fdlibm `Math.expm1` (`num_math.blood`), arbitrary-precision `Math.sumPrecise` (`num_sum.blood`), and exact `toFixed`/`toExponential`/`toPrecision`.
  - `Float16Array`, `DataView.getFloat16`/`setFloat16`, and `Math.f16round` use `.NET`'s native IEEE-754 binary16 `System.Half` (`BitConverter.HalfToUInt16Bits`/`UInt16BitsToHalf`).
  - `BigInt` stores limbs in Blood's **exact** `KIND_BIGINT` arena cell format (64-bit little-endian `ulong` digits + `HF_NEG` sign bit), and bridges directly to `System.Numerics.BigInteger` via `MemoryMarshal.AsBytes` ($O(n)$ with zero hex-string allocation).
- **Justification**: `.NET 11` ships exact, formally verified Dragonbox, Eisel-Lemire, IEEE-754 `Half`, `BigInteger`, and hardware `Math` intrinsics; reimplementing libm/dtoa in managed C# would be slower and risk subtle rounding divergences.

---

## 8. Date TimeZones (`TimeZoneInfo.Local` vs Embedded TZif + CLDR Names)

- **Blood implementation**: Embeds a custom POSIX TZif binary parser (`date.blood`) and a 153-entry CLDR English timezone name table (`date_names.blood`), defaulting to UTC unless supplied TZif bytes from the host.
- **SharpES implementation**: Uses `.NET TimeZoneInfo.Local` (`GetUtcOffset`, `StandardName`/`DaylightName`) with ECMA-262 equivalent-year projection for proleptic years outside `DateTime`'s `0001..9999` range, while preserving Howard Hinnant's civil calendar math across the full ECMAScript `[-271821..+275760]` year range.
- **Justification**: `.NET` already integrates with the host OS timezone database (macOS/Linux `/usr/share/zoneinfo`, Windows Registry/ICU) automatically without shipping a custom TZif parser.

---

## 9. Runtime Clocks, GC Pressure & Memory Limits

- **Blood implementation**: Uses `std.perf.now_ns()`, `std.perf.heap_bytes()`, `std.perf.rss_bytes()`, and `std.mem.trim_heap()` (glibc `malloc_trim`).
- **SharpES implementation**: Uses `Stopwatch.GetTimestamp()` for monotonic timeouts/GC timing and `GC.GetTotalAllocatedBytes(false)` / arena byte accounting (`LiveBytes + Debt`) for `HeapLimit` and GC triggering; `Atomics.waitAsync` uses `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()`; `Math.random` seeds its xorshift64\* state from `Random.Shared.NextInt64() | 1`.
- **Justification**: `.NET`'s managed GC owns OS memory commitment/decommitment, so POSIX `rss_bytes` / `malloc_trim` are not meaningful controls inside the CLR. Arena byte accounting (`LiveBytes + Debt`) faithfully enforces `HeapLimit` and triggers cooperative mark-and-sweep collections at interpreter safepoints.

---

## 10. Minor Internal Layout & Slot Numbering Adjustments

- **`STATE_CAPABILITY = 13`** in [PromiseBuiltins.cs](src/SharpES/Builtins/PromiseBuiltins.cs) (Blood used `12`), because `Constants.STATE_WEAK_SET` occupies `12` in [Constants.cs](src/SharpES/Core/Constants.cs).
- **Intrinsic slots `118` (`F_ARRAY_FROM_ASYNC`) and `119` (`F_ITERATOR_LIB`)** use previously unused slots in the `79..119` intrinsic range.
- **`Array.prototype.copyWithin`** uses a single `Array.Copy` (`memmove`-safe hardware SIMD) over the dense `Heap` list rather than looping in 256-word chunks.
- **`Generator` slot constants (`GEN_STATE=0..GEN_RETURNING=10`)** in [Opcodes.cs](src/SharpES/Vm/Opcodes.cs) follow `generator.blood`/`async.blood` directly.
- **`String.prototype.repeat`** uses $O(\log n)$ rope doubling, matching Blood's rope strings cleanly.
- **`ParserLazy.ArrowStart` lazy-reparse fix**: Rewinds `c.Bindings` for bindings whose `Scope >= c.Scopes` (created inside default parameter expressions such as `([x = class X {}]) => ...`) and stops `ArrowRest` from overwriting `start.Bindings`, fixing an upstream `blood-browser` lazy-parser bug hidden because `blood-browser`'s Test262 runner parses with `lazy: false`.
- **`Array.prototype.toLocaleString` & `TypedArray.prototype.toLocaleString`**: Invoke element `.toLocaleString()` with zero arguments per ECMA-262 §23.1.3.32 because standalone SharpES omits `Intl` (whereas `blood-browser` ships ECMA-402 `Intl` and forwards `(locales, options)`).
