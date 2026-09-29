# Publishes Taskbar Extension to %LOCALAPPDATA%\Programs\TaskbarExtension and starts it.
# Starting it registers the "Pin to taskbar extension" menu entry (HKCU) and autostart.
#   .\install.ps1              install / update
#   .\install.ps1 -Uninstall   remove menu entry, autostart and program files (pins are kept in %APPDATA%)
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$dest = Join-Path $env:LOCALAPPDATA 'Programs\TaskbarExtension'
$exe = Join-Path $dest 'TaskbarExtension.exe'

function Stop-Running {
    $running = Get-Process TaskbarExtension -ErrorAction SilentlyContinue
    if (-not $running) { return }
    # Ask it to exit gracefully through its own pipe, then make sure it's gone.
    $any = $running | Select-Object -First 1 -ExpandProperty Path
    & $any exit
    $running | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
    Get-Process TaskbarExtension -ErrorAction SilentlyContinue | Stop-Process -Force
}

Stop-Running

# Explorer keeps the context-menu handler loaded, so it can't be overwritten or deleted. It can be renamed,
# though: move it aside and clean up leftovers from earlier updates once Explorer has let go of them.
$shellDll = Join-Path $dest 'TaskbarExtensionShell.dll'
if (Test-Path $dest) {
    Get-ChildItem $dest -Filter '*.old' | ForEach-Object { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
}
if (Test-Path $shellDll) {
    try { Remove-Item $shellDll -Force -ErrorAction Stop }
    catch { Rename-Item $shellDll "TaskbarExtensionShell.$([DateTime]::Now.Ticks).old" }
}

if ($Uninstall) {
    Get-AppxPackage -Name TaskbarExtension | Remove-AppxPackage
    if (Test-Path $exe) { & $exe --unregister | Out-Null }
    if (Test-Path $dest) { Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $dest) { Write-Host "Some files are still in use by Explorer; delete $dest after signing out." }
    Write-Host 'Taskbar Extension removed.'
    return
}

dotnet publish (Join-Path $PSScriptRoot 'TaskbarExtension.csproj') -c Release -o $dest --nologo
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }

# Package identity for the menu entry in StartAllBack's Start menu / the Windows 11 context menu.
# Unsigned (loose manifest) registration needs Developer Mode; the classic Explorer menu entry works without it.
Get-AppxPackage -Name TaskbarExtension | Remove-AppxPackage
try {
    Add-AppxPackage -Register (Join-Path $dest 'Package\AppxManifest.xml') -ExternalLocation $dest -ErrorAction Stop
    Write-Host 'Registered the Start menu / Windows 11 menu entry.'
}
catch {
    Write-Warning ("Couldn't register the package ($($_.Exception.Message.Trim())). " +
        'The Explorer menu entry still works; for the Start menu entry enable Developer Mode ' +
        '(Settings > System > For developers) and run this script again.')
}
Start-Process $exe
Write-Host "Installed to $dest"
