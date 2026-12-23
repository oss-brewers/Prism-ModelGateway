# Pester 3 tests of the release check (build/scripts/Gates.psm1). Run: Invoke-Pester build/tests
Import-Module (Join-Path $PSScriptRoot '../scripts/Gates.psm1') -Force

Describe 'Get-ProvingTests' {
    Set-Content "$TestDrive/matrix.md" @(
        '| Requirement | Priority | Work packages | Proving tests |',
        '|---|---|---|---|',
        '| GW-API-1 | Must | WP-1.3 | `ModelGatewayResolutionTests` |',
        '| GW-PRV-10 | Must | WP-2.2, WP-7.5 | `TCK-MODEL-CHAT`, `TCK-MODEL-EMBED`; Pipeline: the conformance matrix |',
        '| GW-PLT-5 | Must | WP-0.5 | Pipeline: the `Microsoft.Extensions.AI` version matrix, lowest and highest |',
        '| GW-PRF-1 | Should | WP-7.4 | `OverheadBenchmark` |')
    $rows = @(Get-ProvingTests -MatrixPath "$TestDrive/matrix.md")

    It 'reads one row for each requirement' { $rows.Count | Should Be 4 }
    It 'reads test classes and suites, not other names in code type' {
        ($rows[1].Tests -join ',') | Should Be 'TCK-MODEL-CHAT,TCK-MODEL-EMBED'
        $rows[2].Tests.Count | Should Be 0
        ($rows[3].Tests -join ',') | Should Be 'OverheadBenchmark'
    }
    It 'reads the verifications that are not tests' {
        $rows[2].Other[0] | Should Match '^Pipeline'
        $rows[1].Other[0] | Should Match '^Pipeline: the conformance matrix'
    }
}

Describe 'Find-TestClass' {
    Set-Content "$TestDrive/A.cs" 'public sealed class ModelGatewayResolutionTests { }'
    Set-Content "$TestDrive/B.cs" 'public abstract class ChatModelConformance { }'
    [System.IO.File]::WriteAllBytes("$TestDrive/T.dll", [System.Text.Encoding]::UTF8.GetBytes("MZ..ModelGatewayResolutionTests..ChatModelConformance.."))

    It 'finds a class in the sources and in an assembly' {
        (Find-TestClass -Name 'ModelGatewayResolutionTests' -SourceFiles "$TestDrive/A.cs", "$TestDrive/B.cs" -Assemblies "$TestDrive/T.dll").Found | Should Be $true
    }
    It 'maps a conformance suite to its class' {
        $r = Find-TestClass -Name 'TCK-MODEL-CHAT' -SourceFiles "$TestDrive/B.cs" -Assemblies "$TestDrive/T.dll"
        $r.Class | Should Be 'ChatModelConformance'
        $r.Found | Should Be $true
    }
    It 'reports a class that is in neither' {
        $r = Find-TestClass -Name 'MissingTests' -SourceFiles "$TestDrive/A.cs" -Assemblies "$TestDrive/T.dll"
        $r.InSource | Should Be $false
        $r.InAssembly | Should Be $false
    }
    It 'does not take a longer class name for the one sought' {
        Set-Content "$TestDrive/C.cs" 'public sealed class ModelGatewayResolutionTestsExtra { }'
        (Find-TestClass -Name 'ModelGatewayResolutionTests' -SourceFiles "$TestDrive/C.cs" -Assemblies "$TestDrive/T.dll").InSource | Should Be $false
    }
}

