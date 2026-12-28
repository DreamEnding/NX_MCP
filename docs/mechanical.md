# Optional mechanical tools

Use an updated bridge with an updated sidecar. Set
`NX_MCP_ENABLE_MECHANICAL=1` in **both processes before launch**. Restart
both when changing the setting. Default tools and protocol v1 are unchanged.
Enable `NX_MCP_ENABLE_INSPECTION=1` on the sidecar to measure results.
Leave legacy tools disabled for this workflow.
The mechanical flag adds eight MCP tools. The default 16 plus inspection and
mechanical tools total 27. Use dedicated disposable parts during evaluation.

| MCP tool | Parameters and limits |
| --- | --- |
| `nx_sketch_circle` | Active sketch ID, local `center` with x and y, positive `radius` in native units |
| `nx_sketch_arc` | Same inputs plus `start_deg` and `end_deg`, measured counterclockwise from sketch +X. Require 0 ≤ start < end ≤ 360. |
| `nx_through_hole` | Current `body_id`, absolute XY `center` and positive `diameter` in mm. Only for an axis-aligned rectangular plate in a standalone mm work part inside the workspace. |
| `nx_finish_edge` | A plain axis-aligned mm block, its `body_id`, a vertical edge's absolute XY `corner`, `kind` of `fillet` or `chamfer` and positive `size` in mm. Radius or symmetric offset must be smaller than both XY spans. |
| `nx_grid_holes` | Same plate and diameter rules. Supply `body_id`, the first absolute XY `origin`, `columns`, `rows`, `pitch_x` and `pitch_y`. Use one row or column for a line. |
| `nx_ring_holes` | Same plate and diameter rules. Supply `body_id`, absolute XY `center`, `pitch_radius` and `count`. Starts at +X and advances counterclockwise. |
| `nx_revolve_solid` | Finished closed profile `sketch_id` and `axis` of `x` or `y`. Creates one new solid by a 360° revolution around the sketch-local axis through its origin. |
| `nx_combine_solids` | Explicit target `body_id` and distinct tool `other_body_id` on a standalone mm part. Select `unite`, `subtract` or `intersect`. The tool is consumed. One solid must result. Refresh IDs after success. |

Both sketch tools use the `nx_add_arc` wire command, separate from the legacy
arc handler. The new MCP name takes precedence when both modes are enabled.
For dimensions, the bridge checks native units before creating a modeling
undo mark. Finishing an existing sketch remains possible.

