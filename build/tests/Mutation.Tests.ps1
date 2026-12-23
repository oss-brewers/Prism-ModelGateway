# Pester 3 tests of the mutation gate (build/scripts/Mutation.psm1). Run: Invoke-Pester build/tests
Import-Module (Join-Path $PSScriptRoot '../scripts/Mutation.psm1') -Force

$source = @"
namespace N;

/// <summary>A.</summary>
internal sealed class A
{
    int X => 1;
}

/// <summary>B.</summary>
[Obsolete]
internal static class B
{
    static int Y => 2;
}

public sealed record C(int Z);
"@ -replace "`r`n", "`n"

Describe 'Get-TypeSpan' {
    It 'spans a type from its declaration to the documentation comment of the next' {
        $span = Get-TypeSpan -Text $source -Type 'A'
        $text = $source.Substring($span.Start, $span.End - $span.Start)
        $text | Should Match '^internal sealed class A'
        $text | Should Match 'int X => 1;'
        $text | Should Not Match 'summary>B'
        $span.FirstLine | Should Be 4
    }

    It 'keeps the attributes of the next type out of the span' {
        $span = Get-TypeSpan -Text $source -Type 'A'
        $source.Substring($span.Start, $span.End - $span.Start) | Should Not Match 'Obsolete'
    }

    It 'runs to the next declaration without a comment, and to the end of the text for the last type' {
        $b = Get-TypeSpan -Text $source -Type 'B'
        $source.Substring($b.Start, $b.End - $b.Start) | Should Match 'static int Y'
        $source.Substring($b.Start, $b.End - $b.Start) | Should Not Match 'record C'
        $c = Get-TypeSpan -Text $source -Type 'C'
        $c.End | Should Be $source.Length
    }

    It 'does not take a type whose name only starts with the one asked for' {
        $renamed = $source -replace 'class A\b', 'class AB'
        $threw = $false
        try { Get-TypeSpan -Text $renamed -Type 'A' } catch { $threw = $true }
        $threw | Should Be $true
    }
}

Describe 'Get-MutationSummary' {
    It 'scores each area from the mutants on its lines, ignoring compile errors and mutants outside the scope' {
        $scope = [pscustomobject]@{ Rows = @(
            [pscustomobject]@{ Area = 'retry'; File = 'src/P/Retry.cs'; FirstLine = 1; LastLine = [int]::MaxValue },
            [pscustomobject]@{ Area = 'cost'; File = 'src/P/Price.cs'; FirstLine = 10; LastLine = 20 }) }
        $mutant = { param($line, $status) @{ location = @{ start = @{ line = $line } }; status = $status; mutatorName = 'M' } }
        $report = @{ files = [ordered]@{
            'C:/w/src/P/Retry.cs' = @{ mutants = @((& $mutant 3 'Killed'), (& $mutant 4 'Survived'), (& $mutant 5 'Timeout'), (& $mutant 6 'CompileError')) }
            'C:/w/src/P/Price.cs' = @{ mutants = @((& $mutant 12 'Killed'), (& $mutant 30 'Survived'), (& $mutant 15 'NoCoverage')) } } }
        $report | ConvertTo-Json -Depth 8 | Set-Content "$TestDrive/report.json"
        $summary = Get-MutationSummary -Report "$TestDrive/report.json" -Scope $scope
        ($summary.Areas | Where-Object Area -eq 'retry').Score | Should BeGreaterThan 66.6
        ($summary.Areas | Where-Object Area -eq 'retry').Valid | Should Be 3
        ($summary.Areas | Where-Object Area -eq 'cost').Score | Should Be 50
        $summary.Valid | Should Be 5
    }
}
