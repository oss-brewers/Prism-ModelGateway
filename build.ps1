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
    [ValidateSet('restore', 'build', 'format', 'test-unit', 'test-component', 'test-samples', 'test-sample-packages', 'test-conformance', 'test-integration', 'test-security',
        'test-parity', 'bench', 'probe', 'architecture', 'api-baseline', 'licences', 'coverage-gate', 'vulnerability', 'mutation', 'verify', 'pack-local', 'image', 'webui', 'release-check', 'status', 'test-all')]
    [string] $Target = 'verify',
    [string] $Project,
    [string[]] $Projects,
    [switch] $Integration,
    [string] $Configuration = 'Debug',
    # coverage-gate: also hold the lines this branch changed since its merge base with this ref to 90%.
    [string] $ChangedSince,
    # api-baseline: first add every new public member to the project's PublicAPI.Unshipped.txt.
    [switch] $Update
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$solution = 'Prism.Gateway.slnx'
# The plan, requirements and their tools live in the suite's design folder (design/Prism-Gateway). A copy of this folder published on its own has
# no plan, so the targets that check it (status, release-check) say so instead of failing on a missing file.
$planRoot = Join-Path $PSScriptRoot '../design/Prism-Gateway'
function Assert-PlanRoot {
    if (-not (Test-Path (Join-Path $planRoot 'implementation/STATUS.md'))) {
        throw "The plan is not here ($planRoot): status and release-check run in the Prism-AI monorepo, where design/Prism-Gateway holds it."
    }
}
Import-Module (Join-Path $PSScriptRoot 'build/scripts/Gates.psm1') -Force

