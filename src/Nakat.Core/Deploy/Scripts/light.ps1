# "Light" Windows. Runs once during setup (specialize pass), before any user exists.
# Defender, Windows Update, SmartScreen, the Store and drivers are left alone. A failed step never stops setup.
$ErrorActionPreference = 'Stop'
$log = "$env:windir\Panther\nakat-light.log"
function Write-Step([string]$text) { Add-Content -LiteralPath $log -Value "$(Get-Date -Format s) $text" -Encoding UTF8 }
function Invoke-Step([string]$name, [scriptblock]$action) {
    try { & $action; Write-Step "OK    $name" } catch { Write-Step "FAIL  ${name}: $($_.Exception.Message)" }
}
function Set-Value([string]$key, [string]$name, [int]$value) {
    Invoke-Step "$key\$name=$value" {
        & reg.exe add $key /v $name /t REG_DWORD /d $value /f | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "reg $LASTEXITCODE" }
    }
}
Write-Step 'start'

# Every app here can be reinstalled from the Microsoft Store.
$apps = @(
    'Clipchamp.Clipchamp', 'Microsoft.BingNews', 'Microsoft.BingWeather', 'Microsoft.BingSearch', 'Microsoft.Copilot', 'Microsoft.549981C3F5F10',
    'Microsoft.GetHelp', 'Microsoft.Getstarted', 'Microsoft.MicrosoftOfficeHub', 'Microsoft.MicrosoftSolitaireCollection', 'Microsoft.MixedReality.Portal',
    'Microsoft.OutlookForWindows', 'Microsoft.People', 'Microsoft.PowerAutomateDesktop', 'Microsoft.SkypeApp', 'Microsoft.Todos', 'Microsoft.Windows.DevHome',
    'Microsoft.WindowsFeedbackHub', 'Microsoft.WindowsMaps', 'Microsoft.YourPhone', 'Microsoft.ZuneVideo', 'microsoft.windowscommunicationsapps',
    'MicrosoftCorporationII.MicrosoftFamily', 'MicrosoftTeams', 'MSTeams', '7EE7776C.LinkedInforWindows'
)
Invoke-Step 'apps' {
    foreach ($package in Get-AppxProvisionedPackage -Online) {
        if ($apps -contains $package.DisplayName) {
            Invoke-Step "remove $($package.DisplayName)" { Remove-AppxProvisionedPackage -Online -PackageName $package.PackageName | Out-Null }
        }
    }
}

$policies = 'HKLM\SOFTWARE\Policies\Microsoft'
Set-Value "$policies\Windows\CloudContent" DisableWindowsConsumerFeatures 1
Set-Value "$policies\Windows\CloudContent" DisableSoftLanding 1
Set-Value "$policies\Windows\DataCollection" AllowTelemetry 1
Set-Value "$policies\Windows\DataCollection" DoNotShowFeedbackNotifications 1
Set-Value "$policies\Windows\AdvertisingInfo" DisabledByGroupPolicy 1
Set-Value "$policies\Windows\WindowsAI" DisableAIDataAnalysis 1
Set-Value "$policies\Dsh" AllowNewsAndInterests 0
Set-Value "$policies\Edge" StartupBoostEnabled 0
Set-Value "$policies\Edge" BackgroundModeEnabled 0

foreach ($name in 'DevHomeUpdate', 'OutlookUpdate') {
    $key = "HKLM\SOFTWARE\Microsoft\WindowsUpdate\Orchestrator\UScheduler_Oobe\$name"
    Invoke-Step "no auto install $name" { if (Test-Path "Registry::$key") { Remove-Item "Registry::$key" -Recurse -Force } }
}

# Default profile: every new user starts with these values.
$hive = 'HKU\NakatDefault'
& reg.exe load $hive "$env:SystemDrive\Users\Default\NTUSER.DAT" 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Step "FAIL  load default profile: reg $LASTEXITCODE" }
else {
    try {
        $content = "$hive\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager"
        foreach ($name in 'ContentDeliveryAllowed', 'OemPreInstalledAppsEnabled', 'PreInstalledAppsEnabled', 'PreInstalledAppsEverEnabled', 'SilentInstalledAppsEnabled',
            'SoftLandingEnabled', 'SystemPaneSuggestionsEnabled', 'SubscribedContentEnabled', 'SubscribedContent-310093Enabled', 'SubscribedContent-338388Enabled',
            'SubscribedContent-338389Enabled', 'SubscribedContent-338393Enabled', 'SubscribedContent-353694Enabled', 'SubscribedContent-353696Enabled') { Set-Value $content $name 0 }
        Set-Value "$hive\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo" Enabled 0
        Set-Value "$hive\Software\Microsoft\Windows\CurrentVersion\Privacy" TailoredExperiencesWithDiagnosticDataEnabled 0
        Set-Value "$hive\Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement" ScoobeSystemSettingEnabled 0
        Set-Value "$hive\Software\Policies\Microsoft\Windows\Explorer" DisableSearchBoxSuggestions 1
    }
    finally {
        [GC]::Collect(); [GC]::WaitForPendingFinalizers()
        & reg.exe unload $hive 2>$null | Out-Null
        Write-Step "unload default profile: $LASTEXITCODE"
    }
}
Write-Step 'done'
