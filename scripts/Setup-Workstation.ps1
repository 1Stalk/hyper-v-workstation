<#
.SYNOPSIS
    Setup-Workstation.ps1 - Unified First-Time Host Setup & Diagnostics Wizard.
.DESCRIPTION
    Provides a dark-themed WPF interface for deploying Hyper-V GPU-PV Workstation
    on a new Windows 11 host:
      - Full non-destructive system & readiness diagnostics (Hyper-V, NVIDIA GPU-PV,
        binaries, Windows 11 ISO, disk space, desktop software, network & existing VMs)
      - Optional 1-click Hyper-V feature activation
      - Individual execution of each step (00..04) OR 1-click automated pipeline
      - Live UTF-8 console streaming and safe cancellation
#>

# Auto-elevate and ensure STA apartment state for WPF
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin = $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$isSTA = [System.Threading.Thread]::CurrentThread.ApartmentState -eq [System.Threading.ApartmentState]::STA
if (-not $isAdmin -or -not $isSTA) {
    $hostExe = (Get-Process -Id $PID).Path
    $startParams = @{
        FilePath     = $hostExe
        ArgumentList = "-NoProfile -ExecutionPolicy Bypass -STA -File `"$PSCommandPath`""
    }
    if (-not $isAdmin) { $startParams["Verb"] = "RunAs" }
    Start-Process @startParams
    exit
}

Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Windows.Forms

$RepoRoot = Split-Path $PSScriptRoot -Parent

[xml]$xaml = @"
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Hyper-V Workstation - Мастер первой настройки"
        Height="780" Width="1080" MinHeight="680" MinWidth="920"
        WindowStartupLocation="CenterScreen"
        Background="#18181b" Foreground="#f4f4f5" FontFamily="Segoe UI">
    <Window.Resources>
        <Style TargetType="Button">
            <Setter Property="Background" Value="#27272a"/>
            <Setter Property="Foreground" Value="#fafafa"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="BorderBrush" Value="#3f3f46"/>
            <Setter Property="Padding" Value="12,6"/>
            <Setter Property="Margin" Value="3"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="6" Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
            <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                    <Setter Property="Background" Value="#3f3f46"/>
                    <Setter Property="BorderBrush" Value="#71717a"/>
                </Trigger>
                <Trigger Property="IsEnabled" Value="False">
                    <Setter Property="Opacity" Value="0.45"/>
                </Trigger>
            </Style.Triggers>
        </Style>

        <Style x:Key="PrimaryButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
            <Setter Property="Background" Value="#2563eb"/>
            <Setter Property="BorderBrush" Value="#3b82f6"/>
            <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                    <Setter Property="Background" Value="#1d4ed8"/>
                </Trigger>
            </Style.Triggers>
        </Style>

        <Style x:Key="SuccessButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
            <Setter Property="Background" Value="#16a34a"/>
            <Setter Property="BorderBrush" Value="#22c55e"/>
            <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                    <Setter Property="Background" Value="#15803d"/>
                </Trigger>
            </Style.Triggers>
        </Style>

        <Style x:Key="DangerButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
            <Setter Property="Background" Value="#dc2626"/>
            <Setter Property="BorderBrush" Value="#ef4444"/>
            <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                    <Setter Property="Background" Value="#b91c1c"/>
                </Trigger>
            </Style.Triggers>
        </Style>

        <Style TargetType="TextBox">
            <Setter Property="Background" Value="#09090b"/>
            <Setter Property="Foreground" Value="#f4f4f5"/>
            <Setter Property="BorderBrush" Value="#3f3f46"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="Padding" Value="6,4"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="VerticalContentAlignment" Value="Center"/>
        </Style>

        <Style TargetType="CheckBox">
            <Setter Property="Foreground" Value="#f4f4f5"/>
            <Setter Property="VerticalContentAlignment" Value="Center"/>
            <Setter Property="Cursor" Value="Hand"/>
        </Style>
    </Window.Resources>

    <Grid Margin="14">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="*"/>
            <RowDefinition Height="210"/>
            <RowDefinition Height="Auto"/>
        </Grid.RowDefinitions>

        <!-- Header -->
        <Border Grid.Row="0" Background="#27272a" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="8" Padding="14,10" Margin="0,0,0,10">
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>
                <StackPanel Grid.Column="0">
                    <TextBlock Text="Hyper-V Workstation — Мастер первой настройки нового ПК" FontSize="18" FontWeight="Bold" Foreground="#fafafa"/>
                    <TextBlock Name="TxtRepoInfo" Text="Проверка окружения, подготовка сети, драйверов GPU, базового VHDX и первой VM" FontSize="12" Foreground="#a1a1aa" Margin="0,2,0,0"/>
                </StackPanel>
                <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center">
                    <Button Name="BtnRunDiagnostics" Content="🔍 Прогнать все тесты" Style="{StaticResource PrimaryButton}" Padding="14,8"/>
                    <Button Name="BtnEnableHyperV" Content="⚙️ Включить Hyper-V" Visibility="Collapsed" Padding="12,8"/>
                    <Button Name="BtnOpenConsole" Content="🖥️ Консоль VM" Padding="12,8"/>
                </StackPanel>
            </Grid>
        </Border>

        <!-- Main Content: Left = Diagnostics & Settings, Right = Pipeline Steps -->
        <Grid Grid.Row="1" Margin="0,0,0,10">
            <Grid.ColumnDefinitions>
                <ColumnDefinition Width="420"/>
                <ColumnDefinition Width="12"/>
                <ColumnDefinition Width="*"/>
            </Grid.ColumnDefinitions>

            <!-- Left Column: Readiness Checks + VM Parameters -->
            <ScrollViewer Grid.Column="0" VerticalScrollBarVisibility="Auto">
                <StackPanel>
                    <!-- Diagnostics Card -->
                    <Border Background="#27272a" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="8" Padding="12" Margin="0,0,0,10">
                        <StackPanel>
                            <Grid Margin="0,0,0,8">
                                <TextBlock Text="АУДИТ ГОТОВНОСТИ СИСТЕМЫ" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa"/>
                                <TextBlock Name="TxtOverallBadge" Text="Проверка..." FontSize="11" FontWeight="Bold" HorizontalAlignment="Right" Foreground="#fbbf24"/>
                            </Grid>

                            <Grid Name="GridChecks">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="22"/>
                                    <ColumnDefinition Width="140"/>
                                    <ColumnDefinition Width="*"/>
                                </Grid.ColumnDefinitions>
                                <Grid.RowDefinitions>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                    <RowDefinition Height="24"/>
                                </Grid.RowDefinitions>

                                <TextBlock Grid.Row="0" Grid.Column="0" Name="IconAdmin" Text="⏳"/>
                                <TextBlock Grid.Row="0" Grid.Column="1" Text="Права / ОС:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="0" Grid.Column="2" Name="ValAdmin" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="1" Grid.Column="0" Name="IconHyperV" Text="⏳"/>
                                <TextBlock Grid.Row="1" Grid.Column="1" Text="Hyper-V (vmms):" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="1" Grid.Column="2" Name="ValHyperV" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="2" Grid.Column="0" Name="IconGPU" Text="⏳"/>
                                <TextBlock Grid.Row="2" Grid.Column="1" Text="GPU + GPU-PV:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="2" Grid.Column="2" Name="ValGPU" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="3" Grid.Column="0" Name="IconTools" Text="⏳"/>
                                <TextBlock Grid.Row="3" Grid.Column="1" Text="Утилиты (00):" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="3" Grid.Column="2" Name="ValTools" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="4" Grid.Column="0" Name="IconISO" Text="⏳"/>
                                <TextBlock Grid.Row="4" Grid.Column="1" Text="Windows 11 ISO:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="4" Grid.Column="2" Name="ValISO" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="5" Grid.Column="0" Name="IconSoft" Text="⏳"/>
                                <TextBlock Grid.Row="5" Grid.Column="1" Text="Софт Desktop:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="5" Grid.Column="2" Name="ValSoft" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="6" Grid.Column="0" Name="IconDisk" Text="⏳"/>
                                <TextBlock Grid.Row="6" Grid.Column="1" Text="Свободно места:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="6" Grid.Column="2" Name="ValDisk" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>

                                <TextBlock Grid.Row="7" Grid.Column="0" Name="IconNetVM" Text="⏳"/>
                                <TextBlock Grid.Row="7" Grid.Column="1" Text="Сеть / База / VM1:" Foreground="#d4d4d8" FontSize="12"/>
                                <TextBlock Grid.Row="7" Grid.Column="2" Name="ValNetVM" Text="..." Foreground="#a1a1aa" FontSize="12" TextTrimming="CharacterEllipsis"/>
                            </Grid>
                        </StackPanel>
                    </Border>

                    <!-- Deployment Parameters Card -->
                    <Border Background="#27272a" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="8" Padding="12">
                        <StackPanel>
                            <TextBlock Text="ПАРАМЕТРЫ РАЗВЁРТЫВАНИЯ" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" Margin="0,0,0,8"/>

                            <TextBlock Text="Папка хранения VHDX дисков:" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                            <Grid Margin="0,0,0,8">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="Auto"/>
                                </Grid.ColumnDefinitions>
                                <TextBox Name="TxtVhdDir" Text="C:\Hyper-V\VMs"/>
                                <Button Grid.Column="1" Name="BtnBrowseVhdDir" Content="📁" Padding="10,4" Margin="4,0,0,0"/>
                            </Grid>

                            <Grid Margin="0,0,0,6">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="10"/>
                                    <ColumnDefinition Width="*"/>
                                </Grid.ColumnDefinitions>
                                <StackPanel Grid.Column="0">
                                    <TextBlock Text="Имя первой VM:" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtVmName" Text="Gaming-VM1"/>
                                </StackPanel>
                                <StackPanel Grid.Column="2">
                                    <TextBlock Text="Статический IP:" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtGuestIP" Text="192.168.100.11"/>
                                </StackPanel>
                            </Grid>

                            <Grid>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="8"/>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="8"/>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="8"/>
                                    <ColumnDefinition Width="*"/>
                                </Grid.ColumnDefinitions>
                                <StackPanel Grid.Column="0">
                                    <TextBlock Text="ISO Index:" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtIsoIndex" Text="3"/>
                                </StackPanel>
                                <StackPanel Grid.Column="2">
                                    <TextBlock Text="vCPU:" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtCPU" Text="4"/>
                                </StackPanel>
                                <StackPanel Grid.Column="4">
                                    <TextBlock Text="RAM (ГБ):" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtRAM" Text="8"/>
                                </StackPanel>
                                <StackPanel Grid.Column="6">
                                    <TextBlock Text="VRAM (МБ):" FontSize="11" Foreground="#a1a1aa" Margin="0,0,0,2"/>
                                    <TextBox Name="TxtVRAM" Text="1024"/>
                                </StackPanel>
                            </Grid>

                            <CheckBox Name="ChkSkipStreaming" IsChecked="True" Content="Не устанавливать и не настраивать Sunshine / Moonlight" Margin="0,10,0,0" FontSize="12"
                                      ToolTip="Пропускает установку Sunshine в ВМ, правила firewall и скачивание Moonlight (подходит для RealVNC, RustDesk, RDP)"/>
                        </StackPanel>
                    </Border>
                </StackPanel>
            </ScrollViewer>

            <!-- Right Column: Pipeline Steps -->
            <Border Grid.Column="2" Background="#27272a" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="8" Padding="12">
                <Grid>
                    <Grid.RowDefinitions>
                        <RowDefinition Height="Auto"/>
                        <RowDefinition Height="*"/>
                        <RowDefinition Height="Auto"/>
                    </Grid.RowDefinitions>

                    <TextBlock Grid.Row="0" Text="ЭТАПЫ УСТАНОВКИ И НАСТРОЙКИ (ПО ОТДЕЛЬНОСТИ ИЛИ ПАКЕТОМ)" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" Margin="0,0,0,8"/>

                    <ScrollViewer Grid.Row="1" VerticalScrollBarVisibility="Auto">
                        <StackPanel>
                            <!-- Step 0 -->
                            <Border Background="#18181b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="6" Padding="10,8" Margin="0,0,0,6">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="*"/>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="Auto"/>
                                    </Grid.ColumnDefinitions>
                                    <CheckBox Grid.Column="0" Name="ChkStep0" IsChecked="False" Margin="0,0,10,0"/>
                                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                                        <TextBlock Text="Шаг 0. Проверка / Докачка утилит (00-Download-Tools.ps1)" FontWeight="SemiBold" FontSize="13"/>
                                        <TextBlock Text="Сверяет sing-box, sunshine, VDD, nefcon, VolumeId, Moonlight. Офлайн-проверка или догрузка." FontSize="11" Foreground="#a1a1aa"/>
                                    </StackPanel>
                                    <TextBlock Grid.Column="2" Name="StsStep0" Text="Ожидает" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" VerticalAlignment="Center" Margin="10,0"/>
                                    <StackPanel Grid.Column="3" Orientation="Horizontal">
                                        <Button Name="BtnCheckTools" Content="🔍 Тест" Padding="10,5"/>
                                        <Button Name="BtnRunStep0" Content="▶ Скачать" Padding="10,5"/>
                                    </StackPanel>
                                </Grid>
                            </Border>

                            <!-- Step 1 -->
                            <Border Background="#18181b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="6" Padding="10,8" Margin="0,0,0,6">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="*"/>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="Auto"/>
                                    </Grid.ColumnDefinitions>
                                    <CheckBox Grid.Column="0" Name="ChkStep1" IsChecked="True" Margin="0,0,10,0"/>
                                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                                        <TextBlock Text="Шаг 1. Настройка сети Hyper-V и NAT (01-Setup-Network.ps1)" FontWeight="SemiBold" FontSize="13"/>
                                        <TextBlock Text="Создаёт VM-Gaming-Switch (192.168.100.1/24), WinNAT и правила Firewall для Moonlight/Sunshine." FontSize="11" Foreground="#a1a1aa"/>
                                    </StackPanel>
                                    <TextBlock Grid.Column="2" Name="StsStep1" Text="Ожидает" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" VerticalAlignment="Center" Margin="10,0"/>
                                    <Button Grid.Column="3" Name="BtnRunStep1" Content="▶ Запустить" Padding="12,5"/>
                                </Grid>
                            </Border>

                            <!-- Step 2 -->
                            <Border Background="#18181b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="6" Padding="10,8" Margin="0,0,0,6">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="*"/>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="Auto"/>
                                    </Grid.ColumnDefinitions>
                                    <CheckBox Grid.Column="0" Name="ChkStep2" IsChecked="True" Margin="0,0,10,0"/>
                                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                                        <TextBlock Text="Шаг 2. Стейджинг видеодрайвера GPU хоста (02-Prepare-Drivers.ps1)" FontWeight="SemiBold" FontSize="13"/>
                                        <TextBlock Text="Извлекает драйвер GPU хоста (AMD / NVIDIA / Intel) из DriverStore, собирает VDD и скрипты." FontSize="11" Foreground="#a1a1aa"/>
                                    </StackPanel>
                                    <TextBlock Grid.Column="2" Name="StsStep2" Text="Ожидает" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" VerticalAlignment="Center" Margin="10,0"/>
                                    <Button Grid.Column="3" Name="BtnRunStep2" Content="▶ Запустить" Padding="12,5"/>
                                </Grid>
                            </Border>

                            <!-- Step 3 -->
                            <Border Background="#18181b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="6" Padding="10,8" Margin="0,0,0,6">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="*"/>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="Auto"/>
                                    </Grid.ColumnDefinitions>
                                    <CheckBox Grid.Column="0" Name="ChkStep3" IsChecked="True" Margin="0,0,10,0"/>
                                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                                        <TextBlock Text="Шаг 3. Сборка базового диска Gaming-Base.vhdx (03-Build-GamingVM.ps1)" FontWeight="SemiBold" FontSize="13"/>
                                        <TextBlock Text="Offline DISM из ISO (~3-5 мин): Windows 11 Pro, драйверы GPU, unattend, софт из software\desktop." FontSize="11" Foreground="#a1a1aa"/>
                                    </StackPanel>
                                    <TextBlock Grid.Column="2" Name="StsStep3" Text="Ожидает" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" VerticalAlignment="Center" Margin="10,0"/>
                                    <Button Grid.Column="3" Name="BtnRunStep3" Content="▶ Запустить" Padding="12,5"/>
                                </Grid>
                            </Border>

                            <!-- Step 4 -->
                            <Border Background="#18181b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="6" Padding="10,8">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="*"/>
                                        <ColumnDefinition Width="Auto"/>
                                        <ColumnDefinition Width="Auto"/>
                                    </Grid.ColumnDefinitions>
                                    <CheckBox Grid.Column="0" Name="ChkStep4" IsChecked="True" Margin="0,0,10,0"/>
                                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                                        <TextBlock Text="Шаг 4. Создание и настройка первой VM (04-Configure-GPU-PV.ps1)" FontWeight="SemiBold" FontSize="13"/>
                                        <TextBlock Text="Differencing VHDX, уникальный HWID/SMBIOS/MAC, выделение GPU-PV и автоконфигурация." FontSize="11" Foreground="#a1a1aa"/>
                                    </StackPanel>
                                    <TextBlock Grid.Column="2" Name="StsStep4" Text="Ожидает" FontSize="11" FontWeight="Bold" Foreground="#a1a1aa" VerticalAlignment="Center" Margin="10,0"/>
                                    <Button Grid.Column="3" Name="BtnRunStep4" Content="▶ Запустить" Padding="12,5"/>
                                </Grid>
                            </Border>
                        </StackPanel>
                    </ScrollViewer>

                    <!-- Action Bar -->
                    <Grid Grid.Row="2" Margin="0,10,0,0">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="Auto"/>
                        </Grid.ColumnDefinitions>
                        <Button Grid.Column="0" Name="BtnRunAll" Content="🚀 Выполнить всё автоматически (отмеченные шаги)" Style="{StaticResource SuccessButton}" FontSize="14" Padding="16,10"/>
                        <Button Grid.Column="1" Name="BtnStop" Content="⛔ Остановить" Style="{StaticResource DangerButton}" IsEnabled="False" Padding="14,10"/>
                    </Grid>
                </Grid>
            </Border>
        </Grid>

        <!-- Console Output -->
        <Border Grid.Row="2" Background="#09090b" BorderBrush="#3f3f46" BorderThickness="1" CornerRadius="8" Padding="8">
            <Grid>
                <Grid.RowDefinitions>
                    <RowDefinition Height="Auto"/>
                    <RowDefinition Height="*"/>
                </Grid.RowDefinitions>
                <Grid Grid.Row="0" Margin="2,0,2,4">
                    <TextBlock Text="ЖУРНАЛ ВЫПОЛНЕНИЯ" FontSize="10" FontWeight="Bold" Foreground="#71717a"/>
                    <Button Name="BtnClearLog" Content="Очистить" Padding="8,2" FontSize="10" Margin="0" HorizontalAlignment="Right"/>
                </Grid>
                <TextBox Grid.Row="1" Name="TxtLog" IsReadOnly="True" TextWrapping="Wrap" VerticalScrollBarVisibility="Auto"
                         Background="Transparent" BorderThickness="0" Foreground="#d4d4d8" FontFamily="Consolas" FontSize="11"
                         VerticalContentAlignment="Top"/>
            </Grid>
        </Border>

        <!-- Footer Status & Progress -->
        <Grid Grid.Row="3" Margin="0,8,0,0">
            <Grid.ColumnDefinitions>
                <ColumnDefinition Width="*"/>
                <ColumnDefinition Width="260"/>
            </Grid.ColumnDefinitions>
            <TextBlock Grid.Column="0" Name="TxtFooterStatus" Text="Готов к проверке и настройке." FontSize="12" Foreground="#a1a1aa" VerticalAlignment="Center"/>
            <ProgressBar Grid.Column="1" Name="ProgressMain" Height="14" Minimum="0" Maximum="100" Value="0" Background="#27272a" Foreground="#22c55e" BorderBrush="#3f3f46"/>
        </Grid>
    </Grid>
</Window>
"@

$reader = New-Object System.Xml.XmlNodeReader $xaml
$window = [Windows.Markup.XamlReader]::Load($reader)

# Bind Controls
$TxtRepoInfo       = $window.FindName("TxtRepoInfo")
$BtnRunDiagnostics = $window.FindName("BtnRunDiagnostics")
$BtnEnableHyperV   = $window.FindName("BtnEnableHyperV")
$BtnOpenConsole    = $window.FindName("BtnOpenConsole")

$TxtOverallBadge   = $window.FindName("TxtOverallBadge")
$IconAdmin = $window.FindName("IconAdmin"); $ValAdmin = $window.FindName("ValAdmin")
$IconHyperV = $window.FindName("IconHyperV"); $ValHyperV = $window.FindName("ValHyperV")
$IconGPU = $window.FindName("IconGPU"); $ValGPU = $window.FindName("ValGPU")
$IconTools = $window.FindName("IconTools"); $ValTools = $window.FindName("ValTools")
$IconISO = $window.FindName("IconISO"); $ValISO = $window.FindName("ValISO")
$IconSoft = $window.FindName("IconSoft"); $ValSoft = $window.FindName("ValSoft")
$IconDisk = $window.FindName("IconDisk"); $ValDisk = $window.FindName("ValDisk")
$IconNetVM = $window.FindName("IconNetVM"); $ValNetVM = $window.FindName("ValNetVM")

$TxtVhdDir         = $window.FindName("TxtVhdDir")
$BtnBrowseVhdDir   = $window.FindName("BtnBrowseVhdDir")
$TxtVmName         = $window.FindName("TxtVmName")
$TxtGuestIP        = $window.FindName("TxtGuestIP")
$TxtIsoIndex       = $window.FindName("TxtIsoIndex")
$TxtCPU            = $window.FindName("TxtCPU")
$TxtRAM            = $window.FindName("TxtRAM")
$TxtVRAM           = $window.FindName("TxtVRAM")
$ChkSkipStreaming  = $window.FindName("ChkSkipStreaming")

$ChkStep0 = $window.FindName("ChkStep0"); $StsStep0 = $window.FindName("StsStep0")
$ChkStep1 = $window.FindName("ChkStep1"); $StsStep1 = $window.FindName("StsStep1")
$ChkStep2 = $window.FindName("ChkStep2"); $StsStep2 = $window.FindName("StsStep2")
$ChkStep3 = $window.FindName("ChkStep3"); $StsStep3 = $window.FindName("StsStep3")
$ChkStep4 = $window.FindName("ChkStep4"); $StsStep4 = $window.FindName("StsStep4")

$BtnCheckTools = $window.FindName("BtnCheckTools")
$BtnRunStep0   = $window.FindName("BtnRunStep0")
$BtnRunStep1   = $window.FindName("BtnRunStep1")
$BtnRunStep2   = $window.FindName("BtnRunStep2")
$BtnRunStep3   = $window.FindName("BtnRunStep3")
$BtnRunStep4   = $window.FindName("BtnRunStep4")
$BtnRunAll     = $window.FindName("BtnRunAll")
$BtnStop       = $window.FindName("BtnStop")
$BtnClearLog   = $window.FindName("BtnClearLog")
$TxtLog        = $window.FindName("TxtLog")
$TxtFooterStatus = $window.FindName("TxtFooterStatus")
$ProgressMain    = $window.FindName("ProgressMain")

$TxtRepoInfo.Text = "Каталог проекта: $RepoRoot"

function Write-Log([string]$msg) {
    $time = (Get-Date).ToString("HH:mm:ss")
    $TxtLog.AppendText("[$time] $msg`r`n")
    $TxtLog.ScrollToEnd()
}

function Set-CheckRow($iconCtrl, $valCtrl, [string]$state, [string]$text) {
    switch ($state) {
        "OK"   { $iconCtrl.Text = "✅"; $valCtrl.Foreground = "#4ade80" }
        "WARN" { $iconCtrl.Text = "⚠️"; $valCtrl.Foreground = "#fbbf24" }
        "ERR"  { $iconCtrl.Text = "❌"; $valCtrl.Foreground = "#f87171" }
        default { $iconCtrl.Text = "ℹ️"; $valCtrl.Foreground = "#a1a1aa" }
    }
    $valCtrl.Text = $text
    $valCtrl.ToolTip = $text
}

function Set-StepBadge($badgeCtrl, [string]$state, [string]$label = "") {
    switch ($state) {
        "WAIT"    { $badgeCtrl.Text = if ($label) { $label } else { "Ожидает" };     $badgeCtrl.Foreground = "#a1a1aa" }
        "RUNNING" { $badgeCtrl.Text = if ($label) { $label } else { "Выполняется" }; $badgeCtrl.Foreground = "#60a5fa" }
        "DONE"    { $badgeCtrl.Text = if ($label) { $label } else { "Готово" };      $badgeCtrl.Foreground = "#4ade80" }
        "ERR"     { $badgeCtrl.Text = if ($label) { $label } else { "Ошибка" };      $badgeCtrl.Foreground = "#f87171" }
    }
}

function Invoke-Diagnostics {
    Write-Log "=== Запуск комплексной проверки системы и проекта ==="
    $readyErrors = 0
    $readyWarnings = 0

    # 1. OS & Admin
    $osCaption = (Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue).Caption
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($isAdmin) {
        Set-CheckRow $IconAdmin $ValAdmin "OK" "Админ • $osCaption"
        Write-Log "[OK] Права Администратора активны ($osCaption)"
    } else {
        Set-CheckRow $IconAdmin $ValAdmin "ERR" "Нет прав Администратора"
        $readyErrors++
    }

    # 2. Hyper-V & Virtualization
    $vmms = Get-Service -Name "vmms" -ErrorAction SilentlyContinue
    $hvFeature = $null
    try { $hvFeature = Get-WindowsOptionalFeature -Online -FeatureName "Microsoft-Hyper-V" -ErrorAction SilentlyContinue } catch {}
    $cpuVirt = (Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1).VirtualizationFirmwareEnabled

    if ($vmms -and $vmms.Status -eq 'Running') {
        Set-CheckRow $IconHyperV $ValHyperV "OK" "Активен (служба vmms работает)"
        $BtnEnableHyperV.Visibility = "Collapsed"
        Write-Log "[OK] Hyper-V включён, служба vmms работает."
    } elseif ($hvFeature -and $hvFeature.State -eq 'Enabled') {
        Set-CheckRow $IconHyperV $ValHyperV "WARN" "Включён, требуется перезагрузка или запуск vmms"
        $BtnEnableHyperV.Visibility = "Collapsed"
        $readyWarnings++
        Write-Log "[!] Hyper-V включён, но служба vmms не запущена (возможно, нужна перезагрузка)."
    } else {
        $virtInfo = if ($cpuVirt -eq $false) { "Отключен Hyper-V и VT-x/SVM в BIOS" } else { "Hyper-V не установлен" }
        Set-CheckRow $IconHyperV $ValHyperV "ERR" $virtInfo
        $BtnEnableHyperV.Visibility = "Visible"
        $readyErrors++
        Write-Log "[!] $virtInfo. Нажмите кнопку 'Включить Hyper-V' вверху."
    }

    # 3. GPU Driver (AMD / NVIDIA / Intel) & GPU-PV
    $displayDrivers = Get-CimInstance Win32_PnPSignedDriver -ErrorAction SilentlyContinue | Where-Object {
        $_.DeviceClass -eq 'DISPLAY' -and
        $_.DeviceName -notmatch 'Microsoft Basic|Hyper-V|Virtual Display|MttVDD|Parsec|LuminonCore'
    }
    $partGpu = Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue
    if ($displayDrivers -and $partGpu) {
        $primaryGpu = $displayDrivers | Select-Object -First 1
        Set-CheckRow $IconGPU $ValGPU "OK" "$($primaryGpu.DeviceName) • GPU-PV OK"
        Write-Log "[OK] GPU: $($primaryGpu.DeviceName) ($($primaryGpu.DriverProviderName), v$($primaryGpu.DriverVersion), INF: $($primaryGpu.InfName)), GPU-PV: $($partGpu.Name -join ', ')"
    } elseif ($displayDrivers) {
        $primaryGpu = $displayDrivers | Select-Object -First 1
        Set-CheckRow $IconGPU $ValGPU "WARN" "$($primaryGpu.DeviceName), GPU-PV не обнаружен"
        $readyWarnings++
        Write-Log "[!] GPU обнаружен ($($primaryGpu.DeviceName)), но Get-VMHostPartitionableGpu не вернул GPU."
    } else {
        Set-CheckRow $IconGPU $ValGPU "ERR" "Драйвер видеокарты не найден"
        $readyErrors++
        Write-Log "[!] Физическая видеокарта с активным драйвером (AMD / NVIDIA / Intel) не найдена."
    }

    # 4. Required Binaries
    $skipStreaming = ($ChkSkipStreaming.IsChecked -eq $true)
    $reqFiles = @(
        @{ Name = "sing-box"; Path = Join-Path $RepoRoot "tools\sing-box\sing-box.exe" },
        @{ Name = "VDD";      Path = Join-Path $RepoRoot "staging\VDD\VirtualDisplayDriver\MttVDD.dll" },
        @{ Name = "nefcon";   Path = Join-Path $RepoRoot "staging\nefcon\x64\nefconw.exe" },
        @{ Name = "VolumeId"; Path = Join-Path $RepoRoot "staging\Volumeid64.exe" }
    )
    if (-not $skipStreaming) {
        $reqFiles += @{ Name = "sunshine"; Path = Join-Path $RepoRoot "staging\sunshine.msi" }
    }
    $missing = @()
    foreach ($rf in $reqFiles) {
        if (-not (Test-Path -LiteralPath $rf.Path)) { $missing += $rf.Name }
    }
    if (-not $skipStreaming) {
        $hasMoonlight = (Test-Path "C:\Program Files\Moonlight Game Streaming\Moonlight.exe") -or (Test-Path (Join-Path $RepoRoot "tools\moonlight\Moonlight.exe"))
        if (-not $hasMoonlight) { $missing += "Moonlight" }
    }

    if ($missing.Count -eq 0) {
        if ($skipStreaming) {
            Set-CheckRow $IconTools $ValTools "OK" "4/4 базовых (без Sunshine/Moonlight)"
            Set-StepBadge $StsStep0 "DONE" "Готово (4/4)"
            Write-Log "[OK] Базовые компоненты присутствуют (Sunshine/Moonlight отключены)."
        } else {
            Set-CheckRow $IconTools $ValTools "OK" "Все 6/6 компонентов готовы"
            Set-StepBadge $StsStep0 "DONE" "Готово (6/6)"
            Write-Log "[OK] Все 6 внешних компонентов присутствуют локально (офлайн-режим готов)."
        }
        $ChkStep0.IsChecked = $false
    } else {
        Set-CheckRow $IconTools $ValTools "WARN" ("Не хватает: " + ($missing -join ", "))
        Set-StepBadge $StsStep0 "WAIT" "Нужна загрузка"
        $ChkStep0.IsChecked = $true
        $readyWarnings++
        Write-Log "[!] Отсутствуют утилиты: $($missing -join ', '). Отмечен Шаг 0 для загрузки."
    }

    # 5. Windows 11 ISO
    $isoFile = Get-ChildItem -Path (Join-Path $RepoRoot "iso") -Filter "*.iso" -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($isoFile) {
        $isoGb = '{0:N2}' -f ($isoFile.Length / 1GB)
        Set-CheckRow $IconISO $ValISO "OK" "$($isoFile.Name) ($isoGb ГБ)"
        Write-Log "[OK] Найден ISO-образ: $($isoFile.Name) ($isoGb ГБ)"
    } else {
        Set-CheckRow $IconISO $ValISO "ERR" "Положите Windows 11 .iso в папку iso\"
        $readyErrors++
        Write-Log "[!] В папке iso\ не найден установочный .iso файл Windows 11."
    }

    # 6. Software Desktop
    $softDir = Join-Path $RepoRoot "software\desktop"
    $softItems = Get-ChildItem -LiteralPath $softDir -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin @(".gitkeep", "README.md", "Thumbs.db", "desktop.ini") }
    if ($softItems) {
        $dirsCount = @($softItems | Where-Object { $_.PSIsContainer }).Count
        $filesCount = @($softItems | Where-Object { -not $_.PSIsContainer }).Count
        Set-CheckRow $IconSoft $ValSoft "OK" "$($softItems.Count) эл. (папок: $dirsCount, файлов: $filesCount)"
        Write-Log "[OK] В software\desktop\ найдено $($softItems.Count) эл. (папок: $dirsCount, файлов: $filesCount)"
    } else {
        Set-CheckRow $IconSoft $ValSoft "INFO" "Папка пуста (опционально)"
        Write-Log "[*] Папка software\desktop\ пуста."
    }

    # 7. Free Disk Space
    $vhdRoot = $TxtVhdDir.Text.Trim()
    $driveLetter = if ($vhdRoot -match '^([A-Za-z]):') { $Matches[1] } else { "C" }
    $psDrive = Get-PSDrive -Name $driveLetter -ErrorAction SilentlyContinue
    if ($psDrive) {
        $freeGb = [math]::Round($psDrive.Free / 1GB, 1)
        if ($freeGb -ge 40) {
            Set-CheckRow $IconDisk $ValDisk "OK" "Диск ${driveLetter}: свободно $freeGb ГБ"
            Write-Log "[OK] На диске ${driveLetter}: доступно $freeGb ГБ."
        } elseif ($freeGb -ge 20) {
            Set-CheckRow $IconDisk $ValDisk "WARN" "Диск ${driveLetter}: $freeGb ГБ (впритык)"
            $readyWarnings++
            Write-Log "[!] На диске ${driveLetter}: всего $freeGb ГБ. Рекомендуется от 40 ГБ."
        } else {
            Set-CheckRow $IconDisk $ValDisk "ERR" "Мало места на ${driveLetter}: ($freeGb ГБ)"
            $readyErrors++
            Write-Log "[!] Критически мало места на диске ${driveLetter}: ($freeGb ГБ)."
        }
    } else {
        Set-CheckRow $IconDisk $ValDisk "WARN" "Диск ${driveLetter}: не найден"
        $readyWarnings++
    }

    # 8. Existing Network / Master VHDX / First VM (non-destructive)
    $swExists = $null -ne (Get-VMSwitch -Name "VM-Gaming-Switch" -ErrorAction SilentlyContinue)
    $baseVhd = Join-Path $vhdRoot "Gaming-Base.vhdx"
    $baseExists = Test-Path -LiteralPath $baseVhd
    $targetVmName = $TxtVmName.Text.Trim()
    $vmExists = if ($targetVmName) { $null -ne (Get-VM -Name $targetVmName -ErrorAction SilentlyContinue) } else { $false }

    $netText = if ($swExists) { "Сеть OK" } else { "Сеть не созд." }
    $baseText = if ($baseExists) { "База OK" } else { "Базы нет" }
    $vmText = if ($vmExists) { "$targetVmName OK" } else { "VM нет" }
    Set-CheckRow $IconNetVM $ValNetVM $(if ($swExists -and $baseExists -and $vmExists) { "OK" } else { "INFO" }) "$netText • $baseText • $vmText"

    if ($swExists) { Set-StepBadge $StsStep1 "DONE" "Уже настроено" } else { Set-StepBadge $StsStep1 "WAIT" }
    $stagingDriversOk = (Test-Path (Join-Path $RepoRoot "staging\drivers\HostDriverStore")) -and (Test-Path (Join-Path $RepoRoot "staging\guest_setup\install_guest_tools.ps1"))
    if ($stagingDriversOk) { Set-StepBadge $StsStep2 "DONE" "Подготовлено" } else { Set-StepBadge $StsStep2 "WAIT" }
    if ($baseExists) { Set-StepBadge $StsStep3 "DONE" "Образ есть" } else { Set-StepBadge $StsStep3 "WAIT" }
    if ($vmExists) { Set-StepBadge $StsStep4 "DONE" "VM создана" } else { Set-StepBadge $StsStep4 "WAIT" }

    if ($readyErrors -eq 0 -and $readyWarnings -eq 0) {
        $TxtOverallBadge.Text = "✅ Полностью готов"
        $TxtOverallBadge.Foreground = "#4ade80"
        $TxtFooterStatus.Text = "Диагностика пройдена: система готова к развёртыванию."
    } elseif ($readyErrors -eq 0) {
        $TxtOverallBadge.Text = "⚠️ Есть замечания ($readyWarnings)"
        $TxtOverallBadge.Foreground = "#fbbf24"
        $TxtFooterStatus.Text = "Система готова с незначительными замечаниями ($readyWarnings)."
    } else {
        $TxtOverallBadge.Text = "❌ Нужна подготовка ($readyErrors ош.)"
        $TxtOverallBadge.Foreground = "#f87171"
        $TxtFooterStatus.Text = "Обнаружены блокирующие проблемы ($readyErrors). См. журнал."
    }
    Write-Log "=== Проверка завершена ==="
}

# Async Process Execution Engine (C# helper avoids PS 5.1 ThreadPool Runspace issues)
if (-not ([System.Management.Automation.PSTypeName]'SetupProcessHelper').Type) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

public class SetupProcessHelper {
    public ConcurrentQueue<string> OutputQueue = new ConcurrentQueue<string>();
    private Process _proc;

    public bool IsActive {
        get { return _proc != null; }
    }
    public bool HasExited {
        get { return _proc == null || _proc.HasExited; }
    }
    public int ExitCode {
        get { return _proc != null ? _proc.ExitCode : -1; }
    }

    public void Start(string fileName, string arguments, string workingDir) {
        var psi = new ProcessStartInfo {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        _proc = new Process();
        _proc.StartInfo = psi;
        _proc.OutputDataReceived += (s, e) => { if (e.Data != null) OutputQueue.Enqueue(e.Data); };
        _proc.ErrorDataReceived += (s, e) => { if (e.Data != null) OutputQueue.Enqueue("[ERR] " + e.Data); };
        _proc.Start();
        _proc.StandardInput.Close();
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
    }

    public void WaitForExit() {
        if (_proc != null) _proc.WaitForExit();
    }

    public void Kill() {
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch {}
    }

    public void Dispose() {
        try { if (_proc != null) _proc.Dispose(); } catch {}
        _proc = null;
    }
}
"@
}

$Script:Runner = New-Object SetupProcessHelper
$Script:IsExecuting = $false
$Script:PipelineQueue = New-Object System.Collections.Generic.Queue[hashtable]
$Script:PipelineTotal = 0
$Script:PipelineDone = 0
$Script:CancelRequested = $false

function Set-UiBusy([bool]$busy) {
    $controls = @($BtnRunDiagnostics, $BtnEnableHyperV, $BtnCheckTools, $BtnRunStep0, $BtnRunStep1, $BtnRunStep2, $BtnRunStep3, $BtnRunStep4, $BtnRunAll, $BtnBrowseVhdDir, $ChkSkipStreaming)
    foreach ($c in $controls) { $c.IsEnabled = -not $busy }
    $BtnStop.IsEnabled = $busy
}

function Build-StepDefinition([int]$stepNum, [bool]$checkOnlyMode = $false) {
    $vhdRoot = $TxtVhdDir.Text.Trim()
    $baseVhd = Join-Path $vhdRoot "Gaming-Base.vhdx"
    $vmName  = $TxtVmName.Text.Trim()
    $vmVhd   = Join-Path $vhdRoot "$vmName.vhdx"
    $guestIp = $TxtGuestIP.Text.Trim()
    $isoIdx  = [int]$TxtIsoIndex.Text.Trim()
    $cpuCnt  = [int]$TxtCPU.Text.Trim()
    $ramBytes = ([int64]$TxtRAM.Text.Trim()) * 1GB
    $vramMB   = [uint64]$TxtVRAM.Text.Trim()
    $hostVramMb = 4096.0
    $hostTotalUnits = 1000000000.0
    try {
        $proxyMgr = Join-Path $PSScriptRoot "Host-Proxy-Manager.ps1"
        if (Test-Path $proxyMgr) {
            . $proxyMgr
            $hg = Get-HostGpuPartitionInfo
            if ($hg) {
                $hostVramMb = [double]$hg.VramMb
                $hostTotalUnits = [double]$hg.TotalUnits
            }
        }
    } catch {}
    $vramUnits = if ($vramMB -gt 0) { [uint64][math]::Min([uint64][math]::Round(([double]$vramMB / $hostVramMb) * $hostTotalUnits), [uint64]$hostTotalUnits) } else { [uint64]0 }
    $skipStreaming = ($ChkSkipStreaming.IsChecked -eq $true)
    $skipStreamFlag = if ($skipStreaming) { "-SkipStreaming" } else { "-SkipStreaming:`$false" }
    $skipSunFlag    = if ($skipStreaming) { "-SkipSunshine" } else { "-SkipSunshine:`$false" }

    switch ($stepNum) {
        0 {
            $args = ($(if ($checkOnlyMode) { "-CheckOnly $skipStreamFlag" } else { $skipStreamFlag })).Trim()
            return @{
                Num = 0; Title = $(if ($checkOnlyMode) { "Проверка утилит (00)" } else { "Загрузка утилит (00)" })
                Script = Join-Path $PSScriptRoot "00-Download-Tools.ps1"
                Args = $args
                Badge = $StsStep0
            }
        }
        1 {
            return @{
                Num = 1; Title = "Настройка сети и NAT (01)"
                Script = Join-Path $PSScriptRoot "01-Setup-Network.ps1"
                Args = $skipStreamFlag
                Badge = $StsStep1
            }
        }
        2 {
            return @{
                Num = 2; Title = "Подготовка драйверов GPU (02)"
                Script = Join-Path $PSScriptRoot "02-Prepare-Drivers.ps1"
                Args = $skipSunFlag
                Badge = $StsStep2
            }
        }
        3 {
            return @{
                Num = 3; Title = "Сборка базового VHDX (03)"
                Script = Join-Path $PSScriptRoot "03-Build-GamingVM.ps1"
                Args = "-VHDPath '$($baseVhd.Replace("'", "''"))' -ImageIndex $isoIdx -GuestIP '$($guestIp.Replace("'", "''"))' $skipSunFlag"
                Badge = $StsStep3
            }
        }
        4 {
            return @{
                Num = 4; Title = "Создание VM '$vmName' (04)"
                Script = Join-Path $PSScriptRoot "04-Configure-GPU-PV.ps1"
                Args = "-MasterVHDPath '$($baseVhd.Replace("'", "''"))' -VMName '$($vmName.Replace("'", "''"))' -VHDPath '$($vmVhd.Replace("'", "''"))' -GuestIP '$($guestIp.Replace("'", "''"))' -CPUCount $cpuCnt -MemoryBytes $ramBytes -VRAMUnits $vramUnits $skipSunFlag"
                Badge = $StsStep4
            }
        }
    }
}

function Start-NextPipelineStep {
    if ($Script:CancelRequested -or $Script:PipelineQueue.Count -eq 0) {
        $Script:IsExecuting = $false
        Set-UiBusy $false
        $Script:CurrentStep = $null
        if ($Script:CancelRequested) {
            $TxtFooterStatus.Text = "Операция остановлена пользователем."
            Write-Log "[!] Выполнение прервано пользователем."
        } else {
            $ProgressMain.Value = 100
            $TxtFooterStatus.Text = "Все выбранные этапы успешно завершены."
            Write-Log "=== Все выбранные этапы успешно выполнены! ==="
            Invoke-Diagnostics
            if ($Script:PipelineTotal -gt 1) {
                $ans = [System.Windows.MessageBox]::Show("Автоматическая настройка завершена!`n`nОткрыть главную консоль управления Hyper-V Workstation?", "Готово", "YesNo", "Information")
                if ($ans -eq "Yes") {
                    Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -STA -File `"$PSScriptRoot\HyperV-Workstation.ps1`""
                }
            }
        }
        return
    }

    $step = $Script:PipelineQueue.Dequeue()
    $Script:CurrentStep = $step
    Set-StepBadge $step.Badge "RUNNING"
    $TxtFooterStatus.Text = "Выполняется: $($step.Title)..."
    Write-Log "`n>>> Запуск этапа: $($step.Title)"

    $innerCmd = @"
`$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
`$OutputEncoding = [System.Text.Encoding]::UTF8
try {
    & '$($step.Script.Replace("'", "''"))' $($step.Args)
    if (`$LASTEXITCODE -and `$LASTEXITCODE -ne 0) { exit `$LASTEXITCODE }
    exit 0
} catch {
    Write-Error `$_.Exception.Message
    exit 1
}
"@
    $Script:StepWrapperPath = Join-Path $env:TEMP "hv_setup_step.ps1"
    [System.IO.File]::WriteAllText($Script:StepWrapperPath, $innerCmd, [System.Text.UTF8Encoding]::new($true))
    $Script:Runner.Start("powershell.exe", "-NoProfile -InputFormat None -ExecutionPolicy Bypass -File `"$($Script:StepWrapperPath)`"", $RepoRoot)
}

$Script:PollTimer = New-Object System.Windows.Threading.DispatcherTimer
$Script:PollTimer.Interval = [TimeSpan]::FromMilliseconds(150)
$Script:PollTimer.Add_Tick({
    $line = $null
    $batch = New-Object System.Text.StringBuilder
    $count = 0
    while ($Script:Runner.OutputQueue.TryDequeue([ref]$line) -and $count -lt 100) {
        [void]$batch.AppendLine($line)
        $count++
    }
    if ($batch.Length -gt 0) {
        $TxtLog.AppendText($batch.ToString())
        $TxtLog.ScrollToEnd()
    }

    if ($Script:Runner.IsActive -and $Script:Runner.HasExited) {
        $Script:Runner.WaitForExit()
        while ($Script:Runner.OutputQueue.TryDequeue([ref]$line)) {
            $TxtLog.AppendText("$line`r`n")
        }
        $TxtLog.ScrollToEnd()

        $exitCode = $Script:Runner.ExitCode
        $Script:Runner.Dispose()
        if ($Script:StepWrapperPath -and (Test-Path $Script:StepWrapperPath)) {
            Remove-Item $Script:StepWrapperPath -Force -ErrorAction SilentlyContinue
        }

        $step = $Script:CurrentStep
        if ($exitCode -eq 0) {
            Set-StepBadge $step.Badge "DONE"
            $Script:PipelineDone++
            if ($Script:PipelineTotal -gt 0) {
                $ProgressMain.Value = [math]::Round(($Script:PipelineDone / $Script:PipelineTotal) * 100)
            }
            Write-Log "<<< Этап '$($step.Title)' завершён успешно."
            Start-NextPipelineStep
        } else {
            Set-StepBadge $step.Badge "ERR" "Ошибка ($exitCode)"
            $Script:PipelineQueue.Clear()
            $Script:CurrentStep = $null
            $Script:IsExecuting = $false
            Set-UiBusy $false
            $TxtFooterStatus.Text = "Ошибка на этапе: $($step.Title) (код $exitCode)."
            Write-Log "[!] Этап '$($step.Title)' завершился с ошибкой (код $exitCode)."
            [System.Windows.MessageBox]::Show("Ошибка при выполнении этапа '$($step.Title)' (код $exitCode).`nПодробности смотрите в журнале.", "Ошибка настройки", "OK", "Error") | Out-Null
        }
    }
})
$Script:PollTimer.Start()

