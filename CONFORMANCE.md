# Test262 Conformance Report

Measured against **`tc39/test262`** pinned at commit `3bdf15a6e251c469fea90cc613486b84272785a7` — the exact commit used by [`blood-browser/docs/CONFORMANCE.md`](https://github.com/context-dot-dev/blood-browser/blob/main/docs/CONFORMANCE.md) — using [`tools/SharpES.Test262`](tools/SharpES.Test262) (`--full --jobs 12 --batch 64 --timeout-ms 1000`, 64 MiB per-variant heap budget, `Lazy = true`, `WebCompat = false`, Interpreter mode).

Every one of the **54,111 test files / 103,970 variants** (sloppy, strict, and module modes counted separately, zero skipped variants) was executed on `.NET 11.0.0` (macOS Arm64, Apple M4 Pro) in **149.3s**.

---

## Summary

| Scope | Passed | Failed | Total | Pass Rate |
| --- | ---: | ---: | ---: | ---: |
| **In-scope ECMAScript** *(excluding intentionally omitted `Temporal`, `intl402`, `ShadowRealm`, ES Modules)* | **85,843** | **324** | **86,167** | **99.62%** |
| **All 6 trees (no skips, including omitted subsystems)** | 85,843 | 18,127 | 103,970 | 82.57% |

### Highlights

- **56 of 64 `built-ins/*` directories pass at 100.00%**, including `Object` (`6,809/6,809`), `Array` (`6,139/6,139`), `TypedArray` (`2,890/2,890`), `String` (`2,473/2,473`), `Promise` (`1,466/1,466`), `TypedArrayConstructors` (`1,454/1,454`), `Iterator` (`1,446/1,446`), `DataView` (`1,120/1,120`), `Function` (`893/893`), `Set` (`766/766`), `Number` (`680/680`), `Math` (`654/654`), `ArrayBuffer` (`444/444`), `Map` (`410/410`), `JSON` (`332/332`), `Reflect` (`306/306`), `WeakMap` (`281/281`), `SharedArrayBuffer` (`210/210`), `AsyncDisposableStack` (`208/208`), `Symbol` (`192/192`), `NativeErrors` (`188/188`), `DisposableStack` (`186/186`), `WeakSet` (`170/170`), `BigInt` (`154/154`), `Uint8Array` (`140/140`), `GeneratorPrototype` (`122/122`), `decodeURIComponent` (`112/112`), `decodeURI` (`110/110`), `parseInt` (`110/110`), `parseFloat` (`108/108`), `Boolean` (`101/101`), `AsyncGeneratorPrototype` (`96/96`), `FinalizationRegistry` (`94/94`), `AsyncFromSyncIteratorPrototype` (`76/76`), `encodeURI` (`62/62`), `encodeURIComponent` (`62/62`), `WeakRef` (`58/58`), `global` (`56/56`), `AggregateError` (`50/50`), `ArrayIteratorPrototype` (`48/48`), `GeneratorFunction` (`46/46`), `AsyncGeneratorFunction` (`46/46`), `SuppressedError` (`44/44`), `AsyncFunction` (`36/36`), `RegExpStringIteratorPrototype` (`34/34`), `isFinite` (`30/30`), `isNaN` (`30/30`), `ThrowTypeError` (`28/28`), `AsyncIteratorPrototype` (`26/26`), `MapIteratorPrototype` (`22/22`), `SetIteratorPrototype` (`22/22`), `eval` (`20/20`), `StringIteratorPrototype` (`14/14`), `undefined` (`12/12`), `Infinity` (`10/10`), and `NaN` (`10/10`).
- **`annexB/built-ins`**: **458 / 458 (100.00%)**.
- **`built-ins/RegExp`** (powered by `Regine 0.1.1`): **3,776 / 3,792 (99.58%)** — 100% pass rate on all implemented features (`property-escapes` 1,226/1,226, `prototype` 980/980, `unicodeSets` 236/236, `regexp-modifiers` 140/140, `named-groups` 72/72, `escape` 40/40, `lookBehind` 34/34, `match-indices` 28/28). All 16 failures are the Stage 2 `regexp-buffer-boundaries` proposal (`\A`, `\z`, `\Z`), unimplemented in both `blood-browser` and `Regine 0.1.1`.
- **`language/`**: **100.00%** on all non-module, non-decorator language variants (`43,419` passed; remaining `1,596` are `1,562` omitted ES module variants + `34` upstream `blood-browser` TC39 decorator syntax tests).

---

## Failure Attribution vs Upstream Source Repos (`blood-browser` `v0.1.10` / `regine` `0.1.1`)

Every single failure out of all **18,127** failed variants is accounted for below and cross-checked directly against the upstream source repositories (`blood-browser` commit `5be02c6` and `Regine 0.1.1`):

| Category | Variants | Origin | Details |
| --- | ---: | --- | --- |
| `Temporal` (`built-ins/Temporal`, `Date.prototype.toTemporalInstant`, `staging/Temporal`) | 9,278 | Documented omission (`DEVIATIONS.md` §5) | Standalone engine omits `Temporal`. |
| `intl402/*` | 6,818 | Documented omission (`DEVIATIONS.md` §5) | Standalone engine omits `Intl` (ECMA-402). |
| ES Modules (`language/module-code`, `language/import`, `dynamic-import`, `import.meta`, `AbstractModuleSource`, `module`-flagged variants) | 1,583 | Documented omission (`DEVIATIONS.md` §5) | Parser supports ES module syntax; standalone engine omits network/host module loading. |
| `built-ins/ShadowRealm` | 124 | Documented omission (`DEVIATIONS.md` §5) | Standalone engine omits `ShadowRealm`. |
| `built-ins/Atomics` | 238 | **Upstream `blood-browser`** | Exact same 238 failures documented in `blood-browser/docs/CONFORMANCE.md` & `FAILURES.md` (224 missing `$262.agent` worker harness + 14 main-agent blocking waits). |
| `language/{expressions,statements}/class/decorator/syntax/*` | 34 | **Upstream `blood-browser`** | Exact same 34 TC39 decorator syntax failures documented in `blood-browser/tests/test262/jscore.md` and `parse.md`. |
| `built-ins/RegExp/buffer-boundaries/*` | 16 | **Upstream `blood-browser` + `Regine 0.1.1`** | Exact same 16 Stage 2 `regexp-buffer-boundaries` (`\A`/`\z`/`\Z`) failures documented in `blood-browser/tests/test262/FAILURES.md` and unimplemented in `Regine 0.1.1`. |
| `annexB/language/expressions/assignmenttargettype/callexpression-*` | 7 | **Upstream `blood-browser`** | Exact same 7 Annex B call-expression LHS failures documented in `blood-browser/tests/test262/jscore.md` (`888/895` in `annexB/language` in both engines). |
| `built-ins/Error/prototype/stack/setter-delete-round-trip.js` | 2 | **Upstream `blood-browser`** | `blood-browser/pkg/engine/js/object.blood:683` intentionally clears `hidden(err, 0)` on `delete err.stack` (`// Error.stack reads what is kept here. Deleting it is how scripts get rid of it.`). |
| `staging/sm/*` (SpiderMonkey staging suite) | 27 | **Upstream `blood-browser` & runner limits** | 11 resource-limit tests (`regress-1507322-deep-weakmap.js` [2, explicitly noted in `blood-browser/tests/test262/FAILURES.md`], `regress-610026.js` [2], `RegExp/unicode-braced.js` [2], `RegExp/unicode-class-braced.js` [2], `String/unicode-braced.js` [2], `TypedArray/sort_large_countingsort.js` [1]) + 16 SpiderMonkey edge cases verified identical in `blood-browser` source (`class/superCallOrder.js` [`interpreter.blood:1010`], `class/superCallProperBase.js` [`class.blood:207`], `class/strictExecution.js` [`bytecode.blood:1744`], `Function/function-caller-restrictions.js` & `extensions/function-caller-skips-eval-frames.js` [`lib_fundamentals.blood:51`], `Function/function-toString-builtin-name.js` [`builtins.blood:337`], `Array/length-truncate-nonconfigurable-sparse.js`, `TypedArray/set-detached.js`, `expressions/destructuring-pattern-parenthesized.js`, `expressions/optional-chain.js`, `lexical-environment/block-scoped-functions-annex-b-eval.js`). |
| **Total** | **18,127** | | **0 unattributed SharpES-specific failures across `language/`, `built-ins/`, `annexB/`, and `harness/`.** |

---

## Bugs Found and Fixed During Test262 Verification

Running the full 103,970-variant suite surfaced and resolved the following real defects (totaling **63+ newly passing variants**):

1. **Upstream `blood-browser` lazy-parser bug in `ArrowStart` (`ParserLazy.cs` / `Parser.cs`)** — `blood-browser/tests/test262/main.blood` parses with `lazy: false`, hiding a bug where `arrow_start` did not rewind `c.bindings` for bindings declared inside scopes created during arrow parameter cover-parsing (e.g., `([x = class X {}]) => ...`), leaving `Scope.Bindings = GONE` after lazy `Reparse` (`IndexOutOfRangeException` in `EnterScope`). Fixed in SharpES (`ParserLazy.ArrowStart` + `Parser.ArrowRest`), making all `454/454` `language/expressions/arrow-function/dstr` variants pass with `Lazy = true`.
2. **`CLASS_HOST_ALL` (`$262.IsHTMLDDA`) invocation (`Vm/CallVm.cs`)** — Added `CLASS_HOST_ALL` handling in `VmApply` matching `blood-browser/pkg/engine/js/call.blood:330` + `doc_legacy.blood:79`, fixing all 12 `annexB/built-ins/String/prototype/*/custom-*-emulates-undefined.js` variants (`annexB/built-ins` → `458/458`).
3. **`RegExp` `IsPlainRegExpExec` non-writable `lastIndex` guard (`Builtins/RegExpBuiltins.cs`)** — Added `(p0.Flags & WRITABLE) != 0` and per-realm checks, plus guarded `TryFastSymbolMethod` against `valueOf`/`toString` side effects and string length overflows, fixing `y-fail-lastindex-no-write.js`, `lastIndex-nonwritable.js`, `lastIndex-match-or-replace.js`, `replace-local-tolength-recompilation.js`, `split-limit.js`, and `replace-math.js`.
4. **Strict-mode call-expression assignment guard (`Parser/ParserExpr.cs`)** — Guarded `Options.WebCompat` call-expression assignments with `!Cx.Strict`, fixing all 4 strict `language/expressions/assignmenttargettype/*callexpression*` early-error variants.
5. **ECMA-262 `Array`/`TypedArray.prototype.toLocaleString` without `Intl` (`ArrayBuiltins.cs`, `TypedArrayBuiltins.cs`)** — Invokes element `toLocaleString()` with zero arguments per ECMA-262 §23.1.3.32 when `Intl` is absent, fixing 6 variants (`built-ins/Array` → `6,139/6,139`).
6. **Unicode `SpecialCasing`, Greek Final Sigma & NFC `localeCompare` (`Builtins/StringsBuiltins.cs`)** — Implemented Unicode SpecialCasing (102 multi-char uppercase expansions + `U+0131` + `U+0130`), context-sensitive Greek Final Sigma (`Case_Ignorable` including `U+180E`), and surrogate-preserving NFC canonical equivalence in `localeCompare`, bringing `built-ins/String` to `2,473/2,473 (100.00%)` and passing all 65,536 BMP mappings in `staging/sm/String/string-upper-lower-mapping.js`.
7. **Accurate fdlibm `Math.expm1` (`Builtins/NumbersBuiltins.cs`)** — Ported `blood-browser/pkg/engine/js/num_math.blood`'s `expm1`, fixing precision and monotonicity near `|x| ≈ 1.5e-5` (`expm1-approx.js` and `expm1-monotonicity.js`).
8. **CR-only YAML frontmatter parsing (`tools/SharpES.Test262/Test262Metadata.cs`)** — Fixed frontmatter splitting on `\r\n`, `\n`, and `\r`, fixing `built-ins/Function/prototype/toString/line-terminator-normalisation-CR.js` (`built-ins/Function` → `893/893`).

---

## Reproduce

```bash
# 1. Shallow-clone tc39/test262 at the pinned commit
mkdir -p /tmp/test262 && cd /tmp/test262
git init -q && git fetch --depth=1 https://github.com/tc39/test262.git 3bdf15a6e251c469fea90cc613486b84272785a7
git checkout -q --detach FETCH_HEAD

# 2. Build and run the full 103,970-variant suite (or pass --core-scope / directory filters)
dotnet build SharpES.slnx -c Release
./tools/SharpES.Test262/bin/Release/net11.0/SharpES.Test262 --suite /tmp/test262 --full --jobs 12 --batch 64 --report /tmp/test262-report.json
```
