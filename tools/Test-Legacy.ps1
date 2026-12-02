[CmdletBinding()]
param(
    [ValidateSet('podman', 'docker')][string]$Engine = 'podman',
    [string[]]$Versions = @('3.2', '3.4', '3.6'),
    [switch]$DisableCgroups,
    [switch]$UseQemu,
    [switch]$ContainerTests,
    [ValidateSet('3.1.0', '3.14.1')][string]$DriverVersion = '3.1.0'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'test\LegacyMongoProxy.Tests\LegacyMongoProxy.Tests.csproj'

function Invoke-Engine {
    param([string[]]$Arguments)
    $result = & $Engine @Arguments
    if ($LASTEXITCODE -ne 0) {
        $result | Out-Host
        throw "$Engine failed: $($Arguments[0]) (exit $LASTEXITCODE)"
    }
    return $result
}

function Wait-Server {
    param([int]$Port)
    for ($i = 0; $i -lt 120; $i++) {
        $client = [System.Net.Sockets.TcpClient]::new()
        try {
            $connect = $client.ConnectAsync('127.0.0.1', $Port)
            if ($connect.Wait(500) -and $client.Connected) { return }
        } catch [System.AggregateException] {
            # A refused connection is expected while mongod starts.
        } finally { $client.Dispose() }
        Start-Sleep -Milliseconds 500
    }
    throw "MongoDB did not start on port $Port."
}

function Invoke-Tests {
    param([string]$Category, [string]$Container)
    $filter = if ($Category -eq 'Unit') { 'Category!=Integration&Category!=Seed' } else { "Category=$Category" }
    if ($ContainerTests) {
        $arguments = @('run', '--rm', '--network', "container:$Container",
            '--env', 'LEGACY_MONGO_PORT=27017', '--env', 'LEGACY_MONGO_PASSWORD')
        if ($Category -eq 'Seed') { $arguments += @('--env', 'LEGACY_MONGO_SEED=1') }
        if ($DisableCgroups) { $arguments += '--cgroups=disabled' }
        Invoke-Engine -Arguments ($arguments + @($testImage, '--filter', $filter))
    } else {
        dotnet test $project --no-build "-p:MongoDbVersion=$DriverVersion" --filter $filter --logger 'console;verbosity=normal'
        if ($LASTEXITCODE -ne 0) { throw "$Category tests failed." }
    }
}

function Wait-Container {
    param([string]$Name)
    for ($i = 0; $i -lt 120; $i++) {
        $lines = Invoke-Engine -Arguments @('logs', '--tail', '100', $Name)
        if ($lines -match 'waiting for connections') { return }
        $running = Invoke-Engine -Arguments @('inspect', '--format', '{{.State.Running}}', $Name)
        if ($running -ne 'true') {
            Invoke-Engine -Arguments @('logs', '--tail', '30', $Name) | Out-Host
            throw "MongoDB container $Name exited before readiness."
        }
        Start-Sleep -Milliseconds 500
    }
    Invoke-Engine -Arguments @('logs', '--tail', '30', $Name) | Out-Host
    throw "MongoDB container $Name did not become ready."
}

$saved = @{}
foreach ($key in @('LEGACY_MONGO_PORT', 'LEGACY_MONGO_PASSWORD', 'LEGACY_MONGO_SEED')) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
Push-Location $root
$testImage = "localhost/legacy-mongo-tests:$([Guid]::NewGuid().ToString('N').Substring(0, 12))"
$imageCreated = $false
try {
    dotnet build LegacyMongoProxy.slnx "-p:MongoDbVersion=$DriverVersion"
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if ($ContainerTests) {
        $build = @('build', '--target', 'tests', '--tag', $testImage, '--build-arg', "MONGO_DRIVER_VERSION=$DriverVersion")
        if ($Engine -eq 'podman') { $build += '--layers' }
        if ($Engine -eq 'podman' -and $DisableCgroups) { $build += @('--isolation', 'chroot') }
        Invoke-Engine -Arguments ($build + '.') | Out-Host
        $imageCreated = $true
    }
    $unitTestsRun = $false
    foreach ($version in $Versions) {
        if ($version -notin @('3.2', '3.4', '3.6')) { throw "Unsupported version: $version" }
        $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
        $name = "legacy-mongo-test-$suffix"
        $volume = "legacy-mongo-test-data-$suffix"
        $created = $false
        $volumeCreated = $false
        $env:LEGACY_MONGO_PASSWORD = [Guid]::NewGuid().ToString('N')
        try {
            Invoke-Engine -Arguments @('volume', 'create', $volume) | Out-Null
            $volumeCreated = $true
            $common = @('run', '--detach', '--platform', 'linux/amd64', '--name', $name,
                '--publish', '127.0.0.1::27017', '--volume', "${volume}:/data/db")
            if ($DisableCgroups) { $common += '--cgroups=disabled' }
            if ($UseQemu) {
                $common += @('--mount', 'type=bind,src=/usr/bin/qemu-x86_64-static,dst=/qemu-x86_64-static,ro',
                    '--entrypoint', '/qemu-x86_64-static')
            } else { $common += @('--entrypoint', '/usr/bin/mongod') }
            $command = @("docker.io/library/mongo:$version")
            if ($UseQemu) { $command += '/usr/bin/mongod' }
            $command += @('--bind_ip', '0.0.0.0', '--nojournal', '--wiredTigerCacheSizeGB', '1')
            Invoke-Engine -Arguments ($common + $command) | Out-Null
            $created = $true
            $mapping = Invoke-Engine -Arguments @('port', $name, '27017/tcp')
            $env:LEGACY_MONGO_PORT = ($mapping | Select-Object -First 1).Split(':')[-1]
            if ($ContainerTests) { Wait-Container -Name $name }
            else { Wait-Server -Port ([int]$env:LEGACY_MONGO_PORT) }
            if (-not $unitTestsRun) {
                Invoke-Tests -Category Unit -Container $name
                $unitTestsRun = $true
            }
            $env:LEGACY_MONGO_SEED = '1'
            Write-Host "Seeding isolated MongoDB $version (no authentication during setup only)"
            Invoke-Tests -Category Seed -Container $name
            Remove-Item Env:\LEGACY_MONGO_SEED
            Invoke-Engine -Arguments @('stop', '--time', '15', $name) | Out-Null
            Invoke-Engine -Arguments @('rm', '--volumes', $name) | Out-Null
            $created = $false
            Invoke-Engine -Arguments ($common + $command + '--auth') | Out-Null
            $created = $true
            $mapping = Invoke-Engine -Arguments @('port', $name, '27017/tcp')
            $env:LEGACY_MONGO_PORT = ($mapping | Select-Object -First 1).Split(':')[-1]
            if ($ContainerTests) { Wait-Container -Name $name }
            else { Wait-Server -Port ([int]$env:LEGACY_MONGO_PORT) }
            Write-Host "Testing MongoDB $version with MongoDB.Driver $DriverVersion and read-only SCRAM-SHA-1 credentials"
            Invoke-Tests -Category Integration -Container $name
        } finally {
            if ($created) { Invoke-Engine -Arguments @('rm', '--force', '--volumes', $name) | Out-Null }
            if ($volumeCreated) { Invoke-Engine -Arguments @('volume', 'rm', $volume) | Out-Null }
        }
    }
} finally {
    if ($imageCreated) { Invoke-Engine -Arguments @('image', 'rm', $testImage) | Out-Null }
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    Pop-Location
}
