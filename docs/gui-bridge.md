# Interactive NX GUI bridge

`nx_gui_bridge/` contains an NX Open .NET add-in that serves bridge protocol v1
from an interactive NX session. NX stays usable and the model updates on screen
while MCP tools run. The 16 default MCP tools, descriptor file and JSON-RPC
envelope remain unchanged. Both DLL builds support the three
[opt-in measurement tools](inspection-contract.md) independently of the panel.

## Why a C# add-in

The bundled Python runner pumps requests in a blocking journal loop, so it is
batch-only. A non-blocking Python scheduler is not possible on NX2206: NX runs
Python startup scripts in a sub-interpreter (interpreter ID 1), and its UI
thread holds the GIL while idle. A ctypes Win32 timer callback deadlocked that
thread on its first tick. Every responsiveness probe over 20 s reported the
window as hung, no tick ran, and a Python daemon thread made no progress. This
is the case [architecture](architecture.md) reserves for a minimal C# plugin.

## How it works

- A background .NET thread owns the loopback listener: `127.0.0.1`, a random
  port, a 256-bit token, a 1 MiB limit per message and a 5 s receive deadline.
  Requests are handled one at a time, as in `nx_mcp.bridge`.
- Each call is handed to NX's UI thread through a hidden WinForms control. It
  starts only after `UF_UI_lock_ug_access(UF_UI_FROM_CUSTOM)` returns
  `UF_UI_LOCK_SET`, and the lock is released after the call.
- While a dialog or command owns NX, the call retries every 250 ms. After 60 s
  it fails with `NX_MAIN_THREAD_UNAVAILABLE` (`not_started`, retryable).
- The executor implements 16 certified commands, three inspection queries
  and the [opt-in mechanical commands](mechanical.md):
  - undo marks, rollback, and stale or wrong-kind IDs;
  - workspace confinement on both sides of the process boundary;
  - the STEP export settings (`InputFile`, layers `1-256`, solids and surfaces),
    including the temporary directory whose file becomes the destination only
    after the translator wrote a non-empty STEP.

  Legacy and experimental commands are not available.
- The NX status bar shows `NX MCP: <command>` while a call runs.

## Build

The build uses the in-box .NET Framework 4.x `csc.exe`; no .NET SDK or
`.csproj` is needed. It references `NXOpen.dll`, `NXOpen.UF.dll`, `NXOpenUI.dll`
and `NXOpen.Utilities.dll` from the installed NX `NXBIN/managed` directory:

```powershell
powershell -ExecutionPolicy Bypass -File nx_gui_bridge\build.ps1 -NxRoot "C:\Program Files\Siemens\NX2206" -OutputDirectory "$env:LOCALAPPDATA\nx-mcp\gui-bridge"
```

NX loads an unsigned add-in only with an NX Open .NET author license
(`dotnet_author`). Otherwise, sign the DLL with NX's `SignDotNet.exe`. Build
to a local folder: NX locks the DLL while it is loaded.

## Optional Copilot panel

Build the NX-owned WinForms tool window with PowerShell 7:

```powershell
./nx_gui_bridge/build.ps1 -NxRoot $env:UGII_BASE_DIR -Copilot
```

The default output is `nx_gui_bridge/build/copilot/`. Configure the workspace
as described below. Use one build per NX session. For on-demand loading, run
the Copilot DLL with Ctrl+U. Dismiss the bridge message to see the window.
Running the DLL again stops the bridge. For automatic startup, place the DLL
and `nx_mcp_copilot.men` together in the custom directory's `startup` folder.
Use **Help > NX MCP Copilot** to reopen the window in that configuration.
Closing the window leaves the bridge running.

For **Plate chat**, keep the generated `assistant/` directory beside the
DLL. The optional build copies the standalone Python worker there and records
the build machine's Python path in `assistant/python.txt` when available.
On another machine, set `NX_MCP_COPILOT_PYTHON` to the absolute path of a
trusted Python 3.10+ interpreter before starting NX. This overrides the
path file. The manual form works without the worker.

