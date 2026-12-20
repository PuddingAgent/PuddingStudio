# TestScripts

This directory contains lightweight local diagnostics and test helpers for the
PuddingAgent development workspace.

`TestScripts` is part of the observability presentation layer. Scripts here
should extract structured, quantitative findings first, then link back to raw
logs only when the original evidence is needed.

Preferred script output includes:

- stable IDs such as session, workspace, trace, benchmark case, tool, and ticket
- counts, durations, rates, line counts, character counts, and threshold levels
- failure categories and recovery paths
- a compact raw-evidence pointer instead of full log dumps

For long-term statistics, prefer SQLite telemetry facts such as
`telemetry_metric_events`; use JSONL and text logs as replay evidence.

## Session log diagnostics

Use `diagnose_session_logs.py` when a chat session needs a focused postmortem
without searching the entire repository.

```powershell
python TestScripts\diagnose_session_logs.py <session-id>
python TestScripts\diagnose_session_logs.py <session-id> --json
python TestScripts\diagnose_session_logs.py <session-id> --max-errors 20
python TestScripts\diagnose_session_logs.py <session-id> --data-dir data
```

The script reads these local runtime files when present:

- `data/jsonl/<session-id>.jsonl`
- `data/runtime/tool-approval/audit-events.jsonl`
- `data/runtime/tool-approval/tickets.json`
- `data/logs/diagnostics/session-timeline/**/<session-id>.jsonl`
- `data/logs/sessions/<session-id>/session-*.log`

The text report is optimized for quick diagnosis:

- token usage
- tool call/result counts
- failed tool results and paired commands
- approval event counts and ticket mismatch reasons
- approval tickets for the session
- timeline failures
- warning/error lines from the session log

Use `--json` when the output needs to feed another script or dashboard.

## Tests

Run the diagnostic script tests with:

```powershell
python TestScripts\diagnose_session_logs_tests.py
```

## Skill observability helpers

Read-only reports over the skill portfolio and over RSI skill-usage telemetry. Both emit
`KEY=VALUE` machine-readable lines as a first-class output, so callers never have to parse prose.

### `report-skill-usage.ps1`

Aggregates the telemetry written by `JsonlSkillUsageTelemetrySink`
(`<DataRoot>/skill-usage/skill-usage-YYYYMMDD.jsonl`) into a per-skill leaderboard
(injected / readFailed / records / distinct keywords / active agents / first-last seen), a
most-matched-keyword table, and - with `-SkillsRoot` - the list of **installed but never
observed** skills. Malformed lines are counted separately rather than silently dropped.

Why the empty case is stated explicitly: the emitter lives **inside the host process** and only
activates once that process restarts with the telemetry DI registration loaded, so the directory
can legitimately be missing. `STATUS=NO_TELEMETRY_DIR` / `STATUS=NO_TELEMETRY_FILES` means
"no instrumentation yet"; it must **never** be read as "no skill was ever used". Absence of
records and absence of instrumentation are not distinguishable yet.

Validate the aggregation against a synthetic fixture before trusting it in either direction -
an instrument that has never been seen to fail is not evidence.

```powershell
pwsh -File TestScripts\report-skill-usage.ps1 -TelemetryDir D:\data\skill-usage
pwsh -File TestScripts\report-skill-usage.ps1 -TelemetryDir <dir> -SkillsRoot <agent skills root> -OutFile report.md
```

### `goal-rotate.ps1`

Keeps `goal.md` under the `goal_read` truncation limit (measured: a 16,692-byte file came back as
tail-only), by moving the oldest entries **verbatim** into an archive file. Rotation is mechanical
work; if it is not a command, it does not happen.

Contract:

- **dry-run by default**; `-Apply` is required to write anything.
- **One structural check decides everything**: `preamble + all entries`, concatenated, must equal
the original byte-for-byte. If not, the script refuses and writes nothing.
- **Refuses when the budget is unreachable** even at `-KeepEntries` (`BUDGET_INFEASIBLE`).
- `-Apply` **backs up first**, then verifies the written size on read-back.
- **The script body is pure ASCII on purpose**: Windows PowerShell 5.1 decodes a BOM-less UTF-8
  script as CP936, which turns non-ASCII source text into a parse error or mojibake. Non-ASCII
  content here is data (goal text, `-PointerText`), read/written as explicit UTF-8 without BOM.
- The pointer line is only inserted when entries actually move, so a no-op plan cannot report
  `BYTES_AFTER > BYTES_BEFORE`.

Statuses: `DRY_RUN_OK`, `APPLIED`, `NOTHING_TO_DO`, `NO_ENTRIES` (exit 0);
`GOAL_NOT_FOUND`, `SLICE_NOT_LOSSLESS`, `BUDGET_INFEASIBLE`, `CONSERVATION_FAILED` (exit 3).

Measured 2026-09-21 on a synthetic fixture (gitignored `TestScripts/temp/`): mutation of the slice
boundary (`$starts[0] - 2`) produced `REBUILD_OK=False` and `SLICE_NOT_LOSSLESS` - i.e. the
lossless check is **not** vacuous; `-Apply` on a copy produced independent conservation evidence
`ENTRIES_TOTAL=4 IN_SLIM=2 IN_ARCHIVE=2 IN_BOTH=0` with `SLIM_STARTS_WITH_PREAMBLE=True`.

## Test suite gates

Run the declared suite list and compare each suite's counts against a declared
baseline budget:

```powershell
pwsh -File TestScripts\test-pudding-suite-gates.ps1              # all declared suites
pwsh -File TestScripts\test-pudding-suite-gates.ps1 -Only Core   # a single suite
pwsh -File TestScripts\test-pudding-suite-gates.ps1 -ListOnly    # show baselines only
```

Why this exists: whole suites once stayed red without anyone noticing
(`PuddingCoreTests` contract-freeze tests were red from 2026-07-23, i.e. ~2 months).
The red tests were the symptom; the missing gate was the cause. "The suites I happened
to run" is not the same as "all suites".

Contract:

- **Judgement is case identity, not a failure count.** The budget is **derived** from `KnownRed.Count`;
  the `AllowedFailures` knob has been **removed**. Replacing an old red with a brand-new red is therefore a
  FAIL, never a silent pass - an optimiser must not be able to move the goalposts. `-SelfTest` prints the
  legacy count-based verdict side by side to show exactly what the old rule let through.
- **Evidence is structured only.** Counts and failing-case names come from machine-readable artifacts:
  dotnet => `--logger "trx;LogFileName=<suite>.trx"` (UTF-8 XML), jest => `--json --outputFile`.
  Human-readable text is **never** parsed. Measured 2026-09-21: the human log is mojibake (CP936 bytes
  decoded as UTF-8), so text regexes silently matched **nothing** and three dotnet suites were
  mis-reported as unmeasured. A missing or unparseable structured artifact means `UNMEASURED`
  (fail-closed; no fallback to text guessing).
- **TRX needs namespace-agnostic XPath.** All TRX elements live under the `VisualStudio/TeamTest/2010`
  namespace, so `//ResultSummary/Counters` matches **nothing**; use `//*[local-name()='Counters']`.
  (Same incident, second cause.)
- **Case names are compared after structural normalisation**: any run of non-letter/non-digit/non-underscore
  characters collapses to a single space, so the jest separator, `>`, and odd whitespace all agree. Both
  sides use the same function, and the script contains no non-ASCII literal in any pattern.
- **An unregistered list cannot pass.** `KnownRed = $null` with observed failures is never a PASS.
- **Known-red lists expire.** `KnownRedMeasuredAt` plus `KnownRedMaxAgeDays` (default 30); an expired list is
  a FAIL, so a known red cannot become a permanent exemption. A declared case that no longer fails is
  reported as `known_red_stale` - a hint to tighten the list, not a FAIL.
- **Required suites must be measured.** `Required = $true` (default) with `UNMEASURED` or `SKIPPED_LOCKED` is a
  FAIL (`required_not_measured`) and a non-zero exit. Not measuring is no longer equivalent to passing.
- **Exemptions carry an expiry.** `Required = $false` requires `Exemption = @{ Reason; ExpiresOn; Owner }`;
  a missing or expired exemption is a FAIL. No silent opt-outs.
- **Source fingerprint** (`HEAD` + dirty-entry hash) is recorded next to each `BaselineCommit`, so a baseline
  can be traced to the revision it was measured on. Fingerprint drift is reported, not enforced - a gate that
  is always red simply gets ignored.
- The per-case disposition ledger for frontend known-red lives in `TestScripts/known-red-dispositions.md`
  (class A = test lag / B = config-copy lag / C = real defect / D = broken test, each with evidence).
  Only cases registered there may be tightened into `KnownRed`; never guess a disposition.
- Evidence artifacts per suite: `.work/suite-gates/<run>/<suite>.raw.log` (human-readable, **not** used for
  judgement) plus `.work/suite-gates/<run>/<suite>.trx` or `<suite>.jest.json` (**the** judgement source).
- Exit code `0` = every suite PASS **and** the operator architecture gate green; `1` = any FAIL or a non-zero
  operator gate (see "Operator architecture gate" below).
- When a baseline changes, update it **inside the script** and state the measurement date plus evidence in the
  commit message (the baseline is a contract, not a convenience).

The default .NET run covers G1 through G6 and E7. Select a suite with
`-Only Components`, `Retrieval`, `SdkAndPlugins`, `CapabilityAndDesktopCore`, `Core`,
`RuntimePlatform` or `WebApi`. Use `-Only Runtime,Platform` for just those two
components of G6. Use `-ListOnly` to inspect projects, filters and budgets.
AdminJest runs through pnpm. All default suites are required.

For the complete project inventory and isolated Windows, host and plugin runs,
see the [test map](../Tests/code_map.md). The [coverage gate](check-slnx-coverage.ps1)
requires each project in the governed roots to appear once in its assigned
solution folder. The MiniProject input fixture is excluded. Initialize the GM
submodule before building. Use [PuddingProbes.slnx](../PuddingProbes.slnx) for
manual probes. `check-dependent-suites.ps1 -Assembly PuddingSsh` prints the
transitive impact and the MSTest or xUnit filter. Add `-Run` to execute it.

