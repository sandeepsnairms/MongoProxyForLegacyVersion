#requires -Version 7.5
<#
.SYNOPSIS
Builds and deploys a TLS-protected, authenticated read-only MongoDB proxy.
.DESCRIPTION
Requires a running Linux-container engine. Supply a source read-only account,
an existing data collection and either an issued PFX or explicit local test
certificate creation. The smoke check validates TLS and performs ping,
buildInfo and find using MongoDB.Driver. No source data is written.
Secrets are forwarded by environment-variable name, never command-line value.
Container administrators can still inspect the deployed environment.
#>
[CmdletBinding(DefaultParameterSetName = 'Certificate')]
param(
    [ValidateSet('podman', 'docker')][string]$Engine = 'podman',
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$BackendHost,
    [ValidateRange(1, 65535)][int]$BackendPort = 27017,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Database,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Collection,
    [ValidateNotNullOrEmpty()][string]$AuthenticationDatabase = 'admin',
    [ValidateSet('MongoCr', 'ScramSha1')][string]$AuthenticationMode = 'MongoCr',
    [PSCredential]$Credential,
    [Parameter(Mandatory, ParameterSetName = 'Certificate')][string]$PfxPath,
    [Parameter(Mandatory, ParameterSetName = 'LocalCertificate')][switch]$CreateLocalCertificate,
    [Parameter(ParameterSetName = 'LocalCertificate')][switch]$TrustLocalCertificate,
    [SecureString]$PfxPassword,
    [string]$ClientCaPath,
    [ValidateNotNullOrEmpty()][string]$ClientHost = 'localhost',
    [ValidateNotNullOrEmpty()][string]$PublishAddress = '127.0.0.1',
    [ValidateRange(1, 65535)][int]$HostPort = 27026,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_.-]*$')][string]$ContainerName = 'legacy-read-proxy26',
    [ValidateNotNullOrEmpty()][string]$ImageTag = 'localhost/legacy-mongo-proxy:latest',
    [ValidateNotNullOrEmpty()][string]$SmokeImageTag = 'localhost/legacy-mongo-proxy-smoke:latest',
    [switch]$BackendTls,
    [string]$BackendTlsServerName,
    [switch]$SkipBuild,
    [switch]$SkipHostReachabilityCheck,
    [switch]$UseChrootIsolation,
    [switch]$DisableCgroups
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Get-Command $Engine -CommandType Application -ErrorAction Stop | Out-Null
if (($UseChrootIsolation -or $DisableCgroups) -and $Engine -ne 'podman') {
    throw 'Chroot isolation and disabled cgroups are Podman-specific.'
}
if ($TrustLocalCertificate -and -not $IsWindows) {
    throw 'Automatic certificate trust is supported only in the Windows current-user store; install the public certificate on other clients explicitly.'
}
$address = $null
if (-not [Net.IPAddress]::TryParse($PublishAddress, [ref]$address)) {
    throw 'PublishAddress must be an IP address.'
}
if ($CreateLocalCertificate -and
    (-not [Net.IPAddress]::IsLoopback($address) -or $ClientHost -notin @('localhost', '127.0.0.1', '::1'))) {
    throw 'Generated local test certificates require a loopback publish address and client hostname.'
}

function Invoke-Engine {
    param([string[]]$Arguments)
    $result = & $Engine @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Engine failed: $($Arguments[0]) (exit $LASTEXITCODE)." }
    return $result
}

Invoke-Engine @('info', '--format', '{{json .}}') | Out-Null
if ([Net.IPAddress]::IsLoopback($address) -and $ClientHost -in @('localhost', '127.0.0.1', '::1')) {
    $probe = [Net.Sockets.TcpListener]::new($address, $HostPort)
    try { $probe.Start() }
    catch [Net.Sockets.SocketException] { throw "Local port $HostPort is unavailable; choose an unused HostPort." }
    finally { $probe.Stop() }
}
$existing = Invoke-Engine @('ps', '--all', '--format', '{{.Names}}')
if ($existing -contains $ContainerName) { throw "Container $ContainerName already exists; choose a new name or remove it explicitly." }
$certificateVolume = "$ContainerName-certificates"
$volumes = Invoke-Engine @('volume', 'ls', '--format', '{{.Name}}')
if ($volumes -contains $certificateVolume) { throw "Volume $certificateVolume already exists; choose a new container name." }
if (-not $Credential) { $Credential = Get-Credential -Message 'Source read-only MongoDB account' }
if (-not $Credential -or $Credential.Password.Length -eq 0) { throw 'A source credential with a nonempty password is required.' }
if (-not $PfxPassword) { $PfxPassword = Read-Host 'Frontend PFX password' -AsSecureString }
if ($PfxPassword.Length -eq 0) { throw 'Use a nonempty PFX password.' }
$plainPfxPassword = [PSCredential]::new('pfx', $PfxPassword).GetNetworkCredential().Password

