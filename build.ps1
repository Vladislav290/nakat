# Собирает готовый dist\Nakat.exe. Нужен .NET SDK 11: https://dotnet.microsoft.com/download
# Если SDK распакован в папку и не установлен в систему: .\build.ps1 -Dotnet C:\путь\dotnet.exe
param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'

# Временные файлы сборки уходят в короткий путь: иначе WPF упирается в предел длины пути Windows.
if (-not $env:NAKAT_BUILD_ROOT) { $env:NAKAT_BUILD_ROOT = Join-Path $env:TEMP 'nakat-build' }
$agent = Join-Path $env:NAKAT_BUILD_ROOT 'agent'

Write-Host '1/2  Программа для WinPE'
& $Dotnet publish (Join-Path $root 'src\Nakat.Agent\Nakat.Agent.csproj') -c Release -o $agent --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Сборка Nakat.Agent не удалась, код $LASTEXITCODE" }

Write-Host '2/2  Накат'
& $Dotnet publish (Join-Path $root 'src\Nakat.App\Nakat.App.csproj') -c Release -o $dist --nologo -v q "-p:NakatAgentPath=$(Join-Path $agent 'Nakat.Agent.exe')"
if ($LASTEXITCODE -ne 0) { throw "Сборка Nakat.App не удалась, код $LASTEXITCODE" }

$exe = Get-Item (Join-Path $dist 'Nakat.exe')
Write-Host ("Готово: {0}, {1:N0} МБ" -f $exe.FullName, ($exe.Length / 1MB))
