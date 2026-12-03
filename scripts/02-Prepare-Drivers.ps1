<#
.SYNOPSIS
    Prepares and stages host GPU drivers (AMD, NVIDIA, Intel), Virtual Display Driver, Sunshine, and Anti-VM HWID Spoofing tools.
.DESCRIPTION
    Detects active partitionable host GPU driver packages (DriverStore, System32, SysWOW64),
    configures Virtual Display Driver with 1024x768 @ 60Hz default, stages desktop tools,
    Volumeid64, and HWID audit/spoofing scripts ready for offline injection into VM VHDX.
#>

[CmdletBinding()]
param(
    [string]$StagingRoot = "",
    [string]$DesktopToolsSource = "",
    [Alias("SkipStreaming")]
    [switch]$SkipSunshine = $true
)

$ErrorActionPreference = "Stop"

# Auto-elevate or require Administrator
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "02-Prepare-Drivers.ps1 must be run in an elevated PowerShell session (as Administrator)."
}

$RepoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($StagingRoot)) {
    $StagingRoot = Join-Path $RepoRoot "staging"
}
if ([string]::IsNullOrWhiteSpace($DesktopToolsSource)) {
    $defaultSoftwareDir = Join-Path $RepoRoot "software\desktop"
    if (Test-Path $defaultSoftwareDir) {
        $DesktopToolsSource = $defaultSoftwareDir
    } else {
        $DesktopToolsSource = Join-Path $StagingRoot "guest_setup\desktop_tools"
    }
}

Write-Host "=== Staging GPU-PV Drivers and Guest Packages ===" -ForegroundColor Cyan

$driverStaging = Join-Path $StagingRoot "drivers"
$guestSetupStaging = Join-Path $StagingRoot "guest_setup"

if (Test-Path $driverStaging) {
    Write-Host "[*] Cleaning previous staged driver files..." -ForegroundColor DarkGray
    Remove-Item -Path $driverStaging -Recurse -Force -ErrorAction SilentlyContinue
}

New-Item -ItemType Directory -Path "$driverStaging\HostDriverStore\FileRepository" -Force | Out-Null
New-Item -ItemType Directory -Path "$driverStaging\System32" -Force | Out-Null
New-Item -ItemType Directory -Path "$driverStaging\SysWOW64" -Force | Out-Null
New-Item -ItemType Directory -Path $guestSetupStaging -Force | Out-Null

