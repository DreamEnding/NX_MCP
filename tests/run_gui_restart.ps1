# Drive the operator prompts in test_real_nx_restart.py using two disposable NX sessions.
param(
    [string]$NxRoot = $env:UGII_BASE_DIR,
    [string]$Python = 'python.exe'
)
$ErrorActionPreference = 'Stop'
if (Get-Process ugraf,run_journal -ErrorAction SilentlyContinue) { throw 'Use an idle NX workstation' }
$repo = Split-Path $PSScriptRoot
$pythonExe = (Get-Command $Python -CommandType Application -ErrorAction Stop).Source
$work = Join-Path $repo "build/gui-restart-$([guid]::NewGuid())"
$addon = Join-Path $work 'addon'
& "$repo/nx_gui_bridge/build.ps1" -NxRoot $NxRoot -OutputDirectory "$addon/startup"
$config = Join-Path $work 'custom_dirs.dat'
Set-Content -LiteralPath $config -Value $addon -Encoding utf8NoBOM
$stop = Join-Path $work 'stop'
$descriptor = Join-Path $work 'state/bridge.json'
$log = Join-Path $work 'operator.log'
$settings = @{
    UGII_BASE_DIR = $NxRoot
    UGII_CUSTOM_DIRECTORY_FILE = $config
    NX_MCP_WORKSPACE = $work
    NX_MCP_STATE_DIR = (Join-Path $work 'state')
    NX_MCP_BRIDGE_STOP_FILE = $stop
    NX_MCP_REAL_NX_GUI_RESTART = '1'
    NX_MCP_REAL_NX_RUN_PREFIX = (Split-Path $work -Leaf)
}

function Start-AcceptanceNx {
    Start-Process "$NxRoot/NXBIN/ugraf.exe" -WorkingDirectory $work -Environment $settings `
        -WindowStyle Hidden -PassThru
}

function Wait-AcceptanceCondition([scriptblock]$Ready, [int]$Seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($Seconds)
    while (!(& $Ready)) {
        if ($nx.HasExited -or ($observer -and $observer.HasExited) -or [datetime]::UtcNow -gt $deadline) {
            throw "Expected GUI transition missing. Inspect $work"
        }
        Start-Sleep -Milliseconds 250
    }
}

function Stop-AcceptanceNx {
    if ($nx.HasExited) { return }
    if (!(Test-Path $stop)) { New-Item -ItemType File $stop | Out-Null }
    $deadline = [datetime]::UtcNow.AddSeconds(30)
    while ((Test-Path $descriptor) -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
    $nx.Refresh()
    if (!$nx.HasExited) { $null = $nx.CloseMainWindow() }
    if (!$nx.WaitForExit(60000)) { throw "Could not close owned NX process $($nx.Id)" }
}

$observer = $null
$nx = Start-AcceptanceNx
try {
    Wait-AcceptanceCondition { Test-Path $descriptor } 300
    if ((Get-Content $descriptor -Raw | ConvertFrom-Json).pid -ne $nx.Id) { throw 'Unexpected bridge owner' }
    $test = 'tests/test_real_nx_restart.py::test_real_nx_gui_client_reconnects_after_operator_restart'
    $observer = Start-Process $pythonExe -WorkingDirectory $repo -Environment $settings `
        -ArgumentList @('-u','-m','pytest','-q','-s','-p','no:cacheprovider',$test,"--junitxml=`"$work/restart.xml`"") `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$work/errors.log"
    Wait-AcceptanceCondition { Select-String -Quiet -LiteralPath $log -SimpleMatch 'Stop the GUI bridge' } 120
    New-Item -ItemType File $stop | Out-Null
    Wait-AcceptanceCondition { Select-String -Quiet -LiteralPath $log -SimpleMatch 'Close NX completely' } 60
    Stop-AcceptanceNx
    $nx = Start-AcceptanceNx
    if (!$observer.WaitForExit(210000)) { throw "GUI restart timed out. Inspect $work" }
    Get-Content $log
    if ($observer.ExitCode -ne 0) { throw "GUI restart failed. Inspect $work" }
    $suite = ([xml](Get-Content "$work/restart.xml" -Raw)).testsuites.testsuite
    if ($suite.tests -ne '1' -or $suite.skipped -ne '0' -or $suite.failures -ne '0' -or $suite.errors -ne '0') {
        throw 'Expected one passing GUI restart case'
    }
} finally {
    Stop-AcceptanceNx
}
