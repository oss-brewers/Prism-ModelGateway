# Pester 3 tests of the status gate (build/scripts/Gates.psm1). Run: Invoke-Pester build/tests
Import-Module (Join-Path $PSScriptRoot '../scripts/Gates.psm1') -Force

Describe 'Test-StatusRows' {
    $impl = Join-Path $TestDrive 'implementation'
    New-Item -ItemType Directory -Force -Path $impl | Out-Null
    Set-Content "$impl/01-phase-0-foundations.md" "# Phase 0`n`n### WP-0.1 Bootstrap`n`ntext`n`n### WP-0.2 Pipeline`n"
    Set-Content "$impl/02-phase-1-models.md" "### WP-1.1 Contract`n"

    It 'passes when every work package has a row' {
        Set-Content "$impl/STATUS.md" "| WP | State |`n|---|---|`n| 0.1 | Done |`n| 0.2 | Open |`n| 1.1 | Open |"
        @(Test-StatusRows -StatusPath "$impl/STATUS.md" -ImplementationDirectory $impl).Count | Should Be 0
    }

    It 'names a work package without a row' {
        Set-Content "$impl/STATUS.md" "| 0.1 | Done |`n| 1.1 | Open |"
        @(Test-StatusRows -StatusPath "$impl/STATUS.md" -ImplementationDirectory $impl) | Should Be 'WP-0.2 has no row in STATUS.md'
    }
}

Describe 'Test-MatrixRows' {
    It 'names a requirement without a matrix row' {
        Set-Content "$TestDrive/req.md" "| GW-API-1 | Must | x |`n| GW-NFR-SEC-2 | Should | y |`n| GW-API-2 | Must | z |"
        Set-Content "$TestDrive/matrix.md" "| GW-API-1 | Must | WP-1.3 | ``ModelGatewayResolutionTests`` |`n| GW-NFR-SEC-2 | Should | WP-7.7 | Review: the policy |"
        @(Test-MatrixRows -RequirementsPath "$TestDrive/req.md" -MatrixPath "$TestDrive/matrix.md") | Should Be 'GW-API-2 has no row in the traceability matrix'
    }

    # The plan is in the suite's design folder (design/Prism-Gateway); a copy of Prism-Gateway published on its own has none, and skips these two.
    $plan = Join-Path $PSScriptRoot '../../../design/Prism-Gateway'
    $noPlan = -not (Test-Path (Join-Path $plan 'implementation/STATUS.md'))

    It 'finds every requirement of the repository in the matrix' -Skip:$noPlan {
        $root = Join-Path $PSScriptRoot '../../../design/Prism-Gateway'
        @(Test-MatrixRows -RequirementsPath "$root/product/requirements/system-requirements.md" -MatrixPath "$root/implementation/09-traceability-matrix.md").Count | Should Be 0
    }

    It 'finds a status row for every work package of the repository' -Skip:$noPlan {
        $root = Join-Path $PSScriptRoot '../../../design/Prism-Gateway'
        @(Test-StatusRows -StatusPath "$root/implementation/STATUS.md" -ImplementationDirectory "$root/implementation").Count | Should Be 0
    }
}
