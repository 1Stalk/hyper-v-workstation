<#
.SYNOPSIS
    Host-Proxy-Manager.ps1 - External SOCKS5 Proxy & DNS Leak-Free Routing Manager for Hyper-V Gaming VMs.
.DESCRIPTION
    Provides host-side transparent SOCKS5 proxy routing via sing-box (WFP + gVisor TUN).
    Ensures 100% clean guest VM without any installed proxy software.
    Guarantees hardware-level kill-switch by disconnecting the direct internet vSwitch adapter,
    and prevents DNS leaks by enforcing remote DNS resolution via SOCKS5 proxy endpoints.
#>

[CmdletBinding()]
param()

$Script:RootDir = Split-Path -Parent $PSScriptRoot
$Script:ConfigDir = Join-Path $Script:RootDir "config"
$Script:ProfilesFile = Join-Path $Script:ConfigDir "proxy-profiles.json"
$Script:SingBoxDir = Join-Path $Script:RootDir "tools\sing-box"
$Script:SingBoxExe = Join-Path $Script:SingBoxDir "sing-box.exe"
$Script:SingBoxCfg = Join-Path $Script:ConfigDir "sing-box.json"
$Script:SingBoxLog = Join-Path $Script:SingBoxDir "sing-box.log"
$Script:GuestWatchdog = Join-Path $PSScriptRoot "guest\ensure_static_ip.ps1"

# Default VM Static IPs mapping
$Script:VMIPMap = @{
    "Gaming-VM1" = "192.168.100.11"
    "Gaming-VM2" = "192.168.100.12"
    "Gaming-VM3" = "192.168.100.13"
    "Gaming-VM4" = "192.168.100.14"
    "Gaming-VM5" = "192.168.100.15"
    "Gaming-VM6" = "192.168.100.16"
}

function Ensure-Directories {
    if (-not (Test-Path $Script:ConfigDir)) { New-Item -ItemType Directory -Path $Script:ConfigDir -Force | Out-Null }
    if (-not (Test-Path $Script:SingBoxDir)) { New-Item -ItemType Directory -Path $Script:SingBoxDir -Force | Out-Null }
}

function Repair-DuplicateProxyProfileIds($configObj) {
    if (-not $configObj -or -not $configObj.profiles) { return $false }
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $changed = $false
    foreach ($p in $configObj.profiles) {
        if (-not $p) { continue }
        $id = [string]$p.id
        if ([string]::IsNullOrWhiteSpace($id) -or -not $seen.Add($id)) {
            $nextIdx = 1
            do {
                $candidate = "proxy-$nextIdx"
                $nextIdx++
            } while ($seen.Contains($candidate))
            $p.id = $candidate
            [void]$seen.Add($candidate)
            $changed = $true
        }
    }
    return $changed
}

function Get-ProxyConfig {
    Ensure-Directories
    if (Test-Path $Script:ProfilesFile) {
        try {
            $parsed = Get-Content $Script:ProfilesFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($parsed -and (Repair-DuplicateProxyProfileIds $parsed)) {
                Save-ProxyConfig $parsed
            }
            return $parsed
        } catch {
            Write-Warning "Failed to parse $Script:ProfilesFile : $_"
        }
    }
    
    $exampleFile = Join-Path $Script:ConfigDir "proxy-profiles.example.json"
    if (Test-Path $exampleFile) {
        try {
            Copy-Item -Path $exampleFile -Destination $Script:ProfilesFile -Force
            return Get-Content $Script:ProfilesFile -Raw -Encoding UTF8 | ConvertFrom-Json
        } catch {}
    }

    # Default clean configuration if template is absent
    $defaultCfg = [PSCustomObject]@{
        profiles = @()
        assignments = [PSCustomObject]@{}
    }
    Save-ProxyConfig $defaultCfg
    return $defaultCfg
}

function Save-ProxyConfig($configObj) {
    Ensure-Directories
    $json = $configObj | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($Script:ProfilesFile, $json, [System.Text.UTF8Encoding]::new($true))
}

function Test-ProxyEndpoint {
    param(
        [Parameter(Mandatory=$true)][string]$Server,
        [Parameter(Mandatory=$true)][int]$Port,
        [string]$Username,
        [string]$Password,
        [int]$TimeoutSec = 6
    )

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $result = [PSCustomObject]@{
        Success = $false
        IP = $null
        Country = $null
        City = $null
        ISP = $null
        LatencyMs = 0
        Error = $null
    }

    try {
        # 1. TCP Socket Ping
        $client = New-Object System.Net.Sockets.TcpClient
        $connectTask = $client.ConnectAsync($Server, $Port)
        if (-not $connectTask.Wait($TimeoutSec * 1000)) {
            $client.Close()
            throw "Connection timed out after ${TimeoutSec}s to $Server ($Port)"
        }
        $sw.Stop()
        $result.LatencyMs = [int]$sw.ElapsedMilliseconds
        $client.Close()

        # 2. Curl HTTP / GeoIP via socks5h (remote DNS resolve at proxy endpoint)
        $proxyUrl = if ($Username -and $Password) {
            "socks5h://" + $Username + ":" + $Password + "@" + $Server + ":" + $Port
        } else {
            "socks5h://" + $Server + ":" + $Port
        }

        $curlCmd = "curl.exe -s --max-time $TimeoutSec -x $proxyUrl https://ipinfo.io/json"
        $rawJson = Invoke-Expression $curlCmd 2>$null
        if ($rawJson) {
            $info = $rawJson | ConvertFrom-Json -ErrorAction SilentlyContinue
            if ($info -and $info.ip) {
                $result.Success = $true
                $result.IP = $info.ip
                $result.Country = $info.country
                $result.City = $info.city
                $result.ISP = $info.org
            }
        }
        if (-not $result.Success) {
            # Fallback simple ip query
            $curlIp = Invoke-Expression "curl.exe -s --max-time $TimeoutSec -x $proxyUrl https://api.ipify.org" 2>$null
            if ($curlIp -match '^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$') {
                $result.Success = $true
                $result.IP = $curlIp.Trim()
            } else {
                throw "Failed to retrieve external IP through proxy"
            }
        }
    } catch {
        $result.Error = $_.Exception.Message
    }

    return $result
}