## Operator architecture gate

`test-operators-architecture-gates.ps1` is **not** an optional standalone script. The suite gate runs it
after the declared suites, prints its raw output, and **its non-zero exit propagates to the main gate's exit
code** (fail-closed). A *missing* gate script is also treated as non-zero, so deleting the guard cannot
silently re-open the boundary.

Checks (recursive over `Source/PuddingCore/Operators/**` and `Source/PuddingRuntime/Operators/**`):

| check | pattern | expected |
|---|---|---|
| vendor isolation | `(?i)jev\|openai\|anthropic\|typesafe` | `hits=0` |
| reverse dependency | `(?i)\bRsi\|GoalService\|ToolApproval\b` | `hits=0` |

Why it must be a gate: a contract layer that quietly starts depending on a concrete implementation or on one
vendor still compiles, and no unit test turns red. Only an architecture gate holds that line.

How the propagation works: the operator gate is launched as an **independent `pwsh` process** and its native
process exit code is read. Measured 2026-09-21: reading `$LASTEXITCODE` after calling a `.ps1` with `&` is
**unreliable when the caller is itself a script** - a nested `exit 1` did *not* update the caller's
`$LASTEXITCODE` (observed `0`), i.e. the guard would have failed **open**. Native process exit codes were
reliable in all three contexts (direct call / inside a pipeline / nested script).

Verification recipe (used on 2026-09-21; restores the tree afterwards):

```powershell
# 1. plant a deliberate violation under a scanned directory (e.g. a .cs comment containing a vendor name)
# 2. plant ⇒ the guard must fail and the main gate must turn non-zero
pwsh -File TestScripts\test-pudding-suite-gates.ps1 -Only Core   # expect OperatorsGateExit: 1 and exit 1
# 3. remove the planted file ⇒ the guard must pass again
pwsh -File TestScripts\test-operators-architecture-gates.ps1     # expect "GATES: PASS" and exit 0
```

Known limitation of the patterns: `\bToolApproval\b` is a **word-boundary** match, so prefixed identifiers
(`ToolApprovalPortalService`) and the snake-case scene key `tool_approval` do **not** match. The check
catches bare-word mentions, not every dependency on the approval domain - widen it deliberately if that
matters (the adapter slice relies on this: it wraps the approval classifier on purpose).

## Coverage: the invocation that actually produces a report (measured 2026-10-07)

> **Why this section exists**: `Directory.Build.targets` declares `CollectCoverage=true`,
> `CoverletOutputFormat=cobertura,json` and `CoverletOutput=$(MSBuildProjectDirectory)/TestResults/`,
> and both `coverlet.collector` and `coverlet.msbuild` are restored. Those settings are **not
> sufficient** - measured on 2026-10-07, the coverlet.msbuild path never runs.

```
dotnet test Tests\Pudding.RuntimePlatform.Tests --filter "TestCategory=Component.PuddingMemoryEngine&TestCategory!=Live" -c Debug ^
  --collect:"XPlat Code Coverage" --results-directory <outputDir>
```

Measured evidence (same project, same machine, same day):

| invocation | coverage artifact |
|---|---|
| `dotnet test <proj>` (props already say `CollectCoverage=true`) | **none** (no `coverage.cobertura.xml`, no `coverage.json`, no `TestResults/`) |
| `dotnet test <proj> -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura -v:n` | **none**; `GenerateCoverageResultAfterTest` appears **0 times** in 1121 verbose log lines |
| `dotnet test <proj> --collect:"XPlat Code Coverage" --results-directory <dir>` | **`coverage.cobertura.xml` (25,285,961 B)** |

So the working mechanism in this repo is `coverlet.collector` + `--collect`, **not** the msbuild properties.
Root cause of the msbuild path not running is **not established** (candidates: interaction with
`Microsoft.Testing.Platform 2.0.1` / `MSTest 4.0.1` / `Microsoft.NET.Test.Sdk 18.0.0`, property evaluation
order, `dotnet test` execution path). Do not assume it works just because the props and packages are present.

**Reading the report**: with no `--include`/`--exclude` filter the report aggregates every *loaded*
assembly, including ones the suite never exercises. Measured 2026-10-07 on `PuddingMemoryEngineTests`:

| package | line-rate | branch-rate |
|---|---|---|
| `PuddingMemoryEngine` | 0.6112 | 0.4545 |
| `PuddingCore` | 0.0682 | 0.0477 |
| `PuddingRuntime` | 0.0572 | 0.0397 |
| `PuddingFullTextIndex` | 0.0127 | 0.0079 |
| `PuddingCodeIndex` / `PuddingCodeIntelligence` / `PuddingPathFiltering` | 0 | 0 |

Aggregate root value was `line-rate=0.0883` / `branch-rate=0.06` (10533/119222 lines) - **do not use the
aggregate as a gate metric**; take the value per package, and freeze the invocation (including filters)
before comparing two runs.

## Environment note: `pwsh` does not exist on the Windows dev host (measured 2026-10-07)

Every recipe in this README (and the usage comments inside the scripts) is written as
`pwsh -File TestScripts\...`. Measured on this host on 2026-10-07:

```
Get-Command pwsh   -> not found
where.exe pwsh     -> (empty)
$PSVersionTable    -> 5.1.26100.9444, PSEdition = Desktop
```

So **use `powershell -File ...` when driving these scripts on this Windows box**; keep `pwsh` for
CI/Linux runners where it is the PowerShell name.

**Consequence inside the gate itself** - `test-pudding-suite-gates.ps1:516`:

```powershell
$pwshExe = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
& $pwshExe -NoProfile -File $operatorsGatePath -RepoRoot $repoRoot
```

`$IsWindows` is an automatic variable **only in PowerShell 6+**; under 5.1 it is `$null`, so this
resolves to `$PSHOME\pwsh` (`...\WindowsPowerShell\v1.0\pwsh`) - a path that does not exist, because
`pwsh` is not installed at all. **The OperatorsGate step therefore cannot be launched on this host.**

This is reported, **not patched**: pointing the launcher at `powershell.exe` would change which engine
runs a gate (and the exit-code-reliability measurements above were taken under `pwsh`), so the switch
needs an explicit decision from the gate's owner rather than a silent edit.

---

## ⚠️ 已知缺陷：**4/18 脚本在 Windows PowerShell 5.1 下无法解析**（2026-10-08 实测）

**根因（已证，非猜测）**：这些脚本是 **UTF-8 无 BOM**、正文含中文；**PowerShell 5.1 在没有 BOM 时按 ANSI(GBK) 解码**，中文字节吃掉了字符串字面量的闭合引号 ⇒ **解析失败**。

| 脚本 | 按字节读（5.1 默认） | 按 UTF-8 文本读 | 结论 |
|---|---|---|---|
| `check-circular-deps.ps1` | **4 个语法错误** | **0** | **不可执行**（实跑已证：`exit -1`，ParserError） |
| `report-skill-portfolio.ps1` | **191** | **0** | **不可执行** |
| `test-platform-api.ps1` | **11** | **0** | **不可执行** |
| **`test-pudding-suite-gates.ps1`** | **31** | **0** | **不可执行（套件身份门禁）** |
| `test-operators-architecture-gates.ps1` | 0 | 0 | 可解析 |
| `test-capability-channel-window.ps1`（**全仓唯一带 BOM**） | 0 | 0 | 可执行 |

> **"按 UTF-8 文本读 = 0 错误"是关键判别**：它证明失败**纯粹是编码**，**不存在 PS7 专有语法** ⇒ **修法就是加 BOM**（3 字节），不需要改代码。

**实测复现（只解析、不执行，无副作用）**：
```powershell
powershell -NoProfile -File TestScripts\check-circular-deps.ps1   # => ParserError / exit -1

Get-ChildItem TestScripts\*.ps1 | ForEach-Object {
  $e=$null; [void][System.Management.Automation.Language.Parser]::ParseFile($_.FullName,[ref]$null,[ref]$e)
  '{0,-46} errors={1}' -f $_.Name, @($e).Count }

# 判别根因（编码 vs 语法）：
$t=[IO.File]::ReadAllText($p,[Text.Encoding]::UTF8); $e=$null
[void][System.Management.Automation.Language.Parser]::ParseInput($t,[ref]$null,[ref]$e); @($e).Count   # => 0
```

**修法（3 字节/文件）—— ✅ 已于 2026-10-08 施加并复验**：
```powershell
foreach($n in @('check-circular-deps.ps1','report-skill-portfolio.ps1','test-platform-api.ps1','test-pudding-suite-gates.ps1')){
  $p = Join-Path 'TestScripts' $n; $b = [IO.File]::ReadAllBytes($p)
  if (-not ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)) {
    [IO.File]::WriteAllBytes($p, ([byte[]](0xEF,0xBB,0xBF)) + $b); "fixed $n" } }
```

### `check-circular-deps.ps1` 的另外四个独立缺陷（**修好编码也不可用**）

> ✅ **已于 2026-10-08 退场**：该文件现为 **fail-closed 委托器**（转发到 `check-project-layering.ps1` 并透传退出码）。以下清单**保留为历史证据**，不再描述当前行为 —— 详见本节末「`check-circular-deps.ps1` 退场处置」。

