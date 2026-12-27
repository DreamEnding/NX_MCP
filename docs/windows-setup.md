# Windows setup and rollback

Use PowerShell 7 on a Windows workstation with a licensed Siemens NX install,
its managed NXOpen assemblies, the in-box .NET Framework compiler and
Python 3.10+. The setup script builds from this checkout. Install the matching
Python package in a dedicated environment. Run the following from the repo root.

```powershell
$env:HTTP_PROXY = $env:HTTPS_PROXY = "http://127.0.0.1:7897"
$env:NO_PROXY = "localhost,127.0.0.1"
$homeDir = Join-Path $HOME 'NX-MCP'
$version = Join-Path $homeDir 'candidate-01'
python -m venv "$version/env"
$python = "$version/env/Scripts/python.exe"
& $python -m pip install .
& $python -m pip check
$options = @{
    NxRoot = 'D:\Siemens'
    Python = $python
    Destination = "$version/install"
    Workspace = "$homeDir/parts"
    Inspection = $true
    Mechanical = $true
    Copilot = $true
}
./nx_gui_bridge/setup.ps1 @options -CheckOnly
./nx_gui_bridge/setup.ps1 @options
```

Use your installed NX root. Set `Copilot` to false for external MCP only.
Omit both optional tool flags for the default surface. Keep the version
directory private. Setup refuses an existing installation directory or one
overlapping the CAD workspace. It does not modify NX startup folders,
client configurations, or persistent environment variables.

Run `start-nx.ps1` in the generated install directory, then press Ctrl+U
and select `plugin/NxMcpGuiBridge.dll`. Import the generated
`mcp-client.example.json` entry using your MCP client's settings, preserving
any existing servers. Verify `nx_status` reports `csharp_gui` and confirm
units after opening a disposable part. Model access is optional. Use manual
entry to avoid any provider request. See [GUI instructions](gui-bridge.md).

For upgrades choose a fresh version directory, stop the old bridge and
exit NX before loading the new one. To roll back, launch the previous
version and restore its client entry. For removal, delete any saved model
credential explicitly from the panel if desired, exit NX and the client,
remove only the matching client entry and the dedicated version directory.
Keep the separate CAD workspace. Do not share the install folder, local
configuration, private state or CAD files. The generated `runtime.json`
contains only version numbers and capability flags for diagnosis.

The developer workstation passed preflight, both DLL builds, matching
workspace/state configuration and overwrite refusal on NX 2506.4021.
Clean-machine installation, NX2206 runtime and full uninstall remain open.

The 2026-12-26 development wheel installed into a fresh Python 3.12 environment
with MCP 2.4.1. Dependency checks passed. Launching stdio with the generated
configuration exposed 16 default tools and 27 with inspection and mechanical
features. A Windows credential round trip used a random synthetic entry,
deleted it and verified removal. The opt-in test runs with
`NX_MCP_TEST_CREDENTIALS=1` and `python -m pytest tests/test_model_credential.py`.
No provider or user credential is needed.

On 2026-12-27, a new wheel including the sketch frame and part identity
fixes passed a fresh installation and dependency check. The local development
build is under `build/candidate-20261227-190811/`. Use `verified-install/`
for the current Copilot DLL and generated client settings, and `wheel/` for
the Python package. Generated paths refer to this workstation. Re-run setup
on another machine instead of copying the environment.
