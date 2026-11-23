<#
.SYNOPSIS
    Automated fast provisioning of Windows 11 Pro Gaming VM master disk using DISM.
.DESCRIPTION
    Creates a dynamic VHDX, initializes GPT with UEFI/FAT32 and Windows/NTFS partitions,
    applies Windows 11 Pro (Index 3) directly from the ISO via DISM, configures UEFI boot,
    performs offline DISM debloat of consumer AppX packages (preserving Store and Xbox),
    applies Winhance privacy and UI tweaks (classic context menu, show extensions, disable telemetry),
    deploys desktop tools (Chrome, RealVNC, RustDesk, Winhance, WinRAR) to Desktop,
    injects unattended answer file (Gamer user, autologon, high performance),
    injects host GPU-PV drivers (AMD / NVIDIA / Intel) into HostDriverStore, System32, and SysWOW64,
    and stages Virtual Display Driver (1024x768 @ 60Hz) and Sunshine with auto-run scripts.
#>

[CmdletBinding()]
param(
    [string]$VMName = "Gaming-Base",
    [string]$VHDPath = "C:\Hyper-V\VMs\Gaming-Base.vhdx",
    [int]$VHDSizeGB = 150,
    [string]$IsoPath = "",
    [int]$ImageIndex = 3, # Windows 11 Pro
    [string]$GuestIP = "192.168.100.11",
    [string]$StagingRoot = "",
    [string]$DesktopToolsSource = "",
    [Alias("SkipStreaming")]
    [switch]$SkipSunshine = $true
)

$ErrorActionPreference = "Stop"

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

if ([string]::IsNullOrWhiteSpace($IsoPath)) {
    $isoFolder = Join-Path $RepoRoot "iso"
    $foundIso = Get-ChildItem -Path $isoFolder -Filter "*.iso" -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($foundIso) {
        $IsoPath = $foundIso.FullName
        Write-Host "[*] Auto-detected ISO from iso/: $IsoPath" -ForegroundColor Cyan
    }
}

# Auto-elevate or require Administrator
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "03-Build-GamingVM.ps1 must be run in an elevated PowerShell session (as Administrator)."
}

Write-Host "=== Starting Build for $VMName ===" -ForegroundColor Cyan

# 1. Validation
if (-not $IsoPath -or -not (Test-Path $IsoPath)) {
    throw "Target Windows ISO not found! Please place a Windows 11 ISO in '$RepoRoot\iso\' or specify -IsoPath 'C:\path\to\windows.iso'"
}
$stagingDrivers = Join-Path $StagingRoot "drivers"
$stagingGuestSetup = Join-Path $StagingRoot "guest_setup"
if (-not (Test-Path $stagingDrivers) -or -not (Test-Path $stagingGuestSetup)) {
    throw "Staged drivers or guest setup not found. Run 02-Prepare-Drivers.ps1 first."
}

# Ensure parent directory for VHDX exists
$vhdDir = Split-Path -Path $VHDPath -Parent
if (-not (Test-Path $vhdDir)) {
    New-Item -ItemType Directory -Path $vhdDir -Force | Out-Null
}

# If VHDX already exists, remove it
if (Test-Path $VHDPath) {
    Write-Host "[!] Existing VHDX found at $VHDPath. Removing..." -ForegroundColor Yellow
    [System.IO.File]::SetAttributes($VHDPath, [System.IO.FileAttributes]::Normal)
    Dismount-DiskImage -ImagePath $VHDPath -ErrorAction SilentlyContinue | Out-Null
    Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
    Start-Sleep -Seconds 2
    Remove-Item -Path $VHDPath -Force
}

# 2. Create Dynamic VHDX
Write-Host "[+] Creating dynamic VHDX ($VHDSizeGB GB) at $VHDPath..." -ForegroundColor Green
New-VHD -Path $VHDPath -SizeBytes ([int64]$VHDSizeGB * 1GB) -Dynamic | Out-Null

# 3. Mount VHDX
Write-Host "[+] Mounting VHDX..." -ForegroundColor Green
$mountedVhd = Mount-VHD -Path $VHDPath -Passthru
$diskNumber = $mountedVhd.DiskNumber
Start-Sleep -Seconds 2

Write-Host "[*] VHDX attached as Disk Number: $diskNumber" -ForegroundColor Gray