1. `$cyclesFound` **从不递增** ⇒ 结尾永远打印"未发现循环依赖" ⇒ **假 PASS**（最危险的一条）。
2. `$root` 多剥了一层目录（3× `Split-Path -Parent`）⇒ `$sourceDir` 指向仓库**外**（实测 `Test-Path D:\CodeProject\PuddingAgent\Source` = **False**）。
3. 只扫 `Source\`，**不覆盖 `Tests\`**（仓库级还有 ≥5 个测试工程）。
4. `Split-Path -LeafBase` 是 **PS 6+ 参数**（本机实测报"找不到与参数名称 LeafBase 匹配的参数"）。
5. **无退出码约定** ⇒ 不能作为 CI 判据（无论好坏都返回 0/解析错误）。

### ✅ 替代实现：`check-project-layering.ps1`（新增 2026-10-08）

- **C-1**：全仓库 `*.csproj` 依赖图**无环**（覆盖 `Source` + `Tests`）。
- **C-4**：**生产工程不得引用测试工程**（`*Tests`）。
- `-SelfTest`：**变异自检**——注入 ①合成环 ②合成 `生产 -> 测试` 引用，断言检查器**必须报错**（对应标准 §4"故意反向依赖能被捕获"的验收精神）。
- **退出码（fail-closed）**：`0`=PASS · `1`=FAIL · `3`=INSTRUMENT_FAILURE（枚举到 0 个工程时**拒绝报绿**）· `4`=SELFTEST_FAIL。
- **ASCII-only**：从设计上免疫上述编码缺陷（本文件不含任何非 ASCII 字节）。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\check-project-layering.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\check-project-layering.ps1 -SelfTest
```

**实测输出（2026-10-08，本机 PS 5.1；两次运行均 exit 0）**：
```
PROJECT_COUNT = 81        EDGE_COUNT = 131
EXTERNAL_TREE_PROJECTS = 4 (vendored; still checked by C-1/C-4; governance undecided: D-5)
  ext: github.hyfree.GM / github.hyfree.GM.ConsoleApp / github.hyfree.GMTests / PerformanceTest
PASS C-1: dependency graph is acyclic
PASS C-4: no production project references a test project
INFO: 2 edge(s) into undecided fixture/probe projects (D-6, NOT enforced):
  PuddingDesktop.Tests -> PuddingDesktop.WpfArchive
  Pudding.RuntimePlatform.Tests -> Mcp.Cli
RESULT: PASS
```
- 变异自检（`-SelfTest`）：`SELFTEST ok: injected cycle detected -> __ZZ_CycleA -> __ZZ_CycleB -> __ZZ_CycleA` · `SELFTEST ok: injected production->test reference detected` · `SELFTEST: PASS`。
- 本文件自身：**`NONASCII=0` / `PARSE_ERRORS=0`** ⇒ 从设计上免疫上述编码缺陷。
- **新发现（D-5 的证据）**：`github.hyfree.GM` 等 **4 个工程位于仓库 `external\` 目录树内** ⇒ 它们是**内嵌的外部源码树**，不是普通本仓工程；治理口径（是否纳入层级/边界断言）需人工裁决。

---

### ✅ 编码缺陷已修复（2026-10-08）+ 新增 C-5 机检脚本 `check-script-encodings.ps1`

**修复动作**：对上节 4 个文件各前置 **3 字节 UTF-8 BOM**（`EF BB BF`），**内容零改动**。

| 文件 | 字节 | 修复前 SHA-256（前 12） | 修复后（前 12） |
|---|---|---|---|
`check-circular-deps.ps1` | 3,609 → **3,612** | `BC5B88AF0BA5` | `5DABACA3F70A` |
`report-skill-portfolio.ps1` | 51,092 → **51,095** | `1506657130A4` | `2120B7A6B501` |
`test-platform-api.ps1` | 23,571 → **23,574** | `DCAE3E83B326` | `763F57357B2E` |
`test-pudding-suite-gates.ps1` | 31,575 → **31,578** | `5F43684B5319` | `7D8898498C78` |

**「内容零改动」的量化取证**：`git diff --numstat -- TestScripts` ⇒ 4 个文件**各 `1 1`**（只动首行），汇总 `4 files changed, 4 insertions(+), 4 deletions(-)`。

> ⚠️ **注意**：修复**只解决「能加载」** —— 这条结论在 2026-10-08 又被 C-6 **独立验证了一次**（该文件当时还带一个 PS 6+ 参数缺陷）。
> ✅ **现状（2026-10-08 起）**：`check-circular-deps.ps1` **已退场**，改为 fail-closed 委托器；上述 5 个逻辑缺陷**已随重写消失**。门禁判据统一由 `check-project-layering.ps1` 提供。

### `check-script-encodings.ps1`（C-5：脚本可加载性机检）

- **判据**：范围内每个 `.ps1` **必须能被本机唯一的 PowerShell 引擎（Windows PowerShell 5.1）加载**。
- **实现**：进程内**复刻 5.1 的解码规则**（起始 `EF BB BF` → UTF-8 去 BOM；否则 → `[Text.Encoding]::Default`＝ANSI），再把解码文本交给**真实 PS 解析器**。解析错误 ⇒ 该脚本**无法执行**（即便在 UTF-8 编辑器里看起来完全正常）。
- **判据不是「必须有 BOM」**：**ASCII-only 且无 BOM 完全合法**（本文件与 `check-project-layering.ps1` 均如此）。BOM / 非 ASCII 仅作为**事实**报告。
- **`-SelfTest`＝纯内存夹具，不写任何文件**：阳性对照（UTF-8 无 BOM + 单个中文字符入单引号串）**必须被测出**；两个阴性对照（同内容加 BOM、纯 ASCII）**必须干净**。
- **退出码（fail-closed）**：`0`=PASS · `1`=FAIL · `3`=FAIL-CLOSED（范围内枚举到 **0** 个脚本时**拒绝报绿**）· `4`=SELFTEST_FAIL。
- **默认范围**＝`TestScripts` **顶层**（**20 个已跟踪脚本**；早前记「18」作废）；`temp/`、`node_modules/` 等草稿区默认排除。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\check-script-encodings.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\check-script-encodings.ps1 -SelfTest
```

**实测（2026-10-08，本机 PS `5.1.26100.9444`）**

`-SelfTest`：
```
POSCTRL errors=1 first=TerminatorExpectedAtEndOfString@L1C6
BOMCTRL errors=0
ASCIICTRL errors=0
SELFTEST PASS
```

修复**前**扫描：`FILES=20 BOM=1 NONASCII=7 BROKEN=4` → `RESULT: FAIL`（exit 1），4 例与上节登记**逐字一致**。
同时产出**3 个阴性对照**（含非 ASCII 但解析 0 错）⇒ 证明判据**不是**「见中文就报错」：
`start-phase2a3b-external-acceptance.ps1` · `test-operators-architecture-gates.ps1` · `test-capability-channel-window.ps1`（后者有 BOM）。

修复**后**扫描：`FILES=20 BOM=5 NONASCII=7 BROKEN=0` → `RESULT: PASS`（exit 0）。

**范围外的残留（已记录，未修）**：递归全扫后仅剩 **2 例**，**均在 `TestScripts\temp\`**（`.gitignore` 覆盖的草稿区）⇒ 判定**不在门禁范围**：
`temp\post-restart-verify-dsh.ps1`（5 错） · `temp\skill-hub-publish\publish-ppt-master.ps1`（1 错）。

---

### ⚠️ C-5 扩展与同日更正：**第二类「无法运行」= 引擎要求不符**（2026-10-08 第二轮）

**触发**：编码修复后直接复验套件身份门禁，**两个入口都失败**：

```
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\test-pudding-suite-gates.ps1 -SelfTest   # exit 1
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\test-pudding-suite-gates.ps1 -ListOnly   # exit 1
stderr: cannot be run because it contained a "#requires" statement for Windows PowerShell 7.0
        ... ScriptRequiresUnmatchedPSVersion
```

> ⇒ **`#requires` 由引擎在执行前强制**；**解析干净 ≠ 能运行**。
> ⇒ **更正**：编码缺陷与引擎要求是**两个彼此独立的障碍**——修好前者**不解除**后者。本文件上一节末尾及标准 §12.3 中「唯一障碍已解除」的表述**作废**。

**判据已并入 `check-script-encodings.ps1`**：解析 `#requires -Version X.Y` 并与**当前引擎主版本**比较；`X > 当前主版本` ⇒ 记 **`UNRUNNABLE`**。
新增列 `req=`、汇总项 `UNRUNNABLE=` / `RUNNABLE=`；**退出码**：`1` 现覆盖 **`BROKEN` 或 `UNRUNNABLE`**；新增 `-AllowUnrunnable`（降级为 INFO，仅在有意面向另一引擎时使用）。
**自检同步扩展**：`REQFUTURE req=7.0 unsat=True` · `REQCURRENT req=5.0 unsat=False`（夹具相对当前引擎构造 ⇒ 在 5.1 与 7+ 下均成立）。

**实测清册（本机 `PS 5.1.26100.9444`，`PWSH_PRESENT=False`）**

```
FILES=20 BOM=5 NONASCII=7 BROKEN=0 UNRUNNABLE=5 RUNNABLE=15
RESULT: FAIL (exit 1)
```

**5 个 `UNRUNNABLE`（全部 `#requires -Version 7.0`）**

| 脚本 | 性质 |
|---|---|
`test-pudding-suite-gates.ps1` | **套件用例身份门禁**（本轮原本要复验的对象） |
`test-operators-architecture-gates.ps1` | 架构门禁 |
`test-pudding-deployment-gates.ps1` | 部署门禁 |
`measure-pudding-process-baseline.ps1` | 进程基线量测 |
`invoke-pudding-desktop-deployment.ps1` | 桌面部署 |

**显式声明且可满足**：`goal-rotate.ps1`（5.1）· `start-pudding-desktop-independent.ps1`（5.1）。
**未声明引擎要求 = 13 个**：按「可加载性」判据全部解析干净（含本轮修复的 3 个）。

**结论**：本机可运行的顶层门禁脚本 = **15/20**；另 5 个**不可运行的原因不是编码，而是引擎要求**。
**处置选项（需人工裁决）**：① **装 PowerShell 7**（最小改动，5 个脚本全部恢复）② 改 5 个脚本为**引擎中立**（可能依赖 7.x 专有语法，工作量大）③ 有意只在 CI/他机运行（则 `#requires` 是**正确设计**，本机属环境缺口）。
⚠️ 因 `.github/workflows` **实测不存在**，选项 ③ 当前等于**永久不可运行** ⇒ 建议至少执行 ①。

