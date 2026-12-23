# The mutation gate of Prism Gateway (implementation/00-solution-structure-and-bootstrap.md, section 8; design 10, section 7).
# build.ps1 imports this module; build/tests/Mutation.Tests.ps1 tests it.
#
# build/mutation-scope.json names the code under the gate: whole files, or one top-level type in a file. Stryker takes a type
# as a character span of its file ('file.cs{start..end}'), so Get-MutatePattern finds the span on every run and the scope
# survives edits elsewhere in the file.

$script:TypeDeclaration = '^(?:(?:public|internal|private|protected|file|sealed|static|abstract|partial|readonly|ref|unsafe)\s+)*(?:class|record|struct|interface|enum)\s+'

function Get-TypeSpan {
    <#
    .SYNOPSIS
        The character span of a top-level type in C# source: from the start of its declaration line to the start of the next
        top-level declaration (its documentation comment or attributes included), or the end of the text. Lines are 1-based.
    #>
    param([Parameter(Mandatory)] [string] $Text, [Parameter(Mandatory)] [string] $Type)
    $lines = [regex]::Matches($Text, '(?m)^.*$')
    $declaration = [regex]::new($script:TypeDeclaration + [regex]::Escape($Type) + '\b')
    $start = $null; $startLine = 0; $end = $Text.Length; $endLine = $lines.Count
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i].Value.TrimEnd("`r")
        if ($null -eq $start) {
            if ($declaration.IsMatch($line)) { $start = $lines[$i].Index; $startLine = $i + 1 }
            continue
        }
        if ($line -match ($script:TypeDeclaration + '\w') -or $line -match '^(///|\[)') {
            # The next declaration starts at its documentation comment or attributes, the first of the lines just above it.
            $first = $i
            while ($first - 1 -ge $startLine -and $lines[$first - 1].Value.TrimEnd("`r") -match '^(///|\[)') { $first-- }
            $end = $lines[$first].Index; $endLine = $first
            break
        }
    }
    if ($null -eq $start) { throw "No top-level type '$Type' in the text" }
    [pscustomobject]@{ Start = $start; End = $end; FirstLine = $startLine; LastLine = $endLine }
}

function Get-MutationScope {
    <#
    .SYNOPSIS
        Reads build/mutation-scope.json and resolves every row to a Stryker mutate pattern and the lines it covers.
    #>
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Root)
    $config = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $rows = foreach ($row in $config.scope) {
        $file = Join-Path $Root $row.file
        if (-not (Test-Path -LiteralPath $file)) { throw "The mutation scope names $($row.file), which does not exist" }
        # Read as Roslyn does: the encoding's preamble is not part of the text, so the offsets agree.
        $text = [System.IO.File]::ReadAllText($file)
        $relative = ($row.file -replace '\\', '/')
        $glob = '**/' + ((($relative -split '/') | Select-Object -Last 2) -join '/')
        if ($row.PSObject.Properties['type'] -and $row.type) {
            $span = Get-TypeSpan -Text $text -Type $row.type
            [pscustomobject]@{ Area = $row.area; File = $relative; Type = $row.type; Pattern = "$glob{$($span.Start)..$($span.End)}"; FirstLine = $span.FirstLine; LastLine = $span.LastLine }
        } else {
            [pscustomobject]@{ Area = $row.area; File = $relative; Type = $null; Pattern = $glob; FirstLine = 1; LastLine = [int]::MaxValue }
        }
    }
    [pscustomobject]@{ Project = $config.project; TestProjects = @($config.testProjects); Break = [double]$config.break; Rows = @($rows) }
}

function Get-MutationSummary {
    <#
    .SYNOPSIS
        Scores a Stryker JSON report (mutation-testing-elements schema) per area of the scope and overall.
        Score = (killed + timeout) / (killed + timeout + survived + no coverage), as Stryker counts it; compile errors and
        ignored mutants do not count.
    #>
    param([Parameter(Mandatory)] [string] $Report, [Parameter(Mandatory)] $Scope)
    $json = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json
    $tally = [ordered]@{}
    foreach ($row in $Scope.Rows) { if (-not $tally.Contains($row.Area)) { $tally[$row.Area] = [ordered]@{ Killed = 0; Survived = 0; NoCoverage = 0; Timeout = 0; Survivors = [System.Collections.Generic.List[string]]::new() } } }
    foreach ($property in $json.files.PSObject.Properties) {
        $path = $property.Name -replace '\\', '/'
        foreach ($mutant in $property.Value.mutants) {
            $line = [int]$mutant.location.start.line
            $row = $Scope.Rows | Where-Object { $path.EndsWith($_.File) -and $line -ge $_.FirstLine -and $line -lt $_.LastLine } | Select-Object -First 1
            if (-not $row) { continue }
            $t = $tally[$row.Area]
            switch ($mutant.status) {
                'Killed' { $t.Killed++ }
                'Timeout' { $t.Timeout++ }
                'Survived' { $t.Survived++; $t.Survivors.Add("$($row.File):$line $($mutant.mutatorName)") }
                'NoCoverage' { $t.NoCoverage++; $t.Survivors.Add("$($row.File):$line $($mutant.mutatorName) (no coverage)") }
            }
        }
    }
    $all = [ordered]@{ Killed = 0; Survived = 0; NoCoverage = 0; Timeout = 0 }
    $areas = foreach ($area in $tally.Keys) {
        $t = $tally[$area]
        foreach ($k in 'Killed', 'Survived', 'NoCoverage', 'Timeout') { $all[$k] += $t[$k] }
        $valid = $t.Killed + $t.Timeout + $t.Survived + $t.NoCoverage
        [pscustomobject]@{ Area = $area; Detected = $t.Killed + $t.Timeout; Valid = $valid; Score = if ($valid) { 100.0 * ($t.Killed + $t.Timeout) / $valid } else { $null }; Survivors = @($t.Survivors) }
    }
    $valid = $all.Killed + $all.Timeout + $all.Survived + $all.NoCoverage
    [pscustomobject]@{ Areas = @($areas); Detected = $all.Killed + $all.Timeout; Valid = $valid; Score = if ($valid) { 100.0 * ($all.Killed + $all.Timeout) / $valid } else { $null } }
}

Export-ModuleMember -Function Get-TypeSpan, Get-MutationScope, Get-MutationSummary
