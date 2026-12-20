<#
.SYNOPSIS
  C-5 gate: every PowerShell script in scope must be loadable AND runnable by the
  PowerShell engines actually available on this machine.

.DESCRIPTION
  Two independent blockers are checked, because either one makes a script dead weight
  even though it looks perfectly fine in an editor:

  (1) LOADABILITY - Windows PowerShell 5.1 decides how to decode a .ps1 file from a
      UTF-8 BOM:
        - bytes begin with EF BB BF  -> decoded as UTF-8 (BOM stripped)
        - otherwise                  -> decoded with [Text.Encoding]::Default (ANSI)
      This script reproduces that rule in-process and runs the real PowerShell parser
      over the decoded text. A parse error means the script CANNOT execute here.

  (2) ENGINE REQUIREMENT - a "#requires -Version X.Y" statement is enforced by the
      engine BEFORE the script runs. If X.Y is higher than the running engine, the file
      is rejected with ScriptRequiresUnmatchedPSVersion no matter how clean it parses.
      Such scripts are reported as UNRUNNABLE.

    A third class is easy to miss: a file that is non-ASCII WITHOUT a BOM and still PARSES,
    because the non-ASCII bytes sit in comments or in strings that survive ANSI decoding.
    Nothing errors, yet the text this engine reads is not the text the author wrote. Those
    are reported as MOJIBAKE (and MOJIBAKE_RISK when they actually run on this engine).

  The gate is NOT "every script must have a BOM", and NOT "every script must avoid
  #requires". An ASCII-only script with no BOM is perfectly valid. BOM presence,
  non-ASCII byte presence and the declared engine are reported as facts.

  Use -AllowUnrunnable to downgrade UNRUNNABLE findings to informational (exit code
  then follows LOADABILITY only). That is appropriate when a script targets another
  engine on purpose; it is NOT appropriate when the gate must run on this machine.

  Windows PowerShell forwards files requiring PS 7+ to pwsh, in one batch.
  Each engine reports its own FILES= count. Only run-gates.ps1 supplies the
  explicit baseline for machines with no pwsh.

.PARAMETER Root
  Directory to scan. Default: TestScripts (resolved relative to the current dir).

.PARAMETER Recurse
  Accepted for compatibility; recursion is ON by default.

.PARAMETER NoRecurse
  Scan the top level only. The scope of a gate must not depend on how it is
  invoked, so recursion is the default and this switch is the explicit opt-out:
  a direct run and run-gates.ps1 must enumerate the same files.

.PARAMETER ExcludeDir
  Directory names (any path segment) to skip. Default: temp, node_modules, .git, bin, obj, dist, .venv, .pudding

.PARAMETER AllowUnrunnable
  Do not fail on satisfied-by-another-engine findings; report them as INFO.

.PARAMETER SelfTest
  Run the in-memory controls and exit. Writes no files.

.EXIT CODES
  0 = PASS       : files enumerated, no parse errors, no unrunnable engine requirement
  1 = FAIL       : a script does not parse, or declares an engine this machine lacks
  3 = FAIL-CLOSED: no script enumerated in scope; refuses to report green
  4 = FAIL       : self-test did not detect the planted defects
#>

[CmdletBinding()]
param(
    [string]$Root = 'TestScripts',
    [switch]$Recurse,
    [switch]$NoRecurse,
    [string[]]$ExcludeDir = @('temp', 'node_modules', '.git', 'bin', 'obj', 'dist', '.venv', '.pudding'),
    [switch]$AllowUnrunnable,
    [switch]$SelfTest,
    [int]$MaxReport = 100,
    [Parameter(DontShow, ValueFromPipeline)][string]$BatchPath,
    [Parameter(DontShow)][switch]$CoreBatch,
    [Parameter(DontShow)][string]$PS7Baseline
)

$ErrorActionPreference = 'Stop'