---

## C-6 —— 脚本**运行期**兼容性门禁（`check-script-runtime-compat.ps1`，2026-10-08 新增）

### 为什么还需要一道门禁

上一节（C-5）的结论是「**解析干净 ≠ 能运行**」。C-6 把这句话**变成了可机检的缺陷**，而不是停留在告诫：

> `check-circular-deps.ps1` 在 C-5 下 **`errors=0` + `req=-`**（能解析、未声明引擎），
> 但它在第 **26** 行调用 `Split-Path -LeafBase` —— 这是 **PowerShell 6+** 的**参数**。
> 在 Windows PowerShell 5.1 下该调用抛 `ParameterBindingException`；本机实测：
> `SPLITPATH_HAS_LEAFBASE=False` · `CALL_ERR=ParameterBindingException`。

**C-5 的判据（字节编码 + 解析 + `#requires`）看不见这一类缺陷。** C-6 专门看这一类。

### 它做什么

1. 用**运行中引擎**同样的规则解码（有 BOM → UTF-8；否则 ANSI），再用**真实解析器**解析；
2. 遍历**每个 `CommandAst`**，用 `Get-Command` 解析命令名；
3. 对已解析的 cmdlet/函数，逐个校验**具名参数**（接受**无歧义前缀**，如 `-Fore` → `-ForegroundColor`）。

| 发现 | 含义 | 是否致命 |
|---|---|---|
**`PARAM_MISSING`** | 命令存在，但该参数在**本引擎**不存在 | 🔴 致命（exit 1） |
**`CMD_MISSING`** | 命令名在本引擎**解析不到** | 🔴 致命（exit 1） |
**`CMD_UNRESOLVED`** | 同 `CMD_MISSING`，但**该文件在运行时会动态注入定义**（见下） | 🟡 仅 WARN（`-StrictCommands` 可升级为致命） |
`UNANALYSABLE` | 文件解码/解析失败 ⇒ **无法分析** | 🔴 致命（exit 2，fail-closed） |

### 动态定义注入：一次**已证伪的假阳性**与它的处置

首跑时 C-6 在 `test-pudding-deployment-gates.ps1:20/:23` 报了 `CMD_MISSING Test-CoreQuiescent`。
**这是假阳性**：该脚本用 `[scriptblock]::Create(...)` **在运行时**从另一个文件里 dot-source 出纯谓词
`Test-CoreQuiescent` —— 动态定义的名字**永远不可能被静态看见**；而该脚本上一轮已被**实跑证明可运行**
（`exit 0` · `{"Passed":7,"Failed":0}`）。

处置：文件文本匹配 `[scriptblock]::Create` 或 `Invoke-Expression` ⇒ 该文件的未解析名降级为
`CMD_UNRESOLVED`（**打印但只警告**），文件标签加 `/DYN`。
⚠️ **代价已明说**：在同时动态注入定义的文件里，**真正缺失的命令也会一起降级为警告**；要强制失败用 `-StrictCommands`。

### 自检（8 组控制，纯内存，不写文件）

| 控制 | 断言 |
|---|---|
A | 不存在的命令**必须**被报出 |
B | 可解析命令 + 可解析参数**必须**干净（不含假阳性） |
C | **相对本引擎**：本引擎有 `-LeafBase` ⇒ 不许报；没有 ⇒ 必须报（在 5.1 与 7+ 下均成立） |
D | **同文件内定义的函数不得**被当成缺失命令 |
E | **原生命令行程序**（`cmd.exe` 等）**只查名、不判参数** |
F | **无歧义前缀**必须被接受（引擎相对，参数集合不唯一时跳过断言） |
G | 动态注入文件**必须**产出 `CMD_UNRESOLVED`、**不得**产出 `CMD_MISSING` |
H | **单个**发现必须计为 **1**（见下） |

### ⚠️ 首跑即抓到本脚本自己的一个缺陷（控制 H 的来源）

首版把函数返回的 `List[object]` 直接当数组用。PowerShell 会**把单元素集合解包**，而
`New-Object PSObject` 造出的对象**没有** `.Count = 1` 的标量垫片 ⇒ `$findings.Count` 得到 `$null`：

```
首版实测：check-circular-deps.ps1 显示 "OK  findings=   "（空）← 明明有 1 个发现
```

**后果是「单发现文件会被标成 OK」—— 与我们要修的假 PASS 同一类错误。**
修法：所有计数点统一走 `Get-FindingCount`（内部 `@($Findings).Count`），并用**控制 H** 把它钉住。

### 实测（本机 `PS 5.1.26100.9444`，`-Root TestScripts`，21 个脚本 / 1,164 处命令引用）

```
FILES=21 ANALYSED=21 UNANALYSABLE=0 DYN_FILES=3 CMDREF=1164
CMD_MISSING=0 CMD_UNRESOLVED=2 PARAM_MISSING=1
FAIL: check-circular-deps.ps1:26 Split-Path -LeafBase
WARN: test-pudding-deployment-gates.ps1:20/:23 Test-CoreQuiescent   (DYN)
RESULT: FAIL   (exit 1)
```

⇒ **全仓唯一「真·运行期不兼容」= `check-circular-deps.ps1`**（与本文件上一节的 5 个逻辑缺陷叠加，它**两种修法都救不回来**：能解析、但跑到第 26 行必然抛错）。

### 已知边界（打印在报告尾部，不隐藏）

动态调用与 `& $var` 跳过 · 路径方式调用的 `*.ps1` 跳过 · 同文件内定义的函数视为已知 ·
原生命令行程序只查名 · **splatting、位置参数、provider 动态参数均不分析** · 只能检查源码里**字面出现**的名字。

### 退出码

`0` PASS · `1` 有发现 · `2` 有文件无法分析（fail-closed） · `3` 范围内**枚举到 0 个脚本**（拒绝报绿） · `4` 自检未检出植入缺陷。

---

### `check-circular-deps.ps1` 退场处置（2026-10-08）

**决定：退场（retire），不修。** 该文件**同时**具备 5 个逻辑缺陷（含 `$cyclesFound` 假 PASS）**与** 1 个运行期不兼容（`Split-Path -LeafBase`）⇒ 两条修法（修逻辑 / 修编码）**都救不回来**。

**做法**：**保留文件名**（既有调用方与文档不必改），内容改为 **fail-closed 委托器** ——
转发到 `check-project-layering.ps1` 并**透传其退出码**；**自身不下任何判定**；若后继脚本缺失则 **exit 3**（缺件**绝不可能**看起来是绿的）。

**验证（全部实测、机检）**

| 检查 | 结果 |
|---|---|
字节 / 非 ASCII | `CD_BYTES=3303` · **`CD_NONASCII=0`**（ASCII-only ⇒ **无需 BOM**，天然免疫 ANSI 陷阱） |
`-File check-circular-deps.ps1` | **exit 0**；输出 `PROJECT_COUNT = 81` · `EDGE_COUNT = 131` · `PASS C-1` · `PASS C-4` · `RESULT: PASS` ⇒ **退出码透传成功** |
`-SelfTest` | **exit 0**；`SELFTEST ok: injected cycle detected -> __ZZ_CycleA -> __ZZ_CycleB -> __ZZ_CycleA` · `injected production->test reference detected` · `SELFTEST: PASS` ⇒ **参数转发成功** |
**C-6 复扫** | **`C6_EXIT=0`** · `CMD_MISSING=0 CMD_UNRESOLVED=2 **PARAM_MISSING=0**`（原 `=1`）⇒ **C-6 由 FAIL 转 PASS** |

> ⭐ **闭环意义**：C-6 在本轮之前唯一报出的「真·运行期不兼容」**就是本文件**；退场后 **C-6 全绿** ⇒
> 「**门禁发现 → 修复 → 门禁确认修复**」这条链**首次走完**（此前各轮均为「发现」或「自纠」，未形成"门禁验收门禁修复"的闭环）。
> 残余的 2 条**仅为 `CMD_UNRESOLVED` 警告**（`test-pudding-deployment-gates.ps1` 的运行时动态注入，已在上节判定为**假阳性**）。

⚠️ **保留的历史痕迹**：`check-circular-deps.ps1` 曾在 2026-10-08 两次被"修"（① 加 BOM 解编码障碍；② 本轮改为委托器）。
第一修**未解决**任何逻辑缺陷——这正是「**能加载 ≠ 能运行 ≠ 判定正确**」三层区分的实证教材。

---

## 统一入口：`run-gates.ps1`（2026-10-08 新增）

**一条命令跑完已登记门禁，并转发聚合结论。**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\run-gates.ps1            # 真实扫描
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\run-gates.ps1 -SelfTest  # 各门禁自己的控制
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\run-gates.ps1 -Skip C-6
```

### 设计要点

| 决定 | 理由 |
|---|---|
**每个门禁跑独立子进程**（`powershell -File`） | 所有门禁都以 `exit <code>` 收尾 —— **在进程内跑会让第一个门禁把 runner 自己终止**；子进程还能隔离作用域/状态/`$ErrorActionPreference` |
**保留子门禁判定** | 入口汇总退出码与扫描范围。缺少 `pwsh.exe` 时，入口向 C-5、C-6、C-7 传入下文所述的环境基线。 |
**未登记 `check-circular-deps.ps1`** | 它已退场为只转发 `check-project-layering.ps1` 的 shim ⇒ 登记它会**重复计数 C-1/C-4**；需要证明 shim 仍可用时**直接跑它** |
**默认 `MaxTail=8`** | 只回显每个门禁输出的尾部 8 行；**不影响判定**（判定只取退出码） |
**ASCII-only** | 同 C-5/C-6 的理由：PS 5.1 把无 BOM 文件按 ANSI 解码 |

### 已登记门禁

| ID | 脚本 | 判据 |
|---|---|---|
**C-1/C-4** | `check-project-layering.ps1` | 依赖图无环 · 生产工程不引用测试工程 |
**SLNX** | `check-slnx-coverage.ps1` | 工程在解文件中的归属与位置正确，工作树需检出 `external/github.hyfree.GM` 子模块 |
**C-5** | `check-script-encodings.ps1` | 在目标引擎下检查编码、解析及最低版本 |
**C-6** | `check-script-runtime-compat.ps1` | 在目标引擎下解析命令、具名参数及别名 |
**C-7** | `check-script-paths.ps1` | 解析错误或盘符缺失会失败。路径缺失默认告警，单独运行时可用 `-StrictPaths` 升为失败。 |

### 混合引擎扫描

入口通过 Windows PowerShell 5.1 启动各门禁。[Get-ScriptGateScope.ps1](Get-ScriptGateScope.ps1) 按解析器识别的 `#requires -Version` 分组。声明 7.0 及以上的脚本交给本机 `pwsh.exe` 运行同一检查，其余脚本仍在 5.1 检查。扫描只读取源码，Guardian 两个验收脚本实际执行时需用 `pwsh`，以支持回环请求的 `-NoProxy` 和新版 .NET 进程 API。

