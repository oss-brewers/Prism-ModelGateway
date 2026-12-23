# The gates of Prism Gateway's build (implementation/00-solution-structure-and-bootstrap.md, sections 6 and 8; WP-0.2 and WP-7.8).
# build.ps1 imports this module; build/tests/*.Tests.ps1 test it.

Set-StrictMode -Version Latest

# Thresholds of document 00, section 8: core projects 80% of lines, adapters 70%, changed lines 90%.
$script:CoreProjects = @('Prism.Gateway.Abstractions', 'Prism.Gateway')
$script:AdapterProjects = @(
    'Prism.Gateway.Providers.Anthropic', 'Prism.Gateway.Providers.OpenAI', 'Prism.Gateway.Providers.Ollama',
    'Prism.Gateway.Stores.PostgreSql', 'Prism.Gateway.Tokenizers', 'Prism.Gateway.Server', 'Prism.Gateway.Cli', 'Prism.Gateway.Testing')

function Get-CoverageThresholds {
    $thresholds = @{}
    foreach ($p in $script:CoreProjects) { $thresholds[$p] = 0.80 }
    foreach ($p in $script:AdapterProjects) { $thresholds[$p] = 0.70 }
    return $thresholds
}

# Merges cobertura reports: a line is covered when any report hit it. Returns package -> file -> line -> covered.
function Merge-Coverage {
    param([Parameter(Mandatory)] [string[]] $Reports)
    $merged = @{}
    foreach ($report in $Reports) {
        [xml] $xml = Get-Content -LiteralPath $report -Raw
        foreach ($package in $xml.SelectNodes('/coverage/packages/package')) {
            $name = $package.GetAttribute('name')
            if (-not $merged.ContainsKey($name)) { $merged[$name] = @{} }
            foreach ($class in $package.SelectNodes('classes/class')) {
                $file = ($class.GetAttribute('filename') -replace '\\', '/')
                if (-not $merged[$name].ContainsKey($file)) { $merged[$name][$file] = @{} }
                $lines = $merged[$name][$file]
                foreach ($line in $class.SelectNodes('lines/line')) {
                    $number = [int] $line.GetAttribute('number')
                    $hit = [int] $line.GetAttribute('hits') -gt 0
                    if ($lines.ContainsKey($number)) { $lines[$number] = $lines[$number] -or $hit } else { $lines[$number] = $hit }
                }
            }
        }
    }
    return $merged
}

# One row for each package: covered lines, coverable lines, rate.
function Get-CoverageSummary {
    param([Parameter(Mandatory)] [hashtable] $Merged)
    foreach ($package in ($Merged.Keys | Sort-Object)) {
        $covered = 0; $valid = 0
        foreach ($file in $Merged[$package].Keys) {
            foreach ($hit in $Merged[$package][$file].Values) { $valid++; if ($hit) { $covered++ } }
        }
        [pscustomobject]@{ Package = $package; Covered = $covered; Valid = $valid; Rate = if ($valid -eq 0) { 1.0 } else { $covered / $valid } }
    }
}

# The projects under their threshold, each named with its rate and its threshold.
function Test-CoverageThresholds {
    param([Parameter(Mandatory)] [object[]] $Summary, [hashtable] $Thresholds = (Get-CoverageThresholds))
    foreach ($row in $Summary) {
        if ($Thresholds.ContainsKey($row.Package) -and $row.Rate -lt $Thresholds[$row.Package]) {
            '{0}: {1:P1} of lines covered, below the threshold of {2:P0}' -f $row.Package, $row.Rate, $Thresholds[$row.Package]
        }
    }
}

# The lines a branch changed, from a unified diff with no context: file -> line numbers.
function Get-ChangedLines {
    param([Parameter(Mandatory)] [string[]] $Diff, [string] $Root = '')
    $changed = @{}; $file = $null
    foreach ($line in $Diff) {
        if ($line -match '^\+\+\+ b/(.+)$') {
            $file = if ($Root) { (Join-Path $Root $Matches[1]) -replace '\\', '/' } else { $Matches[1] }
            continue
        }
        if ($file -and $line -match '^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@') {
            $start = [int] $Matches[1]; $count = if ($Matches[2]) { [int] $Matches[2] } else { 1 }
            if (-not $changed.ContainsKey($file)) { $changed[$file] = New-Object System.Collections.Generic.List[int] }
            for ($i = 0; $i -lt $count; $i++) { $changed[$file].Add($start + $i) }
        }
    }
    return $changed
}