function Build-SingBoxConfig {
    $cfg = Get-ProxyConfig
    
    # Find active VM assignments
    $activeRules = @()
    $dnsServers = @()
    $dnsRules = @()
    $outbounds = @()

    # Base Outbounds: direct and block
    $outbounds += [PSCustomObject]@{
        type = "direct"
        tag = "direct"
    }
    $outbounds += [PSCustomObject]@{
        type = "block"
        tag = "block"
    }

    # Base DNS server: direct (for host / local subnets, NO detour property)
    $dnsServers += [PSCustomObject]@{
        type = "udp"
        tag = "dns-direct"
        server = "9.9.9.9"
    }

    # Pre-fetch live NAT IPs from Hyper-V once (avoids wrong sequential IP guesses for BM1..BM6 / renamed VMs)
    $liveVmIpMap = @{}
    try {
        foreach ($hvm in @(Get-VM -ErrorAction SilentlyContinue)) {
            $liveNat = @($hvm.NetworkAdapters.IPAddresses | Where-Object { $_ -like "192.168.100.*" }) | Select-Object -First 1
            if ($liveNat) {
                $liveVmIpMap[$hvm.Name] = [string]$liveNat
            }
        }
    } catch {}

    # Check each VM assignment
    $hasAnyProxiedVM = $false
    $routeIdx = 0
    $cfgModified = $false
    $seenRouteIps = @{}
    if ($cfg.assignments) {
        foreach ($prop in $cfg.assignments.PSObject.Properties) {
            $vmName = $prop.Name
            $assign = $prop.Value
            if ($assign.enabled) {
                $profile = $cfg.profiles | Where-Object { $_.id -eq $assign.profileId } | Select-Object -First 1
                if ($profile) {
                    $hasAnyProxiedVM = $true
                    $routeIdx++
                    $safeSlug = ($vmName -replace '[^a-zA-Z0-9_-]', '_')
                    if ([string]::IsNullOrWhiteSpace($safeSlug)) { $safeSlug = "vm" }
                    $outboundTag = "socks_${routeIdx}_${safeSlug}"
                    $dnsTag = "dns_${routeIdx}_${safeSlug}"
                    
                    # Outbound SOCKS5 definition
                    $socksOutbound = [PSCustomObject]@{
                        type = "socks"
                        tag = $outboundTag
                        server = $profile.server
                        server_port = [int]$profile.port
                        version = "5"
                    }
                    if ($profile.username -and $profile.password) {
                        $socksOutbound | Add-Member -MemberType NoteProperty -Name "username" -Value $profile.username
                        $socksOutbound | Add-Member -MemberType NoteProperty -Name "password" -Value $profile.password
                    }
                    $outbounds += $socksOutbound

                    # Remote DNS over SOCKS5 proxy via DoH (port 443, Zero DNS Leak!)
                    $dnsServers += [PSCustomObject]@{
                        type = "https"
                        tag = $dnsTag
                        server = "9.9.9.9"
                        server_port = 443
                        path = "/dns-query"
                        detour = $outboundTag
                        tls = [PSCustomObject]@{
                            enabled = $true
                            server_name = "dns.quad9.net"
                        }
                    }

                    # Resolve accurate VM IP: 1) Live Hyper-V NAT IP, 2) Stored assign.ip, 3) VMIPMap, 4) Trailing number (<prefix><N> -> 192.168.100.(10+N))
                    $vmIp = $null
                    if ($liveVmIpMap.ContainsKey($vmName)) {
                        $vmIp = $liveVmIpMap[$vmName]
                    } elseif ($assign.PSObject.Properties['ip'] -and $assign.ip -match '^\d+\.\d+\.\d+\.\d+$') {
                        $vmIp = [string]$assign.ip
                    } elseif ($Script:VMIPMap -and $Script:VMIPMap.ContainsKey($vmName)) {
                        $vmIp = $Script:VMIPMap[$vmName]
                    } elseif ($vmName -match '(\d+)$') {
                        $vmIp = "192.168.100.$(10 + [int]$Matches[1])"
                    } else {
                        $cand = 11
                        while ($seenRouteIps.ContainsKey("192.168.100.$cand") -and $cand -lt 254) { $cand++ }
                        $vmIp = "192.168.100.$cand"
                    }

                    # Backfill accurate IP into proxy-profiles.json so future offline builds stay consistent
                    if (-not ($assign.PSObject.Properties['ip']) -or $assign.ip -ne $vmIp) {
                        $assign | Add-Member -MemberType NoteProperty -Name "ip" -Value $vmIp -Force
                        $cfgModified = $true
                    }

                    if ($seenRouteIps.ContainsKey($vmIp)) {
                        Write-Warning "IP collision detected in sing-box routing: $vmName and $($seenRouteIps[$vmIp]) both use $vmIp!"
                    } else {
                        $seenRouteIps[$vmIp] = $vmName
                    }

                    Write-Host "[*] Route: $vmName ($vmIp) -> $($profile.name) ($($profile.server):$($profile.port)) [id=$($profile.id)]" -ForegroundColor Cyan

                    # DNS Rule: queries originating from this VM use its dedicated DoH-over-SOCKS5 endpoint
                    $dnsRules += [PSCustomObject]@{
                        source_ip_cidr = @("$vmIp/32")
                        server = $dnsTag
                    }

                    # Route Rule: all TCP/UDP traffic from this VM routes to its SOCKS5 proxy
                    $activeRules += [PSCustomObject]@{
                        source_ip_cidr = @("$vmIp/32")
                        outbound = $outboundTag
                    }
                }
            }
        }
    }

    if ($cfgModified) {
        Save-ProxyConfig $cfg
    }

    # Route Rules assembly
    $routeRules = @(
        [PSCustomObject]@{
            action = "hijack-dns"
            protocol = "dns"
        },
        [PSCustomObject]@{
            action = "hijack-dns"
            port = 53
        },
        # Local subnets (LAN, Moonlight streaming, localhost) ALWAYS direct
        [PSCustomObject]@{
            ip_cidr = @("192.168.100.0/24", "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12")
            outbound = "direct"
        }
    )
    $routeRules += $activeRules

    # Full sing-box config object (Sing-box 1.14+ compliant)
    $singBoxObj = [PSCustomObject]@{
        log = [PSCustomObject]@{
            level = "info"
            output = $Script:SingBoxLog
            timestamp = $true
        }
        dns = [PSCustomObject]@{
            servers = $dnsServers
            rules = $dnsRules
            final = "dns-direct"
            strategy = "prefer_ipv4"
        }
        inbounds = @(
            [PSCustomObject]@{
                type = "tun"
                tag = "tun-in"
                interface_name = "singbox-tun"
                address = @("172.19.0.1/30")
                auto_route = $true
                strict_route = $true
                stack = "gvisor"
            }
        )
        outbounds = $outbounds
        route = [PSCustomObject]@{
            auto_detect_interface = $true
            default_domain_resolver = "dns-direct"
            rules = $routeRules
            final = "direct"
        }
    }

    $json = $singBoxObj | ConvertTo-Json -Depth 8
    [System.IO.File]::WriteAllText($Script:SingBoxCfg, $json, [System.Text.UTF8Encoding]::new($false))
    return $hasAnyProxiedVM
}

function Ensure-HostForwardingSafeguard {
    # 1. Disable forwarding on physical Ethernet adapters so outbound sockets do not loop back into TUN
    try {
        Get-NetIPInterface -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -notlike "*VM-Gaming-Switch*" -and $_.Forwarding -eq "Enabled" } | ForEach-Object {
            Set-NetIPInterface -InterfaceIndex $_.ifIndex -Forwarding Disabled -ErrorAction SilentlyContinue
        }
        # 2. Ensure forwarding is enabled on the internal VM switch
        Get-NetIPInterface -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -like "*VM-Gaming-Switch*" } | ForEach-Object {
            Set-NetIPInterface -InterfaceIndex $_.ifIndex -Forwarding Enabled -ErrorAction SilentlyContinue
        }
        # 3. CRITICAL: Remove any NetNat on 192.168.100.0/24 which would mask VM source IPs
        Get-NetNat -ErrorAction SilentlyContinue | Where-Object { $_.InternalIPInterfaceAddressPrefix -like "192.168.100*" } | Remove-NetNat -Confirm:$false -ErrorAction SilentlyContinue
    } catch {}
}

