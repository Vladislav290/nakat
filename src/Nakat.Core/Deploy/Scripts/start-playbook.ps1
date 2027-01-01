# Runs an AME playbook after the first sign-in, in a visible window.
# Windows security is never switched off here: if the playbook needs that, a person does it in Windows Security.
# The task survives restarts (the engine may restart Windows once to prepare it) and removes itself when done or declined.
param([switch]$Register)
$folder = $PSScriptRoot
$task = 'Nakat playbook'
$log = "$folder\playbook.log"
function Write-Log([string]$text) { Add-Content -LiteralPath $log -Value "$(Get-Date -Format s) $text" -Encoding UTF8 }

if ($Register) {
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$folder\start-playbook.ps1`""
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
    Register-ScheduledTask -TaskName $task -Action $action -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $user) -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $task
    exit 0
}

$info = Get-Content -LiteralPath "$folder\playbook.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$engine = "$folder\ame"
$playbook = "$folder\playbook"
$running = "$folder\playbook.running"
$Host.UI.RawUI.WindowTitle = "Nakat: $($info.Title)"

function Remove-Task { Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue }
# Returns the key, or $null when the time is over.
function Wait-Key([int]$seconds) {
    while ([Console]::KeyAvailable) { [void][Console]::ReadKey($true) }
    for ($i = 0; $seconds -le 0 -or $i -lt $seconds * 5; $i++) {
        if ([Console]::KeyAvailable) { return [Console]::ReadKey($true).Key }
        Start-Sleep -Milliseconds 200
    }
    $null
}
function Test-Online {
    $client = New-Object Net.Sockets.TcpClient
    try { $client.ConnectAsync('www.microsoft.com', 443).Wait(4000) -and $client.Connected } catch { $false } finally { $client.Dispose() }
}
function Test-DefenderOn {
    try { $s = Get-MpComputerStatus -ErrorAction Stop; $s.RealTimeProtectionEnabled -or $s.IsTamperProtected } catch { $false }
}
# .apbx is a password-protected archive ("malte" for every playbook). The engine brings its own 7-Zip library.
function Expand-Playbook {
    if (-not ('NakatLibraries' -as [type])) {
        Add-Type -TypeDefinition @"
using System; using System.IO; using System.Reflection;
public static class NakatLibraries {
    static string folder;
    public static void Use(string path) { folder = path; AppDomain.CurrentDomain.AssemblyResolve += Find; }
    static Assembly Find(object sender, ResolveEventArgs e) { string file = Path.Combine(folder, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(file) ? Assembly.LoadFrom(file) : null; }
}
"@
        [NakatLibraries]::Use($engine)
        Add-Type -Path "$engine\SharpSevenZip.dll"
        [SharpSevenZip.SharpSevenZipBase]::SetLibraryPath("$engine\x64\7z.dll")
    }
    New-Item -ItemType Directory -Force $playbook | Out-Null
    $archive = New-Object SharpSevenZip.SharpSevenZipExtractor("$folder\playbook.apbx", 'malte')
    try { $archive.ExtractArchive($playbook) } finally { $archive.Dispose() }
}
function Complete-Playbook([bool]$failedSteps) {
    Write-Log "applied, failed steps: $failedSteps"
    Remove-Task
    Write-Host ''
    if ($failedSteps) { Write-Host '@@Плейбук применён, но часть шагов не удалась. Журнал:@@' -ForegroundColor Yellow; Write-Host "$engine\Logs" }
    else { Write-Host '@@Готово, плейбук применён.@@' -ForegroundColor Green }
    Write-Host '@@Через минуту компьютер перезагрузится. Чтобы остаться, нажмите Esc.@@'
    if ((Wait-Key 60) -ne 'Escape') { Restart-Computer -Force }
    exit 0
}

Write-Host "$($info.Title)" -ForegroundColor Cyan
Write-Host ''
# The mark is there only if Windows went down in the middle of a run. Starting over is for a person to decide.
if (Test-Path $running) {
    Write-Log 'interrupted last time'
    Write-Host '@@Прошлый запуск плейбука прервался на середине. Enter — запустить заново, Esc — больше не запускать.@@' -ForegroundColor Yellow
    do { $key = Wait-Key 0 } until ($key -eq 'Enter' -or $key -eq 'Escape')
    Remove-Item -LiteralPath $running -Force
    if ($key -eq 'Escape') { Write-Log 'gave up'; Remove-Task; exit 1 }
}
elseif (-not (Test-Path "$folder\playbook.started")) {
    Write-Host '@@Плейбук изменит эту Windows. Отменить его потом нельзя, только переустановить систему.@@'
    Write-Host '@@Он начнётся через 30 секунд. Enter — начать сразу, Esc — не применять.@@'
    if ((Wait-Key 30) -eq 'Escape') { Write-Log 'declined'; Remove-Task; exit 0 }
    Set-Content -LiteralPath "$folder\playbook.started" -Value (Get-Date -Format s)
}

while ($true) {
    try {
        if (-not (Test-Path "$engine\TrustedUninstaller.CLI.exe")) { Expand-Archive -LiteralPath "$folder\ame-engine.zip" -DestinationPath $engine -Force -ErrorAction Stop }
        if (-not (Test-Path "$folder\playbook.unpacked")) { Expand-Playbook; Set-Content -LiteralPath "$folder\playbook.unpacked" -Value 1 }
    }
    catch { Write-Log "unpack: $($_.Exception.Message)" }

    $ready = (Test-Path "$engine\TrustedUninstaller.CLI.exe") -and (Test-Path "$playbook\playbook.conf")
    if ($ready) {
        if ($info.Internet -and -not (Test-Online)) {
            Write-Host '@@Плейбуку нужен интернет. Подключитесь к сети, дальше всё продолжится само.@@' -ForegroundColor Yellow
            Start-Process 'ms-settings:network'
            while (-not (Test-Online)) { Start-Sleep -Seconds 5 }
        }
        if ($info.DefenderOff -and (Test-DefenderOn)) {
            Write-Host ''
            Write-Host '@@Автор плейбука требует выключить защиту Windows. Без этого он не запустится.@@' -ForegroundColor Yellow
            Write-Host '@@Решать вам. Если согласны, в открывшемся окне выключите по порядку: защиту в реальном времени, облачную защиту, отправку образцов, защиту от подделки. Если нет, нажмите Esc здесь.@@'
            Start-Process 'windowsdefender://threatsettings'
            while (Test-DefenderOn) { if ((Wait-Key 3) -eq 'Escape') { Write-Log 'declined at security step'; Remove-Task; exit 0 } }
        }
        Write-Host ''
        Write-Host ('@@Применяю плейбук, это займёт примерно {0} мин. Не выключайте компьютер.@@' -f $info.Minutes)
        Write-Log "run: $($info.Options -join ' ')"
        # Without this file the engine works out default options itself and crashes on playbooks that have none.
        Set-Content -LiteralPath "$playbook\options.txt" -Value '' -Encoding ASCII
        $options = @($info.Options)
        Push-Location $engine
        # The engine records nothing on success and returns 0 before its own restart too, so its words are the only proof.
        $result = ''
        Set-Content -LiteralPath $running -Value (Get-Date -Format s)
        & "$engine\TrustedUninstaller.CLI.exe" $playbook @options | ForEach-Object {
            # "12.3456789012345678901234567% Removing Edge......" becomes "12% Removing Edge...", once per change.
            $line = $_ -replace '^(\d+)(\.\d+)?%', '$1%' -replace '\.{3,}$', '...'
            if ($line -ne $shown) { Write-Host $line; $shown = $line }
            if ($_ -match '^Playbook completed|^Restarting system') { $result = $_ }
        }
        $code = $LASTEXITCODE
        Remove-Item -LiteralPath $running -Force -ErrorAction SilentlyContinue
        Pop-Location
        Write-Log "exit $code $result"
        if ($code -eq 0 -and $result -match '^Playbook completed') { Complete-Playbook ($result -match 'errors') }
        if ($code -eq 0 -and $result -match '^Restarting') { exit 0 }
    }
    else { Write-Host '@@Движок AME не распаковался. Возможно, его удалил антивирус.@@' -ForegroundColor Red }

    Write-Host ''
    Write-Host '@@Плейбук не применён. Enter — попробовать ещё раз, Esc — отказаться. Журнал:@@' -ForegroundColor Red
    Write-Host $log
    do { $key = Wait-Key 0 } until ($key -eq 'Enter' -or $key -eq 'Escape')
    if ($key -eq 'Escape') { Write-Log 'gave up'; Remove-Task; exit 1 }
}
