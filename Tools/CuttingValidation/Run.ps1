[CmdletBinding()]
param(
    [ValidateSet('Plan','Quick','Full','Benchmark','Analyze')][string]$Mode='Quick',
    [string]$PolicyPath=(Join-Path $PSScriptRoot 'policy.json'),
    [string]$EvidencePath,
    [string]$PlayerPath,
    [string]$ReferencePlayerPath,
    [string]$OutputRoot,
    [int]$StageTimeoutSeconds=1200,
    [int]$PlayerTimeoutSeconds=180
)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major-lt 7) { throw 'Use PowerShell 7 (pwsh) for argument-safe process execution.' }
$taskPolicy=Get-Content -LiteralPath $PolicyPath -Raw | ConvertFrom-Json
$taskProject=[IO.Path]::GetFullPath($taskPolicy.project)
if(-not $OutputRoot) { $OutputRoot=$taskPolicy.output_root }
if(-not $PlayerPath) { $PlayerPath=$taskPolicy.player }
if(-not $ReferencePlayerPath) { $ReferencePlayerPath=$taskPolicy.reference_player }
if($Mode-eq 'Plan') {
    Write-Output "Project: $taskProject"
    Write-Output 'Quick: selected core parity tests; no editor, build or rendered player.'
    Write-Output 'Full: all core tests, selected Unity checks, fresh Windows build, five sequential rendered replays, analysis and comparison.'
    Write-Output 'Benchmark: five replays of an existing executable; no regression-test certification.'
    Write-Output 'Analyze: compare existing replay files; no build or game launch.'
    Write-Output "Evidence root: $OutputRoot"
    exit 0
}
$taskHasher=[Security.Cryptography.SHA256]::Create()
$taskKey=[Convert]::ToHexString($taskHasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($taskProject.ToLowerInvariant()))).Substring(0,20)
$taskMutex=[Threading.Mutex]::new($false,"Local\SurgeoCuttingValidation-$taskKey")
$taskOwned=$false
$taskRecord=$null
$taskReviewExit=$false
function Get-SourceReceipt {
    $receipt=[ordered]@{}
    foreach($folder in @('Assets\Surgeo','Packages','ProjectSettings','Tools\CuttingValidation','Tools\DotnetTests')) {
        $root=Join-Path $taskProject $folder
        foreach($file in (Get-ChildItem -LiteralPath $root -File -Recurse | Sort-Object FullName)) {
            if($file.FullName-match '\\(?:__pycache__|bin|obj)\\') { continue }
            if($file.Extension-notin @('.cs','.asmdef','.csproj','.json','.ps1','.py','.txt','.unity','.asset','.meta','.shader','.hlsl','.compute','.props','.targets')) { continue }
            $relative=[IO.Path]::GetRelativePath($taskProject,$file.FullName)
            $receipt[$relative]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    return $receipt
}
function Assert-SourceUnchanged {
    $current=Get-SourceReceipt
    if(($current | ConvertTo-Json -Compress)-cne ($script:taskSource | ConvertTo-Json -Compress)) {
        throw 'Project source/configuration changed during this cycle. Evidence is invalid; no files were reverted.'
    }
}
function Assert-BaselineUnchanged {
    foreach($property in $taskBaseline.PSObject.Properties) {
        $file=Join-Path $taskPolicy.baseline $property.Name
        if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash-ne $property.Value) { throw "The baseline changed: $file. Explicitly select and freeze a reviewed baseline before comparing." }
    }
}
function Assert-EditorAvailable {
    $escaped=[regex]::Escape($taskProject)
    foreach($process in (Get-CimInstance Win32_Process -Filter "Name='Unity.exe'")) {
        $line=($process.CommandLine -replace '/','\')
        if($line-match ('-projectPath\s+"?'+$escaped+'(?:"|\s|$)')) {
            throw "Unity already has this project open (PID $($process.ProcessId)). Close that editor before Full mode; unrelated editors are left alone."
        }
    }
}
function Invoke-Program([string]$Name,[string]$Executable,[string[]]$ProgramArgs,[int]$Timeout=$StageTimeoutSeconds,[bool]$Rendered=$false,[bool]$AllowReviewExit=$false) {
    Write-Output "Starting $Name"
    $info=[Diagnostics.ProcessStartInfo]::new()
    $info.FileName=$Executable; $info.WorkingDirectory=$taskProject
    $info.UseShellExecute=$false; $info.CreateNoWindow=-not $Rendered
    $info.WindowStyle=if($Rendered) { [Diagnostics.ProcessWindowStyle]::Normal } else { [Diagnostics.ProcessWindowStyle]::Hidden }
    $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    foreach($argument in $ProgramArgs) { $info.ArgumentList.Add($argument) }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$info
    $started=[DateTimeOffset]::UtcNow
    if(-not $process.Start()) { throw "$Name could not start" }
    $stdout=$process.StandardOutput.ReadToEndAsync(); $stderr=$process.StandardError.ReadToEndAsync()
    try {
        $timedOut=-not $process.WaitForExit($Timeout*1000)
        if($timedOut) { $process.Kill($true); $process.WaitForExit() }
        [IO.File]::WriteAllText((Join-Path $taskCycle "$Name.stdout.log"),$stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText((Join-Path $taskCycle "$Name.stderr.log"),$stderr.GetAwaiter().GetResult())
        $taskRecord.stages+=@{ name=$Name; exit_code=$process.ExitCode; timed_out=$timedOut; seconds=([DateTimeOffset]::UtcNow-$started).TotalSeconds }
        if($timedOut) { throw "$Name exceeded $Timeout seconds; its launched process tree was stopped. Logs were preserved." }
        if($process.ExitCode-ne 0 -and -not ($AllowReviewExit -and $process.ExitCode-eq 2)) { throw "$Name exited $($process.ExitCode). See its logs in $taskCycle" }
        Assert-SourceUnchanged
        if($process.ExitCode-eq 2) { $script:taskReviewExit=$true; Write-Output "$Name completed with review findings" } else { Write-Output "$Name passed" }
    } finally { $process.Dispose() }
}
try {
    try { $taskOwned=$taskMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $taskOwned=$true }
    if(-not $taskOwned) { throw 'Another validation cycle owns this project. No concurrent build or benchmark was started.' }
    $taskCycle=Join-Path ([IO.Path]::GetFullPath($OutputRoot)) ((Get-Date -Format 'yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
    New-Item -ItemType Directory -Path $taskCycle -Force | Out-Null
    $taskRecord=[ordered]@{ mode=$Mode; started_utc=[DateTimeOffset]::UtcNow.ToString('o'); project=$taskProject; status='running'; stages=@(); regression_tests_certified=$false }
    Copy-Item -LiteralPath $PolicyPath -Destination (Join-Path $taskCycle 'policy.json')
    $script:taskSource=Get-SourceReceipt
    $taskSource | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $taskCycle 'source-sha256.json')
    $snapshotDirectories=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($relative in $taskSource.Keys) {
        if([IO.Path]::GetExtension($relative)-notin @('.cs','.asmdef','.csproj','.json','.ps1','.py','.txt','.meta','.shader','.hlsl','.compute','.props','.targets')) { continue }
        $target=Join-Path $taskCycle (Join-Path 'source' $relative)
        $directory=[IO.Path]::GetDirectoryName($target)
        if($snapshotDirectories.Add($directory)) { [IO.Directory]::CreateDirectory($directory) | Out-Null }
        [IO.File]::Copy((Join-Path $taskProject $relative),$target)
    }
    $taskBaseline=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'baseline-sha256.json') -Raw | ConvertFrom-Json
    Assert-BaselineUnchanged
    if($Mode-in @('Quick','Full')) {
        if($Mode-eq 'Full') { Assert-EditorAvailable }
        $arguments=@('test',(Join-Path $taskProject 'Tools\DotnetTests\Tests\Surgeo.Core.Tests.csproj'),'-c','Release','--logger','trx;LogFileName=core.trx','--results-directory',$taskCycle)
        if($Mode-eq 'Quick') { $arguments+=@('--filter',$taskPolicy.quick_core_filter) }
        Invoke-Program 'core-tests' $taskPolicy.dotnet $arguments
        [xml]$tests=Get-Content -LiteralPath (Join-Path $taskCycle 'core.trx')
        $counts=$tests.SelectSingleNode('//*[local-name()="Counters"]')
        if([int]$counts.failed-ne 0 -or [int]$counts.error-ne 0 -or [int]$counts.passed-eq 0 -or $counts.total-ne $counts.passed) { throw 'Core results were empty, skipped or unsuccessful.' }
        $minimum=if($Mode-eq 'Quick') { $taskPolicy.minimum_core_quick_tests } else { $taskPolicy.minimum_core_full_tests }
        if([int]$counts.passed-lt [int]$minimum) { throw "Only $($counts.passed) core tests passed; at least $minimum are required." }
        if($Mode-eq 'Quick') { $taskRecord.status='quick_passed'; Write-Output 'Quick checks passed. No rendered timing or release claim is made.' }
    }
    if($Mode-eq 'Full') {
        $unityResult=Join-Path $taskCycle 'unity.xml'; $unityLog=Join-Path $taskCycle 'unity.log'
        Invoke-Program 'unity-tests' $taskPolicy.unity @('-batchmode','-projectPath',$taskProject,'-runTests','-testPlatform','PlayMode','-testFilter',$taskPolicy.unity_test_filter,'-testResults',$unityResult,'-logFile',$unityLog)
        [xml]$tests=Get-Content -LiteralPath $unityResult
        $run=$tests.SelectSingleNode('/test-run')
        if($run.result-ne 'Passed' -or [int]$run.total-eq 0 -or $run.total-ne $run.passed) { throw 'Unity results were empty, skipped or unsuccessful.' }
        if([int]$run.passed-lt [int]$taskPolicy.minimum_unity_tests) { throw 'The Unity filter did not execute the required minimum number of checks.' }
        $buildFolder=Join-Path $taskCycle 'player'
        Invoke-Program 'windows-build' $taskPolicy.unity @('-batchmode','-quit','-projectPath',$taskProject,'-buildTarget','Win64','-executeMethod','Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine','-surgeo-build-path',$buildFolder,'-surgeo-scene','Assets/Surgeo/Scenes/OrganCuttingLab.unity','-surgeo-profile-build','-logFile',(Join-Path $taskCycle 'build.log'))
        $buildText=Get-Content -LiteralPath (Join-Path $taskCycle 'build.log') -Raw
        if($buildText-notmatch 'desktop build Succeeded \(0 errors, 0 warnings') { throw 'Build did not confirm zero errors and warnings.' }
        $PlayerPath=Join-Path $buildFolder 'Surgeo.exe'
        $taskRecord.regression_tests_certified=$true
    }
    if($Mode-in @('Full','Benchmark')) {
        Assert-EditorAvailable
        $EvidencePath=Join-Path $taskCycle 'replays'; New-Item -ItemType Directory -Path $EvidencePath | Out-Null
        $taskRecord.player_sha256=(Get-FileHash -LiteralPath $PlayerPath -Algorithm SHA256).Hash
        $managed=Join-Path (Split-Path -Parent $PlayerPath) 'Surgeo_Data\Managed'
        $taskRecord.managed_sha256=@{}
        foreach($dll in (Get-ChildItem -LiteralPath $managed -Filter 'Surgeo*.dll')) { $taskRecord.managed_sha256[$dll.Name]=(Get-FileHash -LiteralPath $dll.FullName -Algorithm SHA256).Hash }
        $taskRecord.burst_sha256=@{}
        foreach($dll in (Get-ChildItem -LiteralPath (Split-Path -Parent $PlayerPath) -File -Recurse -Filter '*burst*.dll')) {
            $taskRecord.burst_sha256[[IO.Path]::GetRelativePath((Split-Path -Parent $PlayerPath),$dll.FullName)]=(Get-FileHash -LiteralPath $dll.FullName -Algorithm SHA256).Hash
        }
        if(-not $ReferencePlayerPath) { throw 'A frozen reference player is required for bracketing controls.' }
        $referenceManifest=Get-Content -LiteralPath $taskPolicy.reference_manifest -Raw | ConvertFrom-Json
        $taskRecord.reference_player_sha256=(Get-FileHash -LiteralPath $ReferencePlayerPath -Algorithm SHA256).Hash
        if($taskRecord.reference_player_sha256-ine $referenceManifest.player_sha256) { throw 'The reference executable differs from its frozen manifest.' }
        $taskRecord.reference_managed_sha256=@{}
        foreach($entry in $referenceManifest.managed_player_sha256.PSObject.Properties) {
            $referenceDll=Join-Path (Split-Path -Parent $ReferencePlayerPath) ('Surgeo_Data\Managed\'+$entry.Name)
            $hash=(Get-FileHash -LiteralPath $referenceDll -Algorithm SHA256).Hash
            if($hash-ine $entry.Value) { throw "Frozen reference assembly differs: $($entry.Name)" }
            $taskRecord.reference_managed_sha256[$entry.Name]=$hash
        }
        foreach($tag in $taskPolicy.tags) {
            $prefix=Join-Path $EvidencePath $tag
            $arguments=@('-screen-fullscreen','0','-screen-width','1600','-screen-height','900','-surgeo-view','1','-surgeo-demo-surgery','-surgeo-screenshot',($prefix+'.png'),'-surgeo-shot-delay','1','-surgeo-quit','-surgeo-vsync','0','-surgeo-profile-minimal-diagnostics','-logFile',($prefix+'.log'))
            $arguments+=if($tag.StartsWith('sync-')) { '-surgeo-sync-cutting' } else { '-surgeo-background-cutting' }
            if(-not $tag.StartsWith('sync-')) { foreach($argument in $taskPolicy.candidate_arguments) { $arguments+=[string]$argument } }
            if($tag-ne 'worker-control') { $arguments+=@('-surgeo-cut-profile',$prefix) }
            $executable=if($tag.StartsWith('sync-')) { $ReferencePlayerPath } else { $PlayerPath }
            Invoke-Program $tag $executable $arguments $PlayerTimeoutSeconds $true
        }
    }
    if($Mode-in @('Full','Benchmark','Analyze')) {
        if(-not $EvidencePath) { throw 'Analyze mode needs -EvidencePath with complete saved replays.' }
        if($Mode-eq 'Analyze') {
            $inputFolder=[IO.Path]::GetFullPath($EvidencePath)
            $EvidencePath=Join-Path $taskCycle 'replays'
            New-Item -ItemType Directory -Path $EvidencePath | Out-Null
            foreach($file in (Get-ChildItem -LiteralPath $inputFolder -File)) { Copy-Item -LiteralPath $file.FullName -Destination $EvidencePath }
            $taskRecord.input_evidence=$inputFolder
        }
        Invoke-Program 'analysis' $taskPolicy.python @((Join-Path $PSScriptRoot 'analyze.py'),'--data',[IO.Path]::GetFullPath($EvidencePath))
        Assert-BaselineUnchanged
        Invoke-Program 'evaluation' $taskPolicy.python @((Join-Path $PSScriptRoot 'evaluate.py'),'--candidate',[IO.Path]::GetFullPath($EvidencePath),'--baseline',$taskPolicy.baseline,'--policy',(Join-Path $taskCycle 'policy.json'),'--out',$taskCycle) $StageTimeoutSeconds $false $true
        $decisionPath=Join-Path $taskCycle 'decision.json'
        $decision=Get-Content -LiteralPath $decisionPath -Raw | ConvertFrom-Json
        $decision.regression_tests_certified=$taskRecord.regression_tests_certified
        $decision | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $decisionPath
        Add-Content -LiteralPath (Join-Path $taskCycle 'decision.md') -Value ("`nFull core and selected Unity checks passed in this cycle: "+$taskRecord.regression_tests_certified+'. See cycle.json and XML results.')
        $taskRecord.status='complete_needs_review'
        Write-Output (Get-Content -LiteralPath (Join-Path $taskCycle 'decision.json') -Raw | ConvertFrom-Json).decision
    }
    Assert-SourceUnchanged
    Assert-BaselineUnchanged
    Write-Output "Cycle saved: $taskCycle"
} catch {
    if($taskRecord) { $taskRecord.status='failed'; $taskRecord.error=$_.Exception.Message }
    throw
} finally {
    if($taskRecord) {
        $taskRecord.finished_utc=[DateTimeOffset]::UtcNow.ToString('o')
        $taskRecord | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $taskCycle 'cycle.json')
    }
    if($taskOwned) { $taskMutex.ReleaseMutex() }
    $taskMutex.Dispose(); $taskHasher.Dispose()
}
if($taskReviewExit) { exit 2 }