function Get-InfSystemFiles {
    param([string]$InfPath)
    $lines = Get-Content -LiteralPath $InfPath -ErrorAction Stop
    $sections = @{}
    $cur = ""
    foreach ($raw in $lines) {
        $line = ($raw -replace ';.*$', '').Trim()
        if (-not $line) { continue }
        if ($line -match '^\[([^\]]+)\]$') {
            $cur = $Matches[1].Trim()
            if (-not $sections.ContainsKey($cur)) {
                $sections[$cur] = New-Object System.Collections.Generic.List[string]
            }
        } elseif ($cur) {
            $sections[$cur].Add($line)
        }
    }

    $destDirs = @{}
    $defaultDir = ""
    if ($sections.ContainsKey('DestinationDirs')) {
        foreach ($l in $sections['DestinationDirs']) {
            if ($l -match '^([^=]+?)\s*=\s*(.+)$') {
                $k = $Matches[1].Trim()
                $v = $Matches[2].Trim()
                if ($k -ieq 'DefaultDestDir') { $defaultDir = $v } else { $destDirs[$k] = $v }
            }
        }
    }

    $copySecs = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    $directCopyFiles = New-Object System.Collections.Generic.List[string]
    foreach ($kv in $sections.GetEnumerator()) {
        foreach ($l in $kv.Value) {
            if ($l -match '^CopyFiles\s*=\s*(.+)$') {
                foreach ($part in ($Matches[1] -split ',')) {
                    $p = $part.Trim()
                    if (-not $p) { continue }
                    if ($p.StartsWith("@")) {
                        $directFile = $p.Substring(1).Trim()
                        if ($directFile) { $directCopyFiles.Add($directFile) }
                    } else {
                        [void]$copySecs.Add($p)
                    }
                }
            }
        }
    }

    $sys32 = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    $syswow = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    if ($directCopyFiles.Count -gt 0 -and $defaultDir) {
        $defParts = @($defaultDir -split ',' | ForEach-Object { $_.Trim() })
        $defId = $defParts[0]
        $defSub = if ($defParts.Count -gt 1) { $defParts[1] } else { "" }
        if ($defId -eq '11') {
            $pref = if ($defSub) { "$defSub\" } else { "" }
            foreach ($df in $directCopyFiles) { [void]$sys32.Add("$pref$df") }
        } elseif ($defId -eq '16425' -or ($defId -eq '10' -and $defSub -imatch '^SysWOW64(\\|$)?')) {
            $rest = if ($defId -eq '10') { $defSub -ireplace '^SysWOW64\\?', '' } else { $defSub }
            $pref = if ($rest) { "$rest\" } else { "" }
            foreach ($df in $directCopyFiles) { [void]$syswow.Add("$pref$df") }
        }
    }
    foreach ($secName in $copySecs) {
        if (-not $sections.ContainsKey($secName)) { continue }
        $dirSpec = if ($destDirs.ContainsKey($secName)) { $destDirs[$secName] } else { $defaultDir }
        if (-not $dirSpec) { continue }
        $parts = @($dirSpec -split ',' | ForEach-Object { $_.Trim() })
        $dirId = $parts[0]
        $sub = if ($parts.Count -gt 1) { $parts[1] } else { "" }

        $targetSet = $null
        $relPrefix = ""
        if ($dirId -eq '11') {
            $targetSet = $sys32
            if ($sub) { $relPrefix = "$sub\" }
        } elseif ($dirId -eq '16425' -or ($dirId -eq '10' -and $sub -imatch '^SysWOW64(\\|$)?')) {
            $targetSet = $syswow
            if ($dirId -eq '10') {
                $rest = $sub -ireplace '^SysWOW64\\?', ''
                if ($rest) { $relPrefix = "$rest\" }
            } elseif ($sub) {
                $relPrefix = "$sub\"
            }
        }
        if ($null -eq $targetSet) { continue }

        foreach ($fl in $sections[$secName]) {
            $fn = ($fl -split ',')[0].Trim()
            if ($fn) { [void]$targetSet.Add("$relPrefix$fn") }
        }
    }

    [PSCustomObject]@{
        System32 = $sys32
        SysWOW64 = $syswow
    }
}

# 1. Detect active physical / partitionable GPU(s) on host
Write-Host "[+] Detecting host GPU(s) for GPU-PV driver extraction..." -ForegroundColor Cyan
$gpuDevices = New-Object System.Collections.Generic.List[object]
$seenInstanceIds = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)

$partGpus = Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue
foreach ($pg in $partGpus) {
    if ($pg.Name -match '^\\\\\?\\(PCI#[^#]+#[^#]+)#\{') {
        $instId = $Matches[1].Replace('#', '\')
        $pnp = Get-PnpDevice -InstanceId $instId -ErrorAction SilentlyContinue
        if ($pnp -and $seenInstanceIds.Add($pnp.InstanceId)) {
            $gpuDevices.Add($pnp)
        }
    }
}

if ($gpuDevices.Count -eq 0) {
    $displayPnp = Get-PnpDevice -Class Display -Status OK -ErrorAction SilentlyContinue | Where-Object {
        $_.InstanceId -like 'PCI\*' -and
        $_.FriendlyName -notmatch 'Microsoft Basic Display|Hyper-V|Virtual Display|MttVDD|Parsec|LuminonCore'
    }
    foreach ($pnp in $displayPnp) {
        if ($seenInstanceIds.Add($pnp.InstanceId)) {
            $gpuDevices.Add($pnp)
        }
    }
}

if ($gpuDevices.Count -eq 0) {
    throw "No physical GPU display adapter found on host!"
}

$onlineDrivers = $null
try {
    $onlineDrivers = Get-WindowsDriver -Online -ErrorAction Stop
} catch {
    Write-Warning "Get-WindowsDriver failed ($($_.Exception.Message)); falling back to DriverStore scan."
}

$driverRepoDirs = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([StringComparer]::OrdinalIgnoreCase)
$driverInfPaths = New-Object System.Collections.Generic.List[string]
$detectedGpuNames = New-Object System.Collections.Generic.List[string]
$detectedDriverVersions = New-Object System.Collections.Generic.List[string]
$detectedDeviceIds = New-Object System.Collections.Generic.List[string]
$detectedVendors = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)

function Add-DriverPackageByInfName([string]$infPublishedOrName) {
    if ([string]::IsNullOrWhiteSpace($infPublishedOrName)) { return }
    $infFileName = [System.IO.Path]::GetFileName($infPublishedOrName)
    if ($onlineDrivers) {
        $match = $onlineDrivers | Where-Object {
            $_.Driver -ieq $infFileName -or
            ($_.OriginalFileName -and [System.IO.Path]::GetFileName($_.OriginalFileName) -ieq $infFileName)
        } | Select-Object -First 1
        if ($match -and $match.OriginalFileName -and (Test-Path -LiteralPath $match.OriginalFileName)) {
            $repoDir = Split-Path -Path $match.OriginalFileName -Parent
            $repoName = Split-Path -Path $repoDir -Leaf
            if (-not $driverRepoDirs.ContainsKey($repoName)) {
                $driverRepoDirs[$repoName] = $repoDir
                $driverInfPaths.Add($match.OriginalFileName)
            }
            return
        }
    }

    $stem = [System.IO.Path]::GetFileNameWithoutExtension($infFileName)
    $fallbackDirs = Get-ChildItem "C:\Windows\System32\DriverStore\FileRepository" -Directory -Filter "${stem}.inf_*" -ErrorAction SilentlyContinue
    foreach ($fd in $fallbackDirs) {
        if (-not $driverRepoDirs.ContainsKey($fd.Name)) {
            $driverRepoDirs[$fd.Name] = $fd.FullName
            $infFile = Get-ChildItem -Path $fd.FullName -Filter "*.inf" -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($infFile) { $driverInfPaths.Add($infFile.FullName) }
        }
    }
}

foreach ($gpuDev in $gpuDevices) {
    $gpuName = $gpuDev.FriendlyName
    $detectedGpuNames.Add($gpuName)
    if ($gpuDev.InstanceId) { $detectedDeviceIds.Add($gpuDev.InstanceId) }
    $prov = ($gpuDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_DriverProvider -ErrorAction SilentlyContinue).Data
    $ver = ($gpuDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_DriverVersion -ErrorAction SilentlyContinue).Data
    if ($ver) { $detectedDriverVersions.Add([string]$ver) }
    $infPathProp = ($gpuDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_DriverInfPath -ErrorAction SilentlyContinue).Data

    if ($prov -match 'AMD|Advanced Micro Devices' -or $gpuName -match 'AMD|Radeon') {
        [void]$detectedVendors.Add("AMD")
    } elseif ($prov -match 'NVIDIA' -or $gpuName -match 'NVIDIA|GeForce|Quadro|RTX|GTX') {
        [void]$detectedVendors.Add("NVIDIA")
    } elseif ($prov -match 'Intel' -or $gpuName -match 'Intel') {
        [void]$detectedVendors.Add("Intel")
    } else {
        [void]$detectedVendors.Add($(if ($prov) { $prov } else { "Unknown" }))
    }

    Write-Host "    -> Active GPU: $gpuName (Driver: $ver, INF: $infPathProp, Provider: $prov)" -ForegroundColor Gray
    Add-DriverPackageByInfName $infPathProp

    # Include software component child drivers (e.g. AMDOCL, AMDWIN, NVIDIA components)
    $childrenProp = ($gpuDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_Children -ErrorAction SilentlyContinue).Data
    foreach ($childId in $childrenProp) {
        if ($childId -like 'SWD\DRIVERENUM\*') {
            $childDev = Get-PnpDevice -InstanceId $childId -ErrorAction SilentlyContinue
            if ($childDev) {
                $childInf = ($childDev | Get-PnpDeviceProperty -KeyName DEVPKEY_Device_DriverInfPath -ErrorAction SilentlyContinue).Data
                if ($childInf) {
                    Write-Host "    -> Component: $($childDev.FriendlyName) ($childInf)" -ForegroundColor DarkGray
                    Add-DriverPackageByInfName $childInf
                }
            }
        }
    }
}

# Fallback: parse VideoController InstalledDisplayDrivers if DriverStore mapping missed main package
if ($driverRepoDirs.Count -eq 0) {
    $vcs = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue
    foreach ($vc in $vcs) {
        if ($vc.InstalledDisplayDrivers) {
            foreach ($entry in ($vc.InstalledDisplayDrivers -split ',')) {
                $trimmed = $entry.Trim()
                if ($trimmed -match '(?i)\\DriverStore\\FileRepository\\([^\\]+)') {
                    $pkgName = $Matches[1]
                    $pkgPath = Join-Path "C:\Windows\System32\DriverStore\FileRepository" $pkgName
                    if ((Test-Path $pkgPath) -and (-not $driverRepoDirs.ContainsKey($pkgName))) {
                        $driverRepoDirs[$pkgName] = $pkgPath
                        $infFile = Get-ChildItem -Path $pkgPath -Filter "*.inf" -File -ErrorAction SilentlyContinue | Select-Object -First 1
                        if ($infFile) { $driverInfPaths.Add($infFile.FullName) }
                    }
                }
            }
        }
    }
}

if ($driverRepoDirs.Count -eq 0) {
    throw "Failed to locate active GPU driver package(s) in DriverStore\FileRepository!"
}

foreach ($kv in $driverRepoDirs.GetEnumerator()) {
    Write-Host "[+] Staging DriverStore repository: $($kv.Key)" -ForegroundColor Green
    $dest = Join-Path "$driverStaging\HostDriverStore\FileRepository" $kv.Key
    Copy-Item -Path $kv.Value -Destination $dest -Recurse -Force
}

# 2 & 3. Collect and copy System32 & SysWOW64 driver files from INF directives + vendor wildcard safety net
$sys32RelFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$syswowRelFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)

foreach ($infFull in $driverInfPaths) {
    try {
        $parsed = Get-InfSystemFiles -InfPath $infFull
        foreach ($f in $parsed.System32) { [void]$sys32RelFiles.Add($f) }
        foreach ($f in $parsed.SysWOW64) { [void]$syswowRelFiles.Add($f) }
    } catch {
        Write-Warning "Failed to parse INF '$infFull': $($_.Exception.Message)"
    }
}

function Copy-StagedSystemFile([string]$sourceRoot, [string]$destRoot, [string]$relPath) {
    $src = Join-Path $sourceRoot $relPath
    if (Test-Path -LiteralPath $src -PathType Leaf) {
        $dst = Join-Path $destRoot $relPath
        $dstDir = Split-Path -Path $dst -Parent
        if (-not (Test-Path -LiteralPath $dstDir)) {
            New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $src -Destination $dst -Force
        return $true
    }
    return $false
}

$sys32Count = 0
foreach ($rel in $sys32RelFiles) {
    if (Copy-StagedSystemFile "C:\Windows\System32" "$driverStaging\System32" $rel) { $sys32Count++ }
}

$syswowCount = 0
foreach ($rel in $syswowRelFiles) {
    if (Copy-StagedSystemFile "C:\Windows\SysWOW64" "$driverStaging\SysWOW64" $rel) { $syswowCount++ }
}

# Vendor wildcard safety net (ensures all NVIDIA nv*.* or AMD amd*/ati*/amf* runtime libraries are included)
if ($detectedVendors.Contains("NVIDIA")) {
    foreach ($f in (Get-ChildItem "C:\Windows\System32\nv*.*" -File -ErrorAction SilentlyContinue)) {
        if (-not $sys32RelFiles.Contains($f.Name)) {
            Copy-Item -LiteralPath $f.FullName -Destination "$driverStaging\System32\$($f.Name)" -Force
            $sys32Count++
        }
    }
    foreach ($f in (Get-ChildItem "C:\Windows\SysWOW64\nv*.*" -File -ErrorAction SilentlyContinue)) {
        if (-not $syswowRelFiles.Contains($f.Name)) {
            Copy-Item -LiteralPath $f.FullName -Destination "$driverStaging\SysWOW64\$($f.Name)" -Force
            $syswowCount++
        }
    }
}

if ($detectedVendors.Contains("AMD")) {
    foreach ($f in (Get-ChildItem "C:\Windows\System32" -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(amd|ati|amf)' })) {
        if (-not $sys32RelFiles.Contains($f.Name)) {
            Copy-Item -LiteralPath $f.FullName -Destination "$driverStaging\System32\$($f.Name)" -Force
            $sys32Count++
        }
    }
    foreach ($f in (Get-ChildItem "C:\Windows\SysWOW64" -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(amd|ati|amf)' })) {
        if (-not $syswowRelFiles.Contains($f.Name)) {
            Copy-Item -LiteralPath $f.FullName -Destination "$driverStaging\SysWOW64\$($f.Name)" -Force
            $syswowCount++
        }
    }
}

# Stage MSVC 140 runtime DLLs if present on host (required by AMD OpenCL/HIP/ADLX/vulkaninfo/clinfo on fresh Win11 guest)
$vcRuntimeDlls = @(
    "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll",
    "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
    "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "concrt140.dll"
)
foreach ($rtDll in $vcRuntimeDlls) {
    if (-not $sys32RelFiles.Contains($rtDll) -and (Copy-StagedSystemFile "C:\Windows\System32" "$driverStaging\System32" $rtDll)) {
        $sys32Count++
    }
    if (-not $syswowRelFiles.Contains($rtDll) -and (Copy-StagedSystemFile "C:\Windows\SysWOW64" "$driverStaging\SysWOW64" $rtDll)) {
        $syswowCount++
    }
}

Write-Host "[+] Staged $sys32Count System32 file(s) and $syswowCount SysWOW64 file(s)." -ForegroundColor Cyan

# Write gpu_info.json metadata
$gpuMeta = [PSCustomObject]@{
    Gpus           = @($detectedGpuNames)
    Vendors        = @($detectedVendors)
    DriverVersions = @($detectedDriverVersions)
    DeviceIds      = @($detectedDeviceIds)
    DriverStores   = @($driverRepoDirs.Keys)
    StagedAt       = (Get-Date).ToString("o")
}
$gpuMeta | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $driverStaging "gpu_info.json") -Encoding UTF8

# 4. Configure Virtual Display Driver with 1024x768 60Hz default
Write-Host "[+] Configuring Virtual Display Driver (1024x768 @ 60Hz default)..." -ForegroundColor Cyan
$vddSource = Join-Path $StagingRoot "VDD\VirtualDisplayDriver"
if (-not (Test-Path $vddSource)) {
    throw "VDD source folder not found at $vddSource"
}

$vddTarget = Join-Path $guestSetupStaging "VDD"
New-Item -ItemType Directory -Path $vddTarget -Force | Out-Null
Copy-Item -Path "$vddSource\*" -Destination $vddTarget -Recurse -Force

# Write customized vdd_settings.xml with 1024x768 @ 60Hz default
$vddXml = @"
<?xml version='1.0' encoding='utf-8'?>
<vdd_settings>
    <monitors>
        <count>1</count>
    </monitors>
    <gpu>
        <friendlyname>default</friendlyname>
    </gpu>
    <resolutions>
        <resolution>
            <width>1024</width>
            <height>768</height>
            <refresh_rate>60</refresh_rate>
        </resolution>
        <resolution>
            <width>1280</width>
            <height>720</height>
            <refresh_rate>60</refresh_rate>
        </resolution>
        <resolution>
            <width>1920</width>
            <height>1080</height>
            <refresh_rate>60</refresh_rate>
        </resolution>
    </resolutions>
    <options>
        <CustomEdid>false</CustomEdid>
        <PreventSpoof>false</PreventSpoof>
        <EdidCeaOverride>false</EdidCeaOverride>
        <HardwareCursor>true</HardwareCursor>
        <SDR10bit>false</SDR10bit>
        <HDRPlus>false</HDRPlus>
        <logging>false</logging>
        <debuglogging>false</debuglogging>
    </options>
</vdd_settings>
"@
Set-Content -Path "$vddTarget\vdd_settings.xml" -Value $vddXml -Encoding UTF8

# 5. Copy NefCon to guest setup
Write-Host "[+] Staging NefCon..." -ForegroundColor Cyan
$nefconSource = Join-Path $StagingRoot "nefcon"
$nefconTarget = Join-Path $guestSetupStaging "nefcon"
New-Item -ItemType Directory -Path $nefconTarget -Force | Out-Null
Copy-Item -Path "$nefconSource\*" -Destination $nefconTarget -Recurse -Force

# 6. Copy Sunshine MSI to guest setup (disabled by default; pass -SkipSunshine:$false to include)
$noSunshineFlag = Join-Path $guestSetupStaging "no_sunshine.flag"
$stagedSunshineMsi = Join-Path $guestSetupStaging "sunshine.msi"
if ($SkipSunshine) {
    Write-Host "[*] Skipping Sunshine installer staging (disabled by default; pass -SkipSunshine:`$false to enable)." -ForegroundColor DarkGray
    Remove-Item -Path $stagedSunshineMsi -Force -ErrorAction SilentlyContinue
    Set-Content -Path $noSunshineFlag -Value "1" -Encoding ASCII
} else {
    Remove-Item -Path $noSunshineFlag -Force -ErrorAction SilentlyContinue
    Write-Host "[+] Staging Sunshine installer..." -ForegroundColor Cyan
    $sunshineMsiSource = Join-Path $StagingRoot "sunshine.msi"
    if (-not (Test-Path -LiteralPath $sunshineMsiSource)) {
        throw "Sunshine installer not found at $sunshineMsiSource. Run 00-Download-Tools.ps1 or pass -SkipSunshine."
    }
    Copy-Item -Path $sunshineMsiSource -Destination $stagedSunshineMsi -Force
}

# 7. Stage desktop tools (from software\desktop or staging)
Write-Host "[+] Staging desktop tools..." -ForegroundColor Cyan
$destDesktopTools = Join-Path $guestSetupStaging "desktop_tools"
New-Item -ItemType Directory -Path $destDesktopTools -Force | Out-Null
if ($DesktopToolsSource -and (Test-Path -LiteralPath $DesktopToolsSource)) {
    if ($DesktopToolsSource -ne $destDesktopTools) {
        Get-ChildItem -LiteralPath $destDesktopTools -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    $toolsToStage = Get-ChildItem -LiteralPath $DesktopToolsSource | Where-Object { $_.Name -notin @(".gitkeep", "README.md", "Thumbs.db", "desktop.ini") }
    foreach ($item in $toolsToStage) {
        if ($DesktopToolsSource -ne $destDesktopTools) {
            Copy-Item -LiteralPath $item.FullName -Destination $destDesktopTools -Recurse -Force
        }
    }
    Write-Host "    Staged $($toolsToStage.Count) desktop item(s) (files/folders) from $DesktopToolsSource" -ForegroundColor Gray
} else {
    Write-Host "    [!] Notice: No desktop tools directory found ($DesktopToolsSource). Place files or folders in software\desktop" -ForegroundColor Yellow
}

# 8. Stage Sysinternals Volumeid64 and HWID Spoofing/Verification scripts
Write-Host "[+] Staging Sysinternals Volumeid64 and HWID scripts..." -ForegroundColor Cyan
$volSource = Join-Path $StagingRoot "Volumeid64.exe"
if (Test-Path $volSource) {
    Copy-Item -Path $volSource -Destination "$guestSetupStaging\Volumeid64.exe" -Force
} else {
    Write-Host "    [!] Notice: Volumeid64.exe not found in $StagingRoot. Run scripts\00-Download-Tools.ps1" -ForegroundColor Yellow
}
$verifyScript = Join-Path $PSScriptRoot "guest\Verify-HWID.ps1"
if (Test-Path $verifyScript) {
    Copy-Item -Path $verifyScript -Destination "$guestSetupStaging\Verify-HWID.ps1" -Force
}
$cleanIdScript = Join-Path $PSScriptRoot "guest\Guest-HyperV-CleanID.ps1"
if (Test-Path $cleanIdScript) {
    Copy-Item -Path $cleanIdScript -Destination "$guestSetupStaging\Guest-HyperV-CleanID.ps1" -Force
}

# 9. Stage ensure_static_ip.ps1 from guest scripts
Write-Host "[+] Staging ensure_static_ip.ps1 from guest scripts..." -ForegroundColor Cyan
$centralWatchdog = Join-Path $PSScriptRoot "guest\ensure_static_ip.ps1"
if (-not (Test-Path $centralWatchdog)) {
    $centralWatchdog = Join-Path $StagingRoot "ensure_static_ip.ps1"
}
if (Test-Path $centralWatchdog) {
    Copy-Item -Path $centralWatchdog -Destination "$guestSetupStaging\ensure_static_ip.ps1" -Force
}

# 10. Create guest auto-configuration script (install_guest_tools.ps1)
Write-Host "[+] Creating guest setup automation script (install_guest_tools.ps1)..." -ForegroundColor Cyan
$guestScript = @'
# Guest Automated Setup Script executed on first logon
$ErrorActionPreference = "Continue"

# Auto-elevate if not running as Administrator
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"" -Verb RunAs
    exit
}

Start-Transcript -Path "C:\Setup\guest_install.log" -Append

Write-Host "=== Starting Guest Environment Initialization ===" -ForegroundColor Cyan

# 0. Sync ComputerName if target saved in C:\Setup\vmname.txt
if (Test-Path "C:\Setup\vmname.txt") {
    $targetName = (Get-Content "C:\Setup\vmname.txt").Trim()
    if ($targetName -and $env:COMPUTERNAME -ne $targetName) {
        Write-Host "[+] Setting ComputerName to $targetName..."
        Rename-Computer -NewName $targetName -Force -ErrorAction SilentlyContinue
    }
}

# 1. Install VDD Driver Certificates (use -f so TrustedPublisher store is created during SetupComplete)
Write-Host "[+] Installing VDD Certificates..."
$vddCer = "C:\Setup\VDD\Virtual_Display_Driver.cer"
if (Test-Path $vddCer) {
    & certutil.exe -f -addstore "Root" $vddCer
    & certutil.exe -f -addstore "TrustedPublisher" $vddCer
    try {
        Import-Certificate -FilePath $vddCer -CertStoreLocation "Cert:\LocalMachine\Root" -ErrorAction SilentlyContinue | Out-Null
        Import-Certificate -FilePath $vddCer -CertStoreLocation "Cert:\LocalMachine\TrustedPublisher" -ErrorAction SilentlyContinue | Out-Null
    } catch {}
}

# Copy vdd_settings.xml before installing/starting MttVDD
New-Item -ItemType Directory -Path "C:\VirtualDisplayDriver" -Force -ErrorAction SilentlyContinue | Out-Null
Copy-Item -Path "C:\Setup\VDD\vdd_settings.xml" -Destination "C:\VirtualDisplayDriver\vdd_settings.xml" -Force -ErrorAction SilentlyContinue

# 2. Install VDD Device using NefCon (self-healing & idempotent: remove broken/duplicate nodes, ensure single healthy node)
Write-Host "[+] Installing Virtual Display Driver Device..."
$vddDevices = @(Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object {
    $_.InstanceId -like "ROOT\DISPLAY\*" -or
    $_.FriendlyName -like "*Virtual Display*" -or
    ($_.HardwareID -and ($_.HardwareID -contains "Root\MttVDD"))
})
$healthyVdd = @($vddDevices | Where-Object { $_.Status -eq 'OK' -and $_.Problem -eq 'CM_PROB_NONE' })
$brokenVdd = @($vddDevices | Where-Object { $_.Status -ne 'OK' -or $_.Problem -ne 'CM_PROB_NONE' })

foreach ($bad in $brokenVdd) {
    Write-Host "[!] Removing broken VDD node $($bad.InstanceId) (Status=$($bad.Status), Problem=$($bad.Problem))..."
    & pnputil.exe /remove-device "$($bad.InstanceId)" 2>&1 | Out-Null
}
if ($healthyVdd.Count -gt 1) {
    foreach ($extra in ($healthyVdd | Select-Object -Skip 1)) {
        Write-Host "[!] Removing duplicate VDD node $($extra.InstanceId)..."
        & pnputil.exe /remove-device "$($extra.InstanceId)" 2>&1 | Out-Null
    }
    $healthyVdd = @($healthyVdd | Select-Object -First 1)
}

if ($healthyVdd.Count -ge 1) {
    Write-Host "[*] Virtual Display Driver already installed and healthy ($($healthyVdd[0].InstanceId))."
} else {
    $nefcon = "C:\Setup\nefcon\x64\nefconw.exe"
    if (Test-Path $nefcon) {
        & $nefcon install "C:\Setup\VDD\MttVDD.inf" "Root\MttVDD"
        Start-Sleep -Seconds 5
    }
}

# 3-5. Install & Configure Sunshine (skipped if C:\Setup\no_sunshine.flag exists or installer absent)
$sunshineMsi = "C:\Setup\sunshine.msi"
if ((Test-Path "C:\Setup\no_sunshine.flag") -or (-not (Test-Path $sunshineMsi))) {
    Write-Host "[*] Sunshine installation and configuration skipped."
} else {
    Write-Host "[+] Installing Sunshine..."
    Start-Process msiexec.exe -ArgumentList "/i `"$sunshineMsi`" /qn /norestart" -Wait
    Start-Sleep -Seconds 5

    Write-Host "[+] Configuring Sunshine Service and Admin Credentials..."
    $sunshineExe = "C:\Program Files\Sunshine\sunshine.exe"
    if (-not (Test-Path $sunshineExe)) {
        $sunshineExe = "C:\Program Files\LizardByte\Sunshine\sunshine.exe"
    }
    if (Test-Path $sunshineExe) {
        & $sunshineExe --creds admin admin1234
        
        $serviceBat = Join-Path (Split-Path $sunshineExe) "scripts\install-service.bat"
        if (Test-Path $serviceBat) {
            & cmd.exe /c "`"$serviceBat`""
        } else {
            $svcExe = Join-Path (Split-Path $sunshineExe) "tools\sunshinesvc.exe"
            sc.exe create SunshineService binPath= "`"$svcExe`"" start= auto DisplayName= "Sunshine Service"
            sc.exe start SunshineService
        }
    }

    Write-Host "[+] Adding Firewall Rules for Sunshine..."
    New-NetFirewallRule -DisplayName "Sunshine TCP" -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47984,47989,47990,48010 -Profile Any -ErrorAction SilentlyContinue | Out-Null
    New-NetFirewallRule -DisplayName "Sunshine UDP" -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47998,47999,48000,48002,48010 -Profile Any -ErrorAction SilentlyContinue | Out-Null
}

# 6. Set Static Network IP and register watchdog
Write-Host "[+] Configuring Static Network IP..."
$ip = "192.168.100.11"
if (Test-Path "C:\Setup\ip.txt") {
    $ip = (Get-Content "C:\Setup\ip.txt").Trim()
}

$allAdapters = Get-NetAdapter -ErrorAction SilentlyContinue
$internetNic = $allAdapters | Where-Object { $_.MacAddress -like "00-15-5D*" -or $_.Name -like "*Internet*" } | Select-Object -First 1
$netAdapter = $allAdapters | Where-Object {
    ($_.Status -eq 'Up' -or $_.HardwareInterface) -and
    (-not $internetNic -or $_.ifIndex -ne $internetNic.ifIndex)
} | Select-Object -First 1
if (-not $netAdapter -and $allAdapters) {
    $netAdapter = $allAdapters | Select-Object -First 1
}
if ($netAdapter) {
    Enable-NetAdapter -Name $netAdapter.Name -Confirm:$false -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    if ($internetNic -and $internetNic.Status -eq 'Up') {
        & netsh interface ipv4 set address name="$($netAdapter.Name)" static $ip 255.255.255.0 none
    } else {
        & netsh interface ipv4 set address name="$($netAdapter.Name)" static $ip 255.255.255.0 192.168.100.1 1
        & netsh interface ipv4 set dns name="$($netAdapter.Name)" static 9.9.9.9 primary
        & netsh interface ipv4 add dns name="$($netAdapter.Name)" 149.112.112.112 index=2
    }
    Set-NetIPInterface -InterfaceIndex $netAdapter.ifIndex -Dhcp Disabled -ErrorAction SilentlyContinue
    Write-Host "[+] Configured IP: $ip on $($netAdapter.Name)"
}

# Register network watchdog task and run immediately
try {
    $action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\Setup\ensure_static_ip.ps1"
    $triggerBoot = New-ScheduledTaskTrigger -AtStartup
    $triggerRepeat = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 1)
    $taskPrincipal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName "Ensure-GamingNetwork" -Action $action -Trigger @($triggerBoot, $triggerRepeat) -Principal $taskPrincipal -Force -ErrorAction SilentlyContinue | Out-Null
    Write-Host "[+] Registered Ensure-GamingNetwork scheduled task"
    if (Test-Path "C:\Setup\ensure_static_ip.ps1") {
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Setup\ensure_static_ip.ps1"
    }
} catch {
    Write-Warning "Could not register network watchdog task: $_"
}

# 7. Enable Remote Desktop
Write-Host "[+] Enabling Remote Desktop..."
Set-ItemProperty -Path 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name "fDenyTSConnections" -Value 0
New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -Force -ErrorAction SilentlyContinue | Out-Null
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -Name "fEnableWddmDriver" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
Enable-NetFirewallRule -DisplayGroup "Remote Desktop" -ErrorAction SilentlyContinue
Enable-NetFirewallRule -Name "RemoteDesktop-UserMode-In-TCP", "RemoteDesktop-UserMode-In-UDP" -ErrorAction SilentlyContinue

# 8. Set High Performance Power Plan & Disable Sleep/Hibernation
Write-Host "[+] Setting High Performance Power Plan & Disabling Sleep/Hibernation..."
powercfg -setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c 2>$null
powercfg /change monitor-timeout-ac 0 2>$null
powercfg /change standby-timeout-ac 0 2>$null
powercfg /change hibernate-timeout-ac 0 2>$null
powercfg -h off 2>$null

# 9. Deploy all desktop tools (files and folders) to Public Desktop
Write-Host "[+] Configuring Public Desktop tools..."
$publicDesktop = "C:\Users\Public\Desktop"
if (-not (Test-Path $publicDesktop)) {
    New-Item -ItemType Directory -Path $publicDesktop -Force -ErrorAction SilentlyContinue | Out-Null
}

# Clean any legacy AntiOS leftovers from Public Desktop
Remove-Item -Path "$publicDesktop\*AntiOS*" -Force -Recurse -ErrorAction SilentlyContinue

# Copy all software files and folders to Public\Desktop
if (Test-Path "C:\Setup\desktop_tools") {
    Get-ChildItem -LiteralPath "C:\Setup\desktop_tools" | Where-Object { $_.Name -notin @(".gitkeep", "README.md", "Thumbs.db", "desktop.ini") } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $publicDesktop -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# Clean up any copies from Default\Desktop and user Desktops to prevent duplicate icons in Windows Explorer
$userDesktops = @("C:\Users\Default\Desktop", "C:\Users\Gamer\Desktop")
$currentDesktop = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::Desktop)
if ($currentDesktop -and ($userDesktops -notcontains $currentDesktop)) {
    $userDesktops += $currentDesktop
}
foreach ($dupDir in $userDesktops) {
    if (Test-Path $dupDir) {
        Remove-Item -Path "$dupDir\ChromeSetup*" -Force -ErrorAction SilentlyContinue
        Remove-Item -Path "$dupDir\RealVNC*" -Force -ErrorAction SilentlyContinue
        Remove-Item -Path "$dupDir\rustdesk*" -Force -ErrorAction SilentlyContinue
        Remove-Item -Path "$dupDir\Winhance*" -Force -ErrorAction SilentlyContinue
        Remove-Item -Path "$dupDir\winrar*" -Force -ErrorAction SilentlyContinue
        Remove-Item -Path "$dupDir\*.bat", "$dupDir\*.ps1", "$dupDir\*AntiOS*" -Force -ErrorAction SilentlyContinue
    }
}

# 10. VolumeID Randomization (once per MachineGuid so SetupComplete + RunOnce doesn't run twice)
$volExe = "C:\Setup\Volumeid64.exe"
if (Test-Path $volExe) {
    try {
        $curMachineGuid = (Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Cryptography" -Name "MachineGuid" -ErrorAction SilentlyContinue).MachineGuid
        $volMarker = "C:\Setup\volid_guid.txt"
        $prevGuid = if (Test-Path $volMarker) { (Get-Content $volMarker -Raw -ErrorAction SilentlyContinue).Trim() } else { "" }
        if ($curMachineGuid -and $prevGuid -eq $curMachineGuid) {
            Write-Host "[*] Volume ID already randomized for MachineGuid $curMachineGuid; skipping duplicate run."
        } else {
            $chars = "0123456789ABCDEF".ToCharArray()
            $h1 = -join ($chars | Get-Random -Count 4)
            $h2 = -join ($chars | Get-Random -Count 4)
            $newVol = "$h1-$h2"
            Write-Host "[+] Randomizing C: Volume ID to $newVol..."
            & $volExe /accepteula C: $newVol 2>&1 | Out-Null
            if ($curMachineGuid) {
                Set-Content -Path $volMarker -Value $curMachineGuid -Encoding ASCII -ErrorAction SilentlyContinue
            }
        }
    } catch {
        Write-Warning "Volumeid execution notice: $_"
    }
}

# 11. Apply Winhance UI & Privacy Tweaks
Write-Host "[+] Applying UI and Privacy Tweaks..."
New-Item -Path "HKCU:\Software\Classes\CLSID\{86caaa31-5b10-4b0d-8860-e3430144d436}\InprocServer32" -Force -ErrorAction SilentlyContinue | Out-Null
Set-ItemProperty -Path "HKCU:\Software\Classes\CLSID\{86caaa31-5b10-4b0d-8860-e3430144d436}\InprocServer32" -Name "(default)" -Value "" -Force -ErrorAction SilentlyContinue

New-Item -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" -Force -ErrorAction SilentlyContinue | Out-Null
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" -Name "HideFileExt" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" -Name "Hidden" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" -Name "LaunchTo" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" -Name "HideIcons" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue

New-Item -Path "HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection" -Force -ErrorAction SilentlyContinue | Out-Null
Set-ItemProperty -Path "HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection" -Name "AllowTelemetry" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
Set-ItemProperty -Path "HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection" -Name "MaxTelemetryAllowed" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
Set-ItemProperty -Path "HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection" -Name "DoNotShowFeedbackNotifications" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue

Get-Service "DiagTrack" -ErrorAction SilentlyContinue | Set-Service -StartupType Disabled -ErrorAction SilentlyContinue
Get-Service "WerSvc" -ErrorAction SilentlyContinue | Set-Service -StartupType Disabled -ErrorAction SilentlyContinue
Get-Service "SysMain" -ErrorAction SilentlyContinue | Set-Service -StartupType Disabled -ErrorAction SilentlyContinue

# 11b. Online Debloat (Edge, OneDrive, remaining Copilot/Store/Widgets) - runs once
if (-not (Test-Path "C:\Setup\debloat_done.flag")) {
    Write-Host "[+] Removing Microsoft Edge, OneDrive, and leftover bloat..."
    foreach ($proc in @("msedge", "MicrosoftEdgeUpdate", "OneDrive", "Widgets", "WidgetService")) {
        Get-Process -Name $proc -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }

    # Uninstall Chromium Edge (preserving EdgeWebView)
    $edgeSetup = Get-ChildItem -Path "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\*\Installer\setup.exe", "${env:ProgramFiles}\Microsoft\Edge\Application\*\Installer\setup.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($edgeSetup) {
        Start-Process -FilePath $edgeSetup.FullName -ArgumentList "--uninstall --system-level --verbose-logging --force-uninstall" -Wait -NoNewWindow -ErrorAction SilentlyContinue
    }
    foreach ($edgeDir in @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge",
        "${env:ProgramFiles(x86)}\Microsoft\EdgeCore",
        "${env:ProgramFiles(x86)}\Microsoft\EdgeUpdate",
        "${env:ProgramFiles}\Microsoft\Edge",
        "${env:ProgramFiles}\Microsoft\EdgeUpdate"
    )) {
        if (Test-Path $edgeDir) {
            Remove-Item -Path $edgeDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    Get-ScheduledTask -TaskName "*MicrosoftEdge*" -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item -Path "C:\Users\Public\Desktop\Microsoft Edge.lnk", "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk" -Force -ErrorAction SilentlyContinue

    # Uninstall OneDrive
    foreach ($odSetup in @("$env:SystemRoot\System32\OneDriveSetup.exe", "$env:SystemRoot\SysWOW64\OneDriveSetup.exe")) {
        if (Test-Path $odSetup) {
            Start-Process -FilePath $odSetup -ArgumentList "/uninstall" -Wait -NoNewWindow -ErrorAction SilentlyContinue
            Remove-Item -Path $odSetup -Force -ErrorAction SilentlyContinue
        }
    }
    foreach ($odDir in @("${env:ProgramFiles}\Microsoft OneDrive", "${env:ProgramFiles(x86)}\Microsoft OneDrive", "$env:ProgramData\Microsoft OneDrive")) {
        if (Test-Path $odDir) {
            Remove-Item -Path $odDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    Get-ScheduledTask -TaskName "*OneDrive*" -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item -Path "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\OneDrive.lnk" -Force -ErrorAction SilentlyContinue

    # Clean up any remaining Copilot / Store / Bing / OneDriveSync / Xbox AppX packages
    $leftoverPatterns = @("*Copilot*", "*WindowsStore*", "*StorePurchaseApp*", "*BingNews*", "*BingSearch*", "*BingWeather*", "*OneDriveSync*", "*Xbox*", "*GamingApp*", "*Clipchamp*", "*DevHome*", "*OutlookForWindows*", "*MSTeams*", "*YourPhone*")
    Get-AppxPackage -AllUsers -ErrorAction SilentlyContinue | Where-Object {
        $pkg = $_
        (-not $pkg.NonRemovable) -and (-not $pkg.IsFramework) -and ($leftoverPatterns | Where-Object { $pkg.Name -like $_ })
    } | ForEach-Object {
        try {
            Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction SilentlyContinue | Out-Null
        } catch {}
    }

    Set-Content -Path "C:\Setup\debloat_done.flag" -Value "1" -Encoding ASCII
}

# 12. Allow local PowerShell scripts (Verify-HWID.ps1 / Guest-HyperV-CleanID.ps1) & ensure Gamer AutoLogon
try {
    if ((Get-ExecutionPolicy -Scope LocalMachine) -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
        Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope LocalMachine -Force -ErrorAction SilentlyContinue 2>$null
    }
} catch {}
Write-Host "[+] Ensuring Gamer AutoLogon configuration..."
$winlogonPath = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"
if (Test-Path $winlogonPath) {
    Set-ItemProperty -Path $winlogonPath -Name "AutoAdminLogon" -Value "1" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonPath -Name "DefaultUserName" -Value "Gamer" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonPath -Name "DefaultPassword" -Value "" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonPath -Name "AutoLogonCount" -Value 9999999 -Type DWord -Force -ErrorAction SilentlyContinue
}

Write-Host "=== Guest Initialization Finished ===" -ForegroundColor Green
Stop-Transcript
'@
[System.IO.File]::WriteAllText("$guestSetupStaging\install_guest_tools.ps1", $guestScript, [System.Text.UTF8Encoding]::new($true))

Write-Host "=== Staging Complete! ===" -ForegroundColor Green