- 每个引擎单列 `FILES=` 和 `ENGINE=`，两行相加是已检查文件总数。子进程失败、成功却未回报正确文件数，都会使门禁失败。查看完整明细可加 `-MaxTail 300`。
- 仅当找不到 `pwsh.exe`，入口中 `$ps7Baseline` 登记的顶层脚本且最低版本恰为 7.0 才能列为未检查。文件名和原因逐项输出，`BASELINE_PS7` 单列计数。新增脚本、同名子目录文件及更高要求仍会失败。直接运行子门禁默认不采用该名单。
- 回归命令为 `py -B -m unittest TestScripts.script_gate_tests`，覆盖两种引擎下的参数绑定、解析失败、路径严格模式和无 pwsh 时的名单边界。

### 实跑结果（本机 `PS 5.1.26100.9444`，2026-10-08）

**① 自检模式 —— `AGGREGATE_EXIT=0 · RESULT: PASS`**

```
C-1/C-4   PASS  exit=0    注入「生产→测试」引用被检出
C-5       PASS  exit=0    POSCTRL errors=1 · BOMCTRL 0 · ASCIICTRL 0 · REQFUTURE req=7.0 unsat=True
C-6       PASS  exit=0    LEAFBASE_EXISTS=False ⇒ -LeafBase 被正确报出
```

**② 扫描模式 —— `AGGREGATE_EXIT=1 · RESULT: FAIL`**

```
C-1/C-4   PASS  exit=0
C-5       FAIL  exit=1    FILES=22 BROKEN=0 UNRUNNABLE=5   ← 唯一 FAIL
C-6       PASS  exit=0    （仅 2 条 CMD_UNRESOLVED 警告，已判定为假阳性）
```

> ⭐ **这就是聚合层的价值**：跑到一条命令就能看出「**唯一的红点是 C-5 的 5 个 `#requires` 引擎要求**」，而这正是**待裁决项**（装 PS7 / 改 `#requires`）。
> 换言之：**门禁套件现在能自己指出"当前唯一未决事项是什么"。**

### 退出码

`0` 全部 PASS · `1` 至少一门禁 FAIL · `3` 无 FAIL 但有门禁 fail-closed（仪器坏）· `4` 无 FAIL 但有门禁**自检未检出植入缺陷** · `255` 找不到/起不动某个门禁脚本。
优先级：`255 > 1 > 3 > 4`。

> ⚠️ 非零退出**是门禁的结论，不是 runner 出错**。runner 会在末尾显式打印这句，避免被误读为工具故障。

---

## 仓库级扫描（`-Root <repo> -Recurse`）：范围实测与一次默认排除缺陷修复（2026-10-08）

### 一、真实范围是多少（被上一轮的转义坑挡住的问题）

```
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\check-script-encodings.ps1 -Root <repo> -Recurse
```

**`FILES=28`**（修复后；修复前 29）—— 仓库内 **1,179** 个 `.ps1` 里，**只有 28 个属于"应纳入门禁"**，其余全部落在 `bin` / `obj` / `node_modules` / `temp` / `.venv` 等**构建或依赖目录**，被门禁自带的 `ExcludeDir` 默认挡掉。

**28 个的构成**：`TestScripts` **22** + 仓库其它位置 **6**：
`dev-up.ps1`（根）· `Tools\Dev\dev-up.ps1` · `Source\_search_prompts.ps1` · `Source\PuddingPlatformAdmin\scripts\run-orch-jest.ps1` · `Source\PuddingPlatformAdmin\scripts\run-orch-tsc.ps1` · `Tests\e2e\healthcheck.ps1`

⇒ **"C-6 扩面"不是一个大工程**：`TestScripts` 之外的 PowerShell 面只有 **6 个文件**，且实测**全部干净**。

### 二、⚠️ 仓库级扫描立刻抓到一个**默认排除缺陷**

首跑（修复前）C-6 在 **`.venv\Scripts\Activate.ps1`** 报 **2 条 `CMD_MISSING`**：
`L216 deactivate` · `L234 _OLD_VIRTUAL_PROMPT`。

**判定：这是噪声，不是缺陷。** 三条独立证据：

| 证据 | 实测 |
|---|---|
`git check-ignore -v` | 命中 `.venv/.gitignore:1:*` ⇒ **该文件被 git 忽略** |
是否被跟踪 | `git ls-files .venv/Scripts/Activate.ps1` ⇒ **`TRACKED=0`** |
性质 | Python **虚拟环境生成物**（与 `node_modules` 同类），**不是本仓代码** |

⇒ **缺陷在门禁的默认排除表，不在仓库**：`ExcludeDir` 原本含 `node_modules`，**却没有 `.venv`**。

**修复**：`check-script-encodings.ps1`（C-5）与 `check-script-runtime-compat.ps1`（C-6）的 `ExcludeDir` 默认值各加 **`.venv`**（头注释同步）。

### 三、修复前后对照（同一条命令，同一台机器）

| | 修复前 | 修复后 |
|---|---|---|
C-5 | `FILES=29 BOM=7 NONASCII=10 BROKEN=0 UNRUNNABLE=5 RUNNABLE=24` · exit **1** | `FILES=28 … BROKEN=0 UNRUNNABLE=5 RUNNABLE=23` · exit **1** |
C-6 | `FILES=29 … CMD_MISSING=2 CMD_UNRESOLVED=2 PARAM_MISSING=0` · exit **1** | `FILES=28 … **CMD_MISSING=0** CMD_UNRESOLVED=2 PARAM_MISSING=0` · exit **0** |
`venv` 残留提及 | 有 | **`C5_VENV_MENTION=0` · `C6_VENV_MENTION=0`** |

> ⭐ **C-6 仓库级由 FAIL 转 PASS**（唯一残留是 2 条 `CMD_UNRESOLVED` 警告 —— `test-pudding-deployment-gates.ps1` 的运行时动态注入，已单独判定为假阳性）。
> ⭐ **C-5 仓库级仍 FAIL，且失败原因被收窄到唯一一处**：`TestScripts` 里 5 个脚本的 `#requires -Version 7.0` —— 全仓库**再无第二个**问题。

### 四、这轮又被证明了一次的教训

上一轮记录过：过滤结果**等于总数**时要怀疑过滤器失效。
这一轮是它的**镜像**：过滤器**生效**（29→28）会**立刻暴露一个真实缺陷**；而**不做修复前后对照**，就会把 `.venv` 的 2 条噪声当成"仓库里有 2 个坏脚本"报出去。
⇒ **任何"修好之后"的结论，必须配一次"修好之前"的实测**。

---

## `-RepoWide` 与「分母回显」：让**空扫描的 PASS** 无处可藏（2026-10-08）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File TestScripts\run-gates.ps1 -RepoWide
```

`-RepoWide` 把**仓库根**而不是 `TestScripts` 作为扫描根传给接受脚本扫描根的门禁（C-5、C-6）；C-1/C-4 恒等分析整个仓库，不受影响。

### 三模式实测（`PS 5.1.26100.9444` · `RG_BYTES=9261` · `RG_NONASCII=0`）

| 模式 | SCOPE | C-1/C-4 | C-5 | C-6 | 聚合 |
|---|---|---|---|---|---|
默认扫描 | `TestScripts only` | PASS `PROJECT_COUNT = 81` · `EDGE_COUNT = 131` | **FAIL** `FILES=22 … UNRUNNABLE=5` | PASS `FILES=22 … CMD_MISSING=0` | **exit 1** |
`-RepoWide` | `REPO-WIDE` | PASS `PROJECT_COUNT = 81` | **FAIL** `FILES=28 … UNRUNNABLE=5` | PASS `FILES=28 … CMD_MISSING=0` | **exit 1** |
`-SelfTest` | （不适用） | PASS | PASS | PASS | **exit 0** |

### ⚠️ 交付即被自己抓到的严重缺陷：`-RepoWide` 会**假 PASS**

`-RepoWide` 的第一版**没有把 `-Recurse` 传给子门禁**。仓库根**不是扁平目录**，于是门禁只扫到根下**约 1 个** `.ps1`，**什么都没发现却报 `PASS`**：

```
=== 第一版 -RepoWide（有缺陷） ===
  SCOPE  = REPO-WIDE (D:\CodeProject\PuddingAgent\PuddingAgent)
  C-5              PASS       exit=0      ← 与同机独立实测的 C-5 仓库级 FAIL 直接矛盾
