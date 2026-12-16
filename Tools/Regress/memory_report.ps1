$ErrorActionPreference = 'Stop'
$procs = @(Get-CimInstance -Query 'SELECT ProcessId,ParentProcessId,Name,CreationDate,PrivatePageCount FROM Win32_Process')
$byId = @{}
foreach ($p in $procs) { $byId[[uint32]$p.ProcessId] = $p }
$groups = @{}
$orphanCount = 0
$orphanMB = 0.0
foreach ($n in @($procs | Where-Object Name -eq 'node.exe')) {
    $child = $n
    $app = $null
    $seen = @{}
    while ($true) {
        $parentId = [uint32]$child.ParentProcessId
        if ($parentId -eq 0 -or $seen.ContainsKey($parentId) -or -not $byId.ContainsKey($parentId)) { break }
        $seen[$parentId] = $true
        $parent = $byId[$parentId]
        if ($parent.CreationDate -and $child.CreationDate -and $parent.CreationDate -gt $child.CreationDate) { break }
        if ($parent.Name -in @('cmd.exe','node.exe')) { $child = $parent; continue }
        $app = $parent
        break
    }
    $mb = [double]$n.PrivatePageCount / 1MB
    if ($null -eq $app) {
        $orphanCount++
        $orphanMB += $mb
        continue
    }
    $name = if ($app.Name) { [string]$app.Name } else { '<unknown>' }
    if (-not $groups.ContainsKey($name)) {
        $groups[$name] = [pscustomobject]@{ Application = $name; NodeCount = 0; PrivateMB = 0.0 }
    }
    $groups[$name].NodeCount += 1
    $groups[$name].PrivateMB += $mb
}
$nodeReport = @($groups.Values | Sort-Object PrivateMB -Descending | ForEach-Object {
    $_.PrivateMB = [math]::Round($_.PrivateMB, 1)
    $_
})
Write-Output 'Node.exe grouped by host application (missing/stale parents are unclassified):'
$nodeReport | Format-Table -AutoSize | Out-String -Width 160 | Write-Output
Write-Output ('Unclassified node.exe count: {0}; private MB: {1}' -f $orphanCount, [math]::Round($orphanMB, 1))
$topApps = @($procs | Group-Object Name | ForEach-Object {
    [pscustomobject]@{
        Application = if ($_.Name) { $_.Name } else { '<unknown>' }
        ProcessCount = $_.Count
        PrivateMB = [math]::Round((($_.Group | Measure-Object PrivatePageCount -Sum).Sum / 1MB), 1)
    }
} | Sort-Object PrivateMB -Descending | Select-Object -First 10)
Write-Output 'Top 10 application process-name groups by summed private MB:'
$topApps | Format-Table -AutoSize | Out-String -Width 160 | Write-Output
$memory = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
[pscustomobject]@{
    CommitHeadroomMB = [math]::Round(($memory.CommitLimit - $memory.CommittedBytes) / 1MB)
    PhysicalAvailableMB = $memory.AvailableMBytes
    CommitLimitMB = [math]::Round($memory.CommitLimit / 1MB)
} | Format-List
