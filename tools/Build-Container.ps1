[CmdletBinding()]
param(
    [ValidateSet('podman', 'docker')][string]$Engine = 'podman',
    [ValidateNotNullOrEmpty()][string]$ImageTag = 'localhost/legacy-mongo-proxy:latest',
    [ValidateNotNullOrEmpty()][string]$ArchivePath,
    [ValidateSet('linux/amd64', 'linux/arm64')][string]$Platform,
    [switch]$UseChrootIsolation
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

if ($UseChrootIsolation -and $Engine -ne 'podman') {
    throw '-UseChrootIsolation is supported only with Podman.'
}
Get-Command $Engine -CommandType Application -ErrorAction Stop | Out-Null

$archive = $null
if ($ArchivePath) {
    $archive = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArchivePath)
    if (Test-Path -LiteralPath $archive) {
        throw "Archive path already exists: $archive. Choose a new path or remove the old archive explicitly."
    }
}

function Invoke-Engine {
    param([string[]]$Arguments)
    & $Engine @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Engine failed: $($Arguments[0]) (exit $LASTEXITCODE)"
    }
}

$build = @('build', '--file', (Join-Path $root 'Dockerfile'),
    '--target', 'runtime', '--tag', $ImageTag)
if ($Engine -eq 'podman') { $build += '--layers' }
if ($Platform) { $build += @('--platform', $Platform) }
if ($UseChrootIsolation) { $build += @('--isolation', 'chroot') }
Invoke-Engine -Arguments ($build + $root)
Write-Host "Built runtime image: $ImageTag"

if ($archive) {
    $parent = Split-Path $archive -Parent
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    $save = @('save', '--output', $archive)
    if ($Engine -eq 'podman') { $save += @('--format', 'docker-archive') }
    Invoke-Engine -Arguments ($save + $ImageTag)
    Write-Host "Saved container image: $archive"
}