```

**这正是本套件一直想消灭的失败模式：绿色结论掩盖"其实什么都没看"。**
⇒ 修法两条：① 接受扫描根的门禁**恒定带 `-Recurse`**；② 聚合层**回显每个门禁自己的分母**（`FILES=` / `PROJECT_COUNT`）。

### ⚠️ 第二个自身缺陷：分母行的过滤器**永不命中**

第一版过滤器写的是 `StartsWith('PROJECT_COUNT=')`，而 C-1/C-4 实际打印的是 **`PROJECT_COUNT = 81`（等号两边有空格）** ⇒ C-1/C-4 的分母**永远显示不出来**，等于"想防空扫描的那个门禁恰好防不住"。
修法：只匹配**标签前缀**（`PROJECT_COUNT` / `EDGE_COUNT`），不要求紧跟等号。

> 📌 **教训**：**门禁自己的 `PASS` 也必须带分母。** 判定绿不绿只是"结论"，"看过多少"才是"证据"；两者不同时出现，绿色就是不可信的。

---

## 「PASS 必须带分母」已从**文档规则**升为**机检**（2026-10-08）

上一轮发现：**分母静默缺失**会让一个"其实什么都没扫"的 `PASS` 看起来完全正常。文档里写规则没用 —— 它必须能让**自己**失败。

### 机检设计

| 机制 | 行为 |
|---|---|
`Get-GateScope` | 分母提取抽成**具名函数**（可被控制验证），识别 `FILES=` / `PROJECT_COUNT` / `EDGE_COUNT` 前缀 |
扫描模式 | 某个门禁**退出 0 但没有任何分母行** ⇒ 打印 `scope: !! NO DENOMINATOR LINE RECOGNISED !!`、计入 **`DENOM_MISSING`**，并把它**升为仪器失败（exit 3）** —— 因为这样的 `PASS` 与"什么都没扫"**无法区分** |
`-SelfTest` | **豁免**（门禁的自检本身不产生文件计数），但**检测器自己**有三项控制：`DENOM_CTRL_EMPTY` / `DENOM_CTRL_SPACED` / `DENOM_CTRL_PLAIN` ⇒ 检测器不会悄悄失效 |

### 四组实测（`PS 5.1.26100.9444` · `RG_BYTES=11147` · `RG_NONASCII=0`）

| 组 | 输入 | 结果 |
|---|---|---|
**A** 默认扫描 | 真实门禁 | `EXIT=1` · `DENOM_MISSING=0` · 三门禁分母全在（`PROJECT_COUNT = 81` / `EDGE_COUNT = 131` / `FILES=22` / `FILES=22`） |
**B** `-RepoWide` | 真实门禁 | `EXIT=1` · `DENOM_MISSING=0` · `FILES=28`（C-5 FAIL / C-6 PASS） |
**C** `-SelfTest` | 三门禁自检 | `EXIT=0` · **`DENOM_CTRL_EMPTY=True DENOM_CTRL_SPACED=True DENOM_CTRL_PLAIN=True`** |
**D** ⭐**负向控制** | fixture：3 个只 `exit 0`、什么都不打印的**静默门禁** | **`FIXTURE_EXIT=3`** · **3 条 `!! NO DENOMINATOR LINE RECOGNISED !!`** · **`DENOM_MISSING=3`** · `AGGREGATE_EXIT=3` · `RESULT: FAIL` |

> ⭐ **D 组是关键**：三个门禁**都退出 0（PASS）**，聚合层**仍然拒绝变绿**（exit 3）。
> 这正是上一轮那个假 `PASS` 的**复发疫苗** —— 而且它现在有**控制**，不靠"记得去看"。

> 📌 **规则**：**门禁自己的 `PASS` 也必须带分母。** 绿不绿是「结论」，「看过多少」才是「证据」；两者不同时出现，绿色就不可信 —— 这条现在是**机检**，不是文档里的善意提醒。

---

## `-Skip` 曾**静默失效**（2026-10-08，同轮实测抓到并修掉）

### 缺陷

```powershell
run-gates.ps1 -Skip C-5,C-6      # 修前：GATES_RUN=3 SKIPPED=0  ← 两个都没跳过
run-gates.ps1 -Skip C-5          # 修前：GATES_RUN=2 SKIPPED=1  ← 单值正常
```

**根因**：用 `-File` 启动时，**逗号列表按"单个字符串"绑定**（`-Skip "C-5,C-6"` 是一个元素）。`Test-Skipped` 拿它去 `Contains` 匹配，两个门禁都不命中 ⇒ **跳过命令看起来生效，实际一个也没跳**。第三个「**静默 no-op 看着像成功**」缺陷。

### 修法

- runner **自己拆分** `,` 与 `;`（`Get-SkipPatterns`），不再依赖参数绑定 ⇒ `-Skip C-5,C-6` 与 `-Skip C-5 -Skip C-6` 等价。
- 新增 **`SKIP_UNMATCHED`**：**没有任何门禁命中的跳过模式会被点名报出**，而不是被忽略 —— 「那个门禁被跳过了」和「它其实照跑了」是**完全不同的两件事**。
  ⚠️ 该提示**不改变退出码**（跳过头 ⇒ 跑得更多 ⇒ 判定只会**更严**，不会更松）；它是**读者假设**层面的风险。

### 实测（修后）

| 组 | 命令 | 结果 |
|---|---|---|
E | `-Skip C-5` | `EXIT=0` · `C-5 SKIPPED` · `GATES_RUN=2 SKIPPED=1` · `SKIP_UNMATCHED=0` |
F | `-Skip C-5,C-6` | **`EXIT=0`** · **`C-5 SKIPPED` + `C-6 SKIPPED`** · `GATES_RUN=1 SKIPPED=2` · `SKIP_UNMATCHED=0` |
H | `-Skip C-99`（拼错） | `EXIT=1` · **`SKIP PATTERNS MATCHED NO REGISTERED GATE: C-99`** · `SKIP_UNMATCHED=1` · `GATES_RUN=3`（全跑） |
G | 故意破坏检测器（fixture） | **`BROKEN_FIXTURE_EXIT=4`** · `DENOM_CTRL_EMPTY=False` · `RESULT: SELFTEST FAIL` |

**回归**：默认 `EXIT=1` · `-SelfTest` `EXIT=0` · `-RepoWide` `EXIT=1` · `RG_BYTES=12653` · `RG_NONASCII=0`。

---

## 执行决策**自身**的控制：不再依赖仓库外的 fixture（2026-10-08）

「PASS 无分母 ⇒ 仪器失败（exit 3）」这条**判定**，上一轮只靠**仓库外**的 `probe-baseline\gatefixture\` 证明过 —— 那是**一次性证据**，**不能被 CI 复用**，也**会随主脚本改动而过期**。
⇒ 本轮把判定抽成具名函数 `Get-DenomMissingCount`，并给它**仓库内、纯内存、不写文件**的四项控制：

| 控制 | 构造 | 期望 | 含义 |
|---|---|---|---|
`SILENT_PASS` | `ExitCode=0` · `Scope=@()` | **必须计为违规** | 静默 PASS 正是要抓的 |
`WITH_DENOM` | `ExitCode=0` · `Scope=@('FILES=22')` | 不计违规 | 有分母就不冤 |
`FAIL_NO_DENOM` | `ExitCode=1` · `Scope=@()` | **不计违规** | 它**已经是红的**，不必再算一次 |
`SELFTEST_EXEMPT` | 同 `SILENT_PASS` + `-SelfTest` | 不计违规 | 自检不产生文件计数 |

实测（`PS 5.1.26100.9444` · `RG_BYTES=14085` · `RG_NONASCII=0`）：

```
-SelfTest   EXIT=0
  DENOM_CTRL_EMPTY=True DENOM_CTRL_SPACED=True DENOM_CTRL_PLAIN=True
  DENOM_ENFORCE_CTRL_SILENT_PASS=True WITH_DENOM=True FAIL_NO_DENOM=True SELFTEST_EXEMPT=True