The panel starts in Chinese. Click **English** at the top right to switch, or
**中文** to switch back. Confirming reopens the panel and clears its inputs,
chat, model settings and **Undo plate** button. The NX model stays unchanged.
The preference is saved in `%LOCALAPPDATA%\nx-mcp\copilot-language.txt`.
The instructions below use English labels.

The bilingual monitor shows the work part, native units, current NX
selection count and the object type for a single selection. These are
read-only UI details. Selection does not grant access to objects through MCP.
The model summary counts solid bodies, features and sketches in the work
part and displays the local time of the count. It refreshes on part changes
and after modeling calls. After manual NX edits, click **Refresh stats** to
recount. Large collections are not enumerated on every timer tick.

### Create a rectangular plate

**Plate** is an opt-in modeling workflow in the Copilot build. It writes
to the work part only after confirmation. It adds no remote MCP commands.

1. Open a disposable, standalone millimeter part inside the configured
   workspace. It must be the displayed work part with no bodies, sketches,
   active sketch or outstanding MCP undo marks. Align the WCS with the
   absolute frame.
2. Choose **Plate**, enter positive X length, Y width and Z thickness
   in mm using a decimal point, then choose **Preview plan**. This shows the
   part name, dimensions and expected volume. Editing any field requires
   another preview.
3. Choose **Create plate** to draw a rectangle centered on the XY origin,
   finish its sketch and extrude along +Z. The panel checks the sole solid's
   bounding-box minimum and extents within 0.000001 mm and volume within
   0.001 mm³. These are prototype checks for a rectangular solid. A failed
   operation or check triggers rollback. The workflow does not save the part.
4. **Undo plate** returns to the single NX undo mark before the sketch.
   This action is separate from the remote `nx_undo` history. Use it before
   other edits. Changing parts, modifying the model through the bridge or
   exporting STEP via MCP resets the panel's undo action. The workflow also
   checks the part's modified state, body identity, feature and curve tags,
   expression identities and equations, and latest visible NX undo mark.
   The three inspection queries preserve the panel's undo context.
   Adding, deleting or replacing a curve
   blocks undo even without a new visible mark. Before undo it requires the
   default WCS and rechecks position, dimensions, volume and any planned holes
   against the confirmed plan. Edits that preserve these checks and the undo
   mark can go undetected.
   After undo, the executor checks the original features, curves, expressions,
   body and sketch counts. An unverifiable undo blocks further writes.
   If undo is refused, inspect the NX history before proceeding.

For a 100 × 60 × 20 mm test, expect a minimum corner of (−50, −30, 0) mm,
volume 120000 mm³ and one solid. After undo, compare the body, feature and
sketch counts with the original part. A blank template may contain datum
features. By default the dimensions are creation inputs.

### Linked plate dimensions

Choose **Link dimensions** before preview on NX 2506. The sketch uses
driving dimensions with a centered rectangular outline and optional circular
inner profiles. Choose the default mode instead when separate native Hole
features are needed. The linked workflow checks the solver status and requires
zero remaining degrees of freedom. A build without the sketch origin API
cannot create this variant.

**Edit plate dimensions** applies only to the current verified, unsaved
linked plate. Only `nxp_length`, `nxp_width`, `nxp_thickness`, and, for
a drilled plate, `nxp_diameter` and `nxp_margin` can change. Review the
old and new values in mm. Hole mode cannot change during an edit. The
operation updates NX, recalculates constraints and checks the solid and
hole walls. A failed resize rolls back and rechecks the previous model.
**Undo plate** removes the entire plate including its edits. A changed
expression, a different active part or a saved model invalidates the action.

**Expressions** in the call history view shows a read-only snapshot of
features, direct parents, equations, numeric units and using features.
For the current plate it also lists the features added since the blank
baseline and the approved dimensions and measurements at creation and
after each verified resize. This session record is shown only while the
captured part instance, feature and curve identities and equations match.
It does not restore a previous session or re-enable an expired undo action.
Confirmation rechecks the preview snapshot before creating any geometry.
If a user adds an expression between preview and confirmation, review the
plan again. A new part with recycled NX tags cannot reuse the previous preview.

