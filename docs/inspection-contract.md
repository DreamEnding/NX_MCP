# M2 inspection contract

Updated: 2026-12-26 (Asia/Shanghai).
Tracking: [Roadmap #10, M2](https://github.com/DreamEnding/NX_MCP/issues/10).

Measurements are available for opt-in development and validation. Set
`NX_MCP_ENABLE_INSPECTION=1` on the **sidecar** and restart it with an updated
bridge. The default 16 MCP tools and protocol v1 remain unchanged. The three
new read-only bridge commands are registered in both bridges. When legacy
experimental tools are also enabled, inspection takes precedence for these
three MCP names. Distinct wire methods prevent dispatch to the old name-based
handlers. Inspection alone does not enable legacy tools or journals.

## Status and units (implemented)

`nx_status` adds `units: "mm" | "inch" | null`. Read the active work part's
`BasePart.PartUnits` on every call. Unit display preferences, the display part
and a previous `nx_create_part` request do not determine this value.

- No work part: `active_part: null`, `units: null`.
- Older protocol-v1 bridge without the field: the sidecar returns `units: null`.
  A caller must confirm units before interpreting dimensions on an existing part.
- Unknown native unit: fail with `NX_UNSUPPORTED_UNITS`; never guess.
- NXOpen failures retain `NX_API_ERROR` and the native `nx_code` when available.

Sketch coordinates and extrusion distances already use these native length
units. This change reports them without converting existing inputs or changing
protocol v1. Count bodies, features and sketches through the existing list
tools; status does not introduce separate cached counts.

## Measurement units and coordinates

Return native part units explicitly in every result: lengths as `mm` or `inch`,
volumes as `mm^3` or `inch^3`. Do not silently convert to display units.
Numeric values must be finite; errors do not carry placeholder measurements.

Bounding-box coordinates use the work part's absolute Cartesian frame, named
`work_part_absolute`, independent of the current WCS or view orientation.
Distance is the scalar minimum separation between two bodies in that part.
Inspection is read-only: no temporary persistent geometry, undo mark or WCS
change. Both bridges must implement the same input and output contracts.

## Opt-in surface

| Tool | Input | Result |
| --- | --- | --- |
| `nx_get_bounding_box` | One `body_id` | Absolute-frame `min`, `max`, `dimensions` (each x/y/z), explicit length `units`, `coordinate_system`, `exact` |
| `nx_measure_volume` | One solid `body_id` | `volume`, explicit cubic `units` |
| `nx_measure_distance` | `body_id`, `other_body_id` | `distance`, explicit length `units` |

Use opaque IDs returned by `nx_list_bodies` or `nx_extrude`. Do not accept names,
native tags, part/feature IDs or inferred selections. Both distance bodies must
belong to the current work part. Measuring one body against itself yields zero.
Sheet bodies may have a bounding box and distance, but volume requires a solid.

The wire methods are `nx_inspect_box`, `nx_inspect_volume` and
`nx_inspect_distance`, respectively. The box uses six UF `AskExtreme` queries
per face along the absolute axes. This avoids changing the WCS or creating
a temporary coordinate system, which can dirty a saved part on NX 2506.
`exact` describes the geometry API. Floating-point tolerances still apply.
Volume uses UF `AskMassProps3d` at accuracy 0.999, converting cubic metres to
cubic millimetres for metric parts. Distance uses `GetMinimumDistance`.

## Errors

Reuse `NX_NO_WORK_PART`, `NX_OBJECT_NOT_FOUND`, `NX_OBJECT_STALE`,
`NX_OBJECT_TYPE_MISMATCH`, `NX_INVALID_ARGUMENT`, `NX_UNSUPPORTED_UNITS` and
`NX_API_ERROR`. Use `NX_NOT_SOLID` for volume requested on a sheet body.
Unknown/stale/cross-part IDs fail before NXOpen measurement; native failures
retain `nx_code`. Reads remain available during `NX_ROLLBACK_FAILED` recovery.

## Numeric acceptance

Create a metric `20 x 10` XY rectangle, extrude `12.5`, then verify through MCP:
one solid body; minimum `(0, 0, 0)`, maximum/dimensions `(20, 10, 12.5)`;
volume `2500 mm^3`. Negative extrusion direction must move the z minimum to
`-12.5`. Set a nondefault WCS and confirm absolute-frame results are unchanged.
Save, close and reopen before checking the same results again.

Canonical-test bounds: `1e-6 mm` absolute tolerance per bounding-box
coordinate and `1e-3 mm^3` absolute tolerance for volume. These are test bounds
for this fixture, not universal NX accuracy guarantees. Repeat with equivalent
inch geometry and scaled bounds. For distance, create two bodies separated by
a known gap; test self-distance, touching and separated bodies.

Export STEP and measure its B-rep in an independent Python environment, checking
file units, dimensions, solid count and volume. Mesh bounds alone do not prove
volume. Include wrong-kind/stale IDs, sheet-volume rejection and native errors.
Require both-bridge parity, local failure tests and real-NX numeric acceptance
before adding measurements to the default tool list.

## Run the opt-in checks

Use a fresh workspace and a dedicated bridge with no open work part, following
[real NX setup](real-nx-validation.md). Run from the repository root. With
inspection enabled, each rectangular `real_smoke` iteration verifies the sole
body ID, exact absolute bounds and volume before exporting. The CLI includes
`bounding_box` and `volume` in each run. Without the flag the original workflow
and result shape remain available. The negative test sends a real 13 mm
extrusion and requires a Z mismatch before export. The separate inspection
fixtures check saved solids, since smoke saves the model after undo.

```powershell
$env:NX_MCP_REAL_NX = "1"
$env:NX_MCP_ENABLE_INSPECTION = "1"
$env:NX_MCP_REAL_NX_RUN_PREFIX = "acceptance"
python -m pytest -p no:cacheprovider -q -s tests/test_real_nx.py -k "inspection or certified_workflow or wrong_height"
```

After the run, use a separate Python 3.12 environment with
`cadquery-ocp==7.9.3.1.1` to check the first export against the same targets.
Use a fresh report directory. The validator reads the STEP B-rep independently.

```powershell
python examples/validate_step_geometry.py --workspace $env:NX_MCP_WORKSPACE --input acceptance/run-01.stp --output-dir step-check
```

For a separate C# executor check, close NX and use a fresh PowerShell 7
session. The batch journal loads the compiled DLL directly. It exercises a
translated, rotated WCS and compares the saved part's modified flag and the
complete undo mark list before and after measurement. On NX 2506 the
`NewestVisibleUndoMark` property can start returning an existing mark after
a mass query even though all mark IDs and visibilities remain identical.
This check does not exercise interactive dispatch or the GUI transport.

```powershell
$ErrorActionPreference = 'Stop'
$env:NX_MCP_WORKSPACE = Join-Path $env:TEMP "nx-inspect-$([guid]::NewGuid())"
./nx_gui_bridge/build.ps1 -NxRoot $env:UGII_BASE_DIR -OutputDirectory $env:NX_MCP_WORKSPACE
& "$env:UGII_BASE_DIR/NXBIN/run_journal.exe" (Resolve-Path tests/inspection_journal.vb).Path
$results = Get-Content "$env:NX_MCP_WORKSPACE/result.txt"
$results
if ($results[-1] -ne 'PASS') { throw 'Inspection acceptance failed' }
```