function Start-ProxyEngine {
    Ensure-Directories
    Ensure-HostForwardingSafeguard

    $hasProxied = Build-SingBoxConfig
    if (-not $hasProxied) {
        Write-Host "[*] No active proxy assignments. Sing-box engine not required." -ForegroundColor Yellow
        Stop-ProxyEngine
        return
    }

    if (-not (Test-Path $Script:SingBoxExe)) {
        throw "Sing-box executable not found at '$Script:SingBoxExe'! Run 'scripts\00-Download-Tools.ps1' or place sing-box.exe in '$Script:SingBoxDir'."
    }

    # Validate configuration syntax (safely handle native stderr under ErrorActionPreference=Stop)
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $checkOut = & $Script:SingBoxExe check -c $Script:SingBoxCfg 2>&1
        $checkCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($checkCode -ne 0) {
        throw "Sing-box config validation failed! Check $Script:SingBoxCfg : $($checkOut -join ' ')"
    }

    $taskName = "SingBox-Proxy-Engine"

    # 1. Fully stop any existing scheduled task and sing-box process BEFORE re-registering/starting
    $oldPids = @(Get-Process sing-box -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Get-Process sing-box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (Get-Process sing-box -ErrorAction SilentlyContinue) {
        $prevEap2 = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            & taskkill.exe /F /IM sing-box.exe /T 2>&1 | Out-Null
        } catch {} finally {
            $ErrorActionPreference = $prevEap2
        }
    }

    # Wait until sing-box process is completely terminated and Task Scheduler transitions out of Running
    $stopDeadline = (Get-Date).AddSeconds(6)
    while ((Get-Date) -lt $stopDeadline) {
        $alive = Get-Process sing-box -ErrorAction SilentlyContinue
        $taskState = (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue).State
        if (-not $alive -and $taskState -ne 'Running') {
            break
        }
        if ($alive) {
            $alive | Stop-Process -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Milliseconds 150
    }
    # Small cooldown for Wintun adapter handle release
    Start-Sleep -Milliseconds 350

    # 2. Register elevated SYSTEM task (we already stopped any prior sing-box process above)
    $action = New-ScheduledTaskAction -Execute $Script:SingBoxExe -Argument "run -c `"$Script:SingBoxCfg`""
    $principal = New-ScheduledTaskPrincipal -UserId "NT AUTHORITY\SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0 -Priority 3 -MultipleInstances Parallel
    Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null

    Write-Host "[+] Starting Sing-box Transparent Routing Engine via System Task..." -ForegroundColor Green
    Start-ScheduledTask -TaskName $taskName

    # 3. Wait for a fresh sing-box process (new PID) to come online
    $newProc = $null
    $startDeadline = (Get-Date).AddSeconds(6)
    while ((Get-Date) -lt $startDeadline) {
        $procs = @(Get-Process sing-box -ErrorAction SilentlyContinue)
        $fresh = $procs | Where-Object { $_.Id -notin $oldPids } | Select-Object -First 1
        if ($fresh) {
            $newProc = $fresh
            break
        }
        Start-Sleep -Milliseconds 200
    }

    # Verify it stays alive briefly (didn't crash immediately on TUN bind)
    Start-Sleep -Milliseconds 500
    $checkProc = Get-Process sing-box -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $checkProc) {
        $logTail = if (Test-Path $Script:SingBoxLog) { (Get-Content $Script:SingBoxLog -Tail 5 -ErrorAction SilentlyContinue) -join " | " } else { "" }
        throw "Sing-box process exited unexpectedly. Check $Script:SingBoxLog ($logTail)"
    }
    Write-Host "[+] Sing-box active (PID: $($checkProc.Id))." -ForegroundColor Green
}

function Stop-ProxyEngine {
    Write-Host "[*] Stopping Sing-box Transparent Routing Engine..." -ForegroundColor Yellow
    Stop-ScheduledTask -TaskName "SingBox-Proxy-Engine" -ErrorAction SilentlyContinue
    Get-Process sing-box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (Get-Process sing-box -ErrorAction SilentlyContinue) {
        $prevEap = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            & taskkill.exe /F /IM sing-box.exe /T 2>&1 | Out-Null
        } catch {} finally {
            $ErrorActionPreference = $prevEap
        }
    }
    $deadline = (Get-Date).AddSeconds(4)
    while ((Get-Date) -lt $deadline) {
        $alive = Get-Process sing-box -ErrorAction SilentlyContinue
        $taskState = (Get-ScheduledTask -TaskName "SingBox-Proxy-Engine" -ErrorAction SilentlyContinue).State
        if (-not $alive -and $taskState -ne 'Running') { break }
        Start-Sleep -Milliseconds 150
    }
}

function Set-VMProxyRouting {
    param(
        [Parameter(Mandatory=$true)][string]$VMName,
        [Parameter(Mandatory=$true)][bool]$Enabled,
        [string]$ProfileId,
        [string]$VMIP
    )

    $cfg = Get-ProxyConfig
    if (-not $cfg.assignments) {
        $cfg | Add-Member -MemberType NoteProperty -Name "assignments" -Value ([PSCustomObject]@{}) -Force
    }

    # Find existing assignment case-insensitively to prevent duplicate VM keys
    $existingKey = $null
    foreach ($prop in $cfg.assignments.PSObject.Properties) {
        if ($prop.Name -ieq $VMName) {
            $existingKey = $prop.Name
            break
        }
    }

    $targetKey = if ($existingKey) { $existingKey } else { $VMName }
    $currentAssign = $cfg.assignments.$targetKey
    if (-not $currentAssign) {
        $currentAssign = [PSCustomObject]@{ enabled = $false; profileId = $null; ip = $null }
        $cfg.assignments | Add-Member -MemberType NoteProperty -Name $targetKey -Value $currentAssign -Force
    }

    $currentAssign | Add-Member -MemberType NoteProperty -Name "enabled" -Value $Enabled -Force
    if ($ProfileId) {
        $currentAssign | Add-Member -MemberType NoteProperty -Name "profileId" -Value $ProfileId -Force
    }

    # Ensure VM IP is always persisted so Build-SingBoxConfig never guesses the wrong IP
    $resolvedIp = $VMIP
    if ([string]::IsNullOrWhiteSpace($resolvedIp) -and $currentAssign.PSObject.Properties['ip']) {
        $resolvedIp = [string]$currentAssign.ip
    }
    if ([string]::IsNullOrWhiteSpace($resolvedIp)) {
        try {
            $liveVm = Get-VM -Name $VMName -ErrorAction SilentlyContinue
            if ($liveVm) {
                $liveNat = $liveVm.NetworkAdapters.IPAddresses | Where-Object { $_ -like "192.168.100.*" } | Select-Object -First 1
                if ($liveNat) { $resolvedIp = [string]$liveNat }
            }
        } catch {}
    }
    if ([string]::IsNullOrWhiteSpace($resolvedIp) -and $Script:VMIPMap -and $Script:VMIPMap.ContainsKey($VMName)) {
        $resolvedIp = $Script:VMIPMap[$VMName]
    }
    if (-not [string]::IsNullOrWhiteSpace($resolvedIp)) {
        $currentAssign | Add-Member -MemberType NoteProperty -Name "ip" -Value $resolvedIp -Force
    }

    Save-ProxyConfig $cfg

    # Start or update the transparent routing engine first so endpoints are immediately alive
    Start-ProxyEngine

    # Hyper-V Hardware Kill-Switch:
    # When Enabled: Disconnect Internet adapter on Default Switch (Physically blocks direct host internet leak!)
    # When Disabled: Connect Internet adapter to Default Switch
    try {
        $vm = Get-VM -Name $VMName -ErrorAction SilentlyContinue
        if ($vm) {
            $inetAdapter = Get-VMNetworkAdapter -VMName $VMName | Where-Object { 
                $_.Name -eq "Internet" -or $_.SwitchName -eq "Default Switch" -or $_.Name -like "*Internet*" 
            } | Select-Object -First 1

            if ($inetAdapter) {
                if ($Enabled) {
                    Write-Host "[*] Hardware Kill-Switch: Disconnecting direct Internet adapter on $VMName..." -ForegroundColor Yellow
                    Disconnect-VMNetworkAdapter -VMNetworkAdapter $inetAdapter -ErrorAction SilentlyContinue
                } else {
                    Write-Host "[*] Restoring direct Internet adapter to Default Switch on $VMName..." -ForegroundColor Green
                    Connect-VMNetworkAdapter -VMNetworkAdapter $inetAdapter -SwitchName "Default Switch" -ErrorAction SilentlyContinue
                }
            }

            # Configure Guest Network Settings via single atomic PowerShell Direct call if VM is running
            if ($vm.State -eq 'Running') {
                $watchdogCode = if (Test-Path $Script:GuestWatchdog) { Get-Content -Path $Script:GuestWatchdog -Raw -Encoding UTF8 } else { "" }
                $cred = New-Object System.Management.Automation.PSCredential("Gamer", (New-Object System.Security.SecureString))

                Invoke-Command -VMName $VMName -Credential $cred -ScriptBlock {
                    param($code, $isProxyMode)
                    
                    # 1. Update persistent watchdog script inside VM
                    if ($code) {
                        try {
                            if (-not (Test-Path "C:\Setup")) { New-Item -ItemType Directory -Path "C:\Setup" -Force | Out-Null }
                            [System.IO.File]::WriteAllText("C:\Setup\ensure_static_ip.ps1", $code, [System.Text.UTF8Encoding]::new($true))
                        } catch {}
                    }

                    if ($isProxyMode) {
                        # PROXY MODE:
                        # 2. Disable Internet NIC if present to prevent DNS/gateway leakage and delays
                        $inetNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { 
                            $_.MacAddress -like "00-15-5D*" -or $_.Name -like "*Internet*" 
                        } | Select-Object -First 1
                        if ($inetNic) {
                            Disable-NetAdapter -Name $inetNic.Name -Confirm:$false -ErrorAction SilentlyContinue
                        }

                        # 3. Configure Gaming NIC
                        $gamingNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { 
                            $ip = (Get-NetIPAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).IPAddress
                            $ip -like "192.168.100.*"
                        } | Select-Object -First 1
                        if ($gamingNic) {
                            $gw = Get-NetRoute -InterfaceIndex $gamingNic.ifIndex -DestinationPrefix "0.0.0.0/0" -ErrorAction SilentlyContinue
                            if (-not $gw) {
                                route add 0.0.0.0 mask 0.0.0.0 192.168.100.1 metric 1 -p | Out-Null
                            }
                            Set-DnsClientServerAddress -InterfaceIndex $gamingNic.ifIndex -ServerAddresses @("9.9.9.9", "149.112.112.112") -ErrorAction SilentlyContinue
                            Clear-DnsClientCache
                        }
                    } else {
                        # DIRECT MODE:
                        # 2. Re-enable Internet NIC
                        $inetNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { 
                            $_.MacAddress -like "00-15-5D*" -or $_.Name -like "*Internet*" 
                        } | Select-Object -First 1
                        if ($inetNic) {
                            Enable-NetAdapter -Name $inetNic.Name -Confirm:$false -ErrorAction SilentlyContinue
                            Start-Sleep -Seconds 1
                            & cmd.exe /c "ipconfig /renew `"$($inetNic.Name)`"" | Out-Null
                        }

                        # 3. Reset Gaming NIC: remove gateway so it doesn't conflict
                        $gamingNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { 
                            $ip = (Get-NetIPAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).IPAddress
                            $ip -like "192.168.100.*"
                        } | Select-Object -First 1
                        if ($gamingNic) {
                            Remove-NetRoute -InterfaceIndex $gamingNic.ifIndex -DestinationPrefix "0.0.0.0/0" -Confirm:$false -ErrorAction SilentlyContinue
                            Set-DnsClientServerAddress -InterfaceIndex $gamingNic.ifIndex -ResetServerAddresses -ErrorAction SilentlyContinue
                            Clear-DnsClientCache
                        }
                    }
                } -ArgumentList $watchdogCode, $Enabled -ErrorAction SilentlyContinue
            }
        }
    } catch {
        Write-Warning "Hyper-V adapter adjustment note: $_"
    }
}

function Get-VMProxyState {
    param([Parameter(Mandatory=$true)][string]$VMName)
    $cfg = Get-ProxyConfig
    $assign = if ($cfg.assignments) { $cfg.assignments.$VMName } else { $null }
    
    $res = [PSCustomObject]@{
        VMName = $VMName
        Enabled = if ($assign) { [bool]$assign.enabled } else { $false }
        ProfileId = if ($assign) { $assign.profileId } else { $null }
        ProfileName = "Direct (No Proxy)"
        Server = $null
        Port = 0
        Country = $null
        City = $null
        KillSwitchActive = $false
    }

    if ($res.Enabled -and $res.ProfileId) {
        $p = $cfg.profiles | Where-Object { $_.id -eq $res.ProfileId } | Select-Object -First 1
        if ($p) {
            $res.ProfileName = $p.name
            $res.Server = $p.server
            $res.Port = $p.port
            $res.Country = $p.country
            $res.City = $p.city
            $res.KillSwitchActive = $true
        }
    }

    return $res
}

function Remove-ProxyProfile {
    param(
        [Parameter(Mandatory=$true)][string]$ProfileId
    )

    $cfg = Get-ProxyConfig
    $targetProf = $cfg.profiles | Where-Object { $_.id -eq $ProfileId } | Select-Object -First 1
    if (-not $targetProf) { return $null }

    $unboundVMs = @()

    # 1. Safely unbind and restore direct internet on any VM currently using this profile
    if ($cfg.assignments) {
        foreach ($prop in $cfg.assignments.PSObject.Properties) {
            $vmName = $prop.Name
            $assign = $prop.Value
            if ($assign.profileId -eq $ProfileId) {
                if ($assign.enabled) {
                    Write-Host "[*] Profile '$ProfileId' is active on $vmName. Switching $vmName to direct internet..." -ForegroundColor Yellow
                    Set-VMProxyRouting -VMName $vmName -Enabled $false
                    $unboundVMs += $vmName
                } else {
                    $assign.profileId = $null
                }
            }
        }
    }

    # 2. Reload config (in case Set-VMProxyRouting modified it), remove profile, clear lingering references and save
    $cfg = Get-ProxyConfig
    $cfg.profiles = @($cfg.profiles | Where-Object { $_.id -ne $ProfileId })
    if ($cfg.assignments) {
        foreach ($prop in $cfg.assignments.PSObject.Properties) {
            if ($prop.Value.profileId -eq $ProfileId) {
                $prop.Value.profileId = $null
                $prop.Value.enabled = $false
            }
        }
    }
    Save-ProxyConfig $cfg

    # 3. Reload sing-box engine with updated config
    Start-ProxyEngine

    return [PSCustomObject]@{
        Success = $true
        Profile = $targetProf
        UnboundVMs = $unboundVMs
    }
}