**Copy saved version for review** writes a new sibling `.prt` inside the
workspace after confirmation. It refuses assemblies, pending edits and
existing destinations. Open the copy separately to review it. The original
is never replaced. Copies remain until manually removed and survive NX Undo.
Use this for standalone parts only. External references are not packaged.

### Add four corner through holes

Check **Corner through holes** and enter **Diameter** (diameter) and **Center to edge** (distance
from each hole center to both adjacent edges). For diameter D and margin M,
require D < 2M and 2M + D < min(length, width). These checks prevent circles
from touching or overlapping each other or the outer profile.

For a 120 × 80 × 10 mm plate with Ø9 mm holes and 12 mm margin, the four
centers are (±48, ±28) mm and the expected volume is 96000 − 810π mm³.
The workflow extrudes the rectangular sketch and creates four independent
NX `SIMPLE HOLE` features. Each uses the current top and bottom faces.
It checks the cylindrical walls, axes, radii,
positions, through depth, overall bounds and volume before keeping the plate.
The sketch, extrusion and holes share one undo mark. Pattern features,
threaded, counterbored and blind holes are unsupported.

### Drill a selected top face

Set `NX_MCP_ENABLE_MECHANICAL=1` before starting NX with the Copilot DLL.
Select one horizontal top face on a standalone rectangular mm plate with
default WCS. Choose **Drill top** and check the part, normal and bounds.
Supply absolute X, Y and diameter in mm. Confirmation rechecks selection,
face identities, geometry and expressions. The panel refuses pending remote
undo steps. Use NX Undo for this individual edit. The separate plate undo
action expires. See [mechanical tools](mechanical.md) for MCP and validation.

### Check plate undo in batch NX

Run from the repository root in a fresh PowerShell 7 session with NX closed.
The journal calls the Copilot DLL's executor on six disposable drilled plates
and a separate linked plate.
It checks normal undo, save, a marked edit, an unmarked curve addition, a
curve addition after save and a new expression. Only the first case should undo the plate. This
exercises NXOpen directly. The linked case changes length from 120 to 160 mm,
checks the four centers at (±68, ±28), edits thickness manually to 11 mm and
requires the previous proposal to fail. It checks unsaved and conflicting copy
requests and opens a saved review copy to verify the 160 × 80 × 11 mm model.
See [GUI acceptance](mechanical.md) for separate interactive checks.

```powershell
$ErrorActionPreference = 'Stop'
$env:NX_MCP_WORKSPACE = Join-Path $env:TEMP "nx-plate-$([guid]::NewGuid())"
./nx_gui_bridge/build.ps1 -NxRoot $env:UGII_BASE_DIR -Copilot -OutputDirectory $env:NX_MCP_WORKSPACE
& "$env:UGII_BASE_DIR/NXBIN/run_journal.exe" (Resolve-Path tests/plate_undo_journal.vb).Path
$results = Get-Content "$env:NX_MCP_WORKSPACE/result.txt"
$results
if ($results[-1] -ne 'PASS') { throw 'Plate undo acceptance failed' }
```

### Draft a plate over several turns

1. In **Plate**, open **Plate chat**. Enter a trusted Chat Completions
   base URL including its API prefix (for example `http://127.0.0.1:8080/v1`),
   a model identifier and an optional API key. The worker appends
   `/chat/completions`. Remote endpoints require HTTPS. HTTP is limited to
   loopback. Redirects are refused.
2. **Test connection** sends a fixed 100 × 60 × 20 mm example and verifies the
   returned function arguments. The provider must support a named tool
   choice and nullable numeric fields. A provider may bill this request.
3. Choose **Open chat**, type “A plate 120 mm long and 75 mm wide” and click **Send**.
   The panel asks for missing dimensions. Reply “8 mm thick”, then try
   “Change only the width to 90 mm”. Each turn updates one draft. Fields returned as
   null keep their previous values. **New chat** clears the draft and local
   transcript. Use it before describing a different plate.
