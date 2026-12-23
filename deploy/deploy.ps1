#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Deploys and operates Prism Gateway on one machine with Docker Compose: PostgreSQL, the schema migration, the gateway and its console.

.DESCRIPTION
    Verbs:
      init      Writes .env (random passwords and signing key), secrets.env and the PostgreSQL certificates (certs/), each only if it is absent.
      up        Starts the stack (migrating first) and waits until the gateway is ready.
      down      Stops the stack. With -Volumes -Force it also deletes the data.
      status    Shows the services and whether the gateway is ready.
      logs      Shows the logs of every service, or of -Service; -Follow keeps them coming.
      migrate   Applies pending migrations now (-DryRun lists them).
      token     Prints a bearer token signed with this machine's key, for the console or curl.
      update    Moves to another image (-Tag), migrates, and restarts the gateway.
      cli       Runs the prism-gateway tool with the gateway's configuration; put -- before the tool's arguments:
                ./deploy.ps1 cli -- usage report --from 2027-01-01 --to 2027-01-31

.EXAMPLE
    ./deploy.ps1 init; ./deploy.ps1 up
    $token = ./deploy.ps1 token -Operator
    curl -H "Authorization: Bearer $token" http://127.0.0.1:8080/manage/tenants/default/settings
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0, Mandatory)]
    [ValidateSet('init', 'up', 'down', 'status', 'logs', 'migrate', 'token', 'update', 'cli')]
    [string] $Verb,

    # logs: one service (postgres, migrate, gateway, ollama).
    [string] $Service,
    # logs: keep following.
    [switch] $Follow,
    # down: also delete the volumes (the database and the models). Needs -Force.
    [switch] $Volumes,
    [switch] $Force,
    # migrate: list the pending scripts and change nothing.
    [switch] $DryRun,
    # update: an image tag (1.0.0) or a whole image reference (ghcr.io/oss-brewers/prism-modelgateway:1.0.0).
    [string] $Tag,
    # update: use an image already on this machine (built locally) instead of pulling it.
    [switch] $NoPull,
    # token: the tenant the token is for, whether it may manage every tenant, its permissions, and how long it lasts.
    [string] $Tenant = 'default',
    [switch] $Operator,
    [string[]] $Permission = @('gateway.settings.read', 'gateway.settings.write', 'gateway.usage.read', 'gateway.usage.read_all_tenants',
        'gateway.connections.check', 'gateway.tenants.export', 'gateway.tenants.delete'),
    [ValidateRange(1, 720)] [int] $Hours = 8,
    [string] $Subject = 'operator',
    # up, update: seconds to wait for the gateway to be ready.
    [int] $Timeout = 180,

    # cli: the tool's arguments.
    [Parameter(ValueFromRemainingArguments)]
    [string[]] $Rest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Root = $PSScriptRoot
$EnvFile = Join-Path $Root '.env'
$SecretsFile = Join-Path $Root 'secrets.env'
$CertDir = Join-Path $Root 'certs'
$DefaultImage = 'ghcr.io/oss-brewers/prism-modelgateway'

# ---------------------------------------------------------------- helpers
function Get-Settings {
    if (-not (Test-Path $EnvFile)) { throw "No .env in $Root. Run ./deploy.ps1 init first." }
    $settings = @{}
    foreach ($line in Get-Content $EnvFile) {
        if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$') { $settings[$Matches[1]] = $Matches[2].Trim() }
    }
    return $settings
}

function Get-Setting([hashtable] $Settings, [string] $Name, [string] $Default = '') {
    if ($Settings.ContainsKey($Name) -and $Settings[$Name] -ne '') { return $Settings[$Name] }
    return $Default
}

function Assert-Initialised {
    foreach ($path in $EnvFile, (Join-Path $CertDir 'ca.crt'), (Join-Path $CertDir 'server.crt'), (Join-Path $CertDir 'server.key')) {
        if (-not (Test-Path $path)) { throw "$path is missing. Run ./deploy.ps1 init first." }
    }
}

