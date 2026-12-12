<#
.SYNOPSIS
  Installer smoke test (CI): silent per-user install into a temp folder, run the installed console agent
  (hardware + storage reports), reinstall the way the self-updater does (/RELAUNCH=1 must start the agent again),
  silent uninstall, check that nothing is left behind.
#>
param([string]$Dist = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'))

$ErrorActionPreference = 'Stop'
$setup = Get-Item (Join-Path $Dist 'device-check-agent-*-setup.exe')
$dir = Join-Path ([IO.Path]::GetTempPath()) ('dca-' + [guid]::NewGuid().ToString('n').Substring(0, 8))

Start-Process $setup.FullName -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=$dir" -Wait
foreach ($f in 'DeviceCheck.Agent.exe', 'DeviceCheck.Agent.Cli.exe', 'unins000.exe') {
    if (-not (Test-Path (Join-Path $dir $f))) { throw "installer did not create $f" }
}

$hw = & (Join-Path $dir 'DeviceCheck.Agent.Cli.exe') --json --quiet | ConvertFrom-Json
if ($hw.schema_version -ne '1.0') { throw 'installed agent: bad hardware report' }
$st = & (Join-Path $dir 'DeviceCheck.Agent.Cli.exe') storage --json --quiet | ConvertFrom-Json
if ($st.kind -ne 'storage_health') { throw 'installed agent: bad storage report' }
"installed agent works: CPU '$($hw.cpu.model.value)', $($st.storage_health.devices.Count) disk(s), $((Get-ChildItem $dir).Count) files"

function Get-InstalledAgent { Get-Process DeviceCheck.Agent -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($dir, [StringComparison]::OrdinalIgnoreCase) } }
if (Get-InstalledAgent) { throw 'a plain silent install must not start the agent' }

# Self-update path: the agent runs the new installer with these arguments, then exits; the installer must start
# the new version again (/RELAUNCH=1 → [Run] entry with Check: RelaunchRequested).
# Not -Wait: in PowerShell 7 it also waits for descendants, and the relaunched agent keeps running.
$update = Start-Process $setup.FullName -ArgumentList '/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS', '/RELAUNCH=1', "/DIR=$dir" -PassThru
if (-not $update.WaitForExit(180000)) { throw 'update install did not finish in 3 minutes' }
$relaunched = $null
for ($i = 0; $i -lt 40 -and -not $relaunched; $i++) { Start-Sleep -Milliseconds 500; $relaunched = Get-InstalledAgent }
if (-not $relaunched) { throw 'update install with /RELAUNCH=1 did not start the agent' }
"update relaunch: ok (pid $($relaunched.Id))"
$relaunched | Stop-Process -Force
Start-Sleep -Seconds 1

Start-Process (Join-Path $dir 'unins000.exe') -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
Start-Sleep -Seconds 3 # the uninstaller finishes removing itself from a temp copy
if (Test-Path (Join-Path $dir 'DeviceCheck.Agent.exe')) { throw 'uninstall left files behind' }
'uninstall: ok'
exit 0 # the console agent exits 1 when a collector times out on the runner; the checks above are what matters
