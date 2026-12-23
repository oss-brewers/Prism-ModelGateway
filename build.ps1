#!/usr/bin/env pwsh
<#
.SYNOPSIS
    The one entry point of Prism Gateway's build, for a developer and for the pipeline (implementation/00-solution-structure-and-bootstrap.md, section 6).
.EXAMPLE
    ./build.ps1 verify
    ./build.ps1 test-unit -Project Prism.Gateway.Tests
    ./build.ps1 test-integration
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('restore', 'build', 'format', 'test-unit', 'test-component', 'test-samples', 'test-conformance', 'test-integration', 'test-security',
        'test-parity', 'bench', 'probe', 'architecture', 'api-baseline', 'licences', 'coverage-gate', 'mutation', 'verify', 'pack-local', 'release-check', 'status', 'test-all')]
    [string] $Target = 'verify',
    [string] $Project,
    [string[]] $Projects,
    [switch] $Integration,
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$solution = 'Prism.Gateway.slnx'

function Invoke-Step([string] $Name, [scriptblock] $Body) {
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

function Get-TestProjects([string] $Pattern = '*') {
    Get-ChildItem tests -Directory | Where-Object { $_.Name -like $Pattern -and (Test-Path (Join-Path $_.FullName "$($_.Name).csproj")) } | ForEach-Object { $_.Name }
}

# Runs one test project's executable, filtered by the trait Category (design 10, section 2).
function Invoke-Tier([string[]] $Categories, [string[]] $Names) {
    $failed = @()
    foreach ($name in $Names) {
        $exe = Join-Path "tests/$name/bin/$Configuration/net10.0" "$name.exe"
        if (-not (Test-Path $exe)) { dotnet build "tests/$name" -c $Configuration -v q --nologo | Out-Host; if ($LASTEXITCODE -ne 0) { throw "build of $name failed" } }
        $filters = $Categories | ForEach-Object { '--filter-trait'; "Category=$_" }
        Write-Host "--- $name ($($Categories -join ', '))"
        & $exe @filters --no-progress
        if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 8) { $failed += $name }  # 8: no test matched the filter
    }
    if ($failed.Count -gt 0) { throw "Tests failed in: $($failed -join ', ')" }
}

function Select-Projects([string[]] $Default) {
    if ($Project) { return @($Project) }
    if ($Projects) { return $Projects }
    return $Default
}

switch ($Target) {
    'restore' { Invoke-Step 'restore' { dotnet restore $solution } }
    'build' { Invoke-Step 'build' { dotnet build $solution -c $Configuration --nologo -warnaserror } }
    'format' { Invoke-Step 'format' { dotnet format $solution --verify-no-changes --severity error } }
    'test-unit' { Invoke-Tier @('Unit') (Select-Projects (Get-TestProjects)) }
    'test-component' { Invoke-Tier @('Component') (Select-Projects (Get-TestProjects)) }
    'test-samples' { Invoke-Tier @('Samples') (Select-Projects (Get-TestProjects 'Prism.Gateway.SampleTests')) }
    'test-conformance' {
        $names = Select-Projects (Get-TestProjects | Where-Object { $_ -ne 'Prism.Gateway.IntegrationTests' -or $Integration })
        Invoke-Tier @('Conformance') $names
    }
    'test-integration' { Invoke-Tier @('Integration', 'Conformance') (Select-Projects @('Prism.Gateway.IntegrationTests', 'Prism.Gateway.Cli.Tests')) }
    'test-security' { Invoke-Tier @('Security') (Select-Projects @('Prism.Gateway.SecurityTests')) }
    'test-all' { Invoke-Step 'all tests' { dotnet test --solution $solution -c $Configuration } }
    'test-parity' { throw 'test-parity is not yet available: the frozen kits of Prism-RAG arrive with WP-0.7, which waits for RAG-1.0 (see implementation/STATUS.md).' }
    'bench' { throw 'bench is not yet available: the Perf tier and the reference deployment are WP-7.4.' }
    'probe' { Invoke-Tier @('Unit') @('Prism.Gateway.Probe') }
    'architecture' { Invoke-Tier @('Unit') @('Prism.Gateway.ArchitectureTests') }
    'api-baseline' { throw 'api-baseline is not yet available: the public-API analyzer baselines are WP-0.2 (see implementation/STATUS.md, section 4).' }
    'licences' {
        Invoke-Step 'licences' {
            $allowed = (Get-Content build/licences.allow.json -Raw | ConvertFrom-Json).licences
            $packages = dotnet list $solution package --include-transitive --format json | ConvertFrom-Json
            $root = Join-Path ($env:NUGET_PACKAGES ?? (Join-Path $HOME '.nuget/packages')) ''
            $seen = @{}; $bad = @(); $notices = New-Object System.Text.StringBuilder
            foreach ($p in $packages.projects) { foreach ($f in $p.frameworks) { foreach ($pkg in @($f.topLevelPackages) + @($f.transitivePackages)) {
                if (-not $pkg -or $seen.ContainsKey($pkg.id)) { continue }
                $seen[$pkg.id] = $true
                $nuspec = Get-ChildItem (Join-Path $root "$($pkg.id.ToLowerInvariant())/$($pkg.resolvedVersion)") -Filter *.nuspec -ErrorAction SilentlyContinue | Select-Object -First 1
                $licence = if ($nuspec) { ([xml](Get-Content $nuspec.FullName)).package.metadata.license.'#text' } else { $null }
                if (-not $licence -and $pkg.id -match '^(Microsoft|System|runtime)\.') { $licence = 'MIT' }
                if ($licence -notin $allowed) { $bad += "$($pkg.id) $($pkg.resolvedVersion): $licence" }
                [void]$notices.AppendLine("$($pkg.id) $($pkg.resolvedVersion) - $licence")
            } } }
            Set-Content THIRD-PARTY-NOTICES.txt ("Third-party packages of Prism Gateway, generated by build.ps1 licences.`n`n" + $notices.ToString())
            if ($bad.Count -gt 0) { Write-Error ("Packages whose licence is not on the allow-list:`n" + ($bad -join "`n")); exit 1 }
            $global:LASTEXITCODE = 0
        }
    }
    'coverage-gate' {
        Invoke-Step 'coverage' {
            foreach ($name in (Select-Projects @('Prism.Gateway.Tests', 'Prism.Gateway.Abstractions.Tests', 'Prism.Gateway.Conformance.Tests'))) {
                $exe = Join-Path "tests/$name/bin/$Configuration/net10.0" "$name.exe"
                & $exe --coverage --coverage-output-format cobertura --coverage-output "$PSScriptRoot/TestResults/$name.cobertura.xml"
            }
        }
    }
    'mutation' { throw 'mutation is not yet available: Stryker is installed by the tool manifest of WP-0.2 (see implementation/STATUS.md).' }
    'verify' {
        & $PSCommandPath build -Configuration $Configuration
        & $PSCommandPath architecture -Configuration $Configuration
        & $PSCommandPath probe -Configuration $Configuration
    }
    'pack-local' { Invoke-Step 'pack' { dotnet pack $solution -c Release -o build/local-feed --nologo } }
    'release-check' { throw 'release-check is not yet available: it is WP-7.8.' }
    'status' { Invoke-Step 'status' { python tools/prism-gateway-plan.py } }
}