if ($CreateLocalCertificate) {
    $directory = Join-Path $root "artifacts\deploy\$ContainerName"
    if (Test-Path -LiteralPath $directory) { throw "Certificate directory already exists: $directory." }
    New-Item -ItemType Directory -Path $directory | Out-Null
    if ($IsWindows) {
        $acl = Get-Acl -LiteralPath $directory
        $acl.SetAccessRuleProtection($true, $false)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
            'ContainerInherit,ObjectInherit', 'None', 'Allow'))
        Set-Acl -LiteralPath $directory -AclObject $acl
    } else {
        & chmod 700 $directory
        if ($LASTEXITCODE -ne 0) { throw 'Cannot protect the local certificate directory.' }
    }
    $PfxPath = Join-Path $directory 'proxy.pfx'
    $ClientCaPath = Join-Path $directory 'proxy-public.cer'
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=localhost', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddDnsName('localhost')
        $san.AddIpAddress([Net.IPAddress]::Loopback)
        $san.AddIpAddress([Net.IPAddress]::IPv6Loopback)
        $request.CertificateExtensions.Add($san.Build())
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true))
        $usage = [Security.Cryptography.OidCollection]::new()
        $null = $usage.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage, $true))
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays(30))
        try {
            [IO.File]::WriteAllBytes($PfxPath, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $plainPfxPassword))
            [IO.File]::WriteAllBytes($ClientCaPath, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        } finally { $certificate.Dispose() }
    } finally { $rsa.Dispose() }
}
$PfxPath = (Resolve-Path -LiteralPath $PfxPath).Path
if ($ClientCaPath) { $ClientCaPath = (Resolve-Path -LiteralPath $ClientCaPath).Path }
$pfx = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile(
    $PfxPath, $plainPfxPassword, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
try {
    if (-not $pfx.HasPrivateKey -or -not $pfx.MatchesHostname($ClientHost, $true, $false)) {
        throw 'The PFX must have a private key and a SAN matching ClientHost.'
    }
} finally { $pfx.Dispose() }
if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'Build-Container.ps1') -Engine $Engine -ImageTag $ImageTag -UseChrootIsolation:$UseChrootIsolation
    $build = @('build', '--file', (Join-Path $root 'Dockerfile'), '--target', 'smoke', '--tag', $SmokeImageTag)
    if ($Engine -eq 'podman') { $build += '--layers' }
    if ($UseChrootIsolation) { $build += @('--isolation', 'chroot') }
    Invoke-Engine ($build + $root) | Out-Host
}
foreach ($image in @($ImageTag, $SmokeImageTag)) {
    Invoke-Engine @('image', 'inspect', '--format', '{{.Id}}', $image) | Out-Null
}
$saved = @{}
$settings = @{
    Proxy__FrontendCertificatePassword = $plainPfxPassword
    SMOKE_USERNAME = $Credential.UserName
    SMOKE_PASSWORD = $Credential.GetNetworkCredential().Password
}
if ($AuthenticationMode -eq 'MongoCr') {
    $settings.Proxy__MongoCrCredentials__0__Database = $AuthenticationDatabase
    $settings.Proxy__MongoCrCredentials__0__Username = $Credential.UserName
    $settings.Proxy__MongoCrCredentials__0__Password = $settings.SMOKE_PASSWORD
}
$created = $false
$volumeCreated = $false
$success = $false
try {
    foreach ($key in $settings.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $settings[$key])
    }
    Invoke-Engine @('volume', 'create', $certificateVolume) | Out-Null
    $volumeCreated = $true
    $helper = @('run', '--rm', '--ulimit', 'core=0:0', '--network', 'none', '--user', '0',
        '--mount', "type=bind,src=$PfxPath,dst=/input/proxy.pfx,readonly",
        '--volume', "${certificateVolume}:/certs", '--entrypoint', '/bin/sh')
    if ($ClientCaPath) { $helper += @('--mount', "type=bind,src=$ClientCaPath,dst=/input/client-ca.cer,readonly") }
    if ($DisableCgroups) { $helper += '--cgroups=disabled' }
    $copy = 'umask 077 && cp /input/proxy.pfx /certs/proxy.pfx && chown "$APP_UID:$APP_UID" /certs/proxy.pfx && chmod 400 /certs/proxy.pfx'
    if ($ClientCaPath) { $copy += ' && cp /input/client-ca.cer /certs/client-ca.cer && chmod 444 /certs/client-ca.cer' }
    Invoke-Engine ($helper + @($ImageTag, '-c', $copy)) | Out-Null
    $publish = if ($address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetworkV6) {
        "[${PublishAddress}]:${HostPort}:27017"
    } else { "${PublishAddress}:${HostPort}:27017" }
    $run = @('create', '--name', $ContainerName, '--ulimit', 'core=0:0',
        '--restart', 'unless-stopped', '--publish', $publish,
        '--volume', "${certificateVolume}:/certs:ro",
        '--env', "Proxy__BackendHost=$BackendHost", '--env', "Proxy__BackendPort=$BackendPort",
        '--env', 'Proxy__FrontendCertificatePath=/certs/proxy.pfx', '--env', 'Proxy__FrontendCertificatePassword')
    if ($BackendTls) { $run += @('--env', 'Proxy__BackendTls=true') }
    if ($BackendTlsServerName) { $run += @('--env', "Proxy__BackendTlsServerName=$BackendTlsServerName") }
    if ($AuthenticationMode -eq 'MongoCr') {
        foreach ($key in $settings.Keys | Where-Object { $_ -like 'Proxy__MongoCrCredentials*' }) { $run += @('--env', $key) }
    }
    if ($DisableCgroups) { $run += '--cgroups=disabled' }
    Invoke-Engine ($run + $ImageTag) | Out-Null
    $created = $true
    Invoke-Engine @('start', $ContainerName) | Out-Null
    for ($i = 0; $i -lt 30; $i++) {
        $state = Invoke-Engine @('inspect', '--format', '{{.State.Running}}', $ContainerName)
        if ($state -ne 'true') { throw 'Proxy exited during startup; check certificate permissions and configuration.' }
        $logs = Invoke-Engine @('logs', '--tail', '10', $ContainerName)
        if ($logs -match 'listening') { break }
        if ($i -eq 29) { throw 'Proxy startup timed out.' }
        Start-Sleep -Seconds 1
    }
    $smoke = @('run', '--rm', '--ulimit', 'core=0:0', '--network', "container:$ContainerName",
        '--env', "SMOKE_HOST=$ClientHost", '--env', "SMOKE_AUTH_DATABASE=$AuthenticationDatabase",
        '--env', "SMOKE_DATABASE=$Database", '--env', "SMOKE_COLLECTION=$Collection",
        '--env', 'SMOKE_USERNAME', '--env', 'SMOKE_PASSWORD')
    if ($ClientCaPath) {
        $smoke += @('--volume', "${certificateVolume}:/certs:ro", '--env', 'SMOKE_CA_PATH=/certs/client-ca.cer')
    }
    if ($DisableCgroups) { $smoke += '--cgroups=disabled' }
    $result = Invoke-Engine ($smoke + $SmokeImageTag) | ConvertFrom-Json
    if ($SkipHostReachabilityCheck) {
        Write-Warning 'Host endpoint check explicitly skipped; TLS/authentication/read passed only inside the container network. Verify client reachability separately.'
    } else {
        $connection = [Net.Sockets.TcpClient]::new()
        try {
            $connection.ConnectAsync($ClientHost, $HostPort).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
            Write-Host 'Published client endpoint accepted a TCP connection; TLS/authentication/read were verified inside the container network.'
        } catch [Net.Sockets.SocketException], [TimeoutException] {
            throw 'The published client endpoint is not reachable from this machine. Check engine port forwarding, DNS and firewalls. Use -SkipHostReachabilityCheck only if you will verify client connectivity separately.'
        } finally { $connection.Dispose() }
    }
    if ($TrustLocalCertificate) {
        $store = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'CurrentUser')
        $public = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile($ClientCaPath)
        try { $store.Open('ReadWrite'); $store.Add($public) }
        finally { $store.Dispose(); $public.Dispose() }
        Write-Host 'Trusted the generated local certificate in this Windows user account only.'
    }
    $success = $true
    $uriHost = if ($ClientHost.Contains(':')) { "[$ClientHost]" } else { $ClientHost }
    $user = [Uri]::EscapeDataString($Credential.UserName)
    $auth = [Uri]::EscapeDataString($AuthenticationDatabase)
    $db = [Uri]::EscapeDataString($Database)
    Write-Host "Verified source $($result.sourceVersion); read $($result.documentsRead) document(s)."
    Write-Host "Container: $ContainerName; certificate volume: $certificateVolume"
    Write-Host "Connection string (supply the URL-encoded source password): mongodb://${user}:<password>@${uriHost}:${HostPort}/${db}?authSource=$auth&authMechanism=SCRAM-SHA-1&directConnection=true&retryWrites=false&tls=true"
    if ($CreateLocalCertificate) { Write-Host "Public test certificate: $ClientCaPath (install on other clients explicitly; expires in 30 days)." }
}
finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    $plainPfxPassword = $null
    if (-not $success) {
        if ($created) { Invoke-Engine @('rm', '--force', $ContainerName) | Out-Null }
        if ($volumeCreated) { Invoke-Engine @('volume', 'rm', $certificateVolume) | Out-Null }
    }
}