默认        EXIT=1   DENOM_MISSING=0   SKIP_UNMATCHED=0
-RepoWide   EXIT=1
-破坏检测器  BROKEN_FIXTURE_EXIT=4 （fixture 由当前源码现场生成，不会陈旧）
```

> 📌 **「有控制」才算证明。** 一个判定的正确性如果只由**仓库外的一次性 fixture**支撑，那它在 CI 里等于**没有被证明过**。

---

## 标签契约：**声明**而非**猜测**（2026-10-09）

### 问题

`Get-GateScope` 曾**硬编码三个前缀**（`FILES=` / `PROJECT_COUNT` / `EDGE_COUNT`）。于是一个**新增门禁**如果输出别的标签（例如 `SCANNED=`），它的分母**会静默消失** —— 只有 `DENOM_MISSING` 会在下游兜住判 exit 3，而**「该写哪个标签」永远是 runner 里的一句隐含约定**。

### 修法：注册表**声明** + 启动期**强制**

```powershell
$gates = @(
    (New-Object PSObject -Property @{ Id = 'C-1/C-4'; Script = 'check-project-layering.ps1';      PassRoot = $false; Labels = @('PROJECT_COUNT', 'EDGE_COUNT') })
    (New-Object PSObject -Property @{ Id = 'C-5';     Script = 'check-script-encodings.ps1';      PassRoot = $true;  Labels = @('FILES=') })
    (New-Object PSObject -Property @{ Id = 'C-6';     Script = 'check-script-runtime-compat.ps1'; PassRoot = $true;  Labels = @('FILES=') })
)
```

- **只有门禁自己知道它的分母行长什么样**，所以由门禁**声明**，runner 不再猜。
- `Get-GateScope -Output ... -Labels $g.Labels`：只提取**本门禁声明的**标签。
- `Get-UnlabelledGates` + 启动期检查：**未声明任何标签的注册被拒绝运行**（`REGISTRATION INCOMPLETE: ...` + `exit 3`）——在**跑任何门禁之前**。
- 提取为空时，告警文案**点名期望的标签**：`declared label(s): FILES=`。

### 实测

| 组 | 命令 | 修前 | 修后 |
|---|---|---|---|
**J** | 无标签注册（fixture） | 三门禁照跑 ⇒ `DENOM_MISSING=3` ⇒ exit 3 | **`REGISTRATION INCOMPLETE: C-1/C-4 declare no denominator label.`** ⇒ exit 3 · **`J_GATE_RAN=False`** |
**C** | `-SelfTest` | — | `EXIT=0` · `LABEL_CTRL_MISSING=True DECLARED=True BLANK=True` · `DENOM_CTRL_UNDECLARED=True` |
**A** | 默认 | — | `EXIT=1` · C-1/C-4 两个标签都照常提取 |
**B** | `-RepoWide` | — | `EXIT=1` |

### ⭐ 自检控制**抓住了我自己的两处回归**

1. **签名变更未同步**：改了 `Get-GateScope`（新增 `-Labels`）却没改 `-SelfTest` 里对它的调用 ⇒ `DENOM_CTRL_SPACED/PLAIN=False` ⇒ **exit 4**。
2. **单元素解包陷阱**：`$unlabelled = Get-UnlabelledGates ...` 返回**单个对象**时被解包，`New-Object PSObject` **没有 `.Count` 垫片** ⇒ `$unlabelled.Count -gt 0` 恒为假 ⇒ **启动检查根本没生效**（J 组第一轮实测「照常跑完」正是这个原因）。

⇒ **控制的价值不在于它证明了我做对了，而在于它在我做错时不肯变绿。**

### 未证 / 留白

- 标签**仍然要人手写**：现在它**声明在一处、缺失即拒绝运行**，但「门禁输出哪个标签」这件事本身**无法自动推断**。
- 静默门禁 fixture 仍未仓库化（端到端路径仍只有仓库外证据）。
- 仍未接线 CI。

---

## C-5 的静默漏洞：**「能解析」≠「内容正确」**（2026-10-09）

### 起点：一次独立交叉核对

用独立探针数 `TestScripts` 下的 `.ps1`：**45 个**；而 C-5 报 `FILES=23`。**先怀疑门禁漏扫**，逐项对账后排除：

| 量 | 独立探针（不排除任何目录） | C-5（`ExcludeDir` 生效） | 结论 |
|---|---|---|---|
`.ps1` 总数 | 45 | 23 | 差额 22 = 被排除目录（`temp\` 等）⇒ **不是漏扫** |
`BOM` | 5 | 5 | 一致 |
`NONASCII` | 13 | 7 | 差额 6 全在 `temp\` |
**非 ASCII 且无 BOM** | **8** | **7 − 5 = 2** | **8 − 6 = 2** ⇒ **算术精确闭合** |

> 📌 **对账的价值就在这里**：先假设门禁有洞，再用**独立口径**证伪；**证伪的过程本身产出了真发现**。

### ⭐ 真发现：2 个文件「无 BOM + 非 ASCII 且仍能解析」

C-5 的自检 **Control A** 只覆盖**响**案例：`$s = '中'`（UTF-8 无 BOM）⇒ ANSI 解码**吞掉引号** ⇒ `TerminatorExpectedAtEndOfString` ⇒ `BROKEN`。
但真实世界存在**静**案例：非 ASCII 字节落在**注释/能幸存解码的字符串**里 ⇒ **`errors=0`、解析通过、C-5 判 `OK`**，而**引擎读到的文本已经和作者写的不是一回事**。

编码判定（离线，逐字节）：这两个文件都是 **`VALID_UTF8_DIFFERS_FROM_GBK`** ⇒ **它们是无 BOM 的 UTF-8**。

**受害文件（实测）**

| 范围 | 文件 | 为何危险 |
|---|---|---|
TestScripts | `start-phase2a3b-external-acceptance.ps1` | 无 `#requires` ⇒ **本机 PS 5.1 真会跑它** ⇒ 中文字符串是乱码 |
仓库级（额外） | **`dev-up.ps1`**（仓库根） | 同上；**且是外部看门狗链路上的关键脚本** |
（信息性） | `test-operators-architecture-gates.ps1` | `#requires 7.0` ⇒ 本机跑不了；PS 7 默认 UTF-8 ⇒ **无 BOM 反而是对的** ⇒ 只计数、不算缺陷 |

### 修法（C-5）

- 新增分类 **`MOJIBAKE`**（无 BOM + 非 ASCII + **本机可跑**）与 **`MOJIBAKE_RISK`** 计数。
- 分母扩展：`NONASCII_NO_BOM=n MOJIBAKE_RISK=n`（**分母必须带，才看得见有多少**）。
- `MOJIBAKE_RISK > 0` ⇒ **计入 FAIL**（把缺陷从绿色后面揪出来）；跑不了的只统计并附一行说明（**风险方向相反：那样的文件不算缺陷**）。
- 新增自检 **Control F**：UTF-8 无 BOM、非 ASCII **仅在注释里** ⇒ 断言 `errors=0` **且** 非 ASCII 标志为真 ⇒ **证明「安静案例」确实能静悄悄地过去**。

### 实测（`PS 5.1.26100.9444` · `C5_BYTES=13178` · `C5_NONASCII=0`）

```
C-5 -SelfTest   EXIT=0  POSCTRL errors=1（响案例） · QUIETCTRL errors=0 nonascii=True bom=False（静案例） · SELFTEST PASS
C-5 TestScripts EXIT=1  FILES=23 BOM=5 NONASCII=7 NONASCII_NO_BOM=2 MOJIBAKE_RISK=1 BROKEN=0 UNRUNNABLE=5 RUNNABLE=18
                        FAIL: 1 script(s) are non-ASCII WITHOUT a BOM and DO run on this engine
C-5 仓库级       EXIT=1  FILES=29 BOM=8 NONASCII=11 NONASCII_NO_BOM=3 MOJIBAKE_RISK=2 …
runner 默认      EXIT=1  C-5 FAIL（新分母字段照常被提取，DENOM_MISSING=0）
runner -SelfTest EXIT=0  全部控制 True
runner -RepoWide EXIT=1
```

### 判据层面的一句话

**`能加载` ⟶ `能运行` ⟶ `判定正确` 是三层，各需独立判据。**
本轮补的是最阴的一类：**「能加载」甚至「能运行」，但读到的东西已经不是作者写的那个了。**

### 未做（有意）

- **未修那 2 个受害文件**：`dev-up.ps1` 在仓库根、可能属他人/并行工作流 ⇒ **不擅自加 BOM**（那是改他人文件的字节）。已上报，待裁决。
- 静默门禁端到端 fixture 仍未仓库化 · 仍未接线 CI。

---

## C-7 —— 脚本**绝对路径字面量**门禁（`check-script-paths.ps1`，2026-10-09 新增）

### 触发事件：仓库**整体迁移了路径**，而前三道门禁都看不见这件事

**2026-10-09 实测**：仓库已从 `E:\github\AgentNetworkPlan\PuddingAgent` 迁到 `D:\CodeProject\PuddingAgent\PuddingAgent`，且 **`E:` 盘在本机已不存在**（实测盘符 **C / D / F / H**）。

后果：任何仍写死 `E:\...` 的脚本**在本机必然死**，但它

| 检查 | 结果 | 为什么看不见 |
|---|---|---|
C-5 可加载性 | `errors=0` PASS | 字节解码与解析都不关心路径 |
C-6 运行期兼容性 | `CMD_MISSING=0` PASS | 命令与参数都解析得到 |
**C-7** | **`MISSING_DRIVE=2` FAIL** | **只有它检查路径本身** |

**⇒ 三层判据「能加载 ⟶ 能运行 ⟶ 判定正确」之外，还有第四层：「它指向的东西还在不在」。**

### 它做什么

对范围内每个 `.ps1` / `.py`：

1. `.ps1`：**从 AST 取字符串字面量**（`StringConstantExpressionAst` + `ExpandableStringExpressionAst`）
   ⇒ **注释、注释型帮助、here-string 永不参与**（否则每个帮助示例都会被当成写死的路径）
2. `.py`：逐行扫引号内字符串，**整行 `#` 注释先置空**（保持行号不变）
3. 用 `(?<![A-Za-z0-9_])([A-Za-z]):[\\/]...` 匹配**盘符绝对路径**，并裁掉 `?query` / `#fragment`
4. 判级：

| 判定 | 含义 | 处置 |
|---|---|---|
**`MISSING_DRIVE`** | 字面量的盘符**本机不存在** | 🔴 **FAIL**（任何脚本都无法穿过一个不存在的盘） |
`MISSING_PATH` | 盘符在、路径不在 | 🟡 **WARN**（`-StrictPaths` 升为 FAIL） |
`OK` | 路径可解析 | — |

`MISSING_PATH` **有意只作警告**：输出目录、备份根、密钥目录**本来就是首次运行时才创建**，它们不存在**不构成腐烂的证据**；而**盘符不存在则是确证**。

### 自检（8 组控制，纯内存 + 只读 `Test-Path`，不写文件）

`CTRL_A_MISSING_DRIVE` · `CTRL_B_OK`（现有仓库根**不得**误报）· `CTRL_C_RELATIVE` · `CTRL_D_NONABS`（URL / `%TEMP%` / `~` / 裸 `C:`）· `CTRL_E_MISSING_PATH` · `CTRL_F_COUNT`（**单条发现必须计为 1**）· `CTRL_G_COMMENTS`（注释文本不得贡献字面量）· `CTRL_H_URL_SCHEME`（URL scheme 不是盘符，但行内真实路径仍要抓）

> ⚠️ **首跑即抓到本脚本自己的两个缺陷，均为控制捕获**：
> ① **`https://` 里的 `s:` 被当成盘符** ⇒ `CTRL_D` FAIL。修法＝盘符前加负向断言 `(?<![A-Za-z0-9_])`；**若没有这个控制，全仓每个 URL 都会被报成「缺盘」**。
> ② 一次补丁把注释与赋值**并到了同一行**，`$hText` 永不赋值 ⇒ `CTRL_H` 报「expected 1, got 0」。修法＝拆行。**控制的价值正在于此：它在我改错时不肯变绿。**

### 实测（本机 `PS 5.1.26100.9444`，`-Root TestScripts -Recurse`）

```
FILES=41 ANALYSED=41 UNANALYSABLE=0 LITERALS=19 OK_PATHS=10 MISSING_DRIVE=2 MISSING_PATH=7
FAIL: 2 literal(s) name a drive that does not exist on this machine
  - dev_up_tests.py:343   E:\github\AgentNetworkPlan\PuddingAgent\dev-up.py
  - ef-migration-audit.py:20  E:\github\AgentNetworkPlan\PuddingAgent
```