# Scope must be a property of the gate, not of the invocation. Recursion defaults
# to ON so that a direct run enumerates exactly what run-gates.ps1 enumerates;
# before 2026-10-09 the default was top-level-only and a direct run silently saw
# fewer files (TestScripts\ssh-probe\run-ssh-probe.ps1 was missed).
$scanRecurse = -not $NoRecurse
if ($scanRecurse) { $modeTag = 'REC' } else { $modeTag = 'FLAT' }

$EXIT_PASS = 0
$EXIT_BROKEN = 1
$EXIT_EMPTY = 3
$EXIT_SELFTEST = 4
$ansiDefault = [Text.Encoding]::Default.CodePage -ne [Text.Encoding]::UTF8.CodePage

# Core: mirror exactly how Windows PowerShell 5.1 decodes a script file, then ask the
# real parser, then read the declared engine requirement.
function Get-LoadStateFromBytes {
    param([byte[]]$Bytes)

    $hasBom = $false
    $text = $null
    if ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF) {
        $hasBom = $true
        $text = [System.Text.Encoding]::UTF8.GetString($Bytes, 3, $Bytes.Length - 3)
    }
    else {
        $text = [System.Text.Encoding]::Default.GetString($Bytes)
    }

    $hasNonAscii = $false
    for ($i = 0; $i -lt $Bytes.Length; $i++) {
        if ($Bytes[$i] -gt 0x7F) { $hasNonAscii = $true; break }
    }

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$errors)

    $errCount = 0
    $firstError = ''
    if ($null -ne $errors) {
        $errCount = $errors.Count
        if ($errCount -gt 0) {
            $e = $errors[0]
            $firstError = '{0}@L{1}C{2}' -f $e.ErrorId, $e.Extent.StartLineNumber, $e.Extent.StartColumnNumber
        }
    }

    # #requires -Version X.Y is enforced before execution.
    $required = $ast.ScriptRequirements.RequiredPSVersion
    $reqVersion = [string]$required
    $reqUnsatisfiable = $null -ne $required -and $required -gt $PSVersionTable.PSVersion

    return New-Object PSObject -Property @{
        HasBom           = $hasBom
        HasNonAscii      = $hasNonAscii
        ErrorCount       = $errCount
        FirstError       = $firstError
        RequiredVersion  = $reqVersion
        ReqUnsatisfiable = $reqUnsatisfiable
    }
}

function Get-ScriptLoadState {
    param([string]$Path)
    return Get-LoadStateFromBytes -Bytes ([System.IO.File]::ReadAllBytes($Path))
}

# Classification order matters. A script that declares an engine this machine does not
# have is rejected by the engine BEFORE it is parsed (see (2) above), so its parse result
# under the CURRENT engine is not a loadability defect -- it is the expected consequence of
# targeting another engine. Testing parse errors first reported every PowerShell 7 script
# that uses PowerShell 7 syntax as BROKEN, and it also defeated -AllowUnrunnable: that switch
# is supposed to downgrade "targets another engine" to INFO, yet the same files kept failing
# as BROKEN.
function Get-LoadTag {
    param($State)
    if ($State.ReqUnsatisfiable) { return 'UNRUNNABLE' }
    if ($State.ErrorCount -gt 0) { return 'BROKEN' }
    if ($ansiDefault -and $State.HasNonAscii -and -not $State.HasBom) { return 'MOJIBAKE' }
    return 'OK'
}