function Start-Steps([hashtable[]]$steps) {
    if ($Script:IsExecuting -or $Script:Runner.IsActive) { return }
    $Script:IsExecuting = $true
    $Script:CancelRequested = $false
    $Script:PipelineQueue.Clear()
    foreach ($st in $steps) { $Script:PipelineQueue.Enqueue($st) }
    $Script:PipelineTotal = $steps.Count
    $Script:PipelineDone = 0
    $ProgressMain.Value = 0
    Set-UiBusy $true
    Start-NextPipelineStep
}

# Event Handlers
$BtnRunDiagnostics.Add_Click({ Invoke-Diagnostics })

$BtnClearLog.Add_Click({ $TxtLog.Clear() })

$BtnBrowseVhdDir.Add_Click({
    $fbd = New-Object System.Windows.Forms.FolderBrowserDialog
    $fbd.Description = "Выберите папку для хранения VHDX дисков"
    if (Test-Path $TxtVhdDir.Text) { $fbd.SelectedPath = $TxtVhdDir.Text }
    if ($fbd.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
        $TxtVhdDir.Text = $fbd.SelectedPath
        Invoke-Diagnostics
    }
})

$BtnEnableHyperV.Add_Click({
    $confirm = [System.Windows.MessageBox]::Show("Включить компонент Windows 'Microsoft-Hyper-V' (потребуется перезагрузка ПК)?", "Включение Hyper-V", "YesNo", "Question")
    if ($confirm -ne "Yes") { return }
    Write-Log "Включение компонента Microsoft-Hyper-V..."
    try {
        $res = Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All -NoRestart
        Write-Log "[+] Hyper-V включён. Необходима перезагрузка: $($res.RestartNeeded)"
        if ($res.RestartNeeded) {
            $rb = [System.Windows.MessageBox]::Show("Hyper-V успешно включён! Для активации необходимо перезагрузить компьютер.`n`nПерезагрузить сейчас?", "Требуется перезагрузка", "YesNo", "Information")
            if ($rb -eq "Yes") { Restart-Computer -Force }
        }
        Invoke-Diagnostics
    } catch {
        Write-Log "[!] Ошибка включения Hyper-V: $($_.Exception.Message)"
        [System.Windows.MessageBox]::Show("Ошибка: $($_.Exception.Message)", "Ошибка", "OK", "Error") | Out-Null
    }
})