# The share of changed coverable lines that are covered; fails below the minimum, naming the uncovered lines.
function Test-ChangedLineCoverage {
    param([Parameter(Mandatory)] [hashtable] $Merged, [Parameter(Mandatory)] [hashtable] $Changed, [double] $Minimum = 0.90)
    $byFile = @{}
    foreach ($package in $Merged.Keys) { foreach ($file in $Merged[$package].Keys) { $byFile[$file.ToLowerInvariant()] = $Merged[$package][$file] } }
    $covered = 0; $valid = 0; $missed = New-Object System.Collections.Generic.List[string]
    foreach ($file in $Changed.Keys) {
        $lines = $byFile[($file -replace '\\', '/').ToLowerInvariant()]
        if (-not $lines) { continue }
        foreach ($number in $Changed[$file]) {
            if ($lines.ContainsKey($number)) {
                $valid++
                if ($lines[$number]) { $covered++ } else { $missed.Add("$($file):$number") }
            }
        }
    }
    $rate = if ($valid -eq 0) { 1.0 } else { $covered / $valid }
    [pscustomobject]@{ Covered = $covered; Valid = $valid; Rate = $rate; Passed = $rate -ge $Minimum; Missed = $missed.ToArray() }
}

# The packages whose licence is not on the allow-list, each named with its version and licence.
# A package on the test-only list passes when every project that uses it is a test project (its Projects property, when given).
function Test-Licences {
    param([Parameter(Mandatory)] [object[]] $Packages, [Parameter(Mandatory)] [string[]] $Allowed, [string[]] $TestOnly = @())
    foreach ($package in $Packages) {
        if ($package.Licence -in $Allowed) { continue }
        $projects = if ($package.PSObject.Properties['Projects']) { @($package.Projects) } else { @() }
        if ($package.Id -in $TestOnly -and $projects.Count -gt 0 -and -not ($projects | Where-Object { $_ -notmatch '(^|[\\/])tests[\\/]' })) { continue }
        $where = if ($package.Id -in $TestOnly) { ' (allowed in test projects only, but used by ' + (($projects | Where-Object { $_ -notmatch '(^|[\\/])tests[\\/]' } | ForEach-Object { Split-Path $_ -Leaf }) -join ', ') + ')' } else { '' }
        '{0} {1}: {2}{3}' -f $package.Id, $package.Version, ($package.Licence ?? 'no licence expression'), $where
    }
}

# A licence recognised from the text of a licence file packed in a package.
function Get-LicenceFromText([string] $Text) {
    if (-not $Text) { return $null }
    if ($Text -match 'MICROSOFT SOFTWARE LICENSE TERMS') { return 'LicenseRef-Microsoft-Software-License-Terms' }
    if ($Text -match 'Permission is hereby granted, free of charge') { return 'MIT' }
    if ($Text -match 'Apache License' -and $Text -match 'Version 2\.0') { return 'Apache-2.0' }
    if ($Text -match 'Redistribution and use in source and binary forms') {
        if ($Text -match 'Neither the name') { return 'BSD-3-Clause' } else { return 'BSD-2-Clause' }
    }
    if ($Text -match 'Permission to use, copy, modify, and/or distribute this software') { return 'ISC' }
    return $null
}

# The licence of a package from its nuspec: the expression, or a known licence behind a licence URL.
function Get-PackageLicence {
    param([Parameter(Mandatory)] [string] $Id, [Parameter(Mandatory)] [string] $Version, [string] $PackagesRoot = (Join-Path $HOME '.nuget/packages'))
    $nuspec = Get-ChildItem (Join-Path $PackagesRoot "$($Id.ToLowerInvariant())/$($Version.ToLowerInvariant())") -Filter *.nuspec -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $nuspec) { return $null }
    [xml] $xml = Get-Content $nuspec.FullName -Raw
    $metadata = $xml.package.metadata
    $licenceNode = $metadata.SelectSingleNode("*[local-name()='license']")
    if ($licenceNode -and $licenceNode.GetAttribute('type') -eq 'expression') { return $licenceNode.InnerText.Trim() }
    if ($licenceNode -and $licenceNode.GetAttribute('type') -eq 'file') {
        $file = Join-Path $nuspec.DirectoryName $licenceNode.InnerText.Trim()
        if (Test-Path -LiteralPath $file) { return (Get-LicenceFromText (Get-Content -LiteralPath $file -Raw)) ?? "LicenseRef-file ($($licenceNode.InnerText.Trim()))" }
    }
    $url = $metadata.SelectSingleNode("*[local-name()='licenseUrl']")
    if ($url) {
        switch -Regex ($url.InnerText) {
            'apache\.org/licenses/LICENSE-2\.0|/Apache-2\.0' { return 'Apache-2.0' }
            'opensource\.org/licenses/MIT|/MIT($|\b)|licenses/mit' { return 'MIT' }
            'go\.microsoft\.com/fwlink/\?LinkId=329770|dotnet\.microsoft\.com/.*license' { return 'MIT' }
            'BSD-3-Clause' { return 'BSD-3-Clause' }
            'BSD-2-Clause' { return 'BSD-2-Clause' }
            'postgresql\.org/about/licence' { return 'PostgreSQL' }
        }
    }
    return $null
}

