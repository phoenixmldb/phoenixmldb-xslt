# Status

Generated 2026-12-16 02:26 UTC by `scripts/status.sh`. Do not edit by hand.

## Packages

| package | published | repo version | state |
|---|---|---|---|
| `PhoenixmlDb.Core` | 2.9.0 | 2.9.0 | current |
| `PhoenixmlDb.XQuery` | 3.4.0 | 3.4.0 | current |
| `PhoenixmlDb.Xslt` | 3.3.0 | 3.4.0 | **repo is at 3.4.0, nuget.org has 3.3.0** |
| `xquery4` | 3.3.0 | 3.4.0 | **repo is at 3.4.0, nuget.org has 3.3.0** |
| `xslt` | 3.3.0 | 3.4.0 | **repo is at 3.4.0, nuget.org has 3.3.0** |

## Open work

| repo | open issues | open PRs |
|---|---|---|
| phoenixmldb-core | 3 | 0 |
| phoenixmldb-xquery | 5 | 0 |
| phoenixmldb-xslt | 12 | 1 |
| phoenixmldb-cli | unreadable | unreadable |

### Open issues

**phoenixmldb-core**

- [66] XdmValue: factories for xs:date and xs:time that keep a timezone
- [64] Performance: avoid a 256 MiB-stack OS thread per XInclude expansion
- [62] Performance: avoid eagerly duplicating ancestor string values during XML parsing

**phoenixmldb-xquery**

- [459] Replace exponential full-text window combination search
- [458] Stream FLWOR bindings and short-circuit fn:head
- [457] Avoid quadratic copying in map:merge duplicates=combine
- [456] Bound and share regex compilation across all functions
- [455] Index full-text postings for efficient document removal

**phoenixmldb-xslt**

- [683] fn:transform: source-node is not stripped by xsl:strip-space
- [682] fn:transform: static-params values are bound as strings at run time
- [680] XPST0008 and XTSE0650 are raised at run time, not when the stylesheet is compiled
- [674] Performance: add benchmarks for keys, ids, patterns, template lookup, and transform()
- [673] Performance: eliminate avoidable materialization in hot node traversals
- [672] Performance: remove redundant XML DOM parse from transform() results
- [671] Performance: bucket template rules for faster matching
- [670] Performance: avoid full-tree rescans for positional pattern predicates
- [669] Performance: cache per-tree key() and id() lookup indexes
- [582] Schxslt2 transpiled XSLT 3.0 with streaming passing (after an edit) strict streamability analyis of Saxon EE and of go-xml doesn't stream with PhoenixmlDb.Xslt
- [445] Nightly regression report
- [13] Backlog triage: 37 failing W3C XSLT cases (11,485/11,522 applicable pass)

### Open PRs

**phoenixmldb-xslt**

- [690] xsl:map-entry content that mixes text or elements with other items keeps all of it

## Defect register

`BUGS.md`: **206** entries, **22** marked OPEN. It spans repos deliberately —
the engines are split but the defects are not.

- 34. OPEN — the 1,001 XQTS cases the fail-open was hiding, clustered
- 38. OPEN — where the remaining XQTS failures actually are
- 41. OPEN — eight catalog environment attributes the XSLT runner never reads (2026-09-10)
- 44. OPEN — the harness ledger, and why these keep happening (2026-09-10)
- 46. OPEN — tests that measure the machine, not the engine (2026-09-11)
- 47. OPEN — static shadow-attribute evaluation silently DROPS what it cannot compute (2026-09-11)
- 52. OPEN — accumulators read a later-declared accumulator's value one node late (2026-09-11)
- 54. OPEN — the per-set gate cannot see a set that did not run (2026-09-11)
- 57. OPEN — our published conformance figures describe a build that does not ship (2026-09-11)
- 61. OPEN — an indirect global cycle reports XPST0008 where XTDE0640 is due (2026-09-11)
- 64. OPEN (XQuery-side) — the UCA collation ignores `alternate=shifted` (2026-09-11)
- 65. OPEN (XQuery-side, blocked) — two error-reporting defects found by the XSLT sweep (2026-09-11)
- 68. OPEN — the W3C corpus contradicts itself on streamable accumulator AVTs (2026-09-11)
- 70. OPEN — SENR0001 vs XTDE0450 needs a destination marker, not an error-code swap (2026-09-11)
- 71. OPEN — `streamable="true"` is silently not streamable; 164 corpus stylesheets have never streamed (2026-09-11, re-measured 2026-09-13)
- 77. OPEN (policy) — 919 `sandp` cases are dependency-skipped, and the streamability analyser has no corpus evidence at all (2026-09-12)
- 84. OPEN — a function-produced text node fails every axis step, and the error names an internal type (2026-09-13)
- 85. OPEN — under a streamable mode, non-streamable expressions answer instead of being rejected (2026-09-13)
- 90. OPEN — a second `xsl:mode` declaration silently discards the first's attributes (2026-09-13)
- 91. OPEN — built-in-rule descent to a matching template emits the element empty and leaks its text (2026-09-13)
- 92. OPEN — `has-children()` always answers false under streaming, and the cheap fix is wrong (2026-09-13)
- 105. OPEN — call-template-1003 gives three different verdicts on identical code (2026-09-16)

## Conformance

Figures are only as good as their provenance, so each carries how and when it was measured.

- **W3C XSLT 3.0 — 11483/11522 (99.66%)** across 225 test-sets,
  from the committed per-set baseline, Release build. A ratchet, not a live run: it
  records what each set reaches every time.
- **The denominator moved since the previous baseline revision: XSLT 11528 -> 11522.** A percentage
  change across this revision is partly or wholly cases entering or leaving the count,
  NOT necessarily the engine. Compare pass counts, not percentages, across this line.
- **W3C QT3 / XQuery** — 99.90% — 31,294 / 31,325 across all 428 catalog test-sets, measured 2026-11-02, Release build.
  Verified reproducible from two checkout paths with different execution
  orders. Source: `phoenixmldb-xquery/docs/CONFORMANCE.md`.

## Blocked

- **PhoenixmlDb.Xslt 3.4.0 is tagged, built and tested, but not published.** The
  publish step fails NuGet trusted-publishing login with HTTP 401. This repo pushes TWO
  package ids — `PhoenixmlDb.Xslt` and `xslt` — and a policy for one does not cover the
  other. Needs a nuget.org owner.
- **`PhoenixmlDb.Xslt.Cli` / `PhoenixmlDb.XQuery.Cli` are at 1.4.10** while the
  library line is 1.7.x. These are a second, older CLI distribution from `phoenixmldb-cli`,
  separate from the `xslt`/`xquery4` tools the engine repos ship.