if ($SelfTest) {
    $failures = @()

    # Control A: UTF-8, no BOM, one non-ASCII char inside a single-quoted string.
    # CP936 swallows the closing quote. UTF-8 defaults read it correctly.
    $cn = [string][char]0x4E2D
    $srcA = '$s = ' + "'" + $cn + "'" + [char]10
    $noBom = [System.Text.Encoding]::UTF8.GetBytes($srcA)

    $withBom = New-Object byte[] ($noBom.Length + 3)
    $withBom[0] = 0xEF
    $withBom[1] = 0xBB
    $withBom[2] = 0xBF
    [Array]::Copy($noBom, 0, $withBom, 3, $noBom.Length)

    # Control C: pure ASCII, no BOM, must stay clean.
    $asciiOnly = [System.Text.Encoding]::ASCII.GetBytes('$x = 1' + [char]10)

    # Control D: engine requirement parsing (version chosen relative to this engine so
    # the assertion holds under both Windows PowerShell 5.1 and PowerShell 7+).
    $curMajor = $PSVersionTable.PSVersion.Major
    $futureMajor = $curMajor + 2
    $reqFuture = [System.Text.Encoding]::ASCII.GetBytes('#requires -Version ' + $futureMajor + '.0' + [char]10 + '$x = 1' + [char]10)
    $reqCurrent = [System.Text.Encoding]::ASCII.GetBytes('#requires -Version ' + $curMajor + '.0' + [char]10 + '$x = 1' + [char]10)

    # Control F: UTF-8, no BOM, non-ASCII ONLY inside a comment. This one still PARSES on 5.1,
    # so ErrorCount stays 0 and the file looks OK while holding the wrong text. Control A
    # proves the loud case (parse fails); this proves the quiet one.
    $commentOnly = [System.Text.Encoding]::UTF8.GetBytes('#' + ' ' + $cn + [char]10 + '$x = 1' + [char]10)
    $sF = Get-LoadStateFromBytes -Bytes $commentOnly

    $sA = Get-LoadStateFromBytes -Bytes $noBom
    $sB = Get-LoadStateFromBytes -Bytes $withBom
    $sC = Get-LoadStateFromBytes -Bytes $asciiOnly
    $sD = Get-LoadStateFromBytes -Bytes $reqFuture
    $sE = Get-LoadStateFromBytes -Bytes $reqCurrent

    # Control G: declares a future engine AND does not parse on this engine. The engine
    # rejects the file before parsing it, so the verdict must be UNRUNNABLE, not BROKEN.
    $reqFutureBroken = [System.Text.Encoding]::ASCII.GetBytes('#requires -Version ' + $futureMajor + '.0' + [char]10 + '$x = (' + [char]10)
    $sG = Get-LoadStateFromBytes -Bytes $reqFutureBroken

    # Only some ANSI code pages swallow the quote. Others parse corrupt text.
    if ([Text.Encoding]::Default.CodePage -eq 936 -and $sA.ErrorCount -lt 1) { $failures += 'CP936 parse defect missed' }
    if ($ansiDefault -and (Get-LoadTag $sA) -notin 'BROKEN', 'MOJIBAKE') { $failures += 'ANSI risk missed' }
    if (-not $ansiDefault -and (Get-LoadTag $sA) -ne 'OK') { $failures += 'UTF-8 default misclassified' }
    if (-not $sA.HasNonAscii) { $failures += 'no-BOM control: non-ASCII flag not set' }
    if ($sA.HasBom) { $failures += 'no-BOM control reported a BOM' }
    if ($sB.ErrorCount -ne 0) { $failures += 'BOM control did not parse clean' }
    if (-not $sB.HasBom) { $failures += 'BOM control: BOM flag not set' }
    if ($sC.ErrorCount -ne 0) { $failures += 'ASCII control did not parse clean' }
    if ($sD.RequiredVersion -ne ($futureMajor.ToString() + '.0')) { $failures += 'engine requirement not parsed' }
    if (-not $sD.ReqUnsatisfiable) { $failures += 'future engine requirement not flagged unsatisfiable' }
    if ($sD.ErrorCount -ne 0) { $failures += 'engine requirement fixture did not parse clean' }
    $minor = '{0}.{1}' -f $curMajor, ($PSVersionTable.PSVersion.Minor + 1)
    $next = Get-LoadStateFromBytes -Bytes ([Text.Encoding]::ASCII.GetBytes('#Requires -Version ' + $minor))
    if (-not $next.ReqUnsatisfiable) { $failures += 'higher minor version with mixed case #Requires missed' }
    if ($sE.ReqUnsatisfiable) { $failures += 'current engine requirement wrongly flagged unsatisfiable' }
    if ($sF.ErrorCount -ne 0) { $failures += 'quiet no-BOM control did not parse clean' }
    if (-not $sF.HasNonAscii) { $failures += 'quiet no-BOM control: non-ASCII flag not set' }
    if ($sF.HasBom) { $failures += 'quiet no-BOM control reported a BOM' }
    if (-not $sG.ReqUnsatisfiable) { $failures += 'control G: future engine requirement not flagged unsatisfiable' }
    if ($sG.ErrorCount -lt 1) { $failures += 'control G fixture was expected to fail parsing on this engine' }
    if ((Get-LoadTag -State $sG) -ne 'UNRUNNABLE') { $failures += 'engine-required script with parse errors must classify as UNRUNNABLE, not BROKEN' }

    Write-Output ('POSCTRL   errors={0} first={1}' -f $sA.ErrorCount, $sA.FirstError)
    Write-Output ('BOMCTRL   errors={0}' -f $sB.ErrorCount)
    Write-Output ('ASCIICTRL errors={0}' -f $sC.ErrorCount)
    Write-Output ('REQFUTURE req={0} unsat={1}' -f $sD.RequiredVersion, $sD.ReqUnsatisfiable)
    Write-Output ('REQCURRENT req={0} unsat={1}' -f $sE.RequiredVersion, $sE.ReqUnsatisfiable)
    Write-Output ('QUIETCTRL  errors={0} nonascii={1} bom={2}' -f $sF.ErrorCount, $sF.HasNonAscii, $sF.HasBom)
    Write-Output ('REQBROKEN  errors={0} unsat={1} tag={2}' -f $sG.ErrorCount, $sG.ReqUnsatisfiable, (Get-LoadTag -State $sG))

    if ($failures.Count -gt 0) {
        foreach ($f in $failures) { Write-Output ('SELFTEST FAIL: ' + $f) }
        exit $EXIT_SELFTEST
    }
    Write-Output 'SELFTEST PASS'
    exit $EXIT_PASS
}