# The proving tests of the traceability matrix: one row for each requirement, with its test classes and its other verifications.
function Get-ProvingTests {
    param([Parameter(Mandatory)] [string] $MatrixPath)
    foreach ($line in Get-Content -LiteralPath $MatrixPath) {
        if ($line -notmatch '^\| (GW-[A-Z-]+-\d+) \| (\w+) \| ([^|]*) \| (.*) \|\s*$') { continue }
        $requirement = $Matches[1]; $priority = $Matches[2]; $packages = $Matches[3].Trim(); $cell = $Matches[4]
        $tests = [regex]::Matches($cell, '`([^`]+)`') | ForEach-Object { $_.Groups[1].Value } |
            Where-Object { $_ -match '^[A-Z][A-Za-z0-9]+(Tests|Benchmark)$' -or $_ -match '^TCK-[A-Z]+(-[A-Z]+)+$' } | Select-Object -Unique
        $others = $cell -split ';' | ForEach-Object { ($_ -replace '`', '').Trim() } | Where-Object { $_ -match '^(Gate|Pipeline|Review|External)\b' }
        $notPlanned = $cell -match '^\s*None: not planned'
        [pscustomobject]@{ Requirement = $requirement; Priority = $priority; WorkPackages = $packages; Tests = @($tests); Other = @($others); NotPlanned = $notPlanned }
    }
}

# The class that stands for a conformance suite.
function Resolve-SuiteClass([string] $Name) {
    switch ($Name) {
        'TCK-MODEL-CHAT' { 'ChatModelConformance' }
        'TCK-MODEL-EMBED' { 'EmbeddingModelConformance' }
        'TCK-MODEL-RERANK' { 'RerankModelConformance' }
        'TCK-GATEWAY-STORE' { 'StoreConformance' }
        'TCK-GATEWAY-TENANCY' { 'TenancyConformance' }
        default { $Name }
    }
}

# Whether a test class is declared in the sources and present in a compiled assembly (its name in the metadata).
function Find-TestClass {
    param([Parameter(Mandatory)] [string] $Name, [Parameter(Mandatory)] [string[]] $SourceFiles, [Parameter(Mandatory)] [string[]] $Assemblies)
    $class = Resolve-SuiteClass $Name
    $pattern = "class\s+$([regex]::Escape($class))\b"
    $inSource = $false
    foreach ($file in $SourceFiles) { if (Select-String -LiteralPath $file -Pattern $pattern -Quiet) { $inSource = $true; break } }
    $inAssembly = $false
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($class)
    foreach ($assembly in $Assemblies) {
        $content = [System.IO.File]::ReadAllBytes($assembly)
        if (Find-Bytes $content $bytes) { $inAssembly = $true; break }
    }
    [pscustomobject]@{ Name = $Name; Class = $class; InSource = $inSource; InAssembly = $inAssembly; Found = $inSource -and $inAssembly }
}

function Find-Bytes([byte[]] $Haystack, [byte[]] $Needle) {
    $text = [System.Text.Encoding]::Latin1.GetString($Haystack)
    return $text.Contains([System.Text.Encoding]::Latin1.GetString($Needle))
}

# The work packages of the phase documents that STATUS.md has no row for.
function Test-StatusRows {
    param([Parameter(Mandatory)] [string] $StatusPath, [Parameter(Mandatory)] [string] $ImplementationDirectory)
    $packages = Get-ChildItem $ImplementationDirectory -File | Where-Object Name -Match '^0[1-8]-phase-.*\.md$' | ForEach-Object { Select-String -LiteralPath $_.FullName -Pattern '^### WP-(\d+\.\d+)' } | ForEach-Object { $_.Matches[0].Groups[1].Value }
    $status = Get-Content -LiteralPath $StatusPath -Raw
    foreach ($wp in $packages) {
        if ($status -notmatch "(?m)^\| $([regex]::Escape($wp)) \|") { "WP-$wp has no row in STATUS.md" }
    }
}