function Update-VHDSetupFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$VHDPath,
        [Parameter(Mandatory=$true)][string]$FileName,
        [Parameter(Mandatory=$true)][string]$Content
    )
    if (-not (Test-Path $VHDPath)) { throw "VHD path does not exist: $VHDPath" }

    # Clean up any stale attachment if already attached
    $vhdCheck = Get-VHD -Path $VHDPath -ErrorAction SilentlyContinue
    if ($vhdCheck -and $vhdCheck.Attached) {
        Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
        Start-Sleep -Milliseconds 600
    }

    # Mount VHD with retry against temporary file locks
    $disk = $null
    $mountAttempts = 4
    while (-not $disk -and $mountAttempts -gt 0) {
        try {
            $disk = Mount-VHD -Path $VHDPath -Passthru -ErrorAction Stop
        } catch {
            $mountAttempts--
            if ($mountAttempts -le 0) { throw $_ }
            Start-Sleep -Seconds 1
        }
    }

    $assignedTempLetter = $null
    $winPart = $null
    try {
        Start-Sleep -Seconds 1
        $winPart = Get-Partition -DiskNumber $disk.DiskNumber | Where-Object { $_.Type -like "*Basic*" -or $_.GptType -eq '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}' } | Sort-Object Size -Descending | Select-Object -First 1
        if (-not $winPart) {
            throw "Failed to locate Windows partition on disk $($disk.DiskNumber)"
        }

        $winLetter = $winPart.DriveLetter
        if (-not $winLetter) {
            $vol = Get-Volume -Partition $winPart -ErrorAction SilentlyContinue
            if ($vol -and $vol.DriveLetter) {
                $winLetter = [string]$vol.DriveLetter
            } else {
                $usedLetters = (Get-Volume | Where-Object { $_.DriveLetter }).DriveLetter
                $freeLetter = 71..89 | ForEach-Object { [char]$_ } | Where-Object { $_ -notin $usedLetters } | Select-Object -First 1
                if ($freeLetter) {
                    Set-Partition -DiskNumber $disk.DiskNumber -PartitionNumber $winPart.PartitionNumber -NewDriveLetter $freeLetter -ErrorAction SilentlyContinue | Out-Null
                    $winLetter = $freeLetter
                    $assignedTempLetter = $freeLetter
                } else {
                    $winLetter = ($winPart | Add-PartitionAccessPath -AssignDriveLetter -PassThru -ErrorAction SilentlyContinue).DriveLetter
                }
            }
        }

        if (-not $winLetter) {
            throw "Failed to assign drive letter for disk $($disk.DiskNumber)"
        }

        $setupDir = "${winLetter}:\Setup"
        if (-not (Test-Path $setupDir)) {
            New-Item -ItemType Directory -Path $setupDir -Force -ErrorAction SilentlyContinue | Out-Null
        }

        Set-Content -Path "$setupDir\$FileName" -Value $Content -Encoding ASCII
        Write-Host "    -> Updated $FileName inside $VHDPath with value '$Content'" -ForegroundColor Gray
    } finally {
        if ($assignedTempLetter -and $winPart) {
            Remove-PartitionAccessPath -DiskNumber $disk.DiskNumber -PartitionNumber $winPart.PartitionNumber -AccessPath "${assignedTempLetter}:\" -ErrorAction SilentlyContinue | Out-Null
        }
        $dismountSuccess = $false
        for ($i = 0; $i -lt 5; $i++) {
            try {
                Dismount-VHD -Path $VHDPath -ErrorAction Stop | Out-Null
                $dismountSuccess = $true
                break
            } catch {
                Start-Sleep -Milliseconds 800
            }
        }
        if (-not $dismountSuccess) {
            Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
        }
        Start-Sleep -Milliseconds 500
    }
}

