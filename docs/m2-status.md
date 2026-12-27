# M2 development status

Updated: 2026-12-27 (Asia/Shanghai).
Tracking: [Roadmap #10, M2](https://github.com/DreamEnding/NX_MCP/issues/10).

Both bridges now implement opt-in bounds, volume and distance queries. Set
`NX_MCP_ENABLE_INSPECTION=1` on the sidecar with an updated bridge to expose
19 MCP tools. The default remains 16 tools, protocol v1 and version
`0.2.0.dev0`. M1 still requires matching clean-candidate evidence.

## 2026-12-27 · Principal planes and combined regression

NX 2506.4021, uncommitted tree based on `618da9b`. The original Python
bridge failed all four XZ/YZ cases. Their volumes were correct but both
off-origin profiles landed on XY. The bridges now set and verify the sketch
frame. [Principal plane checks](real-nx-validation.md#principal-plane-checks)
define the local axes and tolerances. Repeated manual closes in the separate
plate journal exposed reused NX tags. The bridges now identify part instances
independently of their tags. The following results include that change.

| Bridge | Combined real-NX suite | Local evidence directory |
| --- | --- | --- |
| Python batch | 25 passed in 49.80 s | `build/parts-suite-20261227-124003/` |
| C# GUI | 25 passed in 342.53 s | `build/parts-suite-20261227-190549/` |

Both runs used `tests/test_real_nx.py tests/test_mechanical.py -m real_nx`
with inspection and mechanical tools enabled. Each included 20 iterations
of the standard block, the wrong-height check, all six plane cases and
11 mechanical scenarios. See `acceptance.xml` and `acceptance.log`.
Independent OCP checks on each run's first STEP file returned one solid,
20 × 10 × 12.5 mm and 2499.9999999999995 mm³ (`step-check/report.json`).
Local regression passed 584 tests, skipped 27 isolated runtime cases and
deselected 27 real-NX cases. Coverage with branches was 80.30%. Mypy
checked 18 files. All 27 skipped tests passed separately in their dedicated
environments (14 OCP and 13 USD). Both STEP exports also passed two independent
conversions each with `usd-convert-cad` 0.2.0. Each stage had one mesh, Z up,
resolved dependencies and 0.020 × 0.010 × 0.0125 m extents. See
`usd-check-a/report.json` and `usd-check-b/report.json` in both directories.
The [GUI panel](gui-bridge.md#december-2026-development-checks) and
[restart](m1-status.md#development-restart-checks) have separate tests.

## 2026-12-26 · Numeric smoke on both bridges

NX 2506.4021 ran the uncommitted tree based on `618da9b`. Both bridges
verified one matching body, exact absolute bounds of (0, 0, 0) to
(20, 10, 12.5) mm and 2500 mm³ before export. The negative case sent
a 13 mm extrusion through MCP, caught the Z mismatch before export and
confirmed cleanup. Both ran the metric and reverse inch inspection fixtures.

| Bridge | Scope | Local evidence |
| --- | --- | --- |
| Python batch | 8 tests passed in 55.19 s including 20 smoke iterations | `build/step-metrology-20261226-150353/acceptance.xml`, adjacent probe and evidence JSON |
| C# GUI | 4 selected tests passed in 76.56 s including 2 smoke iterations through the startup DLL in a dedicated GUI session | `build/gui-numeric-20261226-150844/gui.xml` |

After batch NX exited, two isolated OCP 7.9.3.1.1 runs on the same
`acceptance/run-01.stp` measured one millimetre solid with matching bounds
and 2499.9999999999995 mm³. See `step-check-a/report.json` and
`step-check-b/report.json` in the batch directory. The
[inspection contract](inspection-contract.md#run-the-opt-in-checks) has rerun steps.

Local regression passed 553 tests with 27 skips, 10 real-NX tests deselected
and 84.09% coverage including branches. Ruff and mypy passed.
The GUI run did not exercise manual edits or Copilot panel undo.

## 2026-12-25 · Inspection validation

These runs used the uncommitted development tree based on `618da9b`. Both
logs identify NX v2506 without a patch build. See the [inspection contract](inspection-contract.md)
for inputs, tolerances and rerun commands. The artifact paths below are local.

| Check | Result | Evidence |
| --- | --- | --- |
| Python batch through stdio MCP | 2 passed. A 20 × 10 × 12.5 mm solid measured 2500 mm³. The equivalent reverse extrusion measured 0.1525593602 inch³ with a negative Z minimum. Bounds and volume matched after save and reopen. Self and touching distances were zero. The separated pair measured 3 mm or its inch equivalent. | `build/p2-mcp-ad0e773e/test.log` |
| C# executor loaded by a batch journal | Metric and inch dimensions, volume and gap passed with a rotated and translated WCS. The saved part stayed unmodified. The journal checked WCS origin X, orientation Xy and all undo mark IDs and visibilities. | `build/p2-csharp-94c78678/result.txt` |
| Local regression and builds | 543 passed, 27 skipped, 9 real-NX tests deselected. Python coverage with branches reached 84.20%. Default and Copilot DLL builds, Ruff, mypy and diff checks passed. | `tests/test_inspection.py`, `tests/test_bridge_parity.py`, full non-real-NX suite |

The C# journal bypasses GUI dispatch and transport. A mass query changed the
value reported by `NewestVisibleUndoMark` after save, while the complete mark
list stayed identical. The executor checks absolute face extrema because a
temporary coordinate system marked saved parts as modified on this build.

## 2026-10-02 · Units and operation annotations

- `nx_status.units` reads native work-part units in both bridges: `mm`, `inch`,
  or `null` without a work part. Old-bridge omission stays compatible as `null`.
  Unrecognized units fail explicitly. Sketch/extrusion inputs retain native units.
- All certified tools publish `readOnlyHint` and `destructiveHint`. Status/list
  queries are read-only; save, close, STEP export and undo may be destructive.
- The canonical `nx-modeling` skill uses reported units, converts requested
  dimensions before modeling and asks when an old bridge cannot supply units.
- Hosted tests compare status result fields between Python and C#, in addition
  to the existing command/default/mutation/protocol parity checks.
- Real acceptance exercises metric and inch parts through MCP, including save,
  close and reopen. Cleanup closes only the test's confirmed work part.

### Local validation

New local regressions were run failing before implementation and passing after
the change. They cover units, no work part, a changed work part, unrecognized
units, older-bridge omission and all tools' annotations. MCP negotiation tests
check the serialized hint names in modern and legacy modes.

Interpreter: sidecar Python 3.12.7, MCP 2.2.0; Windows 11 build 26200.
Commands used `.venv/Scripts/python.exe` from the repository root.

| Check | Result |
| --- | --- |
| `python -m pytest -q -p no:cacheprovider -m "not real_nx" --cov=nx_mcp --cov-branch --cov-fail-under=78` | 440 passed, 13 isolated-USD tests skipped, 7 real-NX tests deselected; 83.67% coverage with branch measurement |
| Final status-parity regression after placing it with the existing parity tests | 24 parity tests passed |
| Pre-commit, including new docs/Roadmap; Ruff checks/formatting; mypy; `git diff --check` | Passed; mypy checked 17 source files |
| `nx_gui_bridge/build.ps1 -NxRoot D:\Siemens -OutputDirectory build/m2-gui-bridge` | Complete DLL compiled against NX2506 assemblies |
| `python -m pip wheel . --no-deps -w build/m2-wheel`, isolated target install/imports | Built `0.2.0.dev0`; server/bridge imports and units schema passed |

C# compilation is not evidence of interactive GUI runtime behavior. No NX2206
or C# GUI runtime run was part of the October validation.

### Real Python batch evidence

- Date: 2026-10-02 (Asia/Shanghai).
- NX: `v2506`, installed `ugraf.exe` build `2506.4021`.
- Embedded Python: 3.12.9, 64-bit; bridge imports without MCP/Pydantic.
- Observed bridge: `python_batch`, protocol 1.
- Source: uncommitted development tree at base
  `8f5b123c70ef3300357e75bf4b5b00147b86c047`, `git_dirty: true`.
- Workspace: `build/m2-units-20261002-125906/`, with an isolated shared state
  directory and `NX_MCP_REAL_NX_RUN_PREFIX=m2-units`.

| Real result | Artifact |
| --- | --- |
| Metric/inch units through MCP, including save/close/reopen; 20 original block iterations, four-line profile/solid STEP and negative requests: 5 passed, 0 failures/errors/skips, 40.01 s | `acceptance.xml`; 20 fresh block STEP exports, separate line STEP and unit-test parts |
| Two independently owned NX processes, same client reconnects, token rotates and descriptor is removed: 1 passed, 0 failures/errors/skips, 100.88 s | `restart.xml` |
| Runtime build, Git state, bridge identity and run prefix agree across JSON and JUnit reports | `nx-runtime-probe.json`, `evidence.json` |

Commands, after the runtime probe and isolated bridge startup:

```powershell
.\.venv\Scripts\python.exe -m pytest -q -p no:cacheprovider -m real_nx tests/test_real_nx.py --junitxml=build/m2-units-20261002-125906/acceptance.xml
.\.venv\Scripts\python.exe -m nx_mcp.evidence --probe build/m2-units-20261002-125906/nx-runtime-probe.json --output build/m2-units-20261002-125906/evidence.json --bridge python_batch
# Stop the owned bridge before the independent process restart test.
.\.venv\Scripts\python.exe -m pytest -q -p no:cacheprovider -m real_nx tests/test_real_nx_restart.py::test_real_nx_client_reconnects_after_restart --junitxml=build/m2-units-20261002-125906/restart.xml
```

Setup follows [real-NX validation](real-nx-validation.md). The initial attempt
in `build/m2-units-20261002-125355/` exceeded a two-minute cold-start deadline
before running acceptance; its owned bridge subsequently exited cleanly.
The successful isolated rerun allowed five minutes for startup in the local
driver. The existing restart test retained its 120-second deadlines. Neither
attempt changed the product's timeout configuration.

Share only the evidence/probe JSON and JUnit reports; generated CAD and native
logs remain local. These results validate this Python development tree, not
the clean base commit or a release tag. M1's release matrix remains pending.

## Remaining

- Complete public design review before enabling inspection by default.
- Collect clean-candidate evidence including NX2206 GUI. See the
  [modeling skill](../skills/nx-modeling/SKILL.md), [GUI session skill](../skills/nx-gui-session/SKILL.md)
  and [NX2206 notes](compat/nx2206.md) for current operating guidance.
