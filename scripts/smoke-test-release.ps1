# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

<#
.SYNOPSIS
Smoke-tests an extracted Dev Proxy release on the machine it runs on.

.DESCRIPTION
Verifies that the release reports the expected version, creates a config file
from the bundled templates, and starts with a bundled plugin (MockResponsePlugin)
that answers a request sent through the proxy. The proxy runs detached on a
random port, without registering as the system proxy or trusting its root
certificate, and is stopped when the script ends.

.EXAMPLE
./smoke-test-release.ps1 -ReleasePath ./dev-proxy-win-arm64-v4.1.0 -Version 4.1.0 -Architecture Arm64
#>
param(
    [Parameter(Mandatory)]
    [string]$ReleasePath,
    [Parameter(Mandatory)]
    [string]$Version,
    # Expected OS and executable architecture, e.g. Arm64 or X64. Skipped when omitted.
    [string]$Architecture
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ReleasePath = (Resolve-Path $ReleasePath).Path
$Version = $Version.TrimStart('v')
$isBeta = $Version.Contains('-')
$exeName = ($isBeta ? 'devproxy-beta' : 'devproxy') + ($IsWindows ? '.exe' : '')
$exe = Join-Path $ReleasePath $exeName
if (-not (Test-Path $exe)) {
    throw "Executable $exeName not found in $ReleasePath"
}

if ($Architecture) {
    $osArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    if ($osArchitecture -ne $Architecture) {
        throw "Expected to run on $Architecture but the OS architecture is $osArchitecture"
    }
    if ($IsWindows) {
        $machineTypes = @{ X64 = 0x8664; X86 = 0x14c; Arm64 = 0xAA64 }
        $bytes = [System.IO.File]::ReadAllBytes($exe)
        $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
        $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
        if ($machine -ne $machineTypes[$Architecture]) {
            throw ("Expected a {0} executable but {1} has machine type 0x{2:X}" -f $Architecture, $exeName, $machine)
        }
    }
    Write-Host "✅ Running natively on $Architecture"
}

function Get-ProxyProcess {
    Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) "devproxy-smoke-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
# Keep the generated root certificate out of the user's profile.
$inheritedCertPath = $env:DEV_PROXY_CERT_PATH
$env:DEV_PROXY_CERT_PATH = Join-Path $work 'rootCert.pfx'
# Let the instance generate a disposable API token instead of reusing an inherited one.
$inheritedApiToken = $env:DEV_PROXY_API_TOKEN
Remove-Item Env:DEV_PROXY_API_TOKEN -ErrorAction SilentlyContinue
$proxyPid = $null
$preexistingPids = $null
$logFile = $null
$succeeded = $false

try {
    $reportedVersion = (& $exe --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "$exeName --version exited with $LASTEXITCODE"
    }
    if ($reportedVersion -ne $Version) {
        throw "Expected version $Version but $exeName --version returned '$reportedVersion'"
    }
    Write-Host "✅ --version returned $reportedVersion"

    Push-Location $work
    try {
        & $exe config new smoke-new.json | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "$exeName config new exited with $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
    $newConfig = Join-Path $work 'smoke-new.json'
    if (-not (Test-Path $newConfig) -or -not (Get-Content $newConfig -Raw | ConvertFrom-Json).PSObject.Properties['plugins']) {
        throw "config new didn't create a config file with plugins"
    }
    Write-Host '✅ config new created a config file'

    $mockUrl = 'http://devproxy-smoke.test/mocked'
    @{
        mocks = @(
            @{
                request  = @{ url = $mockUrl }
                response = @{
                    statusCode = 200
                    headers    = @(@{ name = 'X-Smoke-Mock'; value = 'yes' })
                    body       = @{ mocked = $true }
                }
            }
        )
    } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $work 'mocks.json')
    $configFile = Join-Path $work 'devproxyrc.json'
    @{
        plugins                = @(
            @{
                name          = 'MockResponsePlugin'
                enabled       = $true
                pluginPath    = '~appFolder/plugins/DevProxy.Plugins.dll'
                configSection = 'mockResponsePlugin'
            }
        )
        urlsToWatch            = @('http://devproxy-smoke.test/*')
        mockResponsePlugin     = @{ mocksFile = 'mocks.json' }
        logLevel               = 'information'
        newVersionNotification = 'none'
        validateSchemas        = $false
    } | ConvertTo-Json -Depth 10 | Set-Content $configFile

    # On a startup timeout --detach reports no PID but leaves the daemon running,
    # so remember which instances of this executable already existed.
    $preexistingPids = @(Get-ProxyProcess | ForEach-Object Id)
    $started = & $exe --config-file $configFile --detach --output json `
        --as-system-proxy false --install-cert false --no-first-run --port 0 --api-port 0
    $startExitCode = $LASTEXITCODE
    $instance = $started |
        ForEach-Object { try { $_ | ConvertFrom-Json } catch { $null } } |
        Where-Object { $_ -is [System.Management.Automation.PSCustomObject] } |
        ForEach-Object { $_.PSObject.Properties['data'] ? $_.data : $_ } |
        Where-Object { $_ -and ($_.PSObject.Properties['ProxyUrl'] -or $_.PSObject.Properties['proxyUrl']) } |
        Select-Object -First 1
    if ($startExitCode -ne 0 -or -not $instance) {
        $started | Out-Host
        throw "Dev Proxy didn't start (exit code $startExitCode)"
    }
    $proxyPid = $instance.Pid ?? $instance.pid
    $proxyUrl = $instance.ProxyUrl ?? $instance.proxyUrl
    $logFile = $instance.LogFile ?? $instance.logFile
    Write-Host "Dev Proxy started at $proxyUrl (PID $proxyPid)"

    $response = Invoke-WebRequest -Uri $mockUrl -Proxy $proxyUrl -UseBasicParsing -TimeoutSec 30
    $mockHeader = $response.Headers['X-Smoke-Mock']
    if ($response.StatusCode -ne 200 -or "$mockHeader" -ne 'yes' -or -not ($response.Content | ConvertFrom-Json).mocked) {
        throw "Expected the mocked response from MockResponsePlugin but got $($response.StatusCode): $($response.Content)"
    }
    Write-Host '✅ MockResponsePlugin returned the mocked response'

    $succeeded = $true
}
finally {
    if ($proxyPid) {
        & $exe stop --pid $proxyPid | Out-Host
        if ($LASTEXITCODE -ne 0) {
            # --force verifies the recorded process identity, so a reused PID isn't killed.
            & $exe stop --force --pid $proxyPid | Out-Host
        }
    }
    elseif ($null -ne $preexistingPids) {
        Get-ProxyProcess | Where-Object Id -NotIn $preexistingPids | ForEach-Object {
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
            $_.WaitForExit(10000) | Out-Null
        }
    }
    if (-not $succeeded -and $logFile -and (Test-Path $logFile)) {
        Write-Host '--- Dev Proxy log ---'
        Get-Content $logFile | Out-Host
    }
    if ($inheritedCertPath) {
        $env:DEV_PROXY_CERT_PATH = $inheritedCertPath
    }
    else {
        Remove-Item Env:DEV_PROXY_CERT_PATH -ErrorAction SilentlyContinue
    }
    if ($inheritedApiToken) {
        $env:DEV_PROXY_API_TOKEN = $inheritedApiToken
    }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