4. Choose **Complete** for an incomplete proposal or **Review plan** for a
   complete one. Check the part, dimensions, direction and expected
   volume. The example should be 120 × 90 × 8 mm and 86400 mm³.
   Only **Create plate** runs the modeling workflow. Editing the numeric
   form clears the chat draft and requires another preview. Models can
   miss unsupported requirements or infer incorrect dimensions.

For a four-hole draft, try “120 × 80 × 10 mm plate with Ø9 mm through holes at all four corners” followed
by “12 mm from each hole center to the edges”. Check the hole option and all five dimensions before
confirming. The model can request removal of the four holes from the draft.
This does not change an existing model.

Each turn sends the latest message, current draft dimensions, model ID,
fixed instructions and proposal schema. The local transcript, NX part,
selection, screenshots and bridge token stay out of the request. Prior
messages beyond the current dimensions are unavailable to the model.
Changing the model settings resets the draft. Avoid confidential design
text unless the selected provider is approved for it.

The worker runs outside NX and receives one request via standard input.
Each send shows the destination, model and message or fixed test description
plus any draft dimensions. Cancel to revise the request. Use **New chat**
to remove the local transcript and draft before entering a new request.

Keys are session-only by default. **Save key** explicitly stores or replaces a
Windows Credential Manager generic credential for the current account, keyed
by the exact trimmed service URL and model. Select **Use Windows credential**
to read it for a confirmed request. **Delete key** removes only that entry.
Changing the URL clears the typed key and deselects stored credentials.
Closing the panel discards in-memory settings. Saved credentials survive
closing or uninstalling the add-in. Delete them first if no longer required.
**Stop** cancels local processing
and ignores late results. It cannot recall a request already sent. Switching
work parts clears the dimensions and cancels an outstanding proposal.
After a failed request, return via **Manual entry** to use the manual form.

### Measure geometry in the window

Click **Measure** to read the current selection while NX is idle. The panel
uses NXOpen directly on the UI thread. It reports WCS extents. For absolute
coordinates, enable `NX_MCP_ENABLE_INSPECTION=1` on the sidecar and call
`nx_get_bounding_box` with a body ID from `nx_list_bodies`.

| Selection | Panel result |
| --- | --- |
| None | Measures the sole solid in the work part. With multiple solids, prompts for a selection. |
| One solid | X, Y and Z extents along the current WCS axes and volume in native part units. |
| Two solids | Minimum distance between the solids in native length units. |
| Other selection | Prompts for up to two solid bodies belonging to the work part. |

The window uses `AskBoundingBoxExact` with the current WCS and a temporary
`NewMassProperties` measurement with accuracy 0.999. Rotating the WCS can
change the displayed extents. They must not be interpreted as absolute-frame
coordinates. Results are snapshots. After manual edits or WCS changes,
click **Measure again**. The time on the button indicates the last measurement
attempt. Changing parts or selections, refreshing counts or running a
modeling command clears the previous result.

For a disposable metric test, extrude a 20 × 10 rectangle by 12.5 with
the default WCS. Expect 20 × 10 × 12.5 mm and 2500 mm³. A 2 × 1 × 0.5
inch block should read 1 inch³. Check that the body, feature and sketch
counts are unchanged and that undo still removes the extrusion. For a
distance test, extrude another matching block shifted by 25 mm along X.
Select both solids and expect 5 mm.

### Compare a measurement with design targets

After **Measure**, click **Check targets**. Enter a target and an absolute tolerance
for each dimension you want to check. The single-body view uses WCS X, Y, Z
and volume. The two-body view uses minimum distance. Each tolerance uses
the unit on its row, including cubic units for volume. Enter unsigned decimal
numbers with a period. Zero is allowed for distance and tolerance. Leave
both fields empty to skip a row. Incomplete or invalid rows never pass.

The panel compares the measurement snapshot with the targets as you type.
The signed deviation is measured value minus target. A row passes when its
absolute deviation is at most the specified tolerance. For example, with
12.5 mm measured, a 13 mm target and 0.001 mm tolerance, Z shows −0.5 mm
and **Fail**. A passing row only confirms the quantity on that row.

