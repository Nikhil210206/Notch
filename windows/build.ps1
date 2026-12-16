# Builds Notch.exe with the C# compiler that ships with Windows (.NET Framework 4.8).
# No SDK or Visual Studio needed.
#
#   powershell -ExecutionPolicy Bypass -File windows\build.ps1
#
# Output: windows\dist\Notch.exe (and Notch.ico)

param([string]$Out = (Join-Path $PSScriptRoot 'dist'))

$ErrorActionPreference = 'Stop'
$fw  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.8 is required)." }

$refs = @(
  "$fw\WPF\PresentationCore.dll",
  "$fw\WPF\PresentationFramework.dll",
  "$fw\WPF\WindowsBase.dll",
  "$fw\System.Xaml.dll",
  "$fw\System.Windows.Forms.dll",
  "$fw\System.Drawing.dll",
  "$fw\System.Web.Extensions.dll"
)

New-Item -ItemType Directory -Force -Path $Out | Out-Null
$src = Join-Path $PSScriptRoot 'Notch.cs'
$exe = Join-Path $Out 'Notch.exe'
$ico = Join-Path $Out 'Notch.ico'
$cscArgs = @('/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', '/codepage:65001') + ($refs | ForEach-Object { "/reference:$_" })

# 1. Build once, 2. let the app draw its own icon, 3. build again with the icon embedded.
& $csc @cscArgs "/out:$exe" $src
if ($LASTEXITCODE -ne 0) { throw 'Compile failed.' }

Start-Process -FilePath $exe -ArgumentList @('--export-icon', "`"$ico`"") -Wait -WindowStyle Hidden
if (-not (Test-Path $ico)) { throw 'Icon export failed.' }

& $csc @cscArgs "/out:$exe" "/win32icon:$ico" $src
if ($LASTEXITCODE -ne 0) { throw 'Compile with icon failed.' }

Write-Host "Built $exe"