**这 2 条就是仓库迁移的真实受害点**（两者都是可执行脚本，不是文档）。

### 已知边界（打印在报告尾部，不隐藏）

`.ps1` 字面量来自解析器 ⇒ 注释/here-string 除外；`.py` 为逐行扫描，整行 `#` 注释置空、**docstring 未特殊排除**；`%ENV%` / `$env:` / `~` / 相对路径**不是**绝对路径字面量；**超过 400 字符的 token** 与**裸盘符前缀**跳过；存在性用 `Test-Path -LiteralPath`（通配符按字面处理）。

### 退出码

`0` PASS · `1` 至少一条 `MISSING_DRIVE`（或 `-StrictPaths` 下的 `MISSING_PATH`）· `2` 范围内 `.ps1` 无法解析故无法检查 · `3` **枚举到 0 个脚本 ⇒ 拒绝报绿** · `4` 自检未检出植入缺陷。

## 扫描范围不得取决于**调用方式**（2026-10-09 实测抓到的第三个「安静地什么都没做」类缺陷）

### 现象

同一个门禁，直接跑与经 `run-gates.ps1` 跑，**分母不同**：

| 调用 | C-5 的分母 |
|---|---|
| `powershell -File TestScripts\check-script-encodings.ps1`（人最可能敲的那条） | `FILES=24` |
| `powershell -File TestScripts\run-gates.ps1` | `FILES=25` |

差 1 个文件的来源已定位：**`TestScripts\ssh-probe\run-ssh-probe.ps1`** —— 它在一个**子目录**里，而 runner 恒带 `-Recurse`，门禁自身的默认是**只扫顶层**。

### 为什么这比「报错」危险

顶层是**仓库最不缺文件的地方**（24 个 `.ps1`），所以只看分母**看不出少了东西**。一个放在子目录里的坏脚本会让门禁**照常 PASS**，而人对"自己敲的那条命令"有天然信任。

### 修法（三个扫描门禁统一，C-5 / C-6 / C-7）

| 变更 | 说明 |
|---|---|
**默认递归** | `$scanRecurse = -not $NoRecurse`；`-Recurse` 保留但成为兼容参数，`-NoRecurse` 是显式退出 |
**分母带模式** | 范围行尾部追加 `MODE=REC` / `MODE=FLAT`，**人无法再把两种范围看成同一个数** |

### 实测（`5.1.26100.9444`）

| 门禁 | 默认（`MODE=REC`） | `-NoRecurse`（`MODE=FLAT`） | 经 runner |
|---|---|---|---|
| C-5 | `FILES=25 … MOJIBAKE_RISK=0 UNRUNNABLE=5 RUNNABLE=20` exit 1 | `FILES=24 … RUNNABLE=19` exit 1 | `FILES=25 … MODE=REC` FAIL |
| C-6 | `FILES=25 … CMD_MISSING=0` exit 0 | `FILES=24 … CMDREF=1388` exit 0 | `FILES=25 … MODE=REC` PASS |
| C-7 | `FILES=41 … MISSING_DRIVE=0` exit 0 | `FILES=38 … MISSING_PATH=7` exit 0 | `FILES=41 … MODE=REC` PASS |

**三条直接运行的分母与 runner 逐字相同** ⇒ 范围已是**门禁自身的属性**，不再是调用方式的属性。
三个 `-SelfTest` 均为 `PASS`（exit 0），即本次改动未破坏任何控制。

### 同一轮修掉的另一处（C-5 静默漏洞的最后一个实例）

`TestScripts\start-phase2a3b-external-acceptance.ps1`（16,204 B，519 个非 ASCII 字节，**无 BOM**）曾被 C-5 判 `MOJIBAKE_RISK=1`：它在 5.1 下**能解析**，但引擎读到的是**按 ANSI(936) 解码后的另一段文字**。
先做严格 UTF-8 解码校验（`UTF8_STRICT=OK`）确认加 BOM 是**正确**修法，再前置 3 字节 `EF BB BF`：

```
SZ=16204 → 16207    FIRST3=23-20-50 → EF-BB-BF
git diff --numstat -- TestScripts  ⇒  1  1  （仅首行变动 ⇒ 内容零改动，可机检）
C-5 复扫: BOM 6→7, NONASCII_NO_BOM 2→1, MOJIBAKE_RISK 1→0
```

⇒ C-5 的失败原因**收窄为唯一一类**：5 个 `#requires -Version 7.0`（本机无 PS 7）。

## 提交前测试门禁（2026-10-27）

### 为什么有这个门禁

commit `967da97`（压缩心跳契约文案）当时唯一的证据是 `dotnet build` exit 0。构建是绿的，
因为改动本身能编译；但既有测试 `HeartbeatPromptComposerTests`（自 `5199baf` 起就在仓库里）
被这次改动破坏，直到下一个会话才被发现。

工具层指标同样抓不到：`file_write` / `git_commit` / `dotnet build` 全部报成功，因为它们
衡量的是"有没有抛错"，不是"内容是否仍然正确"。

### 它做什么

```powershell
pwsh -File TestScripts\check-staged-tests.ps1              # 检查已暂存的 C# 改动
pwsh -File TestScripts\check-staged-tests.ps1 -ListOnly    # 只看选中了哪些工程/过滤条件
pwsh -File TestScripts\check-staged-tests.ps1 -IncludeAllChanged   # CI 用：看全部改动
```

1. 取 `git diff --cached` 里的 `.cs` 文件；
2. 从每个文件里抽取声明的类型名（`class` / `record` / `interface` / `struct` / `enum`）；
3. 在 `Tests/` 和 `Source/` 下的测试工程里找提到这些类型的源码，用 `--filter` 运行相关测试类；
4. 核对 runner 退出码、TRX 的实际执行数与逐项结果。已选项目缺报告、执行数为零或运行中止时阻断提交；
5. 运行完成后用失败用例名核对基线，新增失败阻断提交。TRX 保存在 `.work/staged-test-gate/<运行标识>/`。

### 基线是 ratchet，不是"全绿"

本仓库当前有 **5 个既有失败**（全在 `BrowserBridge`，实测 2026-10-27 / HEAD `51a84e3` / 共 396 个测试）。
要求全绿的门禁会永远红着，然后被人用 `--no-verify` 绕过——那比没有门禁更糟。

所以基线写在 `TestScripts/staged-test-baseline.json`：**只允许删（修好了就删），不允许随手加**。
新增基线项必须带日期与理由。

### 已知局限（写在明处）

这是**快速第一道闸**，不是全量回归的替代品：

- 如果一次改动破坏的测试**从不提及**被改的类型名，本门禁抓不到；
- 选中为空时门禁会打印 `uncovered changed file(s)` 警告并放行，不会假装检查过。

### 安装

pre-commit hook 在 `.git/hooks/`，**不受版本控制**，每个 clone 装一次：

```powershell
pwsh -File TestScripts\install-git-hooks.ps1     # 安装
pwsh -File TestScripts\install-git-hooks.ps1 -Remove
```

### 验证记录（三份证据）

| 场景 | 结果 |
|---|---|
| 注入真实回归（契约 `work_summary` -> `workSummary`） | `NEW FAILURE` -> `BLOCKED` -> exit 1 |
| 改动命中既有失败（`BrowserSnapshotTool`，滤出 2 个已知失败） | `tolerated (baseline)` x2 -> exit 0 |
| 工作树无 C# 改动 | `no changed C# files` -> exit 0 |

> 环境坑：在 cmd 里写 `pwsh -File x.ps1 *>> log.txt` 是**无效**的。cmd 不认 `*>>`，
> 会把 `*` 当成脚本的参数传进去（`$BaselinePath` 变成通配符 `*`，`Get-Content '*'` 撞上目录）。
> 重定向必须写进 `-Command` 字符串里。

---

## 部署验收脚本（2026-10-27）

`TestScripts/verify-deployment.ps1` —— 把「重启 ≠ 部署」和「文件存在 ≠ 代码已发版」两件事固化成一条命令，且**必须能取红**。

### 三项独立检查

| 检查 | 判据 | 失败含义 |
|---|---|---|
| 进程新鲜度 | 进程 `StartTime` ≥ 各程序集 `mtime` | 进程比程序集旧 ⇒ 跑的是旧产物 |
| 令牌存在 | 期望令牌在部署的 DLL 中出现 | 代码没进这次构建/部署 |
| 对照组 | 正控必须命中、负控必须不命中 | 探针本身坏了，其余结论一律作废 |

### 用法

```powershell
# 默认检查 Pudding 栈，正负控内置
pwsh -NoProfile -File TestScripts/verify-deployment.ps1

# 断言本次改动真的进了部署产物
pwsh -NoProfile -File TestScripts/verify-deployment.ps1 -ExpectToken StorageMaintenance:Auto,EvaluateAutomaticAsync

# 期望-红（证明脚本能失败）
pwsh -NoProfile -File TestScripts/verify-deployment.ps1 -ExpectToken NoSuchShippedCode_ZZZ
```

退出码：`0` 通过；`1` 有问题（逐条列出）。

### 两个必须记住的编码/传参陷阱

1. **令牌要按两种编码都扫。** .NET 程序集里**元数据名（类型/方法/字段名）是 UTF-8**，而**字符串字面量是 UTF-16LE**。只扫 UTF-16 去找方法名会得到 0 命中，看起来像「代码没发版」——2026-10-27 我本人就据此差点误判。脚本对每个令牌同时扫 UTF-8 与 UTF-16，任一命中即算存在。
2. **`pwsh -File` 下 `-ExpectToken a,b` 是单个字符串。** 数组参数不会按逗号拆分（与 `-Command` 不同）。脚本内部自行拆分逗号列表，使两种调用形式行为一致。

### 回滚路径

```powershell
git revert <bad-sha>        # 保留历史，推荐
# 或
git reset --hard <good-sha>
# 然后重新构建 + 重启
```

**不要直接改部署目录里的 DLL** —— 下一次部署会覆盖它，且掩盖真实来源。
