<#
.SYNOPSIS
  Erstellt die portable PdfSicht.exe (eine einzige Datei) in .\dist\<rid>\

.PARAMETER Runtime
  win-x64 (Standard) oder win-arm64

.PARAMETER SelfContained
  Bindet die .NET-Laufzeit mit ein (deutlich größer) – dann läuft die EXE auch auf
  Rechnern ohne installierte ".NET 10 Desktop Runtime".
#>
param(
    [ValidateSet('win-x64', 'win-arm64')] [string]$Runtime = 'win-x64',
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
$suffix = if ($SelfContained) { '-standalone' } else { '' }
$out = Join-Path $PSScriptRoot "dist\$Runtime$suffix"
$sc = if ($SelfContained) { 'true' } else { 'false' }
$extra = if ($SelfContained) { @('-p:EnableCompressionInSingleFile=true') } else { @() }

dotnet publish (Join-Path $PSScriptRoot 'src\PdfSicht\PdfSicht.csproj') `
    -c Release -r $Runtime --self-contained $sc `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    @extra `
    -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish fehlgeschlagen ($LASTEXITCODE)" }

Get-ChildItem $out | Format-Table Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
Write-Host "Fertig: $out\PdfSicht.exe"
