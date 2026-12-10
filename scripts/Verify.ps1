[CmdletBinding()]
param([switch]$BuildOnly, [switch]$Rebuild)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $repo
try {
    $solution = 'Chassis Master Test Suite.slnx'
    $projectFile = 'Chassis Master Test Suite.csproj'
    $target = if ($BuildOnly) { $projectFile } else { $solution }
    $buildArgs = @('build', $target, '-c', 'Release', '-p:CmtsSharedRelease=true', '--nologo')
    if ($Rebuild) { $buildArgs += '-t:Rebuild' }
    & dotnet @buildArgs
    if ($LASTEXITCODE) { throw 'Release build failed.' }
    if ($BuildOnly) { return }

    & python -B tools/check_repository.py
    if ($LASTEXITCODE) { throw 'Repository checks failed.' }
    & dotnet test $solution -c Release -p:CmtsSharedRelease=true --no-build --no-restore --nologo
    if ($LASTEXITCODE) { throw '.NET tests failed.' }
    $mapTestDirs = @($PSScriptRoot, (Join-Path $repo 'ChassisMasterTestSuite.Tests/Rendering'))
    $mapTests = @(Get-ChildItem -LiteralPath $mapTestDirs -Filter 'trackmap-*.test.cjs' -File | ForEach-Object FullName)
    if (!$mapTests.Count) { throw 'Map tests are missing.' }
    & node --test @mapTests
    if ($LASTEXITCODE) { throw 'Map tests failed.' }

    $commit = & git rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Cannot identify the verified checkout.' }
    [xml]$project = Get-Content -LiteralPath $projectFile -Raw
    $entry = "bin/Release/$($project.Project.PropertyGroup.TargetFramework)/Chassis Master Test Suite.exe"
    $assembly = [IO.Path]::ChangeExtension($entry, '.dll')
    if (!(Test-Path -LiteralPath $entry -PathType Leaf)) { throw "Missing Release entry: $entry" }
    $receipt = [ordered]@{
        utc = [DateTime]::UtcNow.ToString('o')
        commit = $commit
        entry = $entry
        assemblySha256 = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
        checks = @('Release build', 'repository', '.NET logic and rendering', 'map JavaScript')
    }
    $dir = [IO.Directory]::CreateDirectory((Join-Path $repo '.artifacts/verification/shared-release')).FullName
    $current = Join-Path $dir 'current.json'
    $previous = Join-Path $dir 'previous.json'
    $temp = Join-Path $dir ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllText($temp, ($receipt | ConvertTo-Json))
        try { [IO.File]::Move($temp, $current) }
        catch [IO.IOException] {
            if (![IO.File]::Exists($current)) { throw }
            [IO.File]::Replace($temp, $current, $previous)
        }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
    & python -B tools/prune_verification.py
    if ($LASTEXITCODE) { throw 'Could not prune expired verification snapshots.' }
    Write-Output "Verified $entry"
} finally { Pop-Location }
