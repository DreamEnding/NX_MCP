# Run in pwsh from the source checkout. Keep each build in its own directory.
[CmdletBinding()]
param(
    [string]$NxRoot = $env:UGII_BASE_DIR,
    [string]$Python = 'python.exe',
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Workspace,
    [switch]$Copilot,
    [switch]$Inspection,
    [switch]$Mechanical,
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'
if (!$NxRoot) { throw 'Pass -NxRoot or set UGII_BASE_DIR.' }
$nx = Get-Item -LiteralPath (Join-Path $NxRoot 'NXBIN/ugraf.exe')
$pythonExe = (Get-Command $Python -CommandType Application -ErrorAction Stop).Source
$destinationPath = [IO.Path]::GetFullPath($Destination, (Get-Location).Path)
$workspacePath = [IO.Path]::GetFullPath($Workspace, (Get-Location).Path)
$prefix = $destinationPath.TrimEnd('\') + '\'
$workPrefix = $workspacePath.TrimEnd('\') + '\'
if ($workPrefix.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
    $prefix.StartsWith($workPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep CAD workspaces separate from installation files.'
}
if (Test-Path -LiteralPath $destinationPath) { throw 'Destination exists. Choose a fresh version directory.' }
if (Test-Path -LiteralPath $workspacePath -PathType Leaf) { throw 'Workspace is a file.' }
$state = Join-Path $destinationPath 'private-state'
$plugin = Join-Path $destinationPath 'plugin'
$probe = @'
import json, sys
if sys.version_info < (3, 10):
    raise SystemExit("Python 3.10+ required")
from nx_mcp import __version__
from nx_mcp.server import create_server
from nx_mcp.nx_bridge import NXOpenExecutor
from nx_mcp.workspace import Workspace
surface = NXOpenExecutor(None, None, "", Workspace("."))._handlers
for command in sys.argv[1:]:
    if command not in surface:
        raise SystemExit("Installed nx-mcp is missing " + command)
print(json.dumps({"version": __version__, "python": sys.version.split()[0]}))
'@
$required = @('nx_status')
if ($Inspection) { $required += 'nx_inspect_box' }
if ($Mechanical) { $required += 'nx_combine_solids' }
$result = & $pythonExe -I -c $probe @required
if ($LASTEXITCODE) { throw 'Install the matching NX_MCP wheel in a dedicated Python environment.' }
$runtime = $result | ConvertFrom-Json
foreach ($assembly in 'NXOpen', 'NXOpen.UF', 'NXOpenUI', 'NXOpen.Utilities') {
    $null = Get-Item -LiteralPath (Join-Path $NxRoot "NXBIN/managed/$assembly.dll")
}
$null = Get-Item -LiteralPath "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
$summary = [ordered]@{
    nx_build = $nx.VersionInfo.FileVersion
    python = $runtime.python
    nx_mcp = $runtime.version
    copilot = $Copilot.IsPresent
    inspection = $Inspection.IsPresent
    mechanical = $Mechanical.IsPresent
}
if ($CheckOnly) { return [pscustomobject]$summary }
New-Item -ItemType Directory -Path $destinationPath | Out-Null
& "$PSScriptRoot/build.ps1" -NxRoot $NxRoot -OutputDirectory $plugin -Copilot:$Copilot
if ($Copilot) {
    Set-Content -LiteralPath "$plugin/assistant/python.txt" -Value $pythonExe -Encoding utf8NoBOM
}
if (!(Test-Path -LiteralPath $workspacePath)) {
    New-Item -ItemType Directory -Path $workspacePath | Out-Null
}
$settings = @{ workspace = $workspacePath; state_dir = $state }
$settings | ConvertTo-Json | Set-Content -LiteralPath "$plugin/gui-bridge.json" -Encoding utf8NoBOM
$environment = @{ NX_MCP_WORKSPACE = $workspacePath; NX_MCP_STATE_DIR = $state }
if ($Inspection) { $environment.NX_MCP_ENABLE_INSPECTION = '1' }
if ($Mechanical) { $environment.NX_MCP_ENABLE_MECHANICAL = '1' }
$sidecar = @{ command = $pythonExe; args = @('-I','-m','nx_mcp.server'); env = $environment }
@{ mcpServers = @{ nx = $sidecar } } | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath "$destinationPath/mcp-client.example.json" -Encoding utf8NoBOM
$summary | ConvertTo-Json | Set-Content -LiteralPath "$destinationPath/runtime.json" -Encoding utf8NoBOM
$launch = @'
$ErrorActionPreference = 'Stop'
$config = Get-Content -Raw -LiteralPath "$PSScriptRoot/mcp-client.example.json" | ConvertFrom-Json
$env:NX_MCP_WORKSPACE = $config.mcpServers.nx.env.NX_MCP_WORKSPACE
$env:NX_MCP_STATE_DIR = $config.mcpServers.nx.env.NX_MCP_STATE_DIR
$env:NX_MCP_ENABLE_MECHANICAL = $config.mcpServers.nx.env.NX_MCP_ENABLE_MECHANICAL
$env:NX_MCP_BRIDGE_STOP_FILE = $null
Start-Process -FilePath (Get-Content -LiteralPath "$PSScriptRoot/nx-path.txt" -Raw).Trim()
'@
Set-Content -LiteralPath "$destinationPath/nx-path.txt" -Value $nx.FullName -Encoding utf8NoBOM
Set-Content -LiteralPath "$destinationPath/start-nx.ps1" -Value $launch -Encoding utf8NoBOM
Write-Output "Start a fresh NX session with $destinationPath/start-nx.ps1"
Write-Output "Load $plugin/NxMcpGuiBridge.dll with Ctrl+U. Existing MCP client settings were left unchanged."