if (-not (Test-Path -LiteralPath $Root)) {
    Write-Output ('FAIL-CLOSED: scope path not found: ' + $Root)
    exit $EXIT_EMPTY
}

$scope = & (Join-Path $PSScriptRoot 'Get-ScriptGateScope.ps1') -Root $Root -ExcludeDir $ExcludeDir -Recursive $scanRecurse `
    -Gate $PSCommandPath -Options $PSBoundParameters -BatchPaths @($input)
$scope.Report
$files = $scope.Files
if ($files.Count -eq 0 -and $scope.Report.Count -gt 0) { exit $scope.ExitCode }

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $repoRoot) { $repoRoot = (Get-Location).Path }

if ($files.Count -eq 0) {
    Write-Output ('FAIL-CLOSED: no .ps1 enumerated under ' + $Root + ' (recurse=' + [string]$scanRecurse + ')')
    exit $EXIT_EMPTY
}

Write-Output ('ENGINE=' + $PSVersionTable.PSVersion.ToString() + ' PWSH_PRESENT=' + [string][bool](Get-Command pwsh -ErrorAction SilentlyContinue))

$broken = @()
$unrunnable = @()
$bomCount = 0
$nonAsciiCount = 0
$noBomNonAsciiCount = 0
$mojiBakeRisk = @()
$parseClean = 0

foreach ($f in $files) {
    $state = Get-ScriptLoadState -Path $f.FullName
    $full = $f.FullName
    $rel = $full
    if ($full.StartsWith($repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        $rel = $full.Substring($repoRoot.Length).TrimStart('\', '/')
    }
    if ($state.HasBom) { $bomCount++ }
    if ($state.HasNonAscii) { $nonAsciiCount++ }
    if ($state.HasNonAscii -and -not $state.HasBom) {
        $noBomNonAsciiCount++
        if ($ansiDefault -and $state.ErrorCount -eq 0 -and -not $state.ReqUnsatisfiable) { $mojiBakeRisk += $rel }
    }

    $tag = Get-LoadTag -State $state
    if ($tag -eq 'BROKEN') {
        $broken += $rel
    }
    elseif ($tag -eq 'UNRUNNABLE') {
        $note = ''
        if ($state.ErrorCount -gt 0) {
            $note = '; current engine parse: ' + $state.FirstError + ' (informational - this engine never loads the file)'
        }
        $unrunnable += ($rel + ' (requires PS ' + $state.RequiredVersion + $note + ')')
    }
    else {
        $parseClean++
    }

    $req = '-'
    if ($state.RequiredVersion -ne '') { $req = $state.RequiredVersion }

    Write-Output ('{0,-11} bom={1,-5} nonascii={2,-5} errors={3,-3} req={4,-5} {5}' -f `
        $tag, $state.HasBom, $state.HasNonAscii, $state.ErrorCount, $req, $rel)
    if ($state.ErrorCount -gt 0 -and $state.FirstError) {
        Write-Output ('            first: ' + $state.FirstError)
    }
}