**Call history** returns to history. **Measure again** updates the snapshot while
retaining targets for the same context. After manual edits or WCS changes,
remeasure before using a result. **Refresh stats** clears the comparison, as do
selection or work-part changes and loss of the current reading. Targets
are local to the panel and do not modify the model.

### Call history

The history shows the latest 30 dispatched calls for this bridge session.
Use **Errors only** to see failures and timeouts, including calls that completed
after the client timed out. Hover over a row to see the full error code.
The monitor keeps no arguments or result payloads. Timings
include queue time. A client timeout can precede a later NX result. A
completed command does not certify the resulting geometry. The display
refreshes on the NX UI thread, so short calls may only appear after completion.
This prototype floats within the NX session. Resource Bar docking is still
pending. The default build has no monitor or menu dependency.

For an interactive check, start with no work part, create a disposable
millimeter part, switch parts, then open an NX dialog and issue a status
request. Check the busy state, release the dialog and compare the final
entry with the bridge log. Close and reopen the window, verify that no
calls are duplicated, then stop the bridge and exit NX.

## CI validation layers

PRs and pushes to `master` run three checks: `quality` (pre-commit and mypy),
`python` (all non-real-NX tests, including legacy/fake-NX/integration, branch
coverage of at least 78%, wheel build and isolated wheel imports), and
`windows-csharp`. Coverage XML and the wheel remain available as artifacts.
The default pre-commit stage excludes the pytest/mypy pre-push hooks.

`windows-csharp` runs `tests/test_gui_bridge_startup.py` on hosted Windows.
It requires the in-box compiler and compiles the production `BridgeHost`,
`Json` and `Protocol` classes with the existing NX/UI test doubles. Tests
exercise cross-process startup, descriptor ownership/probes, ACLs and cleanup.
The harness does not compile or exercise the full executor, dispatcher or
protocol server against NXOpen.

`compatibility.yml` runs every Monday and on manual dispatch across Ubuntu,
Windows and macOS with Python 3.10, 3.11 and 3.12. Every combination runs all
non-real-NX tests, preserving platform skips; Ubuntu/Python 3.10 pins
`mcp==2.2.0` and `pydantic==2.12.0` to verify the declared dependency floors.