function Invoke-Step([string] $Name, [scriptblock] $Body) {
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

function Get-TestProjects([string] $Pattern = '*') {
    Get-ChildItem tests -Directory | Where-Object { $_.Name -like $Pattern -and (Test-Path (Join-Path $_.FullName "$($_.Name).csproj")) } | ForEach-Object { $_.Name }
}

# The test executable of a project: the apphost has no extension outside Windows.
function Get-TestExecutable([string] $Name) {
    Join-Path "tests/$Name/bin/$Configuration/net11.0" ($IsWindows ? "$Name.exe" : $Name)
}

# Runs one test project's executable, filtered by the trait Category (design 10, section 2).
function Invoke-Tier([string[]] $Categories, [string[]] $Names) {
    $failed = @()
    foreach ($name in $Names) {
        $exe = Get-TestExecutable $name
        if (-not (Test-Path $exe)) { dotnet build "tests/$name" -c $Configuration -v q --nologo | Out-Host; if ($LASTEXITCODE -ne 0) { throw "build of $name failed" } }
        $filters = $Categories | ForEach-Object { '--filter-trait'; "Category=$_" }
        Write-Host "--- $name ($($Categories -join ', '))"
        & $exe @filters --progress off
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
    'test-parity' { throw 'test-parity is not yet available: the frozen kits of Prism-RAG arrive with WP-0.7, which waits for RAG-1.0 (see design/Prism-Gateway/implementation/STATUS.md in the Prism-AI monorepo).' }
    'bench' { throw 'bench is not yet available: the Perf tier and the reference deployment are WP-7.4.' }
    'probe' { Invoke-Tier @('Unit') @('Prism.Gateway.Probe') }
    'architecture' { Invoke-Tier @('Unit') @('Prism.Gateway.ArchitectureTests') }
    'api-baseline' {
        # The public-API baseline of every package (GW-EXT-2): PublicAPI.Shipped.txt and PublicAPI.Unshipped.txt beside each project,
        # checked by Microsoft.CodeAnalysis.PublicApiAnalyzers with RS0016 (a member missing) and RS0017 (a member gone) as errors.
        # -Update adds new members to Unshipped (the analyzer's code fix, applied by dotnet format); moving them to Shipped is a release step.
        $packable = Get-ChildItem src -Directory | Where-Object { Test-Path "src/$($_.Name)/PublicAPI.Shipped.txt" } | ForEach-Object Name
        if ($Update) {
            foreach ($name in $packable) {
                Write-Host "--- $name (updating PublicAPI.Unshipped.txt)"
                # The fix-all of dotnet format can stop short; a second pass picks up what the first left.
                foreach ($pass in 1..2) { dotnet format analyzers "src/$name/$name.csproj" --diagnostics RS0016 --severity info | Out-Null }
            }
        }
        $failed = @()
        foreach ($name in $packable) {
            $output = dotnet build "src/$name/$name.csproj" -c $Configuration --nologo -v q -warnaserror 2>&1
            $api = @($output | Select-String -Pattern 'RS00(16|17|26|27|36|37|41)' | ForEach-Object { $_.Line.Trim() } | Sort-Object -Unique)
            if ($api.Count -gt 0) { $failed += $name; Write-Host "--- ${name}: $($api.Count) public-API diagnostic(s)" -ForegroundColor Red; $api | Select-Object -First 20 | Out-Host }
            elseif ($LASTEXITCODE -ne 0) { throw "build of $name failed for a reason other than the public API:`n$($output -join "`n")" }
            else { Write-Host "--- ${name}: public API matches the baseline" }
        }
        if ($failed.Count -gt 0) { throw "The public API differs from the baseline in: $($failed -join ', '). Run ./build.ps1 api-baseline -Update for a new member, and review the change." }
    }
    'licences' {
        Invoke-Step 'licences' {
            $policy = Get-Content build/licences.allow.json -Raw | ConvertFrom-Json
            $allowed = @($policy.licences)
            $testOnly = @($policy.PSObject.Properties['testOnly'] ? ($policy.testOnly | ForEach-Object id) : @())
            $listing = dotnet list $solution package --include-transitive --format json
            if ($LASTEXITCODE -ne 0) { throw 'dotnet list package failed' }
            $root = $env:NUGET_PACKAGES ?? (Join-Path $HOME '.nuget/packages')
            $seen = @{}
            foreach ($p in ($listing | ConvertFrom-Json).projects) {
                foreach ($f in @($p.PSObject.Properties['frameworks'] ? $p.frameworks : @())) {
                    $all = @(); if ($f.PSObject.Properties['topLevelPackages']) { $all += $f.topLevelPackages }; if ($f.PSObject.Properties['transitivePackages']) { $all += $f.transitivePackages }
                    foreach ($pkg in $all) {
                        $key = "$($pkg.id)/$($pkg.resolvedVersion)"
                        if (-not $seen.ContainsKey($key)) {
                            $seen[$key] = [pscustomobject]@{ Id = $pkg.id; Version = $pkg.resolvedVersion; Licence = (Get-PackageLicence -Id $pkg.id -Version $pkg.resolvedVersion -PackagesRoot $root); Projects = [System.Collections.Generic.List[string]]::new() }
                        }
                        $seen[$key].Projects.Add([System.IO.Path]::GetRelativePath($PSScriptRoot, $p.path))
                    }
                }
            }
            $packages = @($seen.Values | Sort-Object Id, Version)
            $lines = @('Third-party packages of Prism Gateway', 'Generated by build.ps1 licences from the restored packages of Prism.Gateway.slnx (direct and transitive, every project including tests).', '')
            $lines += $packages | ForEach-Object {
                $scope = if (-not ($_.Projects | Where-Object { $_ -notmatch '^tests[\\/]' })) { ' (tests only, not shipped)' } else { '' }
                '{0} {1} - {2}{3}' -f $_.Id, $_.Version, ($_.Licence ?? 'UNKNOWN'), $scope
            }
            Set-Content THIRD-PARTY-NOTICES.txt $lines -Encoding utf8
            Write-Host "$($packages.Count) packages written to THIRD-PARTY-NOTICES.txt"
            $bad = @(Test-Licences -Packages $packages -Allowed $allowed -TestOnly $testOnly)
            if ($bad.Count -gt 0) { Write-Host ("Packages whose licence is not on the allow-list (build/licences.allow.json):`n  " + ($bad -join "`n  ")) -ForegroundColor Red; $global:LASTEXITCODE = 1; return }
            $global:LASTEXITCODE = 0
        }
    }
    'coverage-gate' {
        # Line coverage of every product project, merged over the test projects that are not integration tests (document 00, section 8).
        # The PostgreSQL store is exercised by the integration tier only: with -Integration (Docker) it is measured and held to its threshold, without it it is reported as not measured.
        $excluded = @('Prism.Gateway.Probe', 'Prism.Gateway.ArchitectureTests', 'Prism.Gateway.Benchmarks', 'Prism.Gateway.PerfTests') + @(if (-not $Integration) { 'Prism.Gateway.IntegrationTests' })
        $names = Select-Projects (Get-TestProjects | Where-Object { $_ -notin $excluded })
        $traitFilters = @('--filter-not-trait', 'Category=Perf') + @(if (-not $Integration) { '--filter-not-trait', 'Category=Integration' })
        $out = Join-Path $PSScriptRoot 'TestResults/coverage'
        Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
        $failedRuns = @()
        foreach ($name in $names) {
            $exe = Get-TestExecutable $name
            if (-not (Test-Path $exe)) { dotnet build "tests/$name" -c $Configuration -v q --nologo | Out-Host; if ($LASTEXITCODE -ne 0) { throw "build of $name failed" } }
            Write-Host "--- $name (coverage)"
            & $exe --coverage --coverage-output-format cobertura --coverage-output "$name.cobertura.xml" --results-directory $out --progress off @traitFilters --timeout 15m
            if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 8) { $failedRuns += $name }
        }
        if ($failedRuns.Count -gt 0) { throw "Tests failed in: $($failedRuns -join ', ')" }
        $reports = @(Get-ChildItem $out -Recurse -Filter '*.cobertura.xml' | ForEach-Object FullName)
        $merged = Merge-Coverage -Reports $reports
        $thresholds = Get-CoverageThresholds
        if (-not $Integration) { Write-Host 'Prism.Gateway.Stores.PostgreSql is measured by the integration tier: run coverage-gate -Integration (Docker) to hold it to its threshold.' -ForegroundColor Yellow; $thresholds.Remove('Prism.Gateway.Stores.PostgreSql') }
        $summary = @(Get-CoverageSummary -Merged $merged | Where-Object { $thresholds.ContainsKey($_.Package) })
        $summary | Format-Table Package, Covered, Valid, @{ n = 'Lines'; e = { '{0:P1}' -f $_.Rate } }, @{ n = 'Threshold'; e = { '{0:P0}' -f $thresholds[$_.Package] } } -AutoSize | Out-Host
        $summary | ForEach-Object { '| {0} | {1} / {2} | {3:P1} | {4:P0} |' -f $_.Package, $_.Covered, $_.Valid, $_.Rate, $thresholds[$_.Package] } |
            Set-Content (Join-Path $out 'summary.md')
        $problems = @(Test-CoverageThresholds -Summary $summary -Thresholds $thresholds)
        $missingProjects = @($thresholds.Keys | Where-Object { $_ -notin $summary.Package } | Sort-Object)
        $problems += $missingProjects | ForEach-Object { "${_}: no coverage was recorded" }
        if ($ChangedSince) {
            $base = git merge-base $ChangedSince HEAD
            if ($LASTEXITCODE -ne 0) { throw "No merge base with $ChangedSince" }
            $top = (git rev-parse --show-toplevel).Trim()
            $diff = git diff -U0 $base -- . ':(exclude)tests' ':(exclude)samples'
            $changed = Get-ChangedLines -Diff $diff -Root $top
            $result = Test-ChangedLineCoverage -Merged $merged -Changed $changed
            Write-Host ('Changed lines since {0}: {1} of {2} coverable lines covered ({3:P1})' -f $base.Substring(0, 8), $result.Covered, $result.Valid, $result.Rate)
            if (-not $result.Passed) { $problems += 'Changed lines: {0:P1} covered, below 90%. Uncovered: {1}' -f $result.Rate, (($result.Missed | Select-Object -First 20) -join ', ') }
        }
        if ($problems.Count -gt 0) { throw ("Coverage gate failed:`n  " + ($problems -join "`n  ")) }
        Write-Host 'Coverage gate passed.' -ForegroundColor Green
    }
    'vulnerability' {
        # Known vulnerabilities in direct and transitive packages; High and Critical fail (GW-NFR-SEC-1).
        $listing = dotnet list $solution package --vulnerable --include-transitive --format json
        if ($LASTEXITCODE -ne 0) { throw 'dotnet list package --vulnerable failed' }
        $found = @()
        foreach ($p in ($listing | ConvertFrom-Json).projects) {
            if (-not $p.PSObject.Properties['frameworks']) { continue }
            foreach ($f in $p.frameworks) {
                foreach ($kind in 'topLevelPackages', 'transitivePackages') {
                    if (-not $f.PSObject.Properties[$kind]) { continue }
                    foreach ($pkg in $f.$kind) { foreach ($v in @($pkg.vulnerabilities)) { if ($v) { $found += [pscustomobject]@{ Project = (Split-Path $p.path -Leaf); Package = "$($pkg.id) $($pkg.resolvedVersion)"; Severity = $v.severity; Advisory = $v.advisoryurl } } } }
                }
            }
        }
        $found = @($found | Sort-Object Package, Advisory -Unique)
        if ($found.Count -gt 0) { $found | Format-Table -AutoSize | Out-Host } else { Write-Host 'No known vulnerable packages.' }
        $blocking = @($found | Where-Object { $_.Severity -in 'High', 'Critical' })
        if ($blocking.Count -gt 0) { throw "$($blocking.Count) package(s) with a High or Critical vulnerability" }
    }
    'mutation' {
        # Stryker over the scope of build/mutation-scope.json: every area at a mutation score of at least 70% (implementation/00,
        # section 8). With -ChangedSince, only the files changed since that ref are mutated (Stryker's --since).
        Import-Module (Join-Path $PSScriptRoot 'build/scripts/Mutation.psm1') -Force
        $scope = Get-MutationScope -Path (Join-Path $PSScriptRoot 'build/mutation-scope.json') -Root $PSScriptRoot
        $out = Join-Path $PSScriptRoot 'TestResults/mutation'
        if (Test-Path $out) { Remove-Item $out -Recurse -Force }
        Invoke-Step 'tool restore' { dotnet tool restore }
        $projectDir = Split-Path (Join-Path $PSScriptRoot $scope.Project)
        $arguments = @('stryker', '--config-file', (Join-Path $PSScriptRoot 'build/stryker-config.json'), '--output', $out, '--skip-version-check')
        foreach ($testProject in $scope.TestProjects) { $arguments += @('--test-project', (Join-Path $PSScriptRoot $testProject)) }
        foreach ($row in $scope.Rows) { $arguments += @('--mutate', $row.Pattern) }
        if ($ChangedSince) { $arguments += "--since:$ChangedSince" }
        Push-Location $projectDir
        try { Invoke-Step 'stryker' { dotnet @arguments } } finally { Pop-Location }
        $report = Get-ChildItem $out -Recurse -Filter mutation-report.json | Select-Object -First 1
        if (-not $report) { throw "Stryker wrote no JSON report under $out" }
        $summary = Get-MutationSummary -Report $report.FullName -Scope $scope
        $summary.Areas | Format-Table Area, Detected, Valid, @{ n = 'Score'; e = { if ($null -eq $_.Score) { '-' } else { '{0:N1}%' -f $_.Score } } } -AutoSize | Out-Host
        $summary.Areas | ForEach-Object { '| {0} | {1} / {2} | {3} |' -f $_.Area, $_.Detected, $_.Valid, $(if ($null -eq $_.Score) { '-' } else { '{0:N1}%' -f $_.Score }) } |
            Set-Content (Join-Path $out 'summary.md')
        $failing = @($summary.Areas | Where-Object { $null -ne $_.Score -and $_.Score -lt $scope.Break })
        foreach ($area in $failing) { Write-Host "Survivors in $($area.Area):`n  $(($area.Survivors | Select-Object -First 30) -join "`n  ")" -ForegroundColor Yellow }
        if ($failing.Count -gt 0) { throw ("Mutation gate failed: " + (($failing | ForEach-Object { '{0} {1:N1}%' -f $_.Area, $_.Score }) -join ', ') + " (at least $($scope.Break)% each). Report: $($report.Directory.FullName)") }
        Write-Host ('Mutation gate passed: {0:N1}% overall ({1} of {2} mutants detected).' -f $summary.Score, $summary.Detected, $summary.Valid) -ForegroundColor Green
    }
    'verify' {
        & $PSCommandPath build -Configuration $Configuration
        & $PSCommandPath architecture -Configuration $Configuration
        & $PSCommandPath probe -Configuration $Configuration
    }
    'pack-local' { Invoke-Step 'pack' { dotnet pack $solution -c Release -o build/local-feed --nologo } }
    'image' {
        # WP-6.5: the image of the reference host, from this folder (its .dockerignore keeps the context to sources). ReferenceHostImageTests use it
        # when PRISM_GATEWAY_HOST_IMAGE names it, and otherwise build their own (prism-gateway:test).
        # The labels carry the version of Directory.Build.props and the commit; deploy/publish-image.ps1 tags and pushes the same build.
        $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
        $revision = (git rev-parse HEAD 2>$null) ?? 'unknown'
        Invoke-Step 'image' {
            docker build --pull -f src/Prism.Gateway.Host/Dockerfile -t prism-gateway:dev `
                --build-arg "VERSION=$version" --build-arg "REVISION=$revision" --build-arg "CREATED=$([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))" .
        }
    }
    'webui' {
        # The operator console (src/Prism.Gateway.WebUI, React): a clean install from the lock file, the generated API types against
        # docs/reference/openapi.json, types, tests, the bundled packages' licences and notices, then the build to src/Prism.Gateway.WebUI/dist.
        Push-Location src/Prism.Gateway.WebUI
        try {
            Invoke-Step 'webui: npm ci' { npm ci --no-audit --no-fund }
            Invoke-Step 'webui: API types current' { npm run typegen:check }
            Invoke-Step 'webui: typecheck' { npm run typecheck }
            Invoke-Step 'webui: tests' { npm test }
            Invoke-Step 'webui: licences' { npm run licences:check }
            Invoke-Step 'webui: build' { npm run build }
        }
        finally { Pop-Location }
    }
    'test-sample-packages' {
        # WP-2.7, exit criterion 5 of phase 2: the third party's provider and its conformance test, built against the packages of the local feed
        # only. Only the four packages it uses are packed, to the same feed as pack-local; a packages folder of its own, emptied first, so that a
        # package re-packed at the same version is not taken from the cache.
        foreach ($packed in 'Prism.Gateway.Abstractions', 'Prism.Gateway', 'Prism.Gateway.Testing', 'Prism.Gateway.Conformance') {
            Invoke-Step "pack $packed" { dotnet pack "src/$packed/$packed.csproj" -c Release -o build/local-feed --nologo }
        }
        $work = Join-Path $PSScriptRoot 'build/package-check'
        if (Test-Path $work) { Remove-Item $work -Recurse -Force }
        $version = (Select-Xml -Path Directory.Build.props -XPath '//Version').Node.InnerText
        $check = 'samples/ThirdPartyProvider.PackageCheck'
        Invoke-Step 'restore against the local feed' {
            dotnet restore "$check/ThirdPartyProvider.PackageCheck.csproj" --configfile "$check/nuget.config" --packages "$work/packages" `
                -p:PrismGatewayPackageVersion=$version --artifacts-path "$work/artifacts" --nologo
        }
        Invoke-Step 'the sample against packages' {
            dotnet test --project $check --no-restore -p:PrismGatewayPackageVersion=$version -p:RestorePackagesPath="$work/packages" --artifacts-path "$work/artifacts"
        }
    }
    'release-check' {
        # The release criteria that a script can check (WP-7.8): proving tests, matrix and status rows, licences, notices, security policy, slipped requirements.
        Assert-PlanRoot
        $failures = @(Invoke-ReleaseCheck -Root $PSScriptRoot -PlanRoot $planRoot -Configuration $Configuration)
        Write-Host "Report written to build/release/release-report.md"
        if ($failures.Count -gt 0) { throw ("Release check failed:`n  " + ($failures -join "`n  ")) }
        Write-Host 'Release check passed.' -ForegroundColor Green
    }
    'status' {
        Assert-PlanRoot
        Invoke-Step 'plan' { python (Join-Path $planRoot 'tools/prism-gateway-plan.py') --check }
        $problems = @(Test-StatusRows -StatusPath (Join-Path $planRoot 'implementation/STATUS.md') -ImplementationDirectory (Join-Path $planRoot 'implementation')) +
            @(Test-MatrixRows -RequirementsPath (Join-Path $planRoot 'product/requirements/system-requirements.md') -MatrixPath (Join-Path $planRoot 'implementation/09-traceability-matrix.md'))
        if ($problems.Count -gt 0) { throw ("Status check failed:`n  " + ($problems -join "`n  ")) }
        Write-Host 'Every work package has a status row and every requirement a matrix row.' -ForegroundColor Green
    }
}
