# Runs deGDID (https://github.com/yegors/deGDID, MIT) once after the first sign-in.
# deGDID needs a loaded desktop session, so this waits for Explorer. Up to three sign-ins are tried, then the task removes itself.
param([switch]$Register)
$folder = $PSScriptRoot
$log = "$folder\degdid.log"
$task = 'Nakat deGDID'

if ($Register) {
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$folder\start-degdid.ps1`""
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 1)
    Register-ScheduledTask -TaskName $task -Action $action -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $user) -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $task
    exit 0
}

# A playbook changes services and restarts Windows, so it goes first. This task simply tries again at the next sign-in.
if (Get-ScheduledTask -TaskName 'Nakat playbook' -ErrorAction SilentlyContinue) { exit 0 }
for ($i = 0; $i -lt 120 -and -not (Get-Process explorer -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 5 }
Start-Sleep -Seconds 20
$attempt = 1 + @(Get-Content -LiteralPath $log -ErrorAction SilentlyContinue | Where-Object { $_ -like '=== attempt *' }).Count
Add-Content -LiteralPath $log -Value "=== attempt $attempt, $(Get-Date -Format s)" -Encoding UTF8
& "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$folder\degdid.ps1" -Protect 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "$_" -Encoding UTF8 }
$code = $LASTEXITCODE
Add-Content -LiteralPath $log -Value "=== exit $code" -Encoding UTF8

if ($code -eq 0 -or $attempt -ge 3) { Unregister-ScheduledTask -TaskName $task -Confirm:$false }
if ($code -ne 0 -and $attempt -ge 3) {
    $note = Join-Path ([Environment]::GetFolderPath('Desktop')) 'deGDID.txt'
    Set-Content -LiteralPath $note -Value "deGDID: exit code $code", '', "Log: $log", "Retry (PowerShell as administrator): powershell -ExecutionPolicy Bypass -File `"$folder\degdid.ps1`" -Protect", "Undo: powershell -ExecutionPolicy Bypass -File `"$folder\degdid.ps1`" -Unblock" -Encoding UTF8
}