$BtnOpenConsole.Add_Click({
    $mainConsole = Join-Path $PSScriptRoot "HyperV-Workstation.ps1"
    if (Test-Path $mainConsole) {
        Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -STA -File `"$mainConsole`""
    }
})

$BtnCheckTools.Add_Click({ Start-Steps @((Build-StepDefinition 0 $true)) })
$BtnRunStep0.Add_Click({ Start-Steps @((Build-StepDefinition 0 $false)) })
$BtnRunStep1.Add_Click({ Start-Steps @((Build-StepDefinition 1)) })
$BtnRunStep2.Add_Click({ Start-Steps @((Build-StepDefinition 2)) })
$BtnRunStep3.Add_Click({
    $baseVhd = Join-Path $TxtVhdDir.Text.Trim() "Gaming-Base.vhdx"
    if (Test-Path -LiteralPath $baseVhd) {
        $ans = [System.Windows.MessageBox]::Show("Базовый диск уже существует:`n$baseVhd`n`nПересобрать его заново (старый файл будет удалён)?", "Подтверждение", "YesNo", "Warning")
        if ($ans -ne "Yes") { return }
    }
    Start-Steps @((Build-StepDefinition 3))
})
$BtnRunStep4.Add_Click({ Start-Steps @((Build-StepDefinition 4)) })

