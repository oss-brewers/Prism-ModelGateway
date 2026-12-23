#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Builds the gateway image and pushes it to GitHub Container Registry as ghcr.io/oss-brewers/prism-modelgateway.

.DESCRIPTION
    Builds src/Prism.Gateway.Host/Dockerfile (the host, the prism-gateway tool and the operator console) with fresh base images and the OCI labels
    of the version and commit, tags it :<version> and, unless -NoLatest, :latest, logs in to ghcr.io with the GitHub CLI's token and pushes.
    The image's source label names https://github.com/oss-brewers/Prism-ModelGateway, so GitHub links the package to that repository.

    Needs: docker, git, and the GitHub CLI signed in to an account that may write packages of oss-brewers (gh auth refresh -s write:packages).
    The token goes to docker on standard input; it is never printed or put on a command line.

.EXAMPLE
    ./deploy/publish-image.ps1                      # the version of Directory.Build.props
    ./deploy/publish-image.ps1 -Version 1.0.0
    ./deploy/publish-image.ps1 -NoPush              # build and tag only
#>
[CmdletBinding()]
param(
    # The image's version tag; by default the <Version> of Directory.Build.props.
    [string] $Version,
    [string] $Image = 'ghcr.io/oss-brewers/prism-modelgateway',
    # Do not move :latest (for a pre-release or a rebuild of an older version).
    [switch] $NoLatest,
    # Build and tag, but do not log in or push.
    [switch] $NoPush
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Invoke-Native([string] $What, [scriptblock] $Body) {
    & $Body
    if ($LASTEXITCODE -ne 0) { throw "$What failed with exit code $LASTEXITCODE" }
}

if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "'$Version' is not a version such as 1.0.0 or 1.0.0-alpha.1." }

$revision = (git -C $root rev-parse HEAD 2>$null)
if (-not $revision) { $revision = 'unknown' }
$dirty = (git -C $root status --porcelain -- . 2>$null)
if ($dirty) { Write-Warning "The working tree has uncommitted changes: the image's revision label ($revision) will not describe it exactly." }

$tags = @("${Image}:$Version")
if (-not $NoLatest) { $tags += "${Image}:latest" }
$tagArguments = @($tags | ForEach-Object { '-t', $_ })

Write-Host "Building $($tags -join ', ') from $revision"
Invoke-Native 'docker build' {
    docker build --pull -f (Join-Path $root 'src/Prism.Gateway.Host/Dockerfile') @tagArguments `
        --build-arg "VERSION=$Version" --build-arg "REVISION=$revision" --build-arg "CREATED=$([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))" `
        $root
}

if ($NoPush) { Write-Host "Built $($tags -join ', '); not pushed (-NoPush)."; return }

$registry = ($Image -split '/')[0]
$user = (gh api user --jq .login)
if ($LASTEXITCODE -ne 0 -or -not $user) { throw 'The GitHub CLI is not signed in: run gh auth login, then gh auth refresh -s write:packages.' }
Write-Host "Logging in to $registry as $user"
Invoke-Native 'docker login' { gh auth token | docker login $registry --username $user --password-stdin }
try {
    foreach ($tag in $tags) {
        Write-Host "Pushing $tag"
        Invoke-Native "docker push $tag" { docker push $tag }
    }
} finally {
    docker logout $registry | Out-Null
}
$digest = docker image inspect $tags[0] --format '{{index .RepoDigests 0}}'
Write-Host "Pushed: $digest" -ForegroundColor Green
Write-Host "A new package is private: make it public, if it should be, at https://github.com/orgs/oss-brewers/packages/container/package/$(($Image -split '/')[-1])/settings"
