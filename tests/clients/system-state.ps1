<#
.SYNOPSIS
Prints the OS trust stores and system proxy settings in a stable, comparable form.

.DESCRIPTION
Run it before and after a test and compare the output to check that the test didn't
trust a certificate or change the system proxy. Supports macOS and Windows.

- macOS: the SHA-1 hashes of the certificates in the system and user keychains, the
  admin and user trust settings, and the proxy settings of every network service.
- Windows: the thumbprints of the certificates in every CurrentUser and LocalMachine
  store, the WinINET proxy settings of the current user and the WinHTTP proxy.
#>
$ErrorActionPreference = 'Stop'

function Write-Section([string]$Name, [object[]]$Lines) {
    "## $Name"
    $Lines | ForEach-Object { "$_".TrimEnd() } | Where-Object { $_ -ne '' }
}

# Native commands that report "nothing found" with a non-zero exit code
function Invoke-Native([scriptblock]$Command) {
    $output = & $Command 2>&1 | ForEach-Object { "$_" }
    $global:LASTEXITCODE = 0
    $output
}

if ($IsMacOS) {
    $keychains = @('/Library/Keychains/System.keychain') +
        (Invoke-Native { security list-keychains -d user } | ForEach-Object { $_.Trim().Trim('"') })
    foreach ($keychain in $keychains | Sort-Object -Unique) {
        Write-Section "Keychain $keychain" (Invoke-Native { security find-certificate -a -Z $keychain } |
            Where-Object { $_ -like 'SHA-1 hash:*' } | Sort-Object)
    }
    Write-Section 'Admin trust settings' (Invoke-Native { security dump-trust-settings -d })
    Write-Section 'User trust settings' (Invoke-Native { security dump-trust-settings })
    Write-Section 'Effective proxy (scutil --proxy)' (Invoke-Native { scutil --proxy })
    $services = Invoke-Native { networksetup -listallnetworkservices } | Select-Object -Skip 1 |
        ForEach-Object { $_.TrimStart('*') }
    foreach ($service in $services) {
        Write-Section "Network service $service" @(
            Invoke-Native { networksetup -getwebproxy $service }
            Invoke-Native { networksetup -getsecurewebproxy $service }
            Invoke-Native { networksetup -getsocksfirewallproxy $service }
            Invoke-Native { networksetup -getautoproxyurl $service }
            Invoke-Native { networksetup -getproxyautodiscovery $service }
            Invoke-Native { networksetup -getproxybypassdomains $service }
        )
    }
}
elseif ($IsWindows) {
    foreach ($location in 'CurrentUser', 'LocalMachine') {
        foreach ($store in Get-ChildItem "Cert:\$location" | Sort-Object Name) {
            $path = "Cert:\$location\$($store.Name)"
            Write-Section $path (Get-ChildItem $path |
                ForEach-Object Thumbprint | Sort-Object)
        }
    }
    $internetSettings = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $settings = Get-ItemProperty $internetSettings
    Write-Section 'WinINET proxy (current user)' ('ProxyEnable', 'ProxyServer', 'ProxyOverride', 'AutoConfigURL', 'AutoDetect' |
        ForEach-Object { "$_=$($settings.$_)" })
    $connections = Get-ItemProperty "$internetSettings\Connections" -ErrorAction SilentlyContinue
    Write-Section 'WinINET connections (current user)' ($connections.PSObject.Properties |
        Where-Object { $_.Value -is [byte[]] } |
        ForEach-Object { "$($_.Name)=$([Convert]::ToHexString($_.Value))" } | Sort-Object)
    Write-Section 'WinHTTP proxy' (Invoke-Native { netsh winhttp show proxy })
}
else {
    throw 'system-state.ps1 supports macOS and Windows.'
}