# A simple function on purpose: its arguments, -d and --tail among them, go to docker compose as they are.
function Invoke-Compose {
    $Arguments = @($args)
    $settings = Get-Settings
    $auth = if ((Get-Setting $settings 'PRISM_JWT_AUTHORITY') -ne '') { 'auth-oidc.yaml' } else { 'auth-local.yaml' }
    $profiles = @((Get-Setting $settings 'PRISM_PROFILES') -split '[,\s]+' | Where-Object { $_ } | ForEach-Object { '--profile', $_ })
    & docker compose --project-directory $Root --env-file $EnvFile -f (Join-Path $Root 'compose.yaml') -f (Join-Path $Root $auth) @profiles @Arguments
    if ($LASTEXITCODE -ne 0) { throw "docker compose $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

function Get-GatewayUrl {
    $settings = Get-Settings
    $bind = Get-Setting $settings 'PRISM_GATEWAY_BIND' '127.0.0.1'
    if ($bind -in '0.0.0.0', '::', '') { $bind = '127.0.0.1' }
    if ($bind.Contains(':')) { $bind = "[$bind]" }
    return "http://${bind}:$(Get-Setting $settings 'PRISM_GATEWAY_PORT' '8080')"
}

function Wait-Ready([int] $Seconds) {
    $url = "$(Get-GatewayUrl)/health/ready"
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    Write-Host "Waiting for $url ..."
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri $url -TimeoutSec 5 -SkipHttpErrorCheck
            if ($response.StatusCode -eq 200) { Write-Host "The gateway is ready: $(Get-GatewayUrl)" -ForegroundColor Green; return }
        } catch { }
        Start-Sleep -Seconds 2
    }
    Invoke-Compose logs --tail 60 migrate gateway
    throw "The gateway was not ready within $Seconds s. Its log is above; ./deploy.ps1 status shows the services."
}

function New-Secret([int] $Bytes = 24) {
    $buffer = [byte[]]::new($Bytes)
    [Security.Cryptography.RandomNumberGenerator]::Fill($buffer)
    # URL- and connection-string-safe: no ';', '=', quotes or '/'.
    return [Convert]::ToBase64String($buffer).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Protect-File([string] $Path) {
    if ($IsLinux -or $IsMacOS) { chmod 600 $Path }
    else {
        icacls $Path /inheritance:r /grant:r "$($env:USERNAME):(F)" | Out-Null
    }
}

function ConvertTo-Base64Url([byte[]] $Bytes) { [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }

# The PostgreSQL certificates: a CA of this deployment's own, and a server certificate for the host name 'postgres' signed by it. The gateway
# trusts only that CA (Root Certificate=...) and checks the name (SSL Mode=VerifyFull).
function New-DeploymentCertificates {
    New-Item -ItemType Directory -Force $CertDir | Out-Null
    $now = [DateTimeOffset]::UtcNow
    $caKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $caRequest = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Prism Gateway deployment CA', $caKey, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $true, 0, $true))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
        [Security.Cryptography.X509Certificates.X509KeyUsageFlags]'KeyCertSign, CrlSign', $true))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension]::new($caRequest.PublicKey, $false))
    $ca = $caRequest.CreateSelfSigned($now.AddDays(-1), $now.AddYears(10))

    $serverKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=postgres', $serverKey, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
        [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $true))
    $usages = [Security.Cryptography.OidCollection]::new(); [void] $usages.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usages, $false))
    $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddDnsName('postgres'); $names.AddDnsName('localhost')
    $request.CertificateExtensions.Add($names.Build($false))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509AuthorityKeyIdentifierExtension]::CreateFromCertificate($ca, $true, $false))
    $serial = [byte[]]::new(16); [Security.Cryptography.RandomNumberGenerator]::Fill($serial); $serial[0] = $serial[0] -band 0x7F
    $server = $request.Create($ca, $now.AddDays(-1), $now.AddYears(5), $serial)

    Set-Content -Path (Join-Path $CertDir 'ca.crt') -Value $ca.ExportCertificatePem() -NoNewline
    Set-Content -Path (Join-Path $CertDir 'ca.key') -Value $caKey.ExportPkcs8PrivateKeyPem() -NoNewline
    Set-Content -Path (Join-Path $CertDir 'server.crt') -Value $server.ExportCertificatePem() -NoNewline
    Set-Content -Path (Join-Path $CertDir 'server.key') -Value $serverKey.ExportPkcs8PrivateKeyPem() -NoNewline
    Protect-File (Join-Path $CertDir 'ca.key')
    Write-Host "Wrote the PostgreSQL CA and server certificate to $CertDir (valid until $($server.NotAfter.ToString('yyyy-MM-dd')))."
}