Write-Output ''
Write-Output ('FILES={0} BOM={1} NONASCII={2} NONASCII_NO_BOM={3} MOJIBAKE_RISK={4} BROKEN={5} UNRUNNABLE={6} RUNNABLE={7} MODE={8} ENGINE={9}' -f `
    $files.Count, $bomCount, $nonAsciiCount, $noBomNonAsciiCount, $mojiBakeRisk.Count, $broken.Count, $unrunnable.Count, $parseClean, $modeTag, $PSVersionTable.PSVersion)

$failed = $false
if ($broken.Count -gt 0) {
    Write-Output ('FAIL: {0} script(s) cannot be LOADED (decode/parse defect)' -f $broken.Count)
    $shown = 0
    foreach ($b in $broken) {
        if ($shown -ge $MaxReport) { break }
        Write-Output ('  - ' + $b)
        $shown++
    }
    $failed = $true
}

if ($unrunnable.Count -gt 0) {
    $level = 'FAIL'
    if ($AllowUnrunnable) { $level = 'INFO' }
    Write-Output ('{0}: {1} script(s) declare an engine this machine does not have (cannot RUN here)' -f $level, $unrunnable.Count)
    $shown = 0
    foreach ($u in $unrunnable) {
        if ($shown -ge $MaxReport) { break }
        Write-Output ('  - ' + $u)
        $shown++
    }
    if (-not $AllowUnrunnable) { $failed = $true }
}

if ($mojiBakeRisk.Count -gt 0) {
    Write-Output ('FAIL: {0} script(s) are non-ASCII WITHOUT a BOM and DO run on this engine' -f $mojiBakeRisk.Count)
    Write-Output '  Windows PowerShell decodes a BOM-less file as ANSI, so these parse cleanly while already'
    Write-Output '  holding different text than the author wrote. No parse error is not the same as correct.'
    $shown = 0
    foreach ($m in $mojiBakeRisk) {
        if ($shown -ge $MaxReport) { break }
        Write-Output ('  - ' + $m)
        $shown++
    }
    if ($noBomNonAsciiCount -gt $mojiBakeRisk.Count) {
        Write-Output ('  ({0} further BOM-less non-ASCII file(s) need an engine this machine does not have,' -f ($noBomNonAsciiCount - $mojiBakeRisk.Count))
        Write-Output '   where UTF-8 is the default encoding - counted, but not a defect here.)'
    }
    $failed = $true
}

if ($failed) {
    Write-Output 'RESULT: FAIL'
    exit $EXIT_BROKEN
}

if ($scope.ExitCode -ne 0) {
    Write-Output 'RESULT: FAIL (declared engine group)'
    exit $scope.ExitCode
}
Write-Output 'RESULT: PASS'
exit $EXIT_PASS
