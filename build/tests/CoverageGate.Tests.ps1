# Pester 3 tests of the coverage gate (build/scripts/Gates.psm1). Run: Invoke-Pester build/tests
Import-Module (Join-Path $PSScriptRoot '../scripts/Gates.psm1') -Force

function New-CoberturaReport([string] $Path, [hashtable] $Packages) {
    $packagesXml = foreach ($name in $Packages.Keys) {
        $classes = foreach ($file in $Packages[$name].Keys) {
            $lines = foreach ($number in $Packages[$name][$file].Keys) { "<line number=`"$number`" hits=`"$($Packages[$name][$file][$number])`" />" }
            "<class name=`"C`" filename=`"$file`"><lines>$($lines -join '')</lines></class>"
        }
        "<package name=`"$name`"><classes>$($classes -join '')</classes></package>"
    }
    Set-Content -LiteralPath $Path -Value "<?xml version=`"1.0`"?><coverage><packages>$($packagesXml -join '')</packages></coverage>"
}

Describe 'Merge-Coverage' {
    It 'counts a line as covered when any report hit it' {
        New-CoberturaReport "$TestDrive/a.xml" @{ 'Prism.Gateway' = @{ 'C:\src\A.cs' = @{ 1 = 1; 2 = 0; 3 = 0 } } }
        New-CoberturaReport "$TestDrive/b.xml" @{ 'Prism.Gateway' = @{ 'C:\src\A.cs' = @{ 1 = 0; 2 = 4; 3 = 0 } } }
        $merged = Merge-Coverage -Reports "$TestDrive/a.xml", "$TestDrive/b.xml"
        $row = Get-CoverageSummary -Merged $merged
        $row.Covered | Should Be 2
        $row.Valid | Should Be 3
    }

    It 'normalises file paths to forward slashes' {
        New-CoberturaReport "$TestDrive/c.xml" @{ 'Prism.Gateway' = @{ 'C:\src\B.cs' = @{ 1 = 1 } } }
        $merged = Merge-Coverage -Reports "$TestDrive/c.xml"
        $merged['Prism.Gateway'].ContainsKey('C:/src/B.cs') | Should Be $true
    }

    It 'accepts a report with no packages' {
        Set-Content "$TestDrive/empty.xml" '<?xml version="1.0"?><coverage><packages /></coverage>'
        (Merge-Coverage -Reports "$TestDrive/empty.xml").Count | Should Be 0
    }
}

Describe 'Test-CoverageThresholds' {
    It 'holds the core projects to 80% and the adapters to 70%' {
        $t = Get-CoverageThresholds
        $t['Prism.Gateway'] | Should Be 0.80
        $t['Prism.Gateway.Abstractions'] | Should Be 0.80
        $t['Prism.Gateway.Providers.Ollama'] | Should Be 0.70
        $t['Prism.Gateway.Stores.PostgreSql'] | Should Be 0.70
    }

    It 'names the project under its threshold, with its rate and threshold' {
        $summary = @(
            [pscustomobject]@{ Package = 'Prism.Gateway'; Covered = 79; Valid = 100; Rate = 0.79 },
            [pscustomobject]@{ Package = 'Prism.Gateway.Providers.OpenAI'; Covered = 70; Valid = 100; Rate = 0.70 })
        $problems = @(Test-CoverageThresholds -Summary $summary)
        $problems.Count | Should Be 1
        $problems[0] | Should Match '^Prism\.Gateway: 79[.,]0\s?% of lines covered, below the threshold of 80\s?%$'
    }

    It 'ignores a project that has no threshold' {
        $summary = @([pscustomobject]@{ Package = 'Some.Sample'; Covered = 0; Valid = 10; Rate = 0.0 })
        @(Test-CoverageThresholds -Summary $summary).Count | Should Be 0
    }
}

Describe 'Changed-line coverage' {
    $diff = @(
        'diff --git a/Prism-Gateway/src/A.cs b/Prism-Gateway/src/A.cs',
        '--- a/Prism-Gateway/src/A.cs',
        '+++ b/Prism-Gateway/src/A.cs',
        '@@ -10,0 +11,3 @@ class A',
        '+one', '+two', '+three',
        '@@ -20 +23 @@',
        '+four')

    It 'reads the added line numbers of each file from a diff with no context' {
        $changed = Get-ChangedLines -Diff $diff -Root 'C:/repo'
        $changed.Keys | Should Be 'C:/repo/Prism-Gateway/src/A.cs'
        ($changed['C:/repo/Prism-Gateway/src/A.cs'] -join ',') | Should Be '11,12,13,23'
    }

    It 'fails below 90% and names the uncovered lines, counting only coverable lines' {
        New-CoberturaReport "$TestDrive/d.xml" @{ 'Prism.Gateway' = @{ 'C:\repo\Prism-Gateway\src\A.cs' = @{ 11 = 1; 12 = 1; 13 = 0; 50 = 0 } } }
        $merged = Merge-Coverage -Reports "$TestDrive/d.xml"
        $result = Test-ChangedLineCoverage -Merged $merged -Changed (Get-ChangedLines -Diff $diff -Root 'C:/repo')
        $result.Valid | Should Be 3
        $result.Covered | Should Be 2
        $result.Passed | Should Be $false
        $result.Missed | Should Be 'C:/repo/Prism-Gateway/src/A.cs:13'
    }

    It 'passes when no changed line is coverable' {
        $result = Test-ChangedLineCoverage -Merged @{} -Changed @{ 'C:/x.md' = [System.Collections.Generic.List[int]]@(1) }
        $result.Passed | Should Be $true
    }
}
