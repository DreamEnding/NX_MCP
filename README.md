<p align="center">
  <img src="docs/assets/readme-hero.svg" width="1200" alt="NX MCP — Local CAD automation for Siemens NX" />
</p>

<p align="center"><strong>Connect MCP clients to Siemens NX for local CAD automation.</strong></p>

<p align="center">
  <a href="https://github.com/DreamEnding/NX_MCP/actions/workflows/ci.yml"><img src="https://github.com/DreamEnding/NX_MCP/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="pyproject.toml"><img src="https://img.shields.io/badge/Python-3.10%2B-3776AB?logo=python&amp;logoColor=white" alt="Python 3.10+" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-14B8A6" alt="MIT license" /></a>
  <a href="https://github.com/DreamEnding/NX_MCP/stargazers"><img src="https://img.shields.io/github/stars/DreamEnding/NX_MCP?style=flat&amp;color=38BDF8" alt="GitHub stars" /></a>
</p>

<p align="center"><strong>English</strong> · <a href="README.zh-CN.md">简体中文</a></p>

<p align="center"><a href="#quick-start">Quick start</a> · <a href="#nx-mcp-copilot">Set up Copilot</a> · <a href="#tools">Tools</a> · <a href="#example-workflow">Example workflow</a> · <a href="#documentation">Documentation</a></p>

NX MCP provides **16 MCP tools** to create parts, sketch profiles, extrude solids
and export STEP files from your MCP client.

## Copilot preview