The trusted, manual [real-NX gate](real-nx-validation.md#github-actions-self-hosted-gate)
builds the entire DLL against the installed NX assemblies and retains the
Python batch bridge acceptance/restart tests. Compilation and hosted harness
tests do not replace interactive GUI acceptance in a real NX session.

## Configure and run

1. Create `gui-bridge.json` next to the DLL:

   ```json
   {"workspace": "C:\\NX_MCP_WORKSPACE", "state_dir": "C:\\Users\\<you>\\.nx-mcp"}
   ```

   If there is no file next to the DLL, the bridge reads
   `%LOCALAPPDATA%\nx-mcp\gui-bridge.json`. Environment variables override
   both files.
   - `workspace` (or `NX_MCP_WORKSPACE`) is required.
   - `state_dir` (or `NX_MCP_STATE_DIR`) is where the bridge writes
     `bridge.json` and its log. The default is `%LOCALAPPDATA%\nx-mcp`. It must
     be an absolute path: a relative one would resolve against each process's
     own working directory, and both sides must name the same file.
2. Load the add-in:
   - **On demand:** use File > Execute > NX Open (Ctrl+U) and select
     `NxMcpGuiBridge.dll`. A message shows the port and the descriptor path.
     Running it again stops the bridge.
   - **At startup:** put the DLL and its `gui-bridge.json` in the `startup`
     folder of a custom directory listed in `UGII_CUSTOM_DIRECTORY_FILE`.
3. If you set `state_dir`, start the sidecar with the same `NX_MCP_STATE_DIR`.

An optional `stop_file` config value, or `NX_MCP_BRIDGE_STOP_FILE`, stops the
bridge when that file appears. A stale stop file is deleted at start.

The bridge logs each method, its outcome and its duration to `gui-bridge.log`
in the state directory. The token is never logged.

`bridge.json` carries the session token, so anyone who can read it can call the
bridge. The add-in therefore:

- creates a missing state directory with a single rule that allows your account
  and no inherited rules;
- creates and replaces `bridge.json` with that same rule.

A state directory that already exists keeps the rules it has, so do not point
`state_dir` at a folder other accounts can read, and keep the add-in folder
writable only by you: whoever can change the DLL or its config controls the
bridge.

### MSIX-packaged MCP clients

Windows redirects AppData writes into a private copy for an MSIX-packaged app,
such as a Store-installed desktop client, and for every process it starts.
Its sidecar and an NX started from Explorer therefore never see the same
`%LOCALAPPDATA%\nx-mcp\bridge.json`. Put `state_dir` outside AppData, for
example under the user profile, and pass the same directory to the sidecar as
`NX_MCP_STATE_DIR`. The NX2206 test machine needed this for the Claude desktop
app.

## Behavior and limits

- Commands act on NX's current work part. Save, export, open and create stay
  inside the workspace, but sketch, extrude and undo change whichever part is
  current. Create or open a workspace part first.
- A running NXOpen call occupies the UI thread until it returns, like an
  interactive command. NX is free between calls.
- Stopping cancels queued calls. It does not abort a running call: a stop asked
  for during a call refuses new work at once, then waits for that call's
  response to go out before it closes the connection and tears the bridge down.
  A client therefore never loses the answer to a command NX has already run.
- Only one bridge may own the descriptor. Start probes the descriptor's port
  with a deliberately invalid token, which a bridge rejects from its socket
  thread without waiting for NX, and refuses to start unless the answer proves
  the port belongs to something else. Nothing listening, a closed connection or
  a reply that is not a bridge response is such proof; silence is not, because
  a busy bridge answers late.

## Validation on NX2206 (build 2206.9101, 2026-09-18)

| Check | Result |
| --- | --- |
| Load from the `startup` folder | NX called `Startup()` on the UI thread |
| Hand-off to the UI thread when idle | about 0 ms |
| `UF_UI_lock_ug_access` when idle | returned `UF_UI_LOCK_SET` (5) |
| `python -m nx_mcp.real_smoke --iterations 1` | passed in 29 s |
| `pytest -m real_nx tests/test_real_nx.py`, 20 iterations plus negative cases | passed in 297 s |
| STEP output | 20 of 20 files had one solid, 6 faces, and a 20 × 10 × 12.5 mm extent |
| Protocol checks | 21 malformed and edge-case requests matched the Python server's codes and `execution_state` |
| Stop file | descriptor removed; later calls returned `NX_BRIDGE_UNAVAILABLE` (`not_started`) |
| NX started from Explorer, sidecar inside an MSIX package, shared `state_dir` | bridge found at once; 1-iteration smoke passed in 19 s |

UI responsiveness was measured during the whole acceptance run: 1,491 probes
over 570 s, one every 250 ms.

- Windows never reported the window as hung.
- The median probe latency was 0.26 ms.
- The window was busy only while an individual command ran. The longest
  continuous stretch was 4.5 s, and 28 probes timed out at 2 s during
  commands.

### Re-validation after the review changes (2026-09-20)

The add-in was rebuilt with the in-box `csc.exe` and loaded from the `startup`
folder of a test NX:

| Check | Result |
| --- | --- |
| `pytest -m real_nx tests/test_real_nx.py`, 20 iterations plus negative cases | passed in 435 s |
| STEP output | 20 of 20 files had one solid, and `FILE_NAME` in the header stayed the requested `run-01.stp`; the sizes match the runs before the change |
| Three exports to the same path: a fresh part, over the existing file, and after a save | each one replaced the destination with a one-solid STEP and left no temporary directory behind |
| Descriptor whose port an unrelated service holds | logged as stale and ignored; the bridge started |
| Descriptor served by an idle live bridge | start refused, naming that bridge's pid and port, and left the descriptor untouched |
| Descriptor served by a live bridge busy inside a call | start refused as well: the probe gets no answer in time, and silence does not count as proof that the port is free |
| Stop file | descriptor removed |

### Second review round (2026-09-21)

A stop that arrives while a call runs cannot come from the stop-file watcher,
which polls between requests and so only ever stops an idle bridge. These runs
used a test build that calls `Stop` from inside `nx_export_step`, and one that
also waits 300 ms before sending the response, to widen the window:

| Check | Result |
| --- | --- |
| Stop from inside a running export, on the shipped code | The export's success response reached the client, and the bridge stopped afterwards |
| The same, with the widened window, on the code before this fix | The client saw `NX_PROTOCOL_ERROR` and `execution_state: unknown` while NX had already written the STEP: the race this fix removes |
| The same widened window with the fix | The response arrived in full, and teardown followed it |
| `python -m nx_mcp.real_smoke --iterations 2` on the shipped build, then the stop file | passed; the descriptor was removed |
| A state directory the add-in had to create | `icacls` reported one rule, for the current account, with nothing inherited; `bridge.json` the same, and the log inherits it |
| Descriptor with a port outside 1..65535 | logged as stale and ignored; the bridge started and rewrote it |

Not exercised in that September review:

- the Ctrl+U start/stop toggle, which is the interactive way to ask for a stop
  during a call;
- running alongside other in-process NX plugins;
- NX 2506.

## December 2026 development checks

The call list uses a generated session ID and a per-session request number
in row tooltips. These are local identifiers. Incoming request IDs, tokens
and arguments are not displayed. On dispatcher replacement, the panel clears
the previous history rows, selection, cached counts and plate context before
reading the new work part.

On NX 2506.4021, the [mechanical suite](mechanical.md) now covers the GUI
transport. The dedicated panel driver queued a status request while a modal
panel command held the dispatcher. It completed once after the dialog closed.
Reopening the window twice retained one row. The driver also checked refusal
after a manual expression change between preview and confirmation, selected
face changes, linked task history, resizing and undo to the initial feature
count. See `build/gui-panel-60a62e79-70cd-42f8-89d5-405620de4594/gui-check.txt`.
This dialog test uses the production dispatcher from a background task.
It does not simulate mouse interaction with a native NX command.
Batch evidence in `build/plate-frames-20261227-191411/result.txt` includes zero sketch
degrees of freedom, resized centers, stale edit rejection and independent
reopening of a review copy. These were development runs at dirty base
`618da9b`. The panel remains a floating WinForms window. The local NXOpenUI
reference lists resource bar side preferences, which do not establish a
supported way to host an arbitrary docked panel. WebView2Loader presence
alone does not demonstrate docking or an installed compatible runtime.

## Reviewing Copilot results

**Diagnostics** displays aggregate counts for the last 30 external calls.
Clearing finished calls also clears session file history. Pending calls,
undo state and files survive. Late results count toward completed or failed
calls. An unknown outcome requires inspection before continuing. Target
checks only pass when every row passes. A partial check stays unverified
unless a known mismatch already fails the snapshot.

**Expressions** shows sketch status, assembly structure, component degrees
of freedom and up to 30 file operations from this session. Select two solid
occurrences in the displayed assembly and click **Measure** to check that
pair for interference. These assembly reads await live verification.
Saving the visible snapshot creates a unique text file beside the workspace
part. It can contain equations and paths from other parts. Keep it private.
It is a read-only history record and cannot restore geometry. Undo leaves
the snapshot, exported STEP files and saved review copies in place.

Plate chat labels unchanged dimensions, explicit unit matches and proposed
values. Review changes before confirming. Cancel changes restores the last
confirmed form values without modifying NX.

Run `python examples/plate_dxf.py drawing.dxf` for offline dimension review.
The reader accepts a narrow ASCII DXF subset up to 1 MiB, with explicit
inch or mm units, one closed four-vertex rectangular XY LWPOLYLINE and zero
or four equal CIRCLE entities at symmetric corner offsets. It assumes length
along X and width along Y. Review the resulting mm values manually and
supply thickness. The reader neither contacts a provider nor opens NX.
