# Windows. Sample an isolated, already warmed Core. Run separately for the workload and idle minutes 5-10.
# Record only process counters. The caller must verify replay completion and that queues drained.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$CoreId,
    [Parameter(Mandatory)][string]$Csv,
    [ValidateRange(1,900)][int]$Seconds = 60
)
$ErrorActionPreference = 'Stop'
$category = [Diagnostics.PerformanceCounterCategory]::new('Process')
$null = $category.ReadCategory() # warm up counter metadata
$known = @{}
$rootStart = $null
$samples = [Collections.Generic.List[object]]::new()
$clock = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt $Seconds * 4; $i++) {
    $delay = 250 * $i - $clock.ElapsedMilliseconds
    if ($delay -gt 0) { Start-Sleep -Milliseconds $delay }
    $offset = $clock.ElapsedMilliseconds
    if ($offset -ge 250 * ($i + 1)) { throw "Missed sample $i" }
    $stamp = [DateTime]::UtcNow.ToString('o')
    $data = $category.ReadCategory()
    $ids = $data['ID Process']
    $parent = $data['Creating Process ID']
    $birth = $data['Elapsed Time']
    $private = $data['Working Set - Private']
    if (!$ids -or !$parent -or !$birth -or !$private) { throw 'Required process counters missing' }
    $rows = @{}
    foreach ($key in $ids.Keys) {
        $id = $ids[$key].Sample.RawValue
        if ($id -gt 0) { $rows[[int]$id] = $key }
    }
    $root = $rows[$CoreId]
    if (!$root) { throw "Core PID $CoreId exited" }
    $start = $birth[$root].Sample.RawValue
    if ($null -eq $rootStart) { $rootStart = $start }
    if ($rootStart -ne $start) { throw 'Core PID reused' }
    # Keep verified children after parent exit. A reused PID cannot inherit an older process's children.
    $current = @{ $CoreId = $start }
    foreach ($id in $known.Keys) {
        if ($rows.ContainsKey($id) -and $birth[$rows[$id]].Sample.RawValue -eq $known[$id]) {
            $current[$id] = $known[$id]
        }
    }
    do {
        $before = $current.Count
        foreach ($id in $rows.Keys) {
            $key = $rows[$id]
            $owner = [int]$parent[$key].Sample.RawValue
            if ($current.ContainsKey($owner) -and $birth[$key].Sample.RawValue -ge $current[$owner]) {
                $current[$id] = $birth[$key].Sample.RawValue
            }
        }
    } while ($current.Count -gt $before)
    $known = $current
    $sum = 0L
    foreach ($id in $current.Keys) {
        $bytes = $private[$rows[$id]].Sample.RawValue
        if ($null -eq $bytes -or $bytes -lt 0) { throw "Missing private working set for $id" }
        $sum += $bytes
    }
    $samples.Add([pscustomobject]@{
        Utc = $stamp
        OffsetMs = $offset
        CoreBytes = $private[$root].Sample.RawValue
        TreeBytes = $sum
        ProcessIds = ($current.Keys -join '|')
    })
}
$samples | Export-Csv -LiteralPath $Csv -NoTypeInformation -Encoding UTF8
foreach ($column in 'CoreBytes','TreeBytes') {
    $values = @($samples.$column | Sort-Object)
    $mid = $values.Count / 2
    [pscustomobject]@{
        Metric = $column
        Samples = $values.Count
        MedianMiB = ($values[$mid - 1] + $values[$mid]) / 2MB
        P95MiB = $values[[math]::Ceiling(0.95 * $values.Count) - 1] / 1MB
        PeakMiB = $values[-1] / 1MB
    }
}
