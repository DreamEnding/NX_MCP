# NX MCP 0.2 architecture

## MCP compatibility boundary

The external stdio service is an official SDK v2 `MCPServer`, with explicit
project name and version metadata. The SDK serves modern `server/discover`
and pre-2026 `initialize` clients; NX MCP does not implement its own MCP
negotiation or framing. The smoke runner uses `Client(StdioServerParameters(...))`
so it negotiates on entry instead of always invoking the old handshake.

Python SDK fields are now snake_case (`is_error`, `structured_content`,
`input_schema`, `output_schema`); SDK serialization still uses the MCP wire
aliases (`isError`, `structuredContent`, `inputSchema`, `outputSchema`). No
CAD tool signatures or NX bridge messages change as part of the SDK upgrade.
Modern in-process SDK clients can dispatch without JSON-RPC, so the test suite
also checks actual subprocess stdio in both modern and legacy modes.

## Runtime boundary

The MCP sidecar owns stdio, type validation, structured MCP results, and path
resolution. It never imports NXOpen. The manually loaded NX bridge owns the
live NX session, object registry, undo marks, builders, and all NXOpen calls.

The bridge listens on `127.0.0.1` using a random port. Its descriptor contains
the protocol version, host, port, random token, NX PID, and exact NX version.
The sidecar reloads the descriptor for every call, so restarting NX does not
leave a permanently disconnected singleton.

Both bridges claim that descriptor through one ownership protocol, so two NX
processes sharing a state directory cannot both own it. A starting bridge holds
an exclusive lock on `bridge.lock` beside the descriptor for the whole
check-then-publish sequence, and for the token check its own shutdown makes
before deleting. It refuses to start when the descriptor's port still answers
as a bridge: the probe carries a deliberately invalid token, which either
bridge rejects on its socket thread without waiting for NX. Nothing listening,
a closed connection, or a reply that is not a bridge response proves the port
belongs to something else; silence does not, because a bridge busy with a call
answers late. Each writer publishes through a temporary of its own, named after
its process, and removes only that one.

The two implementations enforce that protocol with different mechanisms, and
they are not equivalent in what they protect. The C# add-in takes the lock by
opening `bridge.lock` with `FileShare.None` and writes the descriptor with a
Windows ACL that allows the current user alone. The Python bridge locks a byte
range with `msvcrt.locking` or `fcntl.flock`, because its sidecar is also
tested on Linux and macOS, and protects the descriptor with file mode `0600`,
which grants nothing on Windows: there the file inherits the state directory's
rules, so that directory is what has to be chosen carefully. The two still
serialize against each other, because each waits out the other's way of holding
the lock.

Requests are newline-delimited JSON-RPC objects containing `protocol_version`,
`id`, `token`, `method`, and `params`. Responses echo the ID and contain either
`result` or a stable error with `code`, `message`, optional `suggestion`, and
optional native `nx_code`. Requests and responses (including the newline) are limited to 1 MiB. Non-object
JSON, non-finite numbers, invalid envelopes, and malformed descriptors are
rejected. A complete request must arrive within 5 seconds, not 5 seconds per
byte. The client has one 120-second deadline across connect, send, receive,
and close; NX main-thread dispatch has its own 120-second execution deadline.

A queued request that expires is cancelled and cannot execute later. Errors
known to precede execution report `details.execution_state = "not_started"`;
only known-unexecuted transient failures are retryable. A running timeout,
disconnect after sending, or malformed response reports `"unknown"` and is
not retryable. NXOpen calls already running cannot be safely interrupted.
There is no automatic replay: query the model and reconcile its state before
issuing another mutation. Stop cancels queued work and interrupts partial
request reception; it does not abort an executing NXOpen operation.

## Object and operation lifecycle

