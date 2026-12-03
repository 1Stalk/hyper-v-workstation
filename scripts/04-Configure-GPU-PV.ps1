<#
.SYNOPSIS
    Provisions and configures Gaming-VM1 with GPU-PV and full hardware randomization.
.DESCRIPTION
    Creates differencing disk from Gaming-Base.vhdx, sets unique offline identity (IP 192.168.100.11,
    MachineGuid, ComputerName, SQM MachineId), resets SCSI Disk Identifier, randomizes SMBIOS
    (BIOS, BaseBoard, Chassis, UUID) via Hyper-V WMI v2, assigns realistic vendor MAC address,
    and attaches 1GB GPU partition slice. AntiOS is completely removed and superseded.
#>

[CmdletBinding()]
param(
    [string]$MasterVHDPath = "C:\Hyper-V\VMs\Gaming-Base.vhdx",
    [string]$VMName = "Gaming-VM1",
    [string]$VHDPath = "C:\Hyper-V\VMs\Gaming-VM1.vhdx",
    [string]$GuestIP = "192.168.100.11",
    [string]$SwitchName = "VM-Gaming-Switch",
    [int]$CPUCount = 4,
    [int64]$MemoryBytes = 8GB,
    [uint64]$VRAMUnits = 250000000,
    [string]$DesktopToolsSource = "",
    [Alias("SkipStreaming")]
    [switch]$SkipSunshine = $true
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($DesktopToolsSource)) {
    $defaultSoftwareDir = Join-Path $RepoRoot "software\desktop"
    if (Test-Path $defaultSoftwareDir) {
        $DesktopToolsSource = $defaultSoftwareDir
    } else {
        $DesktopToolsSource = Join-Path $RepoRoot "staging\guest_setup\desktop_tools"
    }
}

# Auto-elevate or require Administrator
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "04-Configure-GPU-PV.ps1 must be run in an elevated PowerShell session (as Administrator)."
}

Write-Host "=== Configuring Gaming VM: $VMName ($GuestIP) ===" -ForegroundColor Cyan

# 1. Resolve Master VHDX
if (-not (Test-Path $MasterVHDPath)) {
    throw "Master VHDX not found at: $MasterVHDPath"
}
Write-Host "[*] Master VHDX resolved: $MasterVHDPath" -ForegroundColor Gray

# Ensure master VHDX is marked Read-Only
try {
    [System.IO.File]::SetAttributes($MasterVHDPath, [System.IO.FileAttributes]::ReadOnly)
} catch {
    Write-Host "    [!] Notice: Master VHDX read-only attribute: $($_.Exception.Message)" -ForegroundColor DarkGray
}

# 2. Clean existing VM if present
$existingVM = Get-VM -Name $VMName -ErrorAction SilentlyContinue
if ($existingVM) {
    Write-Host "[!] VM '$VMName' already exists. Stopping and removing..." -ForegroundColor Yellow
    if ($existingVM.State -ne 'Off') {
        Stop-VM -Name $VMName -TurnOff -Force
        Start-Sleep -Seconds 2
    }
    Remove-VM -Name $VMName -Force
}

if (Test-Path $VHDPath) {
    Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
    Start-Sleep -Seconds 1
    Remove-Item -Path $VHDPath -Force
}

# 3. Create Differencing Disk
Write-Host "[+] Creating Differencing VHDX linked to Master: $VHDPath..." -ForegroundColor Green
New-VHD -ParentPath $MasterVHDPath -Path $VHDPath -Differencing | Out-Null

# 4. Mount Differencing Disk and configure unique identity
Write-Host "[+] Customizing unique guest identity for $VMName (IP: $GuestIP)..." -ForegroundColor Green
$mountedVhd = Mount-VHD -Path $VHDPath -Passthru
$diskNumber = $mountedVhd.DiskNumber
Start-Sleep -Seconds 2