Describe 'Invoke-ReleaseCheck' {
    # A miniature repository: one requirement proven by a present class, one by a missing class.
    $root = Join-Path $TestDrive 'repo'
    foreach ($d in 'implementation', 'product/requirements', 'src/P', 'tests/P.Tests/bin/Debug/net11.0') { New-Item -ItemType Directory -Force -Path "$root/$d" | Out-Null }
    Set-Content "$root/product/requirements/system-requirements.md" "| GW-API-1 | Must | x |`n| GW-API-2 | Must | y |"
    Set-Content "$root/implementation/09-traceability-matrix.md" "| GW-API-1 | Must | WP-1.3 | ``PresentTests`` |`n| GW-API-2 | Must | WP-1.4 | ``AbsentTests`` |"
    Set-Content "$root/implementation/01-phase-0-x.md" '### WP-0.1 x'
    Set-Content "$root/implementation/STATUS.md" "| 0.1 | Done |`n`n## 5. Requirements that slipped`n`nNone yet.`n"
    Set-Content "$root/tests/P.Tests/PresentTests.cs" 'public class PresentTests { }'
    [System.IO.File]::WriteAllBytes("$root/tests/P.Tests/bin/Debug/net11.0/Prism.Gateway.P.Tests.dll", [System.Text.Encoding]::UTF8.GetBytes('PresentTests'))
    Set-Content "$root/Directory.Build.props" '<Project><PropertyGroup><PackageLicenseExpression>Apache-2.0</PackageLicenseExpression></PropertyGroup></Project>'
    Set-Content "$root/Directory.Packages.props" '<Project />'
    Set-Content "$root/src/P/P.csproj" '<Project />'
    Start-Sleep -Milliseconds 50
    Set-Content "$root/THIRD-PARTY-NOTICES.txt" 'notices'
    Set-Content "$root/SECURITY.md" 'policy'

    It 'fails on a missing proving test and names it in the report' {
        $failures = @(Invoke-ReleaseCheck -Root $root)
        $failures.Count | Should Be 1
        $failures[0] | Should Match 'AbsentTests'
        $report = Get-Content "$root/build/release/release-report.md" -Raw
        $report | Should Match '\| `AbsentTests` \| False \| False \| GW-API-2 \(Must\) \|'
    }

    It 'fails when the security policy or the notices are missing' {
        Remove-Item "$root/SECURITY.md", "$root/THIRD-PARTY-NOTICES.txt"
        $failures = @(Invoke-ReleaseCheck -Root $root)
        ($failures -join "`n") | Should Match 'SECURITY\.md is missing'
        ($failures -join "`n") | Should Match 'THIRD-PARTY-NOTICES\.txt is missing'
    }

    It 'fails when a project overrides the licence expression' {
        Set-Content "$root/src/P/P.csproj" '<Project><PropertyGroup><PackageLicenseExpression>MIT</PackageLicenseExpression></PropertyGroup></Project>'
        ((Invoke-ReleaseCheck -Root $root) -join "`n") | Should Match 'P\.csproj overrides the licence expression'
    }

    It 'fails when a slipped requirement has no reason' {
        Set-Content "$root/implementation/STATUS.md" "| 0.1 | Done |`n`n## 5. Requirements that slipped`n`n| Requirement | Reason |`n|---|---|`n| GW-API-9 | |`n"
        ((Invoke-ReleaseCheck -Root $root) -join "`n") | Should Match 'GW-API-9 has no reason'
    }
}

Describe 'Get-ProvingTests, rows without tests' {
    Set-Content "$TestDrive/m2.md" @(
        '| GW-DX-2 | Must | WP-6.8 | Review; Gate: the documentation build |',
        '| GW-NFR-SEC-1 | Should | WP-7.8 | Gate: signatures, the bill of materials and the vulnerability scan |',
        '| GW-RES-9 | Could | — | None: not planned for 1.0 |')
    $rows = @(Get-ProvingTests -MatrixPath "$TestDrive/m2.md")

    It 'keeps each verification whole, split at semicolons' {
        ($rows[0].Other -join ' | ') | Should Be 'Review | Gate: the documentation build'
        $rows[1].Other[0] | Should Be 'Gate: signatures, the bill of materials and the vulnerability scan'
    }
    It 'marks a requirement that is not planned for 1.0' {
        $rows[2].NotPlanned | Should Be $true
        $rows[0].NotPlanned | Should Be $false
    }
}