NX objects are returned as `{id, kind, name, part_id}`. The bridge assigns an
opaque ID to each live work part instance. NX can recycle part and sketch tags
after a manual close, even when another file has the same name or path.
Switching work parts invalidates the previous part's object handles and
clears its tracked undo history. After switching back, query fresh object
IDs. Closing and reopening creates a new part identity. Commands reject
unknown, stale or wrong-kind IDs instead of guessing by display name.

Model mutations are serialized. Each mutation creates a visible undo mark and
rolls back to it when execution fails. Successful marks are tracked so
`nx_undo` affects the last NX MCP mutation rather than an unrelated user
operation; successful saving clears MCP's tracked undo history. A save status
reporting unsaved parts or objects fails with `NX_API_ERROR` and the first native
error code. The part stays open and its tracked undo history is preserved,
including when saving was requested by `nx_close_part(save=True)`.
Undo records are removed
only after native undo succeeds; switching work parts clears tracked history. Builders are destroyed from
`finally` blocks. File operations are independently confined to the configured
workspace on both sides of the process boundary. Save also validates the
current part's absolute `FullPath`; save and close target only the work part,
not all assembly components. Windows rooted, drive-relative, and UNC paths are
not accepted as sidecar-relative file arguments.

Signature, finite numeric, degenerate geometry, and sketch-reference checks run
before creating a native undo mark. Failed mutations roll back and invalidate
all registered references for that part; clients must query fresh IDs. A failed
rollback clears tracked undo history and blocks writes with `NX_ROLLBACK_FAILED`.
Queries and explicit `nx_close_part(save=False)` remain available. Discard-close
and reopen the disposable part, or restart the bridge, to leave this blocked
state; restarting does not itself repair uncertain model contents.

## Certification boundary

`nx_status.units` is additive to protocol v1: `mm` or `inch` comes from the
current work part's `BasePart.PartUnits`, not display settings or the creation
request. Without a work part it is `null`; the sidecar also defaults a missing
older-bridge field to `null`. An unrecognized native unit raises
`NX_UNSUPPORTED_UNITS`. Inputs for sketch coordinates and extrusion distance
remain in native part units. The [inspection contract](inspection-contract.md)
defines absolute bounds, volume and minimum separation for explicit body IDs.
The Copilot window reports WCS extents separately from MCP absolute bounds.

Every certified MCP tool declares `readOnlyHint` and `destructiveHint`.
Status and object lists are read-only. Save, close, STEP export and undo are
marked potentially destructive because they can replace files, discard work
or remove model contents. View fitting changes UI state, so is not read-only.
Annotations are client hints and do not alter validation, undo or permissions.

`server.py` exposes 16 certified tools by default. Setting
`NX_MCP_ENABLE_INSPECTION=1` on the sidecar adds three read-only tools.
Both bridges register separate `nx_inspect_*` commands to avoid collisions
with legacy handlers. The opt-in tools take precedence when both modes are on.
The [mechanical tools](mechanical.md) require `NX_MCP_ENABLE_MECHANICAL=1`
in both processes. They reuse the same undo and object registry boundaries.
New sketches are checked against the [principal plane frames](real-nx-validation.md#principal-plane-checks)
before activation. A mismatched frame fails the mutation and triggers rollback.
Legacy modules under
`tools/` are imported only when `NX_MCP_ENABLE_EXPERIMENTAL=1` is set on both
processes; Journal tools require `NX_MCP_ENABLE_JOURNAL=1` as well. A tool may
join the default surface only after strict boundary tests and a real-NX
contract test pass for the target build.

The listener thread only queues requests. `pump_bridge()` executes them on the
NX journal's main thread, which is required by NXOpen. The bundled runner pumps
while waiting for `NX_MCP_BRIDGE_STOP_FILE`, so it is a batch feasibility path,
not an interactive GUI integration. If a target build cannot provide a
non-blocking GUI scheduler, the NX-side executor moves to a minimal C# plugin;
the JSON-RPC and MCP contracts remain unchanged. NX2206 is such a build; the
plugin lives in `nx_gui_bridge/` (see [GUI bridge](gui-bridge.md)).