$BtnRunAll.Add_Click({
    $selected = @()
    if ($ChkStep0.IsChecked) { $selected += (Build-StepDefinition 0 $false) }
    if ($ChkStep1.IsChecked) { $selected += (Build-StepDefinition 1) }
    if ($ChkStep2.IsChecked) { $selected += (Build-StepDefinition 2) }
    if ($ChkStep3.IsChecked) {
        $baseVhd = Join-Path $TxtVhdDir.Text.Trim() "Gaming-Base.vhdx"
        if (Test-Path -LiteralPath $baseVhd) {
            $ans = [System.Windows.MessageBox]::Show("Базовый диск уже существует:`n$baseVhd`n`nПересобрать Шаг 3 заново? (Нажмите 'Нет', чтобы пропустить пересборку базы и перейти сразу к Шагу 4).", "Базовый образ найден", "YesNoCancel", "Question")
            if ($ans -eq "Cancel") { return }
            if ($ans -eq "Yes") { $selected += (Build-StepDefinition 3) }
        } else {
            $selected += (Build-StepDefinition 3)
        }
    }
    if ($ChkStep4.IsChecked) { $selected += (Build-StepDefinition 4) }

    if ($selected.Count -eq 0) {
        [System.Windows.MessageBox]::Show("Не выбран ни один шаг для выполнения.", "Внимание", "OK", "Warning") | Out-Null
        return
    }
    Start-Steps $selected
})

$BtnStop.Add_Click({
    $Script:CancelRequested = $true
    $Script:PipelineQueue.Clear()
    if ($Script:Runner.IsActive -and -not $Script:Runner.HasExited) {
        $Script:Runner.Kill()
        Write-Log "[!] Текущий процесс принудительно остановлен."
    }
})

$Script:UiInitialized = $false
$ChkSkipStreaming.Add_Checked({ if ($Script:UiInitialized) { Invoke-Diagnostics } })
$ChkSkipStreaming.Add_Unchecked({ if ($Script:UiInitialized) { Invoke-Diagnostics } })

$window.Add_Loaded({
    $ChkSkipStreaming.IsChecked = $true
    $Script:UiInitialized = $true
    Invoke-Diagnostics
})
$window.Add_Closing({
    $Script:PollTimer.Stop()
    if ($Script:Runner.IsActive -and -not $Script:Runner.HasExited) {
        $Script:Runner.Kill()
    }
    $Script:Runner.Dispose()
})

$null = $window.ShowDialog()