try {

# 4. Partition and Format GPT
Write-Host "[+] Initializing GPT disk and creating partitions..." -ForegroundColor Green
Initialize-Disk -Number $diskNumber -PartitionStyle GPT -ErrorAction Stop

# EFI Partition (100MB FAT32)
$efiPart = New-Partition -DiskNumber $diskNumber -Size 100MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
$efiVol = Format-Volume -Partition $efiPart -FileSystem FAT32 -NewFileSystemLabel "SYSTEM" -Confirm:$false

# MSR Partition (16MB)
New-Partition -DiskNumber $diskNumber -Size 16MB -GptType '{e3c9e310-0b5e-4965-9774-360f35e3ea8d}' | Out-Null

# Windows Partition (Remaining space, NTFS)
$winPart = New-Partition -DiskNumber $diskNumber -UseMaximumSize
$winVol = Format-Volume -Partition $winPart -FileSystem NTFS -NewFileSystemLabel "Windows" -Confirm:$false

# Assign Explicit Free Drive Letters
$usedLetters = (Get-Volume | Where-Object { $_.DriveLetter }).DriveLetter
$availableLetters = 71..89 | ForEach-Object { [char]$_ } | Where-Object { $_ -notin $usedLetters }
$efiLetter = [string]$availableLetters[0]
$winLetter = [string]$availableLetters[1]

Set-Partition -DiskNumber $diskNumber -PartitionNumber $efiPart.PartitionNumber -NewDriveLetter $efiLetter
Set-Partition -DiskNumber $diskNumber -PartitionNumber $winPart.PartitionNumber -NewDriveLetter $winLetter
Start-Sleep -Seconds 1

Write-Host "[*] Partitions ready: EFI -> ${efiLetter}:, Windows -> ${winLetter}:" -ForegroundColor Gray

# 5. Mount ISO and Apply Windows Image via DISM
Write-Host "[+] Mounting ISO: $IsoPath..." -ForegroundColor Green
$isoMount = Mount-DiskImage -ImagePath $IsoPath -StorageType ISO -PassThru
Start-Sleep -Seconds 2
$isoDrive = (Get-Volume -DiskImage $isoMount).DriveLetter
$wimPath = "${isoDrive}:\sources\install.wim"
if (-not (Test-Path $wimPath)) {
    $esdPath = "${isoDrive}:\sources\install.esd"
    if (Test-Path $esdPath) {
        $wimPath = $esdPath
    } else {
        throw "install.wim / install.esd not found on mounted ISO (${isoDrive}:\sources\)"
    }
}
Write-Host "[*] ISO mounted at ${isoDrive}: (WIM: $wimPath)" -ForegroundColor Gray

Write-Host "[+] Applying Windows 11 Pro (Index $ImageIndex) to ${winLetter}:\ via DISM..." -ForegroundColor Green
& dism.exe /Apply-Image /ImageFile:"$wimPath" /Index:$ImageIndex /ApplyDir:"${winLetter}:\"
if ($LASTEXITCODE -ne 0) {
    throw "DISM Apply-Image failed with exit code $LASTEXITCODE"
}
Write-Host "[+] Image applied successfully!" -ForegroundColor Green

# 6. Generate Boot Records using bcdboot
Write-Host "[+] Generating UEFI BCD boot records..." -ForegroundColor Green
& bcdboot.exe "${winLetter}:\Windows" /s "${efiLetter}:" /f UEFI
if ($LASTEXITCODE -ne 0) {
    throw "bcdboot failed with exit code $LASTEXITCODE"
}
# Prevent Windows from entering WinRE Startup Repair ("настройка сети / поиск решений") after TurnOff
& bcdedit.exe /store "${efiLetter}:\EFI\Microsoft\Boot\BCD" /set "{default}" bootstatuspolicy ignoreallfailures | Out-Null
& bcdedit.exe /store "${efiLetter}:\EFI\Microsoft\Boot\BCD" /set "{default}" recoveryenabled no | Out-Null
Write-Host "[+] UEFI Boot records configured." -ForegroundColor Green

# 7. Debloat Consumer AppX Packages, Capabilities & Recall Offline via DISM
Write-Host "[+] Performing offline debloat (AppX, Capabilities, Recall) via DISM..." -ForegroundColor Green
$packagesToRemove = @(
    "Microsoft.Microsoft3DViewer",
    "Microsoft.MixedReality.Portal",
    "Microsoft.BingNews",
    "Microsoft.BingSearch",
    "Microsoft.BingWeather",
    "Microsoft.WindowsCamera",
    "Clipchamp.Clipchamp",
    "Microsoft.WindowsAlarms",
    "Microsoft.549981C3F5F10",
    "Microsoft.GetHelp",
    "Microsoft.Windows.DevHome",
    "MicrosoftCorporationII.MicrosoftFamily",
    "microsoft.windowscommunicationsapps",
    "Microsoft.SkypeApp",
    "MSTeams",
    "Microsoft.WindowsFeedbackHub",
    "Microsoft.WindowsMaps",
    "Microsoft.MicrosoftOfficeHub",
    "Microsoft.OutlookForWindows",
    "Microsoft.MSPaint",
    "Microsoft.Paint",
    "Microsoft.Windows.Photos",
    "Microsoft.People",
    "Microsoft.PowerAutomateDesktop",
    "MicrosoftCorporationII.QuickAssist",
    "Microsoft.MicrosoftSolitaireCollection",
    "Microsoft.GamingApp",
    "Microsoft.XboxApp",
    "Microsoft.XboxIdentityProvider",
    "Microsoft.XboxGameOverlay",
    "Microsoft.Xbox.TCUI",
    "Microsoft.XboxGamingOverlay",
    "Microsoft.WindowsStore",
    "Microsoft.StorePurchaseApp",
    "Microsoft.ZuneMusic",
    "Microsoft.ZuneVideo",
    "Microsoft.WindowsSoundRecorder",
    "Microsoft.MicrosoftStickyNotes",
    "Microsoft.Getstarted",
    "Microsoft.Todos",
    "Microsoft.YourPhone",
    "Microsoft.Copilot",
    "Microsoft.Windows.Ai.Copilot.Provider",
    "Microsoft.OneDriveSync",
    "Microsoft.Office.OneNote",
    "MicrosoftWindows.Client.WebExperience"
)

$allProvisioned = & dism.exe /Image:"${winLetter}:\" /Get-ProvisionedAppxPackages | Select-String -Pattern "PackageName : " | ForEach-Object { ($_ -split "PackageName : ")[1].Trim() }
foreach ($fullPkgName in $allProvisioned) {
    $matched = $false
    foreach ($prefix in $packagesToRemove) {
        if ($fullPkgName -like "${prefix}_*" -or $fullPkgName -eq $prefix) {
            $matched = $true
            break
        }
    }
    if ($matched) {
        Write-Host "    -> Removing provisioned package: $fullPkgName..." -ForegroundColor Yellow
        & dism.exe /Image:"${winLetter}:\" /Remove-ProvisionedAppxPackage /PackageName:"$fullPkgName" | Out-Null
    }
}

$capabilitiesToRemove = @(
    "Microsoft.Windows.PowerShell.ISE",
    "App.Support.QuickAssist",
    "App.StepsRecorder",
    "Microsoft.Windows.WordPad",
    "Microsoft.Windows.MSPaint"
)
$allCaps = & dism.exe /Image:"${winLetter}:\" /Get-Capabilities | Select-String -Pattern "Capability Identity : " | ForEach-Object { ($_ -split "Capability Identity : ")[1].Trim() }
foreach ($capName in $allCaps) {
    foreach ($prefix in $capabilitiesToRemove) {
        if ($capName -like "${prefix}*") {
            Write-Host "    -> Removing capability: $capName..." -ForegroundColor Yellow
            & dism.exe /Image:"${winLetter}:\" /Remove-Capability /CapabilityName:"$capName" | Out-Null
            break
        }
    }
}

Write-Host "    -> Disabling Windows Recall feature offline..." -ForegroundColor Yellow
& dism.exe /Image:"${winLetter}:\" /Disable-Feature /FeatureName:Recall /Remove /NoRestart 2>&1 | Out-Null

# 8. Apply Winhance and UI Tweaks to Offline Registry
Write-Host "[+] Applying offline registry tweaks (Winhance optimizations)..." -ForegroundColor Green
reg load HKLM\Offline_SOFTWARE "${winLetter}:\Windows\System32\config\SOFTWARE" 2>&1 | Out-Null
reg load HKLM\Offline_DEFAULT "${winLetter}:\Users\Default\NTUSER.DAT" 2>&1 | Out-Null

try {
    # A. Disable Telemetry in Software Hive
    $telemetryPath = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\DataCollection"
    if (-not (Test-Path $telemetryPath)) { New-Item -Path $telemetryPath -Force | Out-Null }
    Set-ItemProperty -Path $telemetryPath -Name "AllowTelemetry" -Value 0 -Type DWord -Force
    Set-ItemProperty -Path $telemetryPath -Name "MaxTelemetryAllowed" -Value 0 -Type DWord -Force
    Set-ItemProperty -Path $telemetryPath -Name "DoNotShowFeedbackNotifications" -Value 1 -Type DWord -Force

    # B. Disable Windows Consumer Features / Cloud Content & Bypass OOBE network check
    $cloudContent = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\CloudContent"
    if (-not (Test-Path $cloudContent)) { New-Item -Path $cloudContent -Force | Out-Null }
    Set-ItemProperty -Path $cloudContent -Name "DisableWindowsConsumerFeatures" -Value 1 -Type DWord -Force
    Set-ItemProperty -Path $cloudContent -Name "DisableSoftLanding" -Value 1 -Type DWord -Force

    $oobeRegKey = "HKLM:\Offline_SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE"
    if (-not (Test-Path $oobeRegKey)) { New-Item -Path $oobeRegKey -Force | Out-Null }
    Set-ItemProperty -Path $oobeRegKey -Name "BypassNRO" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue

    # C. Enable Remote Desktop & disable RDP WDDM driver (fixes GPU-PV/VDD session disconnect 17)
    $tsKey = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services"
    if (-not (Test-Path $tsKey)) { New-Item -Path $tsKey -Force | Out-Null }
    Set-ItemProperty -Path $tsKey -Name "fDenyTSConnections" -Value 0 -Type DWord -Force
    Set-ItemProperty -Path $tsKey -Name "fEnableWddmDriver" -Value 0 -Type DWord -Force

    # D. Auto Admin Logon for Gamer
    $winlogonKey = "HKLM:\Offline_SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"
    if (-not (Test-Path $winlogonKey)) { New-Item -Path $winlogonKey -Force | Out-Null }
    Set-ItemProperty -Path $winlogonKey -Name "AutoAdminLogon" -Value "1" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonKey -Name "DefaultUserName" -Value "Gamer" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonKey -Name "DefaultPassword" -Value "" -Force -ErrorAction SilentlyContinue

    # E. Default User Profile Tweaks: Classic Context Menu, Show Extensions, Show Hidden
    $advKey = "HKLM:\Offline_DEFAULT\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"
    if (-not (Test-Path $advKey)) { New-Item -Path $advKey -Force | Out-Null }
    Set-ItemProperty -Path $advKey -Name "HideFileExt" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "Hidden" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "LaunchTo" -Value 1 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "HideIcons" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue

    $clsidKey = "HKLM:\Offline_DEFAULT\Software\Classes\CLSID\{86caaa31-5b10-4b0d-8860-e3430144d436}\InprocServer32"
    if (-not (Test-Path $clsidKey)) { New-Item -Path $clsidKey -Force | Out-Null }
    Set-ItemProperty -Path $clsidKey -Name "(default)" -Value "" -Force -ErrorAction SilentlyContinue

    # F. Disable Copilot, Recall, Widgets, OneDrive, Bing Search, ContentDelivery Ads, GameDVR
    $copilotSys = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot"
    if (-not (Test-Path $copilotSys)) { New-Item -Path $copilotSys -Force | Out-Null }
    Set-ItemProperty -Path $copilotSys -Name "TurnOffWindowsCopilot" -Value 1 -Type DWord -Force

    $copilotUsr = "HKLM:\Offline_DEFAULT\Software\Policies\Microsoft\Windows\WindowsCopilot"
    if (-not (Test-Path $copilotUsr)) { New-Item -Path $copilotUsr -Force | Out-Null }
    Set-ItemProperty -Path $copilotUsr -Name "TurnOffWindowsCopilot" -Value 1 -Type DWord -Force

    $winAiKey = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\WindowsAI"
    if (-not (Test-Path $winAiKey)) { New-Item -Path $winAiKey -Force | Out-Null }
    Set-ItemProperty -Path $winAiKey -Name "DisableAIDataAnalysis" -Value 1 -Type DWord -Force

    $dshKey = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Dsh"
    if (-not (Test-Path $dshKey)) { New-Item -Path $dshKey -Force | Out-Null }
    Set-ItemProperty -Path $dshKey -Name "AllowNewsAndInterests" -Value 0 -Type DWord -Force

    $oneDrivePol = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\OneDrive"
    if (-not (Test-Path $oneDrivePol)) { New-Item -Path $oneDrivePol -Force | Out-Null }
    Set-ItemProperty -Path $oneDrivePol -Name "DisableFileSyncNGSC" -Value 1 -Type DWord -Force
    Set-ItemProperty -Path $oneDrivePol -Name "KFMBlockOptIn" -Value 1 -Type DWord -Force
    Remove-ItemProperty -Path "HKLM:\Offline_DEFAULT\Software\Microsoft\Windows\CurrentVersion\Run" -Name "OneDriveSetup" -ErrorAction SilentlyContinue

    $edgeUpdatePol = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\EdgeUpdate"
    if (-not (Test-Path $edgeUpdatePol)) { New-Item -Path $edgeUpdatePol -Force | Out-Null }
    Set-ItemProperty -Path $edgeUpdatePol -Name "CreateDesktopShortcutDefault" -Value 0 -Type DWord -Force

    $winSearchPol = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\Windows Search"
    if (-not (Test-Path $winSearchPol)) { New-Item -Path $winSearchPol -Force | Out-Null }
    Set-ItemProperty -Path $winSearchPol -Name "EnableDynamicContentInWSB" -Value 0 -Type DWord -Force

    $expPol = "HKLM:\Offline_DEFAULT\Software\Policies\Microsoft\Windows\Explorer"
    if (-not (Test-Path $expPol)) { New-Item -Path $expPol -Force | Out-Null }
    Set-ItemProperty -Path $expPol -Name "DisableSearchBoxSuggestions" -Value 1 -Type DWord -Force

    $searchUsr = "HKLM:\Offline_DEFAULT\Software\Microsoft\Windows\CurrentVersion\Search"
    if (-not (Test-Path $searchUsr)) { New-Item -Path $searchUsr -Force | Out-Null }
    Set-ItemProperty -Path $searchUsr -Name "BingSearchEnabled" -Value 0 -Type DWord -Force
    Set-ItemProperty -Path $searchUsr -Name "SearchboxTaskbarMode" -Value 0 -Type DWord -Force

    $cdmKey = "HKLM:\Offline_DEFAULT\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager"
    if (-not (Test-Path $cdmKey)) { New-Item -Path $cdmKey -Force | Out-Null }
    foreach ($cdmVal in @("ContentDeliveryAllowed","OemPreInstalledAppsEnabled","PreInstalledAppsEnabled","PreInstalledAppsEverEnabled","SilentInstalledAppsEnabled","SubscribedContent-338388Enabled","SubscribedContent-338389Enabled","SubscribedContent-353698Enabled","SystemPaneSuggestionsEnabled")) {
        Set-ItemProperty -Path $cdmKey -Name $cdmVal -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    }

    Set-ItemProperty -Path $advKey -Name "TaskbarDa" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "ShowTaskViewButton" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "TaskbarMn" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $advKey -Name "ShowCopilotButton" -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue

    $gameDvrPol = "HKLM:\Offline_SOFTWARE\Policies\Microsoft\Windows\GameDVR"
    if (-not (Test-Path $gameDvrPol)) { New-Item -Path $gameDvrPol -Force | Out-Null }
    Set-ItemProperty -Path $gameDvrPol -Name "AllowGameDVR" -Value 0 -Type DWord -Force
    $gameCfg = "HKLM:\Offline_DEFAULT\System\GameConfigStore"
    if (-not (Test-Path $gameCfg)) { New-Item -Path $gameCfg -Force | Out-Null }
    Set-ItemProperty -Path $gameCfg -Name "GameDVR_Enabled" -Value 0 -Type DWord -Force

} finally {
    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
    Start-Sleep -Milliseconds 500
    reg unload HKLM\Offline_DEFAULT 2>&1 | Out-Null
    reg unload HKLM\Offline_SOFTWARE 2>&1 | Out-Null
}

# 9. Deploy Desktop Tools to Guest Desktop & sync C:\Setup\desktop_tools
Write-Host "[+] Deploying desktop tools (files and folders) to Guest Public Desktop..." -ForegroundColor Green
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

# Clean up any legacy copies from Default\Desktop and Gamer\Desktop to prevent duplicate icons in Windows Explorer
$duplicateTargets = @("${winLetter}:\Users\Default\Desktop", "${winLetter}:\Users\Gamer\Desktop")
foreach ($dupDir in $duplicateTargets) {
    if (Test-Path $dupDir) {
        Remove-Item -Path "$dupDir\*AntiOS*" -Force -Recurse -ErrorAction SilentlyContinue
    }
}

# Stage HWID scripts to C:\Setup (NOT to Desktop!)
$setupDir = "${winLetter}:\Setup"
New-Item -ItemType Directory -Path $setupDir -Force -ErrorAction SilentlyContinue | Out-Null
$verifySrc = Join-Path $PSScriptRoot "guest\Verify-HWID.ps1"
if (Test-Path $verifySrc) {
    Copy-Item -Path $verifySrc -Destination "$setupDir\Verify-HWID.ps1" -Force -ErrorAction SilentlyContinue
}
$cleanIdSrc = Join-Path $PSScriptRoot "guest\Guest-HyperV-CleanID.ps1"
if (Test-Path $cleanIdSrc) {
    Copy-Item -Path $cleanIdSrc -Destination "$setupDir\Guest-HyperV-CleanID.ps1" -Force -ErrorAction SilentlyContinue
}

# 10. Inject Unattended Setup XML
Write-Host "[+] Injecting unattend.xml..." -ForegroundColor Green
$unattendXml = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
    <settings pass="specialize">
        <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
            <InputLocale>0409:00000409;0419:00000419</InputLocale>
            <SystemLocale>ru-RU</SystemLocale>
            <UILanguage>ru-RU</UILanguage>
            <UserLocale>ru-RU</UserLocale>
        </component>
        <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
            <ComputerName>$VMName</ComputerName>
            <TimeZone>Russian Standard Time</TimeZone>
        </component>
    </settings>
    <settings pass="oobeSystem">
        <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
            <InputLocale>0409:00000409;0419:00000419</InputLocale>
            <SystemLocale>ru-RU</SystemLocale>
            <UILanguage>ru-RU</UILanguage>
            <UserLocale>ru-RU</UserLocale>
        </component>
        <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
            <OOBE>
                <HideEULAPage>true</HideEULAPage>
                <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
                <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
                <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
                <ProtectYourPC>3</ProtectYourPC>
                <SkipMachineOOBE>true</SkipMachineOOBE>
                <SkipUserOOBE>true</SkipUserOOBE>
            </OOBE>
            <AutoLogon>
                <Password>
                    <Value></Value>
                    <PlainText>true</PlainText>
                </Password>
                <Enabled>true</Enabled>
                <LogonCount>9999999</LogonCount>
                <Username>Gamer</Username>
            </AutoLogon>
            <UserAccounts>
                <LocalAccounts>
                    <LocalAccount wcm:action="add">
                        <Password>
                            <Value></Value>
                            <PlainText>true</PlainText>
                        </Password>
                        <Description>Gamer Virtual Machine User</Description>
                        <DisplayName>Gamer</DisplayName>
                        <Group>Administrators</Group>
                        <Name>Gamer</Name>
                    </LocalAccount>
                </LocalAccounts>
            </UserAccounts>
        </component>
    </settings>
</unattend>
"@

$pantherDir = "${winLetter}:\Windows\Panther"
if (-not (Test-Path $pantherDir)) { New-Item -ItemType Directory -Path $pantherDir -Force | Out-Null }
[System.IO.File]::WriteAllText("$pantherDir\unattend.xml", $unattendXml, [System.Text.UTF8Encoding]::new($false))

$sysprepDir = "${winLetter}:\Windows\System32\Sysprep"
if (-not (Test-Path $sysprepDir)) { New-Item -ItemType Directory -Path $sysprepDir -Force | Out-Null }
[System.IO.File]::WriteAllText("$sysprepDir\unattend.xml", $unattendXml, [System.Text.UTF8Encoding]::new($false))

# SetupComplete.cmd
$setupScriptsDir = "${winLetter}:\Windows\Setup\Scripts"
if (-not (Test-Path $setupScriptsDir)) { New-Item -ItemType Directory -Path $setupScriptsDir -Force | Out-Null }
$setupCompleteCmd = @"
@echo off
powershell.exe -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\Setup\install_guest_tools.ps1 >> C:\Setup\setupcomplete.log 2>&1
"@
[System.IO.File]::WriteAllText("$setupScriptsDir\SetupComplete.cmd", $setupCompleteCmd, [System.Text.Encoding]::ASCII)

# 11. Inject Host GPU-PV Drivers (AMD / NVIDIA / Intel)
Write-Host "[+] Injecting GPU-PV Host Drivers..." -ForegroundColor Green
$destHostDriverStore = "${winLetter}:\Windows\System32\HostDriverStore\FileRepository"
New-Item -ItemType Directory -Path $destHostDriverStore -Force | Out-Null

Copy-Item -Path "$stagingDrivers\HostDriverStore\FileRepository\*" -Destination $destHostDriverStore -Recurse -Force
if ((Test-Path "$stagingDrivers\System32") -and (Get-ChildItem "$stagingDrivers\System32" -Force | Select-Object -First 1)) {
    Copy-Item -Path "$stagingDrivers\System32\*" -Destination "${winLetter}:\Windows\System32" -Recurse -Force
}
if ((Test-Path "$stagingDrivers\SysWOW64") -and (Get-ChildItem "$stagingDrivers\SysWOW64" -Force | Select-Object -First 1)) {
    Copy-Item -Path "$stagingDrivers\SysWOW64\*" -Destination "${winLetter}:\Windows\SysWOW64" -Recurse -Force
}

# 12. Copy Guest Setup Packages (VDD, NefCon, Sunshine, Script, HWID tools)
Write-Host "[+] Copying Guest Setup packages to ${winLetter}:\Setup..." -ForegroundColor Green
$guestSetupTarget = "${winLetter}:\Setup"
New-Item -ItemType Directory -Path $guestSetupTarget -Force | Out-Null
Copy-Item -Path "$stagingGuestSetup\*" -Destination $guestSetupTarget -Recurse -Force

if ($SkipSunshine) {
    Write-Host "[*] Sunshine installation disabled for master image (-SkipSunshine)." -ForegroundColor DarkGray
    Remove-Item -Path "$guestSetupTarget\sunshine.msi" -Force -ErrorAction SilentlyContinue
    Set-Content -Path "$guestSetupTarget\no_sunshine.flag" -Value "1" -Encoding ASCII
} else {
    Remove-Item -Path "$guestSetupTarget\no_sunshine.flag" -Force -ErrorAction SilentlyContinue
}

Set-Content -Path "$guestSetupTarget\ip.txt" -Value $GuestIP -Encoding ASCII
Set-Content -Path "$guestSetupTarget\vmname.txt" -Value $VMName -Encoding ASCII

} finally {
    Write-Host "[+] Cleaning up and dismounting..." -ForegroundColor Cyan
    if (Test-Path "HKLM:\Offline_DEFAULT") { [GC]::Collect(); Start-Sleep -Milliseconds 200; reg unload HKLM\Offline_DEFAULT 2>&1 | Out-Null }
    if (Test-Path "HKLM:\Offline_SOFTWARE") { [GC]::Collect(); Start-Sleep -Milliseconds 200; reg unload HKLM\Offline_SOFTWARE 2>&1 | Out-Null }

    if ($efiLetter) {
        Remove-PartitionAccessPath -DiskNumber $diskNumber -PartitionNumber $efiPart.PartitionNumber -AccessPath "${efiLetter}:\" -ErrorAction SilentlyContinue
    }
    if ($isoMount) {
        Dismount-DiskImage -ImagePath $IsoPath -ErrorAction SilentlyContinue | Out-Null
    }
    Dismount-VHD -Path $VHDPath -ErrorAction SilentlyContinue | Out-Null
    Start-Sleep -Seconds 2
}

# Set master disk as Read-Only
try {
    [System.IO.File]::SetAttributes($VHDPath, [System.IO.FileAttributes]::ReadOnly)
} catch {}

Write-Host "=== Build Completed Successfully for $VMName ($VHDPath) ===" -ForegroundColor Green