function Get-HostGpuPartitionInfo {
    $hostVramMb = 4096
    $totalUnits = [uint64]1000000000
    $computeCap = [uint64]1000000000
    $decodeCap = [uint64]1000000000
    $encodeMax = [uint64]18446744073709551615
    $instancePath = $null
    $partCount = 0

    $partGpus = @(Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)
    $partCount = $partGpus.Count

    $vcs = @()
    try {
        $vcs = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object {
            $_.PNPDeviceID -like 'PCI\*' -and $_.Name -notmatch 'Microsoft Basic|Hyper-V|Virtual Display|MttVDD|Parsec|LuminonCore'
        })
    } catch {}

    # Prefer discrete GPU (NVIDIA / AMD / Intel Arc) when multiple partitionable GPUs exist
    $selectedPg = $null
    $selectedVc = $null
    if ($partCount -gt 0) {
        $bestScore = -1
        foreach ($pg in $partGpus) {
            $pnpId = $null
            if ($pg.Name -match '^\\\\\?\\(PCI#[^#]+#[^#]+)#\{') {
                $pnpId = $Matches[1].Replace('#', '\')
            }
            $vcMatch = if ($pnpId) { $vcs | Where-Object { $_.PNPDeviceID -ieq $pnpId } | Select-Object -First 1 } else { $null }
            $score = 0
            if ($vcMatch) {
                $score += 10
                if ($vcMatch.Name -match 'NVIDIA|GeForce|RTX|GTX|Radeon RX|Radeon Pro|Arc') { $score += 100 }
                elseif ($vcMatch.Name -match 'AMD|Radeon') { $score += 50 }
            } elseif ($pg.Name -match 'VEN_10DE|VEN_1002') {
                $score += 50
            }
            if ($score -gt $bestScore) {
                $bestScore = $score
                $selectedPg = $pg
                $selectedVc = $vcMatch
            }
        }
        if (-not $selectedPg) { $selectedPg = $partGpus | Select-Object -First 1 }
    }

    $targetPnpId = $null
    if ($selectedPg) {
        $instancePath = $selectedPg.Name
        if ($selectedPg.MaxPartitionVRAM -and $selectedPg.MaxPartitionVRAM -gt 0) {
            $totalUnits = [uint64]$selectedPg.MaxPartitionVRAM
        }
        $computeCap = if ($selectedPg.MaxPartitionCompute -and $selectedPg.MaxPartitionCompute -gt 0) { [uint64]$selectedPg.MaxPartitionCompute } else { $totalUnits }
        $decodeCap = if ($selectedPg.MaxPartitionDecode -and $selectedPg.MaxPartitionDecode -gt 0) { [uint64]$selectedPg.MaxPartitionDecode } else { $totalUnits }
        if ($selectedPg.MaxPartitionEncode -and $selectedPg.MaxPartitionEncode -gt 0) {
            $encodeMax = [uint64]$selectedPg.MaxPartitionEncode
        }
        if ($selectedPg.Name -match '^\\\\\?\\(PCI#[^#]+#[^#]+)#\{') {
            $targetPnpId = $Matches[1].Replace('#', '\')
        }
    }

    try {
        $vc = $selectedVc
        if (-not $vc -and $targetPnpId) {
            $vc = $vcs | Where-Object { $_.PNPDeviceID -ieq $targetPnpId } | Select-Object -First 1
        }
        if (-not $vc) {
            $vc = $vcs | Where-Object { $_.Name -match 'NVIDIA|GeForce|RTX|GTX|AMD|Radeon' } | Select-Object -First 1
        }
        if (-not $vc) {
            $vc = $vcs | Select-Object -First 1
        }
        if ($vc) {
            $detectedBytes = [uint64]0
            $pnpDev = Get-PnpDevice -InstanceId $vc.PNPDeviceID -ErrorAction SilentlyContinue
            if ($pnpDev) {
                $drvSub = ($pnpDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_Driver -ErrorAction SilentlyContinue).Data
                if ($drvSub) {
                    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Control\Class\$drvSub"
                    if (Test-Path $regPath) {
                        $props = Get-ItemProperty -LiteralPath $regPath -ErrorAction SilentlyContinue
                        $qw = $props.'HardwareInformation.qwMemorySize'
                        if ($qw -and [uint64]$qw -ge 256MB) {
                            $detectedBytes = [uint64]$qw
                        } elseif ($props.'HardwareInformation.MemorySize') {
                            $rawMem = $props.'HardwareInformation.MemorySize'
                            $memVal = if ($rawMem -is [byte[]]) { [BitConverter]::ToUInt32($rawMem, 0) } else { [uint64]$rawMem }
                            if ($memVal -ge 256MB) { $detectedBytes = [uint64]$memVal }
                        }
                    }
                }
            }
            if ($detectedBytes -eq 0 -and $vc.AdapterRAM -and [uint64]$vc.AdapterRAM -ge 256MB) {
                $detectedBytes = [uint64]$vc.AdapterRAM
            }
            if ($detectedBytes -ge 256MB) {
                $mb = [int][math]::Round($detectedBytes / 1048576.0)
                if ($mb -ge 4090 -and $mb -le 4096) { $mb = 4096 }
                $hostVramMb = $mb
            }
        }
    } catch {}

    return [PSCustomObject]@{
        VramMb            = $hostVramMb
        TotalUnits        = $totalUnits
        ComputeCap        = $computeCap
        DecodeCap         = $decodeCap
        EncodeMax         = $encodeMax
        InstancePath      = $instancePath
        PartitionGpuCount = $partCount
    }
}

function Resolve-VMConfigFilePath {
    param([Parameter(Mandatory=$true)]$VM)

    $vmIdUpper = $VM.Id.ToString().ToUpperInvariant()
    try {
        $vssd = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemSettingData -Filter "InstanceID='Microsoft:$vmIdUpper'" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($vssd -and $vssd.ConfigurationDataRoot -and $vssd.ConfigurationFile) {
            $candidate = Join-Path $vssd.ConfigurationDataRoot $vssd.ConfigurationFile
            if (Test-Path -LiteralPath $candidate) { return $candidate }
        }
    } catch {}

    if ($VM.ConfigurationLocation) {
        $candidate = Join-Path (Join-Path $VM.ConfigurationLocation "Virtual Machines") "$vmIdUpper.vmcx"
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }

    $fallback = "C:\ProgramData\Microsoft\Windows\Hyper-V\Virtual Machines\$vmIdUpper.vmcx"
    if (Test-Path -LiteralPath $fallback) { return $fallback }
    return $null
}

function Find-OrphanedVMGpuPartitions {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$VMName)

    $vm = Get-VM -Name $VMName -ErrorAction Stop
    $vmcxPath = Resolve-VMConfigFilePath -VM $vm
    if (-not $vmcxPath) {
        return [PSCustomObject]@{
            VM              = $vm
            HasOrphaned     = $false
            StaleHostPaths  = @()
            OrphanedIds     = @()
            HealthyCount    = @(Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue).Count
        }
    }

    $fs = [System.IO.FileStream]::new($vmcxPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $bytes = New-Object byte[] $fs.Length
        [void]$fs.Read($bytes, 0, $bytes.Length)
    } finally {
        $fs.Close()
    }
    $text = [System.Text.Encoding]::Unicode.GetString($bytes)

    $liveGpuNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($pg in (Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)) {
        if ($pg.Name) { [void]$liveGpuNames.Add($pg.Name) }
    }

    $stalePaths = New-Object System.Collections.Generic.List[string]
    foreach ($m in [regex]::Matches($text, '\\\\\?\\PCI#VEN_[^"\x00]+GPUPARAV', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
        if (-not $liveGpuNames.Contains($m.Value) -and -not $stalePaths.Contains($m.Value)) {
            $stalePaths.Add($m.Value)
        }
    }

    $healthyAdapters = @(Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue)
    if ($stalePaths.Count -eq 0) {
        return [PSCustomObject]@{
            VM              = $vm
            HasOrphaned     = $false
            StaleHostPaths  = @()
            OrphanedIds     = @()
            HealthyCount    = $healthyAdapters.Count
        }
    }

    $healthyGuids = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($ha in $healthyAdapters) {
        if ($ha.Id -and $ha.Id -match '\\([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$') {
            [void]$healthyGuids.Add($Matches[1])
        }
    }

    $vmIdUpper = $vm.Id.ToString().ToUpperInvariant()
    $orphanedIds = New-Object System.Collections.Generic.List[string]
    $seenGuids = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($m in [regex]::Matches($text, '99dcd00c-fbd6-42d3-9dfd-1b5ad7058f61.{0,40}?([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
        $g = $m.Groups[1].Value
        if (-not $healthyGuids.Contains($g) -and $seenGuids.Add($g)) {
            $orphanedIds.Add("Microsoft:$vmIdUpper\$g")
        }
    }

    return [PSCustomObject]@{
        VM              = $vm
        HasOrphaned     = ($orphanedIds.Count -gt 0)
        StaleHostPaths  = @($stalePaths)
        OrphanedIds     = @($orphanedIds)
        HealthyCount    = $healthyAdapters.Count
    }
}

function Invoke-WmiWaitConcreteJob {
    param(
        [Parameter(Mandatory=$true)]$Scope,
        [Parameter(Mandatory=$true)][string]$JobPath
    )
    $job = New-Object System.Management.ManagementObject($Scope, (New-Object System.Management.ManagementPath($JobPath)), $null)
    try {
        for ($i = 0; $i -lt 120; $i++) {
            $job.Get()
            $state = [int]$job["JobState"]
            if ($state -eq 7) { return }
            if ($state -in @(8, 9, 10)) {
                $desc = $job["ErrorDescription"]
                $code = $job["ErrorCode"]
                throw "Hyper-V job failed (code $code): $desc"
            }
            Start-Sleep -Milliseconds 150
        }
        throw "Timed out waiting for Hyper-V WMI job."
    } finally {
        $job.Dispose()
    }
}

function Sync-VMGpuDrivers {
    [CmdletBinding()]
    param(
        [string]$VMName = "",
        [switch]$RefreshStaging
    )

    $driversDir = Join-Path $Script:RootDir "staging\drivers"
    $gpuInfoPath = Join-Path $driversDir "gpu_info.json"
    $prepareScript = Join-Path $PSScriptRoot "02-Prepare-Drivers.ps1"

    $liveDriverStores = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($pg in (Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)) {
        if ($pg.Name -match '^\\\\\?\\(PCI#[^#]+#[^#]+)#\{') {
            $instId = $Matches[1].Replace('#', '\')
            $pnp = Get-PnpDevice -InstanceId $instId -ErrorAction SilentlyContinue
            if ($pnp) {
                $inf = ($pnp | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_DriverInfPath -ErrorAction SilentlyContinue).Data
                if ($inf) {
                    $stem = [System.IO.Path]::GetFileNameWithoutExtension([System.IO.Path]::GetFileName($inf))
                    $pkgDir = Get-ChildItem "C:\Windows\System32\DriverStore\FileRepository" -Directory -Filter "${stem}.inf_*" -ErrorAction SilentlyContinue |
                              Sort-Object LastWriteTime -Descending | Select-Object -First 1
                    if ($pkgDir) { [void]$liveDriverStores.Add($pkgDir.Name) }
                }
            }
        }
    }

    $stagingValid = $false
    if ((Test-Path -LiteralPath $gpuInfoPath) -and (Test-Path -LiteralPath (Join-Path $driversDir "HostDriverStore\FileRepository"))) {
        try {
            $meta = Get-Content -LiteralPath $gpuInfoPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $stagedStores = @($meta.DriverStores)
            if ($liveDriverStores.Count -eq 0 -or ($stagedStores.Count -gt 0 -and ($liveDriverStores | Where-Object { $_ -in $stagedStores }).Count -eq $liveDriverStores.Count)) {
                $stagingValid = $true
            }
        } catch {}
    }

    if ((-not $stagingValid -or $RefreshStaging) -and (Test-Path -LiteralPath $prepareScript)) {
        Write-Host "[+] Refreshing staged GPU-PV drivers for current host GPU..." -ForegroundColor Cyan
        & $prepareScript -SkipSunshine | Out-Null
    }

    if ([string]::IsNullOrWhiteSpace($VMName)) {
        return $true
    }

    if (-not (Test-Path -LiteralPath (Join-Path $driversDir "HostDriverStore\FileRepository"))) {
        return $false
    }

    $vm = Get-VM -Name $VMName -ErrorAction Stop
    if ($vm.State -ne 'Off') {
        Write-Warning "VM '$VMName' must be Off to sync GPU drivers into VHDX."
        return $false
    }

    $vhd = Get-VMHardDiskDrive -VMName $VMName -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $vhd -or -not (Test-Path -LiteralPath $vhd.Path)) { return $false }

    $stagedPkgDirs = @(Get-ChildItem (Join-Path $driversDir "HostDriverStore\FileRepository") -Directory -ErrorAction SilentlyContinue)
    if ($stagedPkgDirs.Count -eq 0) { return $false }

    $mountedVhd = Mount-VHD -Path $vhd.Path -Passthru -ErrorAction Stop
    $diskNumber = $mountedVhd.DiskNumber
    $assignedTempLetter = $null
    $winPart = $null
    Start-Sleep -Seconds 1
    try {
        $winPart = Get-Partition -DiskNumber $diskNumber | Where-Object {
            $_.Type -like "*Basic data*" -or $_.GptType -eq '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
        } | Sort-Object Size -Descending | Select-Object -First 1
        if (-not $winPart) { return $false }

        $winLetter = $winPart.DriveLetter
        if (-not $winLetter) {
            $vol = Get-Volume -Partition $winPart -ErrorAction SilentlyContinue
            if ($vol -and $vol.DriveLetter) {
                $winLetter = [string]$vol.DriveLetter
            } else {
                $usedLetters = (Get-Volume | Where-Object { $_.DriveLetter }).DriveLetter
                $freeLetter = 71..89 | ForEach-Object { [char]$_ } | Where-Object { $_ -notin $usedLetters } | Select-Object -First 1
                if ($freeLetter) {
                    Set-Partition -DiskNumber $diskNumber -PartitionNumber $winPart.PartitionNumber -NewDriveLetter $freeLetter -ErrorAction SilentlyContinue | Out-Null
                    $winLetter = $freeLetter
                    $assignedTempLetter = $freeLetter
                }
            }
        }
        if (-not $winLetter) { return $false }

        $guestRepo = "${winLetter}:\Windows\System32\HostDriverStore\FileRepository"
        $missing = $stagedPkgDirs | Where-Object { -not (Test-Path -LiteralPath (Join-Path $guestRepo $_.Name)) }
        if ($missing) {
            Write-Host "[+] Syncing host GPU-PV drivers into '$VMName' VHDX..." -ForegroundColor Green
            New-Item -ItemType Directory -Path $guestRepo -Force | Out-Null
            Copy-Item -Path (Join-Path $driversDir "HostDriverStore\FileRepository\*") -Destination $guestRepo -Recurse -Force
            if (Test-Path (Join-Path $driversDir "System32")) {
                Copy-Item -Path (Join-Path $driversDir "System32\*") -Destination "${winLetter}:\Windows\System32" -Recurse -Force -ErrorAction SilentlyContinue
            }
            if (Test-Path (Join-Path $driversDir "SysWOW64")) {
                Copy-Item -Path (Join-Path $driversDir "SysWOW64\*") -Destination "${winLetter}:\Windows\SysWOW64" -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        return $true
    } finally {
        if ($assignedTempLetter -and $winPart) {
            Remove-PartitionAccessPath -DiskNumber $diskNumber -PartitionNumber $winPart.PartitionNumber -AccessPath "${assignedTempLetter}:\" -ErrorAction SilentlyContinue | Out-Null
        }
        Dismount-VHD -Path $vhd.Path -ErrorAction SilentlyContinue | Out-Null
    }
}

function Repair-VMGpuPartitionAdapter {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$VMName,
        [int]$DefaultVramMb = 1024,
        [switch]$SkipReAdd,
        [switch]$SyncDrivers,
        [switch]$ForceStop
    )

    $scan = Find-OrphanedVMGpuPartitions -VMName $VMName
    $removedCount = 0
    $reAdded = $false

    if ($scan.HasOrphaned) {
        if ($scan.VM.State -ne 'Off') {
            if (-not $ForceStop) {
                throw "VM '$VMName' has stale GPU-PV adapter(s) from previous hardware and must be turned off to repair."
            }
            Stop-VM -Name $VMName -TurnOff -Force -ErrorAction Stop
            $timeout = 20
            while ((Get-VM -Name $VMName).State -ne 'Off' -and $timeout -gt 0) {
                Start-Sleep -Seconds 1
                $timeout--
            }
        }

        Write-Host "[!] Detected $($scan.OrphanedIds.Count) orphaned GPU-PV adapter(s) on '$VMName' (old GPU: $($scan.StaleHostPaths -join ', ')). Repairing..." -ForegroundColor Yellow

        Add-Type -AssemblyName System.Management -ErrorAction SilentlyContinue
        $scope = New-Object System.Management.ManagementScope("\\.\root\virtualization\v2")
        $scope.Connect()
        $vmmsSearcher = New-Object System.Management.ManagementObjectSearcher($scope, (New-Object System.Management.ObjectQuery("SELECT * FROM Msvm_VirtualSystemManagementService")))
        $vmms = $vmmsSearcher.Get() | Select-Object -First 1
        if (-not $vmms) {
            throw "Failed to connect to Msvm_VirtualSystemManagementService."
        }

        $resourcePaths = @($scan.OrphanedIds | ForEach-Object { "\\.\root\virtualization\v2:Msvm_GpuPartitionSettingData.InstanceID='$_'" })
        $inParams = $vmms.GetMethodParameters("RemoveResourceSettings")
        $inParams["ResourceSettings"] = [string[]]$resourcePaths
        $outParams = $vmms.InvokeMethod("RemoveResourceSettings", $inParams, $null)
        $ret = [uint32]$outParams["ReturnValue"]
        if ($ret -eq 4096 -and $outParams["Job"]) {
            Invoke-WmiWaitConcreteJob -Scope $scope -JobPath ([string]$outParams["Job"])
        } elseif ($ret -ne 0) {
            throw "RemoveResourceSettings failed with code $ret while removing orphaned GPU-PV adapter."
        }
        $removedCount = $scan.OrphanedIds.Count
        Write-Host "[+] Removed $removedCount orphaned GPU-PV adapter(s) from '$VMName'." -ForegroundColor Green

        if (-not $SkipReAdd) {
            $remaining = @(Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue)
            if ($remaining.Count -eq 0) {
                $hostGpu = Get-HostGpuPartitionInfo
                if ($hostGpu.PartitionGpuCount -gt 0) {
                    $targetMb = [math]::Min([math]::Max(256, $DefaultVramMb), $hostGpu.VramMb)
                    $vramUnits = [uint64][math]::Min([uint64][math]::Round(([double]$targetMb / [double]$hostGpu.VramMb) * [double]$hostGpu.TotalUnits), $hostGpu.TotalUnits)
                    if ($vramUnits -lt 1) { $vramUnits = [uint64]1 }
                    $computeAlloc = [uint64][math]::Min($vramUnits, $hostGpu.ComputeCap)
                    $decodeAlloc = [uint64][math]::Min($vramUnits, $hostGpu.DecodeCap)
                    $encodeMax = $hostGpu.EncodeMax
                    $encodeMin = if ($encodeMax -ge 1) { [uint64]1 } else { [uint64]0 }

                    if ($hostGpu.PartitionGpuCount -gt 1 -and $hostGpu.InstancePath) {
                        Add-VMGpuPartitionAdapter -VMName $VMName -InstancePath $hostGpu.InstancePath -ErrorAction Stop
                    } else {
                        Add-VMGpuPartitionAdapter -VMName $VMName -ErrorAction Stop
                    }
                    Set-VMGpuPartitionAdapter -VMName $VMName `
                        -MinPartitionVRAM 1 `
                        -MaxPartitionVRAM $vramUnits `
                        -OptimalPartitionVRAM $vramUnits `
                        -MinPartitionCompute 1 `
                        -MaxPartitionCompute $computeAlloc `
                        -OptimalPartitionCompute $computeAlloc `
                        -MinPartitionDecode 1 `
                        -MaxPartitionDecode $decodeAlloc `
                        -OptimalPartitionDecode $decodeAlloc `
                        -MinPartitionEncode $encodeMin `
                        -MaxPartitionEncode $encodeMax `
                        -OptimalPartitionEncode $encodeMax `
                        -ErrorAction Stop
                    $reAdded = $true
                    Write-Host "[+] Re-attached hardware-agnostic GPU-PV adapter ($targetMb MB VRAM) to '$VMName'." -ForegroundColor Green
                }
            }
        }

        if ($SyncDrivers) {
            try {
                [void](Sync-VMGpuDrivers -VMName $VMName)
            } catch {
                Write-Warning "GPU driver sync warning for '$VMName': $($_.Exception.Message)"
            }
        }
    }

    return [PSCustomObject]@{
        Repaired     = ($removedCount -gt 0)
        RemovedCount = $removedCount
        ReAdded      = $reAdded
    }
}

function Set-VMHardwareConfig {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$VMName,
        [int]$CPUCount = 0,
        [int64]$RAMBytes = 0,
        [int]$VRAMMB = -1,
        [switch]$ForceStop
    )

    $vm = Get-VM -Name $VMName -ErrorAction Stop
    $hostGpu = Get-HostGpuPartitionInfo
    $hostMaxVramMb = $hostGpu.VramMb
    $totalVramUnits = [double]$hostGpu.TotalUnits

    if ($vm.State -eq 'Off') {
        [void](Repair-VMGpuPartitionAdapter -VMName $VMName -SkipReAdd)
    }

    $needsStop = $false
    if ($CPUCount -gt 0 -and $CPUCount -ne $vm.ProcessorCount) { $needsStop = $true }
    if ($RAMBytes -gt 0 -and $RAMBytes -ne $vm.MemoryStartup) { $needsStop = $true }
    if ($VRAMMB -ge 0) {
        $gpu = Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue
        $currentMB = 0
        if ($gpu -and $gpu.MaxPartitionVRAM) {
            $currentMB = [math]::Round(($gpu.MaxPartitionVRAM / $totalVramUnits) * $hostMaxVramMb)
        }
        if ($VRAMMB -ne $currentMB -or (-not $gpu -and $VRAMMB -gt 0)) { $needsStop = $true }
    }

    if ($needsStop -and $vm.State -ne 'Off') {
        if (-not $ForceStop) {
            throw "Virtual machine '$VMName' must be turned off to modify hardware configuration (CPU, RAM, GPU-PV)."
        }
        Write-Host "[*] Stopping VM '$VMName' for hardware reconfiguration..." -ForegroundColor Yellow
        Stop-VM -Name $VMName -TurnOff -Force -ErrorAction Stop
        $timeout = 20
        while ((Get-VM -Name $VMName).State -ne 'Off' -and $timeout -gt 0) {
            Start-Sleep -Seconds 1
            $timeout--
        }
        if ((Get-VM -Name $VMName).State -ne 'Off') {
            throw "Failed to stop virtual machine '$VMName'."
        }
        [void](Repair-VMGpuPartitionAdapter -VMName $VMName -SkipReAdd)
    }

    # 1. CPU
    if ($CPUCount -gt 0 -and $CPUCount -ne $vm.ProcessorCount) {
        $maxCores = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
        if ($CPUCount -lt 1 -or $CPUCount -gt $maxCores) {
            throw "CPU core count ($CPUCount) must be between 1 and $maxCores."
        }
        Write-Host "[+] Setting vCPU count for ${VMName}: $CPUCount cores..." -ForegroundColor Green
        Set-VMProcessor -VMName $VMName -Count $CPUCount -ErrorAction Stop
    }

    # 2. RAM
    if ($RAMBytes -gt 0 -and $RAMBytes -ne $vm.MemoryStartup) {
        if ($RAMBytes -lt 512MB) {
            throw "RAM size must be at least 512 MB."
        }
        $maxRam = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
        if ($RAMBytes -gt $maxRam) {
            throw "RAM size ($([math]::Round($RAMBytes / 1GB, 1)) GB) exceeds host physical memory ($([math]::Round($maxRam / 1GB, 1)) GB)."
        }
        Write-Host "[+] Setting Startup Memory for ${VMName}: $([math]::Round($RAMBytes / 1GB, 1)) GB..." -ForegroundColor Green
        Set-VMMemory -VMName $VMName -StartupBytes $RAMBytes -DynamicMemoryEnabled $false -ErrorAction Stop
    }

    # 3. GPU-PV VRAM
    if ($VRAMMB -ge 0) {
        if ($VRAMMB -gt $hostMaxVramMb) {
            throw "GPU-PV VRAM size ($VRAMMB MB) exceeds host GPU maximum ($hostMaxVramMb MB)."
        }
        $existingGpu = Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue
        $currentMB = 0
        if ($existingGpu -and $existingGpu.MaxPartitionVRAM) {
            $currentMB = [math]::Round(($existingGpu.MaxPartitionVRAM / $totalVramUnits) * $hostMaxVramMb)
        }

        if ($VRAMMB -ne $currentMB -or (-not $existingGpu -and $VRAMMB -gt 0)) {
            if ($VRAMMB -eq 0) {
                if ($existingGpu) {
                    Write-Host "[+] Removing GPU-PV partition adapter from $VMName..." -ForegroundColor Yellow
                    Remove-VMGpuPartitionAdapter -VMName $VMName -Confirm:$false -ErrorAction Stop
                }
            } else {
                if ($hostGpu.PartitionGpuCount -eq 0) {
                    throw "No partitionable GPU found on host (Get-VMHostPartitionableGpu returned empty)."
                }
                if (-not $existingGpu) {
                    Write-Host "[+] Adding GPU-PV partition adapter to $VMName..." -ForegroundColor Green
                    if ($hostGpu.PartitionGpuCount -gt 1 -and $hostGpu.InstancePath) {
                        Add-VMGpuPartitionAdapter -VMName $VMName -InstancePath $hostGpu.InstancePath -ErrorAction Stop
                    } else {
                        Add-VMGpuPartitionAdapter -VMName $VMName -ErrorAction Stop
                    }
                }
                $vramUnits = [uint64][math]::Min([uint64][math]::Round(([double]$VRAMMB / [double]$hostMaxVramMb) * $totalVramUnits), [uint64]$hostGpu.TotalUnits)
                if ($vramUnits -lt 1) { $vramUnits = [uint64]1 }
                $computeAlloc = [uint64][math]::Min($vramUnits, [uint64]$hostGpu.ComputeCap)
                $decodeAlloc = [uint64][math]::Min($vramUnits, [uint64]$hostGpu.DecodeCap)
                $encodeMax = $hostGpu.EncodeMax
                $encodeMin = if ($encodeMax -ge 1) { [uint64]1 } else { [uint64]0 }
                Write-Host "[+] Configuring GPU-PV VRAM: $VRAMMB MB ($vramUnits units of $hostMaxVramMb MB) on $VMName..." -ForegroundColor Green
                Set-VMGpuPartitionAdapter -VMName $VMName `
                    -MinPartitionVRAM 1 `
                    -MaxPartitionVRAM $vramUnits `
                    -OptimalPartitionVRAM $vramUnits `
                    -MinPartitionCompute 1 `
                    -MaxPartitionCompute $computeAlloc `
                    -OptimalPartitionCompute $computeAlloc `
                    -MinPartitionDecode 1 `
                    -MaxPartitionDecode $decodeAlloc `
                    -OptimalPartitionDecode $decodeAlloc `
                    -MinPartitionEncode $encodeMin `
                    -MaxPartitionEncode $encodeMax `
                    -OptimalPartitionEncode $encodeMax `
                    -ErrorAction Stop
            }
        }
    }

    $updatedVM = Get-VM -Name $VMName
    $updatedGpu = Get-VMGpuPartitionAdapter -VMName $VMName -ErrorAction SilentlyContinue
    $finalVRAM = 0
    if ($updatedGpu -and $updatedGpu.MaxPartitionVRAM) {
        $finalVRAM = [math]::Round(($updatedGpu.MaxPartitionVRAM / $totalVramUnits) * $hostMaxVramMb)
    }

    return [PSCustomObject]@{
        Success = $true
        VMName = $VMName
        ProcessorCount = $updatedVM.ProcessorCount
        MemoryStartupGB = [math]::Round($updatedVM.MemoryStartup / 1GB, 1)
        VRAMMB = $finalVRAM
    }
}

function Rename-GamingVM {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$OldVMName,
        [Parameter(Mandatory=$true)][string]$NewVMName
    )

    $OldVMName = $OldVMName.Trim()
    $NewVMName = $NewVMName.Trim()

    if ($OldVMName -eq $NewVMName) {
        return [PSCustomObject]@{ Success = $true; OldVMName = $OldVMName; NewVMName = $NewVMName; NoChange = $true }
    }

    if ([string]::IsNullOrWhiteSpace($NewVMName)) {
        throw "New VM name cannot be empty."
    }

    if ($NewVMName -match '[\\/:*?"<>|]') {
        throw "VM name contains invalid characters (\ / : * ? `"` < > |)."
    }

    $targetVM = Get-VM -Name $OldVMName -ErrorAction SilentlyContinue
    if (-not $targetVM) {
        throw "Virtual machine '$OldVMName' not found in Hyper-V."
    }

    $existing = Get-VM -Name $NewVMName -ErrorAction SilentlyContinue
    if ($existing) {
        throw "Virtual machine named '$NewVMName' already exists."
    }

    Write-Host "[+] Renaming Hyper-V VM from '$OldVMName' to '$NewVMName'..." -ForegroundColor Green
    Rename-VM -Name $OldVMName -NewName $NewVMName -ErrorAction Stop

    # Update proxy-profiles.json
    $cfg = Get-ProxyConfig
    if (-not $cfg.assignments) {
        $cfg | Add-Member -MemberType NoteProperty -Name "assignments" -Value ([PSCustomObject]@{}) -Force
    }
    $oldAssign = $cfg.assignments.$OldVMName
    $assignedIP = if ($oldAssign -and $oldAssign.ip) {
        $oldAssign.ip
    } elseif ($Script:VMIPMap -and $Script:VMIPMap.ContainsKey($OldVMName)) {
        $Script:VMIPMap[$OldVMName]
    } else {
        $null
    }
    $newAssign = [PSCustomObject]@{
        enabled   = if ($oldAssign) { [bool]$oldAssign.enabled } else { $false }
        profileId = if ($oldAssign) { $oldAssign.profileId } else { $null }
        ip        = $assignedIP
    }
    $cfg.assignments | Add-Member -MemberType NoteProperty -Name $NewVMName -Value $newAssign -Force
    if ($oldAssign) {
        $cfg.assignments.PSObject.Properties.Remove($OldVMName)
    }
    Save-ProxyConfig $cfg

    # Update $Script:VMIPMap
    if ($Script:VMIPMap) {
        if ($assignedIP) {
            $Script:VMIPMap[$NewVMName] = $assignedIP
        } elseif ($Script:VMIPMap.ContainsKey($OldVMName)) {
            $Script:VMIPMap[$NewVMName] = $Script:VMIPMap[$OldVMName]
        }
        if ($Script:VMIPMap.ContainsKey($OldVMName)) {
            $Script:VMIPMap.Remove($OldVMName)
        }
    }

    # Update guest C:\Setup\vmname.txt
    $vm = Get-VM -Name $NewVMName
    if ($vm.State -eq 'Running') {
        try {
            $cred = New-Object System.Management.Automation.PSCredential("Gamer", (New-Object System.Security.SecureString))
            Invoke-Command -VMName $NewVMName -Credential $cred -ScriptBlock {
                param($name)
                try {
                    if (-not (Test-Path "C:\Setup")) { New-Item -ItemType Directory -Path "C:\Setup" -Force | Out-Null }
                    Set-Content -Path "C:\Setup\vmname.txt" -Value $name -Encoding ASCII
                    Rename-Computer -NewName $name -Force -ErrorAction SilentlyContinue
                } catch {}
            } -ArgumentList $NewVMName -ErrorAction SilentlyContinue
        } catch {}
    } else {
        try {
            $vhd = (Get-VMHardDiskDrive -VMName $NewVMName -ErrorAction SilentlyContinue | Select-Object -First 1).Path
            if ($vhd -and (Test-Path $vhd)) {
                Update-VHDSetupFile -VHDPath $vhd -FileName "vmname.txt" -Content $NewVMName
            }
        } catch {
            Write-Warning "Offline vmname.txt update note: $_"
        }
    }

    # Rebuild Sing-box configuration
    Build-SingBoxConfig
    if (Get-Process sing-box -ErrorAction SilentlyContinue) {
        Start-ProxyEngine
    }

    return [PSCustomObject]@{
        Success = $true
        OldVMName = $OldVMName
        NewVMName = $NewVMName
    }
}

function Set-VMStaticIP {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$VMName,
        [Parameter(Mandatory=$true)][string]$IPAddress
    )

    $VMName = $VMName.Trim()
    $IPAddress = $IPAddress.Trim()

    if ($IPAddress -notmatch '^192\.168\.100\.(\d+)$') {
        throw "IP address '$IPAddress' is not in subnet 192.168.100.x (valid range 192.168.100.2 - 192.168.100.254)."
    }

    $octet = [int]$Matches[1]
    if ($octet -lt 2 -or $octet -gt 254) {
        throw "IP address last octet ($octet) must be between 2 and 254 (1 is reserved for host gateway)."
    }

    # Check for IP collisions across all configs, maps, and live adapters
    $cfg = Get-ProxyConfig
    $usedIps = @{}
    if ($cfg -and $cfg.assignments) {
        foreach ($prop in $cfg.assignments.PSObject.Properties) {
            if ($prop.Name -ne $VMName -and $prop.Value -and $prop.Value.ip) {
                $usedIps[$prop.Value.ip] = $prop.Name
            }
        }
    }
    if ($Script:VMIPMap) {
        foreach ($k in $Script:VMIPMap.Keys) {
            if ($k -ne $VMName -and $Script:VMIPMap[$k]) {
                if (-not $usedIps.ContainsKey($Script:VMIPMap[$k])) {
                    $usedIps[$Script:VMIPMap[$k]] = $k
                }
            }
        }
    }
    $allVMs = Get-VM -ErrorAction SilentlyContinue
    foreach ($v in $allVMs) {
        if ($v.Name -ne $VMName) {
            $liveIps = $v.NetworkAdapters.IPAddresses | Where-Object { $_ -like "192.168.100.*" }
            foreach ($lip in $liveIps) {
                if (-not $usedIps.ContainsKey($lip)) {
                    $usedIps[$lip] = $v.Name
                }
            }
        }
    }

    if ($usedIps.ContainsKey($IPAddress)) {
        throw "IP address '$IPAddress' is already in use by virtual machine '$($usedIps[$IPAddress])'."
    }

    Write-Host "[+] Configuring static IP '$IPAddress' for $VMName..." -ForegroundColor Green

    # Update guest filesystem and adapter
    $vm = Get-VM -Name $VMName -ErrorAction Stop
    if ($vm.State -eq 'Running') {
        try {
            $cred = New-Object System.Management.Automation.PSCredential("Gamer", (New-Object System.Security.SecureString))
            Invoke-Command -VMName $VMName -Credential $cred -ScriptBlock {
                param($newIp)
                try {
                    if (-not (Test-Path "C:\Setup")) { New-Item -ItemType Directory -Path "C:\Setup" -Force | Out-Null }
                    Set-Content -Path "C:\Setup\ip.txt" -Value $newIp -Encoding ASCII
                    $gamingNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { 
                        $ips = (Get-NetIPAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).IPAddress
                        $ips -like "192.168.100.*"
                    } | Select-Object -First 1
                    if (-not $gamingNic) {
                        $gamingNic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.MacAddress -notlike "00-15-5D*" -and $_.Name -notlike "*Internet*" } | Select-Object -First 1
                    }
                    if ($gamingNic) {
                        & netsh interface ipv4 set address name="$($gamingNic.Name)" static $newIp 255.255.255.0 192.168.100.1 1
                    }
                } catch {}
            } -ArgumentList $IPAddress -ErrorAction SilentlyContinue
        } catch {
            Write-Warning "PowerShell Direct guest IP update note: $_"
        }
    } else {
        $vhd = (Get-VMHardDiskDrive -VMName $VMName -ErrorAction Stop | Select-Object -First 1).Path
        if ($vhd -and (Test-Path $vhd)) {
            Update-VHDSetupFile -VHDPath $vhd -FileName "ip.txt" -Content $IPAddress
        }
    }

    # Update proxy-profiles.json
    if (-not $cfg.assignments) {
        $cfg | Add-Member -MemberType NoteProperty -Name "assignments" -Value ([PSCustomObject]@{}) -Force
    }
    if (-not $cfg.assignments.$VMName) {
        $newAssign = [PSCustomObject]@{ enabled = $false; profileId = $null; ip = $IPAddress }
        $cfg.assignments | Add-Member -MemberType NoteProperty -Name $VMName -Value $newAssign -Force
    } else {
        if (-not ($cfg.assignments.$VMName.PSObject.Properties['ip'])) {
            $cfg.assignments.$VMName | Add-Member -MemberType NoteProperty -Name "ip" -Value $IPAddress -Force
        } else {
            $cfg.assignments.$VMName.ip = $IPAddress
        }
    }
    Save-ProxyConfig $cfg

    # Update $Script:VMIPMap
    if ($Script:VMIPMap) {
        $Script:VMIPMap[$VMName] = $IPAddress
    }

    # Rebuild Sing-box configuration
    Build-SingBoxConfig
    if (Get-Process sing-box -ErrorAction SilentlyContinue) {
        Start-ProxyEngine
    }

    return [PSCustomObject]@{
        Success = $true
        VMName = $VMName
        IP = $IPAddress
    }
}

function Remove-GamingVM {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$VMName,
        [switch]$DeleteDiskFiles = $true,
        [switch]$ForceStop
    )

    $VMName = $VMName.Trim()
    if ([string]::IsNullOrWhiteSpace($VMName)) {
        throw "VM name cannot be empty."
    }

    $vm = Get-VM -Name $VMName -ErrorAction SilentlyContinue
    if (-not $vm) {
        throw "Virtual machine '$VMName' not found in Hyper-V."
    }

    if ($vm.State -ne 'Off') {
        if (-not $ForceStop) {
            throw "Virtual machine '$VMName' must be turned off before deletion."
        }
        Write-Host "[*] Stopping running VM '$VMName' before deletion..." -ForegroundColor Yellow
        Stop-VM -Name $VMName -TurnOff -Force -ErrorAction Stop
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline) {
            $cur = Get-VM -Name $VMName -ErrorAction SilentlyContinue
            if (-not $cur -or $cur.State -eq 'Off') { break }
            Start-Sleep -Milliseconds 300
        }
    }

    $diskPaths = @(
        Get-VMHardDiskDrive -VMName $VMName -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty Path |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        Select-Object -Unique
    )
    $snapshotPaths = @()
    $snapshots = @(Get-VMSnapshot -VMName $VMName -ErrorAction SilentlyContinue)
    if ($snapshots.Count -gt 0) {
        foreach ($snap in $snapshots) {
            foreach ($sd in @($snap.HardDrives)) {
                if ($sd.Path) { $snapshotPaths += $sd.Path }
            }
        }
        Write-Host "[*] Removing $($snapshots.Count) snapshot(s) for '$VMName'..." -ForegroundColor Gray
        $snapshots | Remove-VMSnapshot -IncludeAllChildSnapshots -Confirm:$false -ErrorAction SilentlyContinue
    }

    # Protect any VHDX still referenced by other VMs (directly or as a parent differencing base)
    $protectedPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($otherVm in @(Get-VM -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne $VMName })) {
        foreach ($otherDisk in @(Get-VMHardDiskDrive -VMName $otherVm.Name -ErrorAction SilentlyContinue)) {
            if (-not [string]::IsNullOrWhiteSpace($otherDisk.Path)) {
                [void]$protectedPaths.Add($otherDisk.Path)
                try {
                    $vhdMeta = Get-VHD -Path $otherDisk.Path -ErrorAction SilentlyContinue
                    if ($vhdMeta -and -not [string]::IsNullOrWhiteSpace($vhdMeta.ParentPath)) {
                        [void]$protectedPaths.Add($vhdMeta.ParentPath)
                    }
                } catch {}
            }
        }
    }

    Write-Host "[+] Removing Hyper-V VM '$VMName'..." -ForegroundColor Yellow
    Remove-VM -Name $VMName -Force -ErrorAction Stop

    $deletedDisks = @()
    $skippedDisks = @()
    if ($DeleteDiskFiles) {
        $allCandidateDisks = @($diskPaths + $snapshotPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
        foreach ($dp in $allCandidateDisks) {
            $leaf = [System.IO.Path]::GetFileName($dp)
            if ($protectedPaths.Contains($dp) -or $leaf -ieq 'Gaming-Base.vhdx') {
                Write-Host "    [*] Preserving shared/base disk: $dp" -ForegroundColor DarkGray
                $skippedDisks += $dp
                continue
            }
            if (Test-Path -LiteralPath $dp) {
                try {
                    Dismount-VHD -Path $dp -ErrorAction SilentlyContinue | Out-Null
                    Remove-Item -LiteralPath $dp -Force -ErrorAction Stop
                    Write-Host "    -> Deleted virtual disk: $dp" -ForegroundColor Gray
                    $deletedDisks += $dp
                } catch {
                    Write-Warning "Failed to delete disk '$dp': $($_.Exception.Message)"
                    $skippedDisks += $dp
                }
            }
        }
    }

    # Clean up proxy-profiles.json assignment (case-insensitive)
    $hadActiveProxy = $false
    $cfg = Get-ProxyConfig
    if ($cfg -and $cfg.assignments) {
        $matchingKeys = @($cfg.assignments.PSObject.Properties | Where-Object { $_.Name -ieq $VMName } | Select-Object -ExpandProperty Name)
        foreach ($k in $matchingKeys) {
            if ($cfg.assignments.$k -and $cfg.assignments.$k.enabled) {
                $hadActiveProxy = $true
            }
            $cfg.assignments.PSObject.Properties.Remove($k)
        }
        if ($matchingKeys.Count -gt 0) {
            Save-ProxyConfig $cfg
            Write-Host "    -> Removed '$VMName' from proxy-profiles.json" -ForegroundColor Gray
        }
    }

    if ($Script:VMIPMap -and $Script:VMIPMap.ContainsKey($VMName)) {
        $Script:VMIPMap.Remove($VMName)
    }

    # Rebuild sing-box configuration (and reload if running & this VM had an active proxy route)
    $hasAnyProxied = Build-SingBoxConfig
    if ($hadActiveProxy -and (Get-Process sing-box -ErrorAction SilentlyContinue)) {
        if ($hasAnyProxied) {
            Start-ProxyEngine
        } else {
            Stop-ProxyEngine
        }
    }

    return [PSCustomObject]@{
        Success      = $true
        VMName       = $VMName
        DeletedDisks = $deletedDisks
        SkippedDisks = $skippedDisks
    }
}

if ($MyInvocation.MyCommand.CommandType -eq 'Script' -and $ExecutionContext.SessionState.Module) {
    Export-ModuleMember -Function Get-ProxyConfig, Save-ProxyConfig, Test-ProxyEndpoint, Build-SingBoxConfig, `
                                Start-ProxyEngine, Stop-ProxyEngine, Set-VMProxyRouting, Get-VMProxyState, Remove-ProxyProfile, `
                                Set-VMHardwareConfig, Rename-GamingVM, Set-VMStaticIP, Remove-GamingVM, Update-VHDSetupFile, `
                                Get-HostGpuPartitionInfo, Find-OrphanedVMGpuPartitions, Repair-VMGpuPartitionAdapter, Sync-VMGpuDrivers -ErrorAction SilentlyContinue
}
