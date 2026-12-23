# Pester 3 tests of the licence gate (build/scripts/Gates.psm1). Run: Invoke-Pester build/tests
Import-Module (Join-Path $PSScriptRoot '../scripts/Gates.psm1') -Force

function New-Nuspec([string] $Root, [string] $Id, [string] $Version, [string] $Metadata, [hashtable] $Files = @{}) {
    $dir = Join-Path $Root "$($Id.ToLowerInvariant())/$Version"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Set-Content (Join-Path $dir "$($Id.ToLowerInvariant()).nuspec") "<?xml version=`"1.0`"?><package xmlns=`"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd`"><metadata><id>$Id</id><version>$Version</version>$Metadata</metadata></package>"
    foreach ($name in $Files.Keys) { Set-Content (Join-Path $dir $name) $Files[$name] }
}

Describe 'Get-PackageLicence' {
    $root = Join-Path $TestDrive 'packages'
    New-Nuspec $root 'Expr.Package' '1.0.0' '<license type="expression">Apache-2.0</license>'
    New-Nuspec $root 'Url.Package' '2.0.0' '<licenseUrl>https://opensource.org/licenses/MIT</licenseUrl>'
    New-Nuspec $root 'File.Package' '3.0.0' '<license type="file">LICENSE</license><licenseUrl>https://aka.ms/deprecateLicenseUrl</licenseUrl>' @{ 'LICENSE' = "MIT License`n`nPermission is hereby granted, free of charge, to any person" }
    New-Nuspec $root 'Odd.Package' '4.0.0' '<license type="file">EULA.txt</license>' @{ 'EULA.txt' = 'You may not redistribute this software.' }

    It 'reads a licence expression' { Get-PackageLicence -Id 'Expr.Package' -Version '1.0.0' -PackagesRoot $root | Should Be 'Apache-2.0' }
    It 'maps a known licence URL' { Get-PackageLicence -Id 'Url.Package' -Version '2.0.0' -PackagesRoot $root | Should Be 'MIT' }
    It 'recognises a packed licence file' { Get-PackageLicence -Id 'File.Package' -Version '3.0.0' -PackagesRoot $root | Should Be 'MIT' }
    It 'marks an unrecognised licence file as a reference to it' { Get-PackageLicence -Id 'Odd.Package' -Version '4.0.0' -PackagesRoot $root | Should Be 'LicenseRef-file (EULA.txt)' }
    It 'returns nothing for a package that is not restored' { Get-PackageLicence -Id 'Missing' -Version '1.0.0' -PackagesRoot $root | Should BeNullOrEmpty }
}

Describe 'Test-Licences' {
    $allowed = @('Apache-2.0', 'MIT')

    It 'passes packages on the allow-list' {
        @(Test-Licences -Packages @([pscustomobject]@{ Id = 'A'; Version = '1.0.0'; Licence = 'MIT' }) -Allowed $allowed).Count | Should Be 0
    }

    It 'names a package whose licence is not allowed, or has none' {
        $packages = @([pscustomobject]@{ Id = 'Gpl'; Version = '1.0.0'; Licence = 'GPL-3.0-only' }, [pscustomobject]@{ Id = 'None'; Version = '2.0.0'; Licence = $null })
        $problems = @(Test-Licences -Packages $packages -Allowed $allowed)
        $problems[0] | Should Be 'Gpl 1.0.0: GPL-3.0-only'
        $problems[1] | Should Be 'None 2.0.0: no licence expression'
    }

    It 'allows a test-only exception used by test projects only' {
        $package = [pscustomobject]@{ Id = 'Coverage'; Version = '1.0.0'; Licence = 'LicenseRef-x'; Projects = @('tests/A.Tests/A.Tests.csproj', 'tests\B.Tests\B.Tests.csproj') }
        @(Test-Licences -Packages @($package) -Allowed $allowed -TestOnly 'Coverage').Count | Should Be 0
    }

    It 'fails a test-only exception that a shipped project uses' {
        $package = [pscustomobject]@{ Id = 'Coverage'; Version = '1.0.0'; Licence = 'LicenseRef-x'; Projects = @('tests/A.Tests/A.Tests.csproj', 'src/Prism.Gateway/Prism.Gateway.csproj') }
        $problems = @(Test-Licences -Packages @($package) -Allowed $allowed -TestOnly 'Coverage')
        $problems[0] | Should Match 'used by Prism\.Gateway\.csproj'
    }

    It 'reads the allow-list of the repository' {
        $policy = Get-Content (Join-Path $PSScriptRoot '../licences.allow.json') -Raw | ConvertFrom-Json
        $policy.licences -contains 'Apache-2.0' | Should Be $true
        $policy.licences -contains 'PostgreSQL' | Should Be $true
    }
}