The drill uses the unique upper and lower horizontal faces and cuts along
absolute −Z. It rejects ambiguous planes, boundary contact and intersection
with existing vertical holes. It verifies the native feature, axis, center,
diameter, depth and change in volume. Checks use 1e-6 mm for lengths and
1e-3 mm³ for volume. On Windows NX 2506 the Python wrapper lacks the .NET
`CreateSimpleHole` method. The Python bridge calls the corresponding
`UF_MODL_create_simple_hole` entry in the installed NX `NXBIN/libufun.dll`.
The tool does not accept library paths, formulas, thread specifications or
native tags. Each successful call has its own undo step. Requery IDs after
rollback or undo. For manual selection see [Drill a selected top face](gui-bridge.md#drill-a-selected-top-face).

By default groups contain 2–16 independent native holes under one undo mark. A failure rolls back the group.
For example, use origin (−48, −28), two columns, two rows, pitches 96 and
56, and diameter 9 for the four-hole fixture. Check its volume after creation.

## Reproduce on a dedicated runner

Follow [real-NX setup](real-nx-validation.md) with the flags above, a fresh
workspace and no work part. Set `NX_MCP_EXPECTED_BRIDGE` to `python_batch`
or `csharp_gui` to match the runner. Run from the repository root.

```powershell
$env:NX_MCP_REAL_NX = "1"
python -m pytest -q -p no:cacheprovider tests/test_mechanical.py -m real_nx
```

The first three tests extrude a full circle and two semicircles to 250π mm³ each,
then drill four independent Ø9 holes at (±48, ±28) in a 120 × 80 × 10 mm
plate. A duplicate and an edge-crossing hole must fail. The remaining solid
must measure 96000 − 810π mm³. On 2026-12-26, NX 2506.4021 passed all three
cases on each development bridge at dirty base `618da9b`. Local reports are
`build/gui-mech-20261226-160857/gui.xml` and `build/p4-20261226-161102/batch.xml`.

NX 2506.4021 also passed the expanded seven-case suite on both bridges.
Tests rejected oversized edge treatments and nonexistent corners, measured
the volume removed by a 5 mm round and chamfer, rejected a second hole
outside the plate after a valid first cut and verified one-step group undo.
See `build/p4-20261226-162522/batch.xml` and `build/gui-mech-20261226-162723/gui.xml`.

The ten-case run adds revolved coaxial cylinders of radii 10 and 5 mm
over X intervals [0, 30] and [20, 50] mm. Union, difference and intersection
produced 3500π, 2750π and 250π mm³ respectively. Undo restored two bodies.
NX 2506.4021 passed all ten via the C# GUI in 97.52 s and Python batch in
42.15 s. Reports are `build/gui-mech-20261226-163606/gui.xml` and
`build/p4-20261226-163916/batch.xml`. The axis uses a modeling point and
direction. The initial point/vector overload failed during commit on this build.

### Scenario report

The eleventh scenario makes a bracket from a rounded 120 × 80 × 10 mm
base, two Ø9 holes and a 120 × 10 × 50 mm upright overlapping the base by
10 mm. It checks one solid, 120 × 80 × 50 mm overall dimensions and volume
`144000 − 250(1 − π/4) − 405π` mm³. Each test starts without a work part
and closes only its own part. No scenario automatically retries a mutation.

Add `--junitxml=mechanical.xml` to the dedicated test command above, using
a fresh path. Summarize the complete run with the installed NX build:

```powershell
python examples/summarize_scenarios.py mechanical.xml --nx-build 2506.4021 --output summary.json
```

The summary requires exactly one case per profile and excludes logs. First
pass means the single attempt in this run, excluding earlier development
iterations. The tool reports the sum of case times. Model calls, model costs
and automatic retries are zero for this deterministic suite. Human takeover,
correction rates and model false positives require a separate agent evaluation.

On 2026-12-26 NX 2506.4021 passed 11/11 scenarios on both bridges at dirty
base `618da9b`. Local records are `build/p7-20261226-212312/batch.xml`
(40.46 s) and `build/gui-suite-20261226-212556/gui.xml` (166.76 s), each with
an adjacent `summary.json`. Neither run called a model.

### GUI panel driver

For the separate GUI test, close NX and use PowerShell 7.4+ on an idle
workstation. Run `./tests/run_copilot_gui.ps1 -NxRoot $env:UGII_BASE_DIR`.
The script builds a temporary startup DLL and loads the Copilot assembly
in the same application domain. Never install the test DLL into a normal
startup directory. It creates and closes disposable parts, simulates a
user feature via NXOpen and changes the real NX selection list. It does
not simulate mouse clicks or test layout, DPI or keyboard focus.
Window reopen, normal undo, refusal after saving or adding a user feature,
stale selection rejection and selected-face drilling passed on NX 2506.4021
in `build/gui-panel-d3591eee-e979-446a-8e43-37d3445286c0/gui-check.txt`.
The six batch undo cases passed in `build/p4-20261226-160207/result.txt`.

## Experimental associative arrays

Grid and ring tools default to independent holes. For a dedicated experimental
run enable `NX_MCP_ENABLE_PATTERNS=1` on both processes alongside mechanical
mode, and request `associative=true`. Use a plain plate with the default WCS.
The two returned objects identify the seed and native instance set. Geometry
checks cover volume loss and the position, axis, diameter and depth of each
cut. If the Python instance-set wrappers are unavailable, the Windows bridge
uses the matching UF functions in NXBIN/libufun.dll. Missing native APIs
or failed checks abort the group without falling
back to independent cuts. Repeat the mechanical suite with this flag in a
fresh workspace. Inspect the feature tree and change the seed diameter to
check propagation. The NX 2506.4021 Python runtime lacks both instance-set wrappers. Keep this option off during release acceptance.