$assignedTempLetter = $null
try {
    $winPart = Get-Partition -DiskNumber $diskNumber | Where-Object { $_.Type -like "*Basic data*" -or $_.GptType -eq '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}' } | Sort-Object Size -Descending | Select-Object -First 1
    if (-not $winPart) {
        throw "Failed to locate Windows partition on disk $diskNumber"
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
                Set-Partition -DiskNumber $diskNumber -PartitionNumber $winPart.PartitionNumber -NewDriveLetter $freeLetter -ErrorAction SilentlyContinue | Out-Null
                $winLetter = $freeLetter
                $assignedTempLetter = $freeLetter
            } else {
                $winLetter = ($winPart | Add-PartitionAccessPath -AssignDriveLetter -PassThru -ErrorAction SilentlyContinue).DriveLetter
            }
        }
    }

    if (-not $winLetter) {
        throw "Failed to obtain drive letter for partition on disk $diskNumber"
    }
    Write-Host "    -> Mounted Windows partition at ${winLetter}:" -ForegroundColor Gray

    # Update ip.txt and vmname.txt
    $setupDir = "${winLetter}:\Setup"
    if (-not (Test-Path $setupDir)) {
        New-Item -ItemType Directory -Path $setupDir -Force -ErrorAction SilentlyContinue | Out-Null
    }
    Set-Content -Path "$setupDir\ip.txt" -Value $GuestIP -Encoding ASCII
    Set-Content -Path "$setupDir\vmname.txt" -Value $VMName -Encoding ASCII
    Write-Host "    -> Configured target IP ($GuestIP) and target VM name ($VMName)" -ForegroundColor Gray

    # Ensure AntiOS is purged
    Get-ChildItem -Path "${winLetter}:\" -Filter "*AntiOS*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -Recurse -ErrorAction SilentlyContinue

    # Ensure desktop tools (files and folders) are present on Public Desktop & synced in C:\Setup\desktop_tools
    $publicDesktop = "${winLetter}:\Users\Public\Desktop"
    New-Item -ItemType Directory -Path $publicDesktop -Force -ErrorAction SilentlyContinue | Out-Null

    # Clean any legacy AntiOS leftovers from Public Desktop
    Remove-Item -Path "$publicDesktop\*AntiOS*" -Force -Recurse -ErrorAction SilentlyContinue

    $setupDesktopTools = "${winLetter}:\Setup\desktop_tools"
    New-Item -ItemType Directory -Path $setupDesktopTools -Force -ErrorAction SilentlyContinue | Out-Null

    # Copy all software files and folders to Public\Desktop and sync C:\Setup\desktop_tools
    if ($DesktopToolsSource -and (Test-Path -LiteralPath $DesktopToolsSource)) {
        Get-ChildItem -LiteralPath $setupDesktopTools -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath $DesktopToolsSource | Where-Object { $_.Name -notin @(".gitkeep", "README.md", "Thumbs.db", "desktop.ini") } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $publicDesktop -Recurse -Force -ErrorAction SilentlyContinue
            Copy-Item -LiteralPath $_.FullName -Destination $setupDesktopTools -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # Clean up any legacy copies from Default\Desktop and Gamer\Desktop
    $duplicateTargets = @("${winLetter}:\Users\Default\Desktop", "${winLetter}:\Users\Gamer\Desktop")
    foreach ($dupDir in $duplicateTargets) {
        if (Test-Path $dupDir) {
            Remove-Item -Path "$dupDir\*AntiOS*" -Force -Recurse -ErrorAction SilentlyContinue
        }
    }

    # Stage HWID scripts to C:\Setup (NOT to Desktop!)
    $setupDir = "${winLetter}:\Setup"
    New-Item -ItemType Directory -Path $setupDir -Force -ErrorAction SilentlyContinue | Out-Null
    if ($SkipSunshine) {
        Write-Host "    -> Sunshine installation disabled for $VMName (-SkipSunshine)" -ForegroundColor DarkGray
        Remove-Item -Path "$setupDir\sunshine.msi" -Force -ErrorAction SilentlyContinue
        Set-Content -Path "$setupDir\no_sunshine.flag" -Value "1" -Encoding ASCII
    } else {
        Remove-Item -Path "$setupDir\no_sunshine.flag" -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path "$setupDir\sunshine.msi")) {
            $sunSrc = @((Join-Path $RepoRoot "staging\guest_setup\sunshine.msi"), (Join-Path $RepoRoot "staging\sunshine.msi")) | Where-Object { Test-Path $_ } | Select-Object -First 1
            if ($sunSrc) { Copy-Item -Path $sunSrc -Destination "$setupDir\sunshine.msi" -Force -ErrorAction SilentlyContinue }
        }
    }
    $verifySrc = Join-Path $PSScriptRoot "guest\Verify-HWID.ps1"
    if (Test-Path $verifySrc) {
        Copy-Item -Path $verifySrc -Destination "$setupDir\Verify-HWID.ps1" -Force -ErrorAction SilentlyContinue
    }
    $cleanIdSrc = Join-Path $PSScriptRoot "guest\Guest-HyperV-CleanID.ps1"
    if (Test-Path $cleanIdSrc) {
        Copy-Item -Path $cleanIdSrc -Destination "$setupDir\Guest-HyperV-CleanID.ps1" -Force -ErrorAction SilentlyContinue
    }
    $guestInitSrc = Join-Path $RepoRoot "staging\guest_setup\install_guest_tools.ps1"
    if (Test-Path $guestInitSrc) {
        Copy-Item -Path $guestInitSrc -Destination "$setupDir\install_guest_tools.ps1" -Force -ErrorAction SilentlyContinue
    }
    $watchdogSrc = Join-Path $PSScriptRoot "guest\ensure_static_ip.ps1"
    if (Test-Path $watchdogSrc) {
        Copy-Item -Path $watchdogSrc -Destination "$setupDir\ensure_static_ip.ps1" -Force -ErrorAction SilentlyContinue
    }

    # Unique MachineGuid and SQM MachineId in offline SOFTWARE hive
    $softwareHive = "${winLetter}:\Windows\System32\config\SOFTWARE"
    if (Test-Path $softwareHive) {
        reg load HKLM\VM1_SOFTWARE "$softwareHive" 2>&1 | Out-Null
        try {
            $newGuid = [guid]::NewGuid().ToString()
            $newSqmGuid = "{$([guid]::NewGuid().ToString())}"
            $cryptoKey = "HKLM:\VM1_SOFTWARE\Microsoft\Cryptography"
            if (-not (Test-Path $cryptoKey)) { New-Item -Path $cryptoKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $cryptoKey -Name "MachineGuid" -Value $newGuid -Force
            $sqmKey = "HKLM:\VM1_SOFTWARE\Microsoft\SQMClient"
            if (-not (Test-Path $sqmKey)) { New-Item -Path $sqmKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $sqmKey -Name "MachineId" -Value $newSqmGuid -Force
            Write-Host "    -> Generated unique MachineGuid: $newGuid" -ForegroundColor Gray

            # Ensure RunOnce for Guest Tools initialization on boot
            $runOnceKey = "HKLM:\VM1_SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"
            if (-not (Test-Path $runOnceKey)) { New-Item -Path $runOnceKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $runOnceKey -Name "InstallGuestTools" -Value "powershell.exe -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\Setup\install_guest_tools.ps1" -Force -ErrorAction SilentlyContinue
        } finally {
            [GC]::Collect()
            [GC]::WaitForPendingFinalizers()
            Start-Sleep -Milliseconds 500
            reg unload HKLM\VM1_SOFTWARE 2>&1 | Out-Null
        }
    }

    # Unique ComputerName and Hostname in offline SYSTEM hive
    $systemHive = "${winLetter}:\Windows\System32\config\SYSTEM"
    if (Test-Path $systemHive) {
        reg load HKLM\VM1_SYSTEM "$systemHive" 2>&1 | Out-Null
        try {
            $compKey = "HKLM:\VM1_SYSTEM\ControlSet001\Control\ComputerName\ComputerName"
            if (-not (Test-Path $compKey)) { New-Item -Path $compKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $compKey -Name "ComputerName" -Value $VMName -Force -ErrorAction SilentlyContinue

            # ActiveComputerName must remain a kernel-managed volatile key; remove if persisted offline
            $activeKey = "HKLM:\VM1_SYSTEM\ControlSet001\Control\ComputerName\ActiveComputerName"
            if (Test-Path $activeKey) { Remove-Item -Path $activeKey -Recurse -Force -ErrorAction SilentlyContinue }

            $tcpKey = "HKLM:\VM1_SYSTEM\ControlSet001\Services\Tcpip\Parameters"
            if (-not (Test-Path $tcpKey)) { New-Item -Path $tcpKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $tcpKey -Name "Hostname" -Value $VMName -Force -ErrorAction SilentlyContinue
            Set-ItemProperty -Path $tcpKey -Name "NV Hostname" -Value $VMName -Force -ErrorAction SilentlyContinue

            $lsaKey = "HKLM:\VM1_SYSTEM\ControlSet001\Control\Lsa"
            if (-not (Test-Path $lsaKey)) { New-Item -Path $lsaKey -Force -ErrorAction SilentlyContinue | Out-Null }
            Set-ItemProperty -Path $lsaKey -Name "LimitBlankPasswordUse" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
            Write-Host "    -> Configured unique ComputerName and Hostname: $VMName (and LimitBlankPasswordUse = 0)" -ForegroundColor Gray
        } finally {
            [GC]::Collect()
            [GC]::WaitForPendingFinalizers()
            Start-Sleep -Milliseconds 500
            reg unload HKLM\VM1_SYSTEM 2>&1 | Out-Null
        }
    }

    # Ensure guest VHDX has current host GPU-PV drivers if host hardware changed since Gaming-Base.vhdx was built
    $proxyMgrForDrv = Join-Path $PSScriptRoot "Host-Proxy-Manager.ps1"
    if (Test-Path $proxyMgrForDrv) {
        try {
            . $proxyMgrForDrv
            [void](Sync-VMGpuDrivers)
            $stagedDrvRoot = Join-Path $RepoRoot "staging\drivers"
            $stagedRepo = Join-Path $stagedDrvRoot "HostDriverStore\FileRepository"
            if (Test-Path $stagedRepo) {
                $guestRepo = "${winLetter}:\Windows\System32\HostDriverStore\FileRepository"
                $missingPkgs = Get-ChildItem $stagedRepo -Directory -ErrorAction SilentlyContinue | Where-Object { -not (Test-Path (Join-Path $guestRepo $_.Name)) }
                if ($missingPkgs) {
                    Write-Host "    -> Syncing updated host GPU-PV drivers into guest VHDX..." -ForegroundColor Cyan
                    New-Item -ItemType Directory -Path $guestRepo -Force | Out-Null
                    Copy-Item -Path "$stagedRepo\*" -Destination $guestRepo -Recurse -Force
                    if (Test-Path (Join-Path $stagedDrvRoot "System32")) {
                        Copy-Item -Path (Join-Path $stagedDrvRoot "System32\*") -Destination "${winLetter}:\Windows\System32" -Recurse -Force -ErrorAction SilentlyContinue
                    }
                    if (Test-Path (Join-Path $stagedDrvRoot "SysWOW64")) {
                        Copy-Item -Path (Join-Path $stagedDrvRoot "SysWOW64\*") -Destination "${winLetter}:\Windows\SysWOW64" -Recurse -Force -ErrorAction SilentlyContinue
                    }
                }
            }
        } catch {
            Write-Warning "    [!] Notice syncing GPU-PV drivers: $_"
        }
    }

    # Update ComputerName and sanitize Windows 11 unattend.xml tags if present
    $pantherXml = "${winLetter}:\Windows\Panther\unattend.xml"
    $sysprepXml = "${winLetter}:\Windows\System32\Sysprep\unattend.xml"
    foreach ($xmlPath in @($pantherXml, $sysprepXml)) {
        if (Test-Path $xmlPath) {
            $xmlContent = [System.IO.File]::ReadAllText($xmlPath)
            $xmlContent = $xmlContent -replace '<ComputerName>.*?</ComputerName>', "<ComputerName>$VMName</ComputerName>"
            $xmlContent = $xmlContent -replace '(?m)^\s*<HideLocalAccountScreen>.*?</HideLocalAccountScreen>\r?\n?', ''
            $xmlContent = $xmlContent -replace '<(/?)HideOEMRegistrationScreens>', '<$1HideOEMRegistrationScreen>'
            [System.IO.File]::WriteAllText($xmlPath, $xmlContent, [System.Text.UTF8Encoding]::new($false))
        }
    }

} finally {
    if (Test-Path "HKLM:\VM1_SOFTWARE") {
        [GC]::Collect()
        Start-Sleep -Milliseconds 200
        reg unload HKLM\VM1_SOFTWARE 2>&1 | Out-Null
    }
    if (Test-Path "HKLM:\VM1_SYSTEM") {
        [GC]::Collect()
        Start-Sleep -Milliseconds 200
        reg unload HKLM\VM1_SYSTEM 2>&1 | Out-Null
    }
    if ($assignedTempLetter -and $winPart) {
        Remove-PartitionAccessPath -DiskNumber $diskNumber -PartitionNumber $winPart.PartitionNumber -AccessPath "${assignedTempLetter}:\" -ErrorAction SilentlyContinue | Out-Null
    }
    Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
    Start-Sleep -Seconds 2
}

# 5. Reset SCSI Disk Identifier on VHDX
Write-Host "[+] Resetting SCSI Disk Identifier for $VHDPath..." -ForegroundColor Green
try {
    Set-VHD -Path $VHDPath -ResetDiskIdentifier -Force -Confirm:$false
    Write-Host "    -> Reset SCSI Disk Identifier succeeded." -ForegroundColor Gray
} catch {
    Write-Warning "    [!] Notice resetting disk identifier: $_"
}

# 6. Create and Configure Hyper-V VM
Write-Host "[+] Registering VM '$VMName'..." -ForegroundColor Green
New-VM -Name $VMName -Generation 2 -MemoryStartupBytes $MemoryBytes -VHDPath $VHDPath -SwitchName $SwitchName | Out-Null
Set-VMMemory -VMName $VMName -DynamicMemoryEnabled $false
Set-VMProcessor -VMName $VMName -Count $CPUCount
Set-VMFirmware -VMName $VMName -EnableSecureBoot Off
Set-VM -VMName $VMName `
    -GuestControlledCacheTypes $true `
    -LowMemoryMappedIoSpace 1GB `
    -HighMemoryMappedIoSpace 32GB `
    -AutomaticStopAction TurnOff

# Attach secondary network adapter to Default Switch for high-speed Internet NAT
$defaultSwitch = Get-VMSwitch -Name "Default Switch" -ErrorAction SilentlyContinue
if ($defaultSwitch) {
    Write-Host "[+] Attaching secondary network adapter connected to 'Default Switch' for Internet..." -ForegroundColor Green
    Add-VMNetworkAdapter -VMName $VMName -SwitchName "Default Switch" -Name "Internet" -ErrorAction SilentlyContinue | Out-Null
}
Get-VMIntegrationService -VMName $VMName -ErrorAction SilentlyContinue | Where-Object {
    $_.Id -like '*6c09bb55-d683-4da0-8931-c9bf705f6480*' -or $_.Name -eq 'Guest Service Interface'
} | Enable-VMIntegrationService -ErrorAction SilentlyContinue | Out-Null

# 7. Hardware Randomization: SMBIOS via Hyper-V WMI v2
Write-Host "[+] Applying SMBIOS hardware randomization via WMI v2..." -ForegroundColor Green
try {
    function Get-RandomAlphaNum([int]$length) {
        $chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray()
        -join ($chars | Get-Random -Count $length)
    }
    
    $newBiosSerial    = Get-RandomAlphaNum 12
    $newBoardSerial   = Get-RandomAlphaNum 14
    $newChassisSerial = Get-RandomAlphaNum 10
    $newAssetTag      = "AT-" + (Get-RandomAlphaNum 8)
    $newBiosGuid      = [guid]::NewGuid().ToString().ToUpper()

    Add-Type -AssemblyName System.Management -ErrorAction SilentlyContinue
    $wmiScope = New-Object System.Management.ManagementScope("\\.\root\virtualization\v2")
    $wmiScope.Connect()
    $escapedVmName = $VMName.Replace("'", "''")
    $csSearcher = New-Object System.Management.ManagementObjectSearcher($wmiScope, (New-Object System.Management.ObjectQuery("SELECT * FROM Msvm_ComputerSystem WHERE ElementName = '$escapedVmName'")))
    $cs = $csSearcher.Get() | Select-Object -First 1
    if ($cs) {
        $vssdSearcher = New-Object System.Management.ManagementObjectSearcher($wmiScope, (New-Object System.Management.ObjectQuery("SELECT * FROM Msvm_VirtualSystemSettingData WHERE ElementName = '$escapedVmName'")))
        $vssd = $vssdSearcher.Get() | Where-Object { $_["InstanceID"] -like "*$($cs['Name'])*" } | Select-Object -First 1
        if ($vssd) {
            $vssd["BIOSSerialNumber"]      = $newBiosSerial
            $vssd["BaseBoardSerialNumber"] = $newBoardSerial
            $vssd["ChassisSerialNumber"]   = $newChassisSerial
            $vssd["ChassisAssetTag"]       = $newAssetTag
            $vssd["BIOSGUID"]              = "{$newBiosGuid}"

            $vmmsSearcher = New-Object System.Management.ManagementObjectSearcher($wmiScope, (New-Object System.Management.ObjectQuery("SELECT * FROM Msvm_VirtualSystemManagementService")))
            $vmms = $vmmsSearcher.Get() | Select-Object -First 1
            $methodParams = $vmms.GetMethodParameters("ModifySystemSettings")
            $methodParams["SystemSettings"] = $vssd.GetText([System.Management.TextFormat]::CimDtd20)
            $res = $vmms.InvokeMethod("ModifySystemSettings", $methodParams, $null)
            if ($res["ReturnValue"] -eq 0 -or $res["ReturnValue"] -eq 4096) {
                Write-Host "    -> SMBIOS Serial: $newBiosSerial, Board: $newBoardSerial, UUID: {$newBiosGuid}" -ForegroundColor Gray
            } else {
                Write-Warning "    [!] SMBIOS WMI returned: $($res['ReturnValue'])"
            }
        }
    }
} catch {
    Write-Warning "    [!] SMBIOS randomization warning: $_"
}

# 8. Assign Randomized Vendor MAC Address (Intel / Realtek / Dell)
Write-Host "[+] Generating randomized vendor MAC address for $VMName..." -ForegroundColor Green
$vendorOUIList = @("001B21", "00215C", "001E67", "00E04C", "04D9F5", "2C4D54", "1866DA", "B82A72")
$chosenOUI = $vendorOUIList | Get-Random
$nicHex = 1..3 | ForEach-Object { "{0:X2}" -f (Get-Random -Min 0 -Max 256) }
$randomMac = "$chosenOUI$($nicHex -join '')"
Write-Host "    -> Vendor MAC assigned: $randomMac" -ForegroundColor Gray
$gamingNic = Get-VMNetworkAdapter -VMName $VMName | Where-Object { $_.Name -ne "Internet" } | Select-Object -First 1
if ($gamingNic) {
    Set-VMNetworkAdapter -VMNetworkAdapter $gamingNic -StaticMacAddress $randomMac -MacAddressSpoofing On
    Write-Host "    -> Vendor MAC assigned to Gaming Adapter: $randomMac" -ForegroundColor Gray
}

# 9. Attach GPU Partition Adapter
if ($VRAMUnits -gt 0) {
    $allPartGpus = @(Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)
    if ($allPartGpus.Count -eq 0) {
        throw "No partitionable GPU found on host (Get-VMHostPartitionableGpu returned empty)."
    }

    $proxyMgrPath = Join-Path $PSScriptRoot "Host-Proxy-Manager.ps1"
    $hostGpuInfo = $null
    if (Test-Path $proxyMgrPath) {
        . $proxyMgrPath
        $hostGpuInfo = Get-HostGpuPartitionInfo
    }

    if ($hostGpuInfo) {
        $vramCap = $hostGpuInfo.TotalUnits
        $computeCap = $hostGpuInfo.ComputeCap
        $decodeCap = $hostGpuInfo.DecodeCap
        $encodeMax = $hostGpuInfo.EncodeMax
        $preferredPath = $hostGpuInfo.InstancePath
    } else {
        $partGpu = $allPartGpus | Select-Object -First 1
        $vramCap = if ($partGpu.MaxPartitionVRAM -and $partGpu.MaxPartitionVRAM -gt 0) { [uint64]$partGpu.MaxPartitionVRAM } else { [uint64]1000000000 }
        $computeCap = if ($partGpu.MaxPartitionCompute -and $partGpu.MaxPartitionCompute -gt 0) { [uint64]$partGpu.MaxPartitionCompute } else { $vramCap }
        $decodeCap = if ($partGpu.MaxPartitionDecode -and $partGpu.MaxPartitionDecode -gt 0) { [uint64]$partGpu.MaxPartitionDecode } else { $vramCap }
        $encodeMax = if ($partGpu.MaxPartitionEncode -and $partGpu.MaxPartitionEncode -gt 0) { [uint64]$partGpu.MaxPartitionEncode } else { [uint64]18446744073709551615 }
        $preferredPath = $partGpu.Name
    }

    $vramAlloc = [uint64][math]::Min($VRAMUnits, $vramCap)
    $computeAlloc = [uint64][math]::Min($VRAMUnits, $computeCap)
    $decodeAlloc = [uint64][math]::Min($VRAMUnits, $decodeCap)
    $encodeMin = if ($encodeMax -ge 1) { [uint64]1 } else { [uint64]0 }

    if ($allPartGpus.Count -gt 1 -and $preferredPath) {
        Write-Host "[+] Allocating GPU-PV Partition ($vramAlloc units VRAM on $preferredPath)..." -ForegroundColor Green
        Add-VMGpuPartitionAdapter -VMName $VMName -InstancePath $preferredPath
    } else {
        Write-Host "[+] Allocating hardware-agnostic GPU-PV Partition ($vramAlloc units VRAM)..." -ForegroundColor Green
        Add-VMGpuPartitionAdapter -VMName $VMName
    }
    Set-VMGpuPartitionAdapter -VMName $VMName `
        -MinPartitionVRAM 1 `
        -MaxPartitionVRAM $vramAlloc `
        -OptimalPartitionVRAM $vramAlloc `
        -MinPartitionCompute 1 `
        -MaxPartitionCompute $computeAlloc `
        -OptimalPartitionCompute $computeAlloc `
        -MinPartitionDecode 1 `
        -MaxPartitionDecode $decodeAlloc `
        -OptimalPartitionDecode $decodeAlloc `
        -MinPartitionEncode $encodeMin `
        -MaxPartitionEncode $encodeMax `
        -OptimalPartitionEncode $encodeMax
} else {
    Write-Host "[*] GPU-PV Partition skipped (0 VRAM requested)." -ForegroundColor DarkGray
}

Write-Host "=== Successfully provisioned $VMName! ===" -ForegroundColor Green
