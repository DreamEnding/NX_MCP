# Run in a fresh pwsh process on an idle NX workstation.
param([string]$NxRoot = $env:UGII_BASE_DIR)
$ErrorActionPreference = 'Stop'
if (Get-Process ugraf,run_journal -ErrorAction SilentlyContinue) { throw 'NX is busy' }
$repo = Split-Path $PSScriptRoot
$work = Join-Path $repo "build/gui-panel-$([guid]::NewGuid())"
$startup = Join-Path $work 'addon/startup'
New-Item -ItemType Directory $startup | Out-Null
& "$repo/nx_gui_bridge/build.ps1" -Copilot -NxRoot $NxRoot -OutputDirectory "$work/plugin"
$managed = Join-Path $NxRoot 'NXBIN/managed'
$refs = 'NXOpen', 'NXOpen.UF', 'NXOpenUI', 'NXOpen.Utilities' | ForEach-Object {
    "/reference:$managed\$_.dll"
}
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /codepage:65001 /target:library @refs `
    "/out:$startup\ZZCopilotGuiAcceptance.dll" "$PSScriptRoot\copilot_gui_acceptance.cs"
if ($LASTEXITCODE) { throw 'GUI test DLL compilation failed' }
$config = Join-Path $work 'custom_dirs.dat'
Set-Content -LiteralPath $config -Value (Join-Path $work 'addon') -Encoding utf8NoBOM
New-Item -ItemType File "$work/disposable.test" | Out-Null
$log = Join-Path $work 'gui-check.txt'
$stop = Join-Path $work 'stop'
$settings = @{
    UGII_BASE_DIR = $NxRoot
    UGII_CUSTOM_DIRECTORY_FILE = $config
    NX_MCP_GUI_TEST_ROOT = $work
    NX_MCP_WORKSPACE = $work
    NX_MCP_STATE_DIR = (Join-Path $work 'state')
    NX_MCP_BRIDGE_STOP_FILE = $stop
    NX_MCP_ENABLE_MECHANICAL = '1'
}
$nx = Start-Process "$NxRoot/NXBIN/ugraf.exe" -WorkingDirectory $work -Environment $settings `
    -WindowStyle Hidden -PassThru
try {
    $deadline = [datetime]::UtcNow.AddMinutes(6)
    do {
        if ($nx.HasExited -or [datetime]::UtcNow -gt $deadline) { throw "GUI test stalled. Inspect $work" }
        Start-Sleep -Seconds 2
    } until ((Test-Path $log) -and (Get-Content $log -Raw) -match '(?m)^(PASS|FAIL)')
    Get-Content $log
    if ((Get-Content $log -Tail 1) -ne 'PASS') { throw "GUI check failed. Inspect $work" }
} finally {
    New-Item -ItemType File $stop | Out-Null
    Start-Sleep -Seconds 3
    $nx.Refresh()
    if (!$nx.HasExited) { $null = $nx.CloseMainWindow() }
    if (!$nx.WaitForExit(60000)) { Write-Warning "Close test NX process $($nx.Id) after inspecting $work" }
}
