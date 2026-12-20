# Exercise the staged gate's actual parser without staging files or invoking dotnet.
$ErrorActionPreference = 'Stop'
$gate = Join-Path $PSScriptRoot 'check-staged-tests.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($gate, [ref]$null, [ref]$null)
$function = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Read-TestRun'
}, $true)
$readTestRun = $function.Body.GetScriptBlock()

function Test-RejectedRun([string]$Xml, [int]$ExitCode = 1) {
    Set-Content -LiteralPath $path -Value $Xml -Encoding UTF8
    try {
        & $readTestRun -TrxPath $path -ExitCode $ExitCode -FailureExitCode 1 | Out-Null
    } catch {
        if ($_.Exception.Message -like '*did not report a complete run*') { return }
        throw
    }
    throw "Expected an incomplete run to block the gate."
}

$work = Join-Path (Split-Path -Parent $PSScriptRoot) ('.work/staged-trx/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$path = Join-Path $work 'result.trx'
$notice = '<RunInfo outcome="Error"><Text>[xUnit.net 00:00:01.02]     Example.Tests.Theory(value: 1) [FAIL]</Text></RunInfo>'
$xml = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult testId="a" testName="Example.Tests.Theory(value: 1)" outcome="Failed"/></Results>
  <TestDefinitions><UnitTest id="a"><TestMethod adapterTypeName="executor://xunit/VsTestRunner3/netcore/"/></UnitTest></TestDefinitions>
  <ResultSummary outcome="Failed">
    <Counters total="1" executed="1" passed="0" failed="1"/>
    <RunInfos>$notice</RunInfos>
  </ResultSummary>
</TestRun>
"@
Set-Content -LiteralPath $path -Value $xml -Encoding UTF8
$run = & $readTestRun -TrxPath $path -ExitCode 1 -FailureExitCode 1
if ($run.Executed -ne 1 -or $run.Failed.Count -ne 1 -or $run.Failed[0] -cne 'Example.Tests.Theory(value: 1)') {
    throw 'The gate must receive the complete failed display name for baseline matching.'
}
Test-RejectedRun ($xml.Replace($notice, $notice.Replace('value: 1', 'value: 2')))
Test-RejectedRun ($xml.Replace($notice, $notice + '<RunInfo outcome="Error"><Text>Test host crashed</Text></RunInfo>'))
Test-RejectedRun ($xml.Replace($notice, $notice + $notice))
Test-RejectedRun ($xml.Replace('executor://xunit/', 'executor://mstest/'))
Test-RejectedRun ($xml.Replace('testId="a"', 'testId="b"'))
Test-RejectedRun ($xml.Replace('failed="1"', 'failed="1" aborted="1"'))
Test-RejectedRun $xml 0
Write-Host 'PASS: failed test retained and seven invalid runs rejected.'
