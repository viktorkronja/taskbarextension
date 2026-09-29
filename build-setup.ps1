# Builds dist\TaskbarExtension-Setup.exe: the app as a self-contained single file (.NET runtime included).
# Named *Setup*.exe it runs as the installer; installed, the same file is the app and its uninstaller.
$ErrorActionPreference = 'Stop'
$publish = Join-Path $PSScriptRoot 'obj\setup-publish'
$dist = Join-Path $PSScriptRoot 'dist'

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'TaskbarExtension.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }

New-Item -ItemType Directory -Force $dist | Out-Null
$setup = Join-Path $dist 'TaskbarExtension-Setup.exe'
Copy-Item (Join-Path $publish 'TaskbarExtension.exe') $setup -Force
$size = (Get-Item $setup).Length / 1MB
Write-Host ("Built {0} ({1:N1} MB)" -f $setup, $size)
