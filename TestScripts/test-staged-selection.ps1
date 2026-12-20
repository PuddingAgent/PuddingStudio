# Exercise the production selector and the strict long-filter path without launching dotnet.
$ErrorActionPreference = 'Stop'
$gate = Join-Path $PSScriptRoot 'check-staged-tests.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($gate, [ref]$null, [ref]$null)
$checks = @{}
foreach ($name in 'Get-ProjectMentionIndex','Test-ProjectMentionsAny','Invoke-TestProject') {
    $node = $ast.Find({
        param($n)
        $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name
    }, $true)
    $checks[$name] = $node.Body.GetScriptBlock()
}

$work = Join-Path (Split-Path -Parent $PSScriptRoot) ('.work/staged-selection/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
Set-Content -LiteralPath "$work/First.cs" -Value '[TestClass] class AlphaTests { Foo foo; FooBar baz; }' -Encoding UTF8
Set-Content -LiteralPath "$work/Second.cs" -Value '[TestClass] class BetaTests { FooBar bar; }' -Encoding UTF8
Set-Content -LiteralPath "$work/Helper.cs" -Value 'class Helper { FooNested value; }' -Encoding UTF8

$index = & $checks['Get-ProjectMentionIndex'] -ProjectPath "$work/Test.csproj" -Pattern '\b(?:Foo|FooBar|FOO|FooN|Helper)\b'
$first = & $checks['Test-ProjectMentionsAny'] -Index $index -Names 'Foo','FOO','FooN'
if (($first.Hits -join ',') -cne 'Foo' -or ($first.Types -join ',') -cne 'AlphaTests') { throw 'Word boundary or case mismatch' }
$both = & $checks['Test-ProjectMentionsAny'] -Index $index -Names 'Foo','FooBar','Helper'
if ((($both.Hits | Sort-Object) -join ',') -cne 'Foo,FooBar,Helper' -or
    (($both.Types | Sort-Object) -join ',') -cne 'AlphaTests,BetaTests') { throw 'Missing hit or duplicate class' }

function Invoke-TestProjectOnce {
    param($ProjectPath, $Filter, $ResultsDirectory, [switch]$AllowZero)
    if ($Filter -or $AllowZero) { throw 'Long filter must use strict unfiltered execution' }
    [pscustomobject]@{ Executed = 1; Failed = @('ExistingFailure') }
}
$result = & $checks['Invoke-TestProject'] -ProjectPath 'Test.csproj' -Filter ('x' * 44095) -ResultsDirectory $work
if ($result.Executed -ne 1 -or $result.Failed[0] -ne 'ExistingFailure') { throw 'Dropped failure' }
function Invoke-TestProjectOnce { throw 'Incomplete TRX' }
try {
    & $checks['Invoke-TestProject'] -ProjectPath 'Test.csproj' -Filter ('x' * 44095) -ResultsDirectory $work
    throw 'Incomplete result accepted'
} catch {
    if ($_.Exception.Message -ne 'Incomplete TRX') { throw }
}
Write-Host 'PASS staged test selection and long filters'