The optional [NX MCP Copilot panel](#nx-mcp-copilot) runs inside NX. Its manual
plate form works without a model API.

| Preview a plate | Inspect a solid and review calls |
| :--- | :--- |
| [![Plate dimensions, corner holes and expected volume](docs/assets/copilot-plate-en.png)](docs/assets/copilot-plate-en.png) | [![WCS extents, solid volume and recent MCP calls](docs/assets/copilot-history-en.png)](docs/assets/copilot-history-en.png) |
| Enter dimensions and hole diameter, then check hole locations and expected volume before creating the plate. | Select a solid to measure its dimensions and volume. Review the status and duration of each MCP call. |

These screenshots show the actual WinForms panel with separate sample parts and
simulated session data. Click either image for the full-size view.

> [!IMPORTANT]
>
> **Development preview — `0.2.0.dev0`.** Historical validation covers Python
> batch mode on NX2506 and the C# GUI bridge on NX2206. Release acceptance for
> the same clean candidate on both environments is still pending.
> See [capabilities and validation](#capabilities-and-validation).

## How it works

```mermaid
flowchart LR
    Client["MCP client"] -->|stdio| Sidecar["Python sidecar"]
    Sidecar -->|"Authenticated loopback JSON-RPC"| Bridge["NX bridge: Python or C#"]
    Bridge -->|"NXOpen on the main thread"| NX["Siemens NX"]
```

The sidecar handles tool schemas, input validation and MCP responses. The bridge
owns the NX session, object references, undo marks and model operations. The
sidecar can start without NX; CAD calls require a running bridge.

| Bridge | Use case | Documented runtime |
| --- | --- | --- |
| **C# GUI** | Model in an open NX window; the UI remains available between calls | NX2206 |
| **Python batch** | Run an explicitly enabled, blocking journal loop | NX2506 |

Both bridges expose the same default tool contract. Use **one bridge per state
directory**. See [architecture](docs/architecture.md) for the protocol and
[GUI bridge setup](docs/gui-bridge.md) for scheduling and deployment details.

## Quick start

The [Windows setup helper](docs/windows-setup.md) checks NX and Python,
builds an isolated GUI add-in and writes a client configuration example
without overwriting existing settings.

### 1. Install the sidecar

You need **Windows**, a local native **Siemens NX** installation, **Python 3.10+**,
**PowerShell 7**, Git and an MCP client that supports stdio servers. Use a
disposable workspace for your first run.

```powershell
git clone https://github.com/DreamEnding/NX_MCP.git
Set-Location NX_MCP
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -e .
New-Item -ItemType Directory -Force 'C:\NX_MCP_WORKSPACE' | Out-Null
```

Run the following commands from the repository root. Replace the sample NX,
checkout and user paths with your own. If your network requires a proxy,
configure it before cloning or installing packages.

### 2. Start one NX bridge

<details>
<summary><strong>Option A — Interactive C# bridge</strong></summary>

Build against your installed NX assemblies:

```powershell
.\nx_gui_bridge\build.ps1 -NxRoot 'C:\Program Files\Siemens\NX2206'
```

Create `nx_gui_bridge/build/gui-bridge.json` next to the generated DLL:

```json
{
  "workspace": "C:\\NX_MCP_WORKSPACE",
  "state_dir": "C:\\Users\\<you>\\.nx-mcp"
}
```

In NX, choose **File → Execute → NX Open** (`Ctrl+U`) and load
`nx_gui_bridge/build/NxMcpGuiBridge.dll`. Running it again stops the bridge.
Environment variables override the JSON configuration.

Loading an unsigned DLL requires an NX Open .NET author license
(`dotnet_author`); otherwise sign it with NX's `SignDotNet.exe`.
See the [GUI bridge guide](docs/gui-bridge.md) for signing, startup loading and
client AppData isolation.

</details>

<details>
<summary><strong>Option B — Python batch bridge</strong></summary>

In a dedicated PowerShell terminal, set the bridge environment and run the
bundled journal through NX's journal runner:

```powershell
$env:NX_MCP_WORKSPACE = 'C:\NX_MCP_WORKSPACE'
$env:NX_MCP_STATE_DIR = Join-Path $env:USERPROFILE '.nx-mcp'
$env:NX_MCP_ALLOW_UNVERIFIED_PYTHON_BRIDGE = '1'
$env:NX_MCP_BRIDGE_STOP_FILE = Join-Path $env:NX_MCP_WORKSPACE "bridge-$([guid]::NewGuid()).stop"
Write-Output "Stop the bridge by creating: $env:NX_MCP_BRIDGE_STOP_FILE"
& 'C:\Program Files\Siemens\NX2506\NXBIN\run_journal.exe' (Join-Path (Get-Location) 'examples/start_nx_bridge.py')
```

This command keeps running while the bridge pumps requests. To stop it, create
the printed stop-file path from another terminal using `New-Item -ItemType File`.
The journal loads this checkout's `src/` automatically; the default Python bridge
needs no MCP or Pydantic installation inside NX. This runner is batch-only.

</details>

### 3. Configure your MCP client

Use the virtual environment's **absolute Python path**. The workspace and state
directory must match the bridge configuration, including the real username in
place of `<you>`.

```json
{
  "mcpServers": {
    "nx-mcp": {
      "command": "C:\\src\\NX_MCP\\.venv\\Scripts\\python.exe",
      "args": ["-m", "nx_mcp.server"],
      "env": {
        "NX_MCP_WORKSPACE": "C:\\NX_MCP_WORKSPACE",
        "NX_MCP_STATE_DIR": "C:\\Users\\<you>\\.nx-mcp"
      }
    }
  }
}
```

Reload the client and call `nx_status`. A connected bridge returns
`connected: true`, its NX version and `bridge_implementation` (`python_batch`
or `csharp_gui`). With no work part, `active_part` and `units` are `null`.

If you receive `NX_BRIDGE_UNAVAILABLE`, check that the bridge is running and
that both processes use the same absolute `NX_MCP_STATE_DIR`.

## Tools

The default `tools/list` contains exactly **16 tools**:

| Area | Tools |
| --- | --- |
| Session | `nx_status` |
| Part files | `nx_create_part`, `nx_open_part`, `nx_save_part`, `nx_close_part` |
| Export | `nx_export_step` |
| Inspection | `nx_list_sketches`, `nx_list_bodies`, `nx_list_features` |
| Sketches | `nx_create_sketch`, `nx_sketch_line`, `nx_sketch_rectangle`, `nx_finish_sketch` |
| Modeling | `nx_extrude` |
| Recovery and view | `nx_undo`, `nx_fit_view` |

Tools publish typed inputs, structured results and MCP operation hints. Geometry
inputs use the work part's **native units**, reported by `nx_status.units` as
`mm` or `inch`. If units are missing or `null`, confirm them before modeling.

The 34 legacy tools are hidden and unverified. Their opt-in settings are
explained in the [0.1 migration guide](docs/migration-0.2.md); the C# bridge does
not support them. STEP-to-USD conversion is a [separate validation example](docs/usd-validation.md),
not an MCP tool.

With an updated bridge, set `NX_MCP_ENABLE_INSPECTION=1` on the sidecar and
restart it to try [three read-only measurement tools](docs/inspection-contract.md).
Use IDs from `nx_list_bodies` for absolute bounds, volume and minimum separation.
The default tool list stays unchanged.

Set `NX_MCP_ENABLE_MECHANICAL=1` before launching both NX and the sidecar
to add [eight mechanical tools](docs/mechanical.md). With inspection also
enabled and legacy tools disabled, the client discovers 27 tools.

## NX MCP Copilot

This preview adds a floating, bilingual window to interactive NX.
It keeps the default 16 MCP tools unchanged. The window shows recent calls,
work-part statistics and selections. Measure one solid's WCS extents and
volume, or select two solids to check their minimum distance.

The panel starts in Chinese. Click **English** at the top right to switch, or
**中文** to switch back. Copilot remembers your choice. Confirming reopens
the panel and clears its inputs, chat, model settings and **Undo plate** button.
The NX model stays unchanged.

1. In PowerShell 7, build the optional variant with your NX installation root:

   ```powershell
   .\nx_gui_bridge\build.ps1 -NxRoot $env:UGII_BASE_DIR -Copilot
   ```

2. Use the workspace configuration from [Option A](#2-start-one-nx-bridge)
   beside `nx_gui_bridge/build/copilot/NxMcpGuiBridge.dll`. Load this DLL
   with **Ctrl+U** in a fresh NX session. Keep the generated `assistant/`
   directory alongside it for optional plate chat.
3. Open a blank standalone millimeter part in the workspace with the default
   WCS. Choose **Plate** and enter 120 × 80 × 10 mm. Enable **Corner through holes**
   for four Ø9 mm through holes with a 12 mm center-to-edge distance.
   Confirm to extrude the plate, create four independent NX hole features
   and verify the result. NX leaves the part unsaved.

See [optional mechanical tools](docs/mechanical.md) for selected-face drilling,
sketch circles, arcs and plain through holes.

Select **Link dimensions** before preview to use a constrained sketch with
circular profiles and editable plate dimensions. **Expressions** shows model
dependencies and offers a review copy of a saved standalone part. See
[linked plates](docs/gui-bridge.md#linked-plate-dimensions).

**Plate chat** sends your current message and draft dimensions to a provider
you configure. Review all values before confirming. See the [Copilot guide](docs/gui-bridge.md#optional-copilot-panel)
for provider setup, privacy, undo limits and measurement examples.

## Example workflow

Create a **20 × 10 × 12.5 mm** block in a new part. These are MCP tool calls,
not a Python script; pass each row's arguments through your client.
Use fresh output paths and confirm the intended work part before making changes.

| Step | Tool | Arguments or result to retain |
| --- | --- | --- |
| 1 | `nx_status` | Check the active part and connection |
| 2 | `nx_create_part` | `{"path":"demo/block.prt","units":"mm"}` |
| 3 | `nx_create_sketch` | `{"plane":"XY"}`; retain `object.id` as `sketch_id` |
| 4 | `nx_sketch_rectangle` | `{"sketch_id":"<id>","corner1":{"x":0,"y":0},"corner2":{"x":20,"y":10}}` |
| 5 | `nx_finish_sketch` | `{"sketch_id":"<id>"}` |
| 6 | `nx_extrude` | `{"sketch_id":"<id>","distance":12.5}` |
| 7 | `nx_list_bodies`, `nx_list_features` | Check the returned body and feature |
| 8 | `nx_save_part` | `{}` |
| 9 | `nx_export_step` | `{"path":"demo/block.stp"}` |

Replace `<id>` with the actual sketch ID from step 3. The example uses XY.
Sketch points use local coordinates. For a new XY, XZ or YZ sketch, local
`(u, v)` maps to absolute `(u, v, 0)`, `(u, 0, −v)` or `(0, u, v)`
respectively. [Plane acceptance](docs/real-nx-validation.md#principal-plane-checks)
checks placement and forward extrusion.
Object lists verify model structure, not exact dimensional measurements.
The [NX modeling skill](skills/nx-modeling/SKILL.md) describes unit handling,
part ownership, verification and recovery for agents.

## Operational boundaries

- **Files:** pass paths relative to `NX_MCP_WORKSPACE`. Both processes validate
  file boundaries. Geometry commands operate on the current work part, so
  establish the target part before editing.
- **Save and close:** operate on the work part, not its whole assembly tree.
  An incomplete save returns an error, preserves undo history and prevents
  save-before-close from discarding the part.
- **Object IDs** refer to live objects in the current work part. Query fresh
  IDs after switching parts, undo, failed-mutation rollback or reopening a part.
  A reopened part gets a new `part_id` even when NX recycles its native tag.
- **Recovery:** never automatically replay a mutation whose
  `details.execution_state` is `unknown`. Inspect the model first. A rollback
  failure blocks writes until explicit recovery; see the [recovery contract](docs/architecture.md#object-and-operation-lifecycle).
- **Local access:** the bridge binds to `127.0.0.1` and authenticates requests.
  Keep the state directory private: `bridge.json` contains the session token.
  Remote exposure and Teamcenter-managed sessions are outside the current scope.

## Capabilities and validation

Default availability, automated tests and real-NX acceptance are separate claims.

| Area | Evidence and remaining boundary |
| --- | --- |
| Default modeling workflow | Development-tree NX2506 batch acceptance; clean release-candidate matrix pending |
| Interactive GUI bridge | Historical NX2206 acceptance; matching current-candidate acceptance pending |
| Optional Copilot panel | Development checks on NX 2506.4021 with a simulated model service. Live provider quality and release acceptance remain unverified. |
| Native units | Both development bridges verified metric and inch inspection after save and reopen on NX 2506.4021 |
| Mechanical preview | Both bridges passed 11 scenarios on NX 2506.4021. See [limits and results](docs/mechanical.md). |
| Failure and recovery paths | Local fault-injection tests; no blanket real-NX acceptance of every error branch |
| Legacy tools and USD conversion | Outside the default tool surface; separate validation requirements |

See [real-NX validation](docs/real-nx-validation.md), [M1 status](docs/m1-status.md),
[M2 status](docs/m2-status.md) and the [release checklist](RELEASE.md) for exact
builds, dates and acceptance criteria. A fake-NX test or successful C# build does
not certify native CAD behavior.

## Development

Use the repository virtual environment from PowerShell 7:

```powershell
.\.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
python -m pre_commit install --install-hooks
python -m pre_commit run --all-files
python -m mypy src/nx_mcp
python -m pytest -q -p no:cacheprovider -m "not real_nx" --cov=nx_mcp --cov-branch --cov-fail-under=78
```

Ordinary tests do not require NX. CI runs Python tests, coverage, packaging,
contract parity and isolated Windows C# harnesses. Real-NX acceptance runs
separately on a dedicated runner. See [contributing](CONTRIBUTING.md) before
adding tools or collecting release evidence.

## Documentation

| Guide | What it covers |
| --- | --- |
| [Architecture](docs/architecture.md) | Process boundaries, protocol, object lifecycle and recovery |
| [GUI bridge](docs/gui-bridge.md) | C# build, configuration, loading and NX2206 evidence |
| [Real-NX validation](docs/real-nx-validation.md) | Batch setup, acceptance commands and runtime evidence |
| [NX modeling skill](skills/nx-modeling/SKILL.md) | Agent workflow using the existing tools |
| [0.1 → 0.2 migration](docs/migration-0.2.md) | Tool and parameter changes |
| [MCP SDK v2 migration](docs/migration-mcp-sdk-2.md) | Official Python SDK dependencies and client compatibility |
| [STEP → USD validation](docs/usd-validation.md) | Independent conversion and geometry checks |
| [Inspection contract](docs/inspection-contract.md) | Native units, absolute bounds, volume, distance and tolerances |
| [Mechanical tools](docs/mechanical.md) | Optional tools, supported geometry and real-NX scenarios |
| [Development roadmap](Roadmap.md) | Milestones, validation evidence and release requirements |

[Changelog](CHANGELOG.md) · [Release checklist](RELEASE.md) · [Security policy](SECURITY.md) · [MIT license](LICENSE)

## Star History

If NX MCP helps your workflow, give it a star or share your feedback in an issue.

<p align="center">
  <a href="https://star-history.com/#DreamEnding/NX_MCP&amp;Date">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=DreamEnding/NX_MCP&amp;type=Date&amp;theme=dark" />
      <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=DreamEnding/NX_MCP&amp;type=Date" />
      <img width="800" alt="NX MCP GitHub star history" src="https://api.star-history.com/svg?repos=DreamEnding/NX_MCP&amp;type=Date" />
    </picture>
  </a>
</p>

[Explore the chart](https://star-history.com/#DreamEnding/NX_MCP&Date)