# ---------------------------------------------------------------- verbs
switch ($Verb) {
    'init' {
        if (Test-Path $EnvFile) { Write-Host ".env exists; kept as it is." }
        else {
            $text = Get-Content (Join-Path $Root '.env.example') -Raw
            $text = [regex]::Replace($text, '(?m)^(PRISM_JWT_SIGNING_KEY)=<generated>', { param($m) "$($m.Groups[1].Value)=$([Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))" })
            $text = [regex]::Replace($text, '(?m)^([A-Z_]+)=<generated>', { param($m) "$($m.Groups[1].Value)=$(New-Secret)" })
            Set-Content -Path $EnvFile -Value $text -NoNewline
            Protect-File $EnvFile
            Write-Host "Wrote .env with generated passwords and signing key."
        }
        if (Test-Path $SecretsFile) { Write-Host "secrets.env exists; kept as it is." }
        else {
            Copy-Item (Join-Path $Root 'secrets.env.example') $SecretsFile
            Protect-File $SecretsFile
            Write-Host "Wrote secrets.env: add your providers' keys there."
        }
        if (Test-Path (Join-Path $CertDir 'server.crt')) { Write-Host "certs/ exists; kept as it is." } else { New-DeploymentCertificates }
        Write-Host "Next: edit config/appsettings.Production.json and secrets.env if you need to, then ./deploy.ps1 up"
    }
    'up' {
        Assert-Initialised
        Invoke-Compose up -d --remove-orphans
        Wait-Ready $Timeout
        Write-Host "Console: $(Get-GatewayUrl)/ui/   (a token: ./deploy.ps1 token -Operator)"
    }
    'down' {
        if ($Volumes) {
            if (-not $Force) { throw 'down -Volumes deletes the database and the models. Add -Force to confirm.' }
            Invoke-Compose down --volumes --remove-orphans
        } else {
            Invoke-Compose down --remove-orphans
        }
    }
    'status' {
        Invoke-Compose ps --all
        try {
            $response = Invoke-WebRequest -Uri "$(Get-GatewayUrl)/health/ready" -TimeoutSec 5 -SkipHttpErrorCheck
            Write-Host "Readiness: $($response.StatusCode)"
        } catch { Write-Host "Readiness: no answer from $(Get-GatewayUrl)" }
    }
    'logs' {
        $arguments = @('logs', '--tail', '200')
        if ($Follow) { $arguments += '--follow' }
        if ($Service) { $arguments += $Service }
        Invoke-Compose @arguments
    }
    'migrate' {
        Assert-Initialised
        if ($DryRun) { Invoke-Compose run --rm migrate migrate --dry-run } else { Invoke-Compose run --rm migrate }
    }
    'token' {
        $settings = Get-Settings
        if ((Get-Setting $settings 'PRISM_JWT_AUTHORITY') -ne '') { throw 'PRISM_JWT_AUTHORITY is set: tokens come from the identity provider, not from this machine.' }
        $key = [Convert]::FromBase64String((Get-Setting $settings 'PRISM_JWT_SIGNING_KEY'))
        if ($key.Length -lt 32) { throw 'PRISM_JWT_SIGNING_KEY must be at least 32 bytes, base64.' }
        $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        $payload = [ordered]@{
            iss = Get-Setting $settings 'PRISM_JWT_ISSUER' 'prism-gateway-local'
            aud = Get-Setting $settings 'PRISM_JWT_AUDIENCE' 'prism-gateway'
            sub = $Subject
            iat = $now; nbf = $now - 60; exp = $now + $Hours * 3600
            prism_tenant = $Tenant
            prism_permission = @($Permission)
        }
        if ($Operator) { $payload['prism_operator'] = 'true' }
        $header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))
        $body = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress)))
        $signature = ConvertTo-Base64Url ([Security.Cryptography.HMACSHA256]::HashData($key, [Text.Encoding]::ASCII.GetBytes("$header.$body")))
        # The token alone on standard output, so that $token = ./deploy.ps1 token works.
        Write-Output "$header.$body.$signature"
    }
    'update' {
        Assert-Initialised
        if (-not $Tag) { throw 'update needs -Tag: a version such as 1.0.0, or a whole image reference.' }
        $image = if ($Tag.Contains('/') -or $Tag.Contains(':')) { $Tag } else { "${DefaultImage}:$Tag" }
        $lines = @(Get-Content $EnvFile)
        if ($lines -match '^PRISM_GATEWAY_IMAGE=') { $lines = $lines -replace '^PRISM_GATEWAY_IMAGE=.*$', "PRISM_GATEWAY_IMAGE=$image" }
        else { $lines += "PRISM_GATEWAY_IMAGE=$image" }
        Set-Content -Path $EnvFile -Value $lines
        Write-Host "Image: $image"
        if (-not $NoPull) { Invoke-Compose pull migrate gateway }
        # The schema first, then the new code (design 07, upgrades): the running gateway keeps working on a schema of the same major version.
        Invoke-Compose run --rm migrate
        Invoke-Compose up -d --remove-orphans gateway
        Wait-Ready $Timeout
    }
    'cli' {
        Assert-Initialised
        if (-not $Rest) { $Rest = @('--help') }
        Invoke-Compose run --rm --no-deps --entrypoint prism-gateway gateway @Rest
    }
}
