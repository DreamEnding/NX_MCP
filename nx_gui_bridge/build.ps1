<#
.SYNOPSIS
Builds the NX MCP GUI bridge add-in (NxMcpGuiBridge.dll) against a local NX installation.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File nx_gui_bridge\build.ps1 -NxRoot 'C:\Program Files\Siemens\NX2206'
#>
param(
    [string]$NxRoot = $env:UGII_BASE_DIR,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'build'),
    [switch]$Copilot
)

$ErrorActionPreference = 'Stop'
if (-not $NxRoot) {
    throw 'Set UGII_BASE_DIR or pass -NxRoot, for example C:\Program Files\Siemens\NX2206.'
}
$managed = Join-Path $NxRoot 'NXBIN\managed'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
foreach ($required in @($compiler, (Join-Path $managed 'NXOpen.dll'))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required file not found: $required"
    }
}

if ($Copilot -and -not $PSBoundParameters.ContainsKey('OutputDirectory')) {
    $OutputDirectory = Join-Path $OutputDirectory 'copilot'
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$output = Join-Path $OutputDirectory 'NxMcpGuiBridge.dll'
$arguments = @('/nologo', '/target:library', '/optimize+', '/warn:4', "/out:$output")
foreach ($assembly in 'NXOpen.dll', 'NXOpen.UF.dll', 'NXOpenUI.dll', 'NXOpen.Utilities.dll') {
    $arguments += "/reference:$(Join-Path $managed $assembly)"
}
$arguments += '/reference:System.Windows.Forms.dll'
$arguments += (Join-Path $PSScriptRoot 'NxMcpGuiBridge.cs')
if ($Copilot) {
    $arguments += '/define:COPILOT', '/reference:System.Drawing.dll', '/codepage:65001'
    $arguments += (Join-Path $PSScriptRoot 'UiText.cs')
    $arguments += (Join-Path $PSScriptRoot 'CopilotPanel.cs')
    $arguments += (Join-Path $PSScriptRoot 'PanelMeasurement.cs')
    $arguments += (Join-Path $PSScriptRoot 'TargetCheck.cs')
    $arguments += (Join-Path $PSScriptRoot 'PlatePlan.cs')
    $arguments += (Join-Path $PSScriptRoot 'PlateWorkflow.cs')
    $arguments += (Join-Path $PSScriptRoot 'SelectedFace.cs')
    $arguments += (Join-Path $PSScriptRoot 'LinkedPlate.cs')
    $arguments += (Join-Path $PSScriptRoot 'PlateAssistant.cs')
    $arguments += (Join-Path $PSScriptRoot 'ModelCredential.cs')
    $arguments += (Join-Path $PSScriptRoot 'CallHistory.cs')
}

& $compiler @arguments
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}
if ($Copilot) {
    Copy-Item (Join-Path $PSScriptRoot 'nx_mcp_copilot.men') -Destination $OutputDirectory
    $assistant = Join-Path $OutputDirectory 'assistant'
    New-Item -ItemType Directory -Path $assistant -Force | Out-Null
    Copy-Item (Join-Path $PSScriptRoot '../src/nx_mcp/plate_assistant.py') -Destination $assistant
    $python = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($python) {
        Set-Content -LiteralPath (Join-Path $assistant 'python.txt') -Value $python.Source -Encoding UTF8
    }
}
Write-Output $output
