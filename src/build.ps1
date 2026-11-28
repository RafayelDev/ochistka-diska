# Собирает "Очистка диска C.exe" встроенным в Windows компилятором C#.
param(
    [string]$Out = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Очистка диска C.exe'),
    [string]$Manifest = (Join-Path $PSScriptRoot 'app.manifest'),
    [string[]]$Define = @()
)

$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

$cscArgs = @(
    '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', '/platform:anycpu',
    "/out:$Out",
    "/win32manifest:$Manifest",
    "/win32icon:$(Join-Path $PSScriptRoot 'app.ico')",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', '/r:System.ServiceProcess.dll'
)
if ($Define.Count -gt 0) { $cscArgs += "/define:$($Define -join ';')" }
$cscArgs += (Join-Path $PSScriptRoot 'Cleaner.cs')

& $csc @cscArgs
if ($LASTEXITCODE -eq 0) { Write-Host "Готово: $Out" } else { exit $LASTEXITCODE }