# The requirements of the requirements document that the matrix has no row for.
function Test-MatrixRows {
    param([Parameter(Mandatory)] [string] $RequirementsPath, [Parameter(Mandatory)] [string] $MatrixPath)
    $required = Select-String -LiteralPath $RequirementsPath -Pattern '^\| (GW-(?:NFR-)?[A-Z]+-\d+) \|' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Select-Object -Unique
    $traced = (Get-ProvingTests -MatrixPath $MatrixPath).Requirement
    foreach ($id in $required) { if ($id -notin $traced) { "$id has no row in the traceability matrix" } }
}

# The release check (WP-7.8, design 10 section 11): every named proving test exists, every packable project declares Apache-2.0, the notices are
# present and current, a security policy is published, and a slipped Should has a reason. Writes the report and returns the failures.
function Invoke-ReleaseCheck {
    # Root holds the code; PlanRoot holds product/requirements/ and implementation/ (design/Prism-Gateway in the monorepo).
    param([Parameter(Mandatory)] [string] $Root, [string] $PlanRoot = $Root, [string] $ReportPath = (Join-Path $Root 'build/release/release-report.md'), [string] $Configuration = 'Debug')
    $failures = New-Object System.Collections.Generic.List[string]
    $report = New-Object System.Text.StringBuilder
    [void]$report.AppendLine('# Prism Gateway release report').AppendLine()
    [void]$report.AppendLine("Generated by ``build.ps1 release-check`` on $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) UTC, at commit $(git -C $Root rev-parse --short HEAD 2>$null).").AppendLine()

    # 1. Proving tests of the traceability matrix.
    $sources = @(Get-ChildItem (Join-Path $Root 'tests'), (Join-Path $Root 'src/Prism.Gateway.Conformance'), (Join-Path $Root 'samples') -Recurse -Filter *.cs -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object FullName)
    $assemblies = @(Get-ChildItem (Join-Path $Root 'tests') -Recurse -Filter '*.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "[\\/]bin[\\/]$Configuration[\\/]" -and $_.Name -like 'Prism.Gateway*' } | ForEach-Object FullName | Select-Object -Unique)
    $rows = @(Get-ProvingTests -MatrixPath (Join-Path $PlanRoot 'implementation/09-traceability-matrix.md'))
    $names = $rows | ForEach-Object { $_.Tests } | Select-Object -Unique | Sort-Object
    $found = @{}
    foreach ($name in $names) { $found[$name] = Find-TestClass -Name $name -SourceFiles $sources -Assemblies $assemblies }
    $missing = @($names | Where-Object { -not $found[$_].Found })
    [void]$report.AppendLine('## 1. Proving tests').AppendLine()
    [void]$report.AppendLine("$($names.Count) test classes and suites are named by the matrix; $($names.Count - $missing.Count) were found in the sources and the compiled test assemblies.").AppendLine()
    if ($missing.Count -gt 0) {
        [void]$report.AppendLine('| Test | In source | In assembly | Requirements |').AppendLine('|---|---|---|---|')
        foreach ($name in $missing) {
            $requirements = ($rows | Where-Object { $_.Tests -contains $name } | ForEach-Object { "$($_.Requirement) ($($_.Priority))" }) -join ', '
            [void]$report.AppendLine("| ``$name`` | $($found[$name].InSource) | $($found[$name].InAssembly) | $requirements |")
            $failures.Add("The proving test $name is not found (needed by $requirements)")
        }
        [void]$report.AppendLine()
    }

    $untested = @($rows | Where-Object { $_.Tests.Count -eq 0 })
    [void]$report.AppendLine('**Verifications that are not tests of this component**, which need a recorded result for a release:').AppendLine()
    [void]$report.AppendLine('| Requirement | Priority | Verification |').AppendLine('|---|---|---|')
    foreach ($row in ($rows | Where-Object { $_.Other.Count -gt 0 })) { [void]$report.AppendLine("| $($row.Requirement) | $($row.Priority) | $($row.Other -join '; ') |") }
    [void]$report.AppendLine()
    $notPlanned = @($rows | Where-Object { $_.NotPlanned })
    if ($notPlanned.Count -gt 0) { [void]$report.AppendLine("**Not planned for 1.0** (no verification expected): $(($notPlanned | ForEach-Object { "$($_.Requirement) ($($_.Priority))" }) -join ', ').").AppendLine() }
    foreach ($row in ($untested | Where-Object { $_.Other.Count -eq 0 -and -not ($_.NotPlanned -and $_.Priority -ne 'Must') })) { $failures.Add("$($row.Requirement) ($($row.Priority)) names neither a proving test nor another verification") }

    # 2. Matrix and status completeness.
    $matrixGaps = @(Test-MatrixRows -RequirementsPath (Join-Path $PlanRoot 'product/requirements/system-requirements.md') -MatrixPath (Join-Path $PlanRoot 'implementation/09-traceability-matrix.md'))
    $statusGaps = @(Test-StatusRows -StatusPath (Join-Path $PlanRoot 'implementation/STATUS.md') -ImplementationDirectory (Join-Path $PlanRoot 'implementation'))
    [void]$report.AppendLine('## 2. Matrix and status').AppendLine()
    [void]$report.AppendLine("Requirements without a matrix row: $($matrixGaps.Count). Work packages without a status row: $($statusGaps.Count).").AppendLine()
    $matrixGaps + $statusGaps | ForEach-Object { $failures.Add($_) }

    # 3. Licences and notices.
    [void]$report.AppendLine('## 3. Licences').AppendLine()
    $props = Get-Content (Join-Path $Root 'Directory.Build.props') -Raw
    $licenceOk = $props -match '<PackageLicenseExpression>Apache-2\.0</PackageLicenseExpression>'
    $overrides = @(Get-ChildItem (Join-Path $Root 'src') -Recurse -Filter *.csproj | Where-Object { (Get-Content $_.FullName -Raw) -match '<PackageLicenseExpression>(?!Apache-2\.0)' } | ForEach-Object Name)
    [void]$report.AppendLine("Every packable project declares Apache-2.0: $($licenceOk -and $overrides.Count -eq 0).")
    if (-not $licenceOk) { $failures.Add('Directory.Build.props does not declare PackageLicenseExpression Apache-2.0') }
    $overrides | ForEach-Object { $failures.Add("$_ overrides the licence expression") }
    $notices = Join-Path $Root 'THIRD-PARTY-NOTICES.txt'
    $noticesOk = (Test-Path $notices) -and ((Get-Item $notices).LastWriteTimeUtc -ge (Get-Item (Join-Path $Root 'Directory.Packages.props')).LastWriteTimeUtc)
    [void]$report.AppendLine("THIRD-PARTY-NOTICES.txt present and newer than the pinned versions: $noticesOk.").AppendLine()
    if (-not $noticesOk) { $failures.Add('THIRD-PARTY-NOTICES.txt is missing or older than Directory.Packages.props: run build.ps1 licences') }

    # 4. Security policy and slipped requirements.
    [void]$report.AppendLine('## 4. Policy and slipped requirements').AppendLine()
    $security = Test-Path (Join-Path $Root 'SECURITY.md')
    [void]$report.AppendLine("SECURITY.md published: $security.")
    if (-not $security) { $failures.Add('SECURITY.md is missing (GW-NFR-SEC-2)') }
    $status = Get-Content (Join-Path $PlanRoot 'implementation/STATUS.md') -Raw
    $slipped = if ($status -match '(?s)## 5\. Requirements that slipped(.*?)(\n## |\z)') { $Matches[1] } else { '' }
    $slippedRows = @([regex]::Matches($slipped, '(?m)^\| (GW-[A-Z-]+-\d+) \|([^|]*)\|') | ForEach-Object { [pscustomobject]@{ Id = $_.Groups[1].Value; Reason = $_.Groups[2].Value.Trim() } })
    [void]$report.AppendLine("Slipped requirements listed: $($slippedRows.Count).").AppendLine()
    foreach ($row in $slippedRows) { if (-not $row.Reason) { $failures.Add("The slipped requirement $($row.Id) has no reason") } }

    # Verdict.
    [void]$report.AppendLine('## Verdict').AppendLine()
    if ($failures.Count -eq 0) { [void]$report.AppendLine('Every check passed.') }
    else { [void]$report.AppendLine("$($failures.Count) check(s) failed:").AppendLine(); $failures | ForEach-Object { [void]$report.AppendLine("- $_") } }
    New-Item -ItemType Directory -Force -Path (Split-Path $ReportPath) | Out-Null
    Set-Content -LiteralPath $ReportPath -Value $report.ToString() -Encoding utf8
    return $failures.ToArray()
}

Export-ModuleMember -Function Get-CoverageThresholds, Merge-Coverage, Get-CoverageSummary, Test-CoverageThresholds, Get-ChangedLines, Test-ChangedLineCoverage,
    Test-Licences, Get-PackageLicence, Get-LicenceFromText, Get-ProvingTests, Resolve-SuiteClass, Find-TestClass, Test-StatusRows, Test-MatrixRows, Invoke-ReleaseCheck
