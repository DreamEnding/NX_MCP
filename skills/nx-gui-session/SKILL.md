---
name: nx-gui-session
description: Use when operating NX_MCP in a shared interactive Siemens NX session, connecting the C# GUI bridge, handling busy dialogs or recovering from manual edits.
---

# Interactive NX sessions

1. Call `nx_status` and confirm `bridge_implementation` is `csharp_gui`.
   If unavailable, check the [add-in configuration](../../docs/gui-bridge.md#configure-and-run).
   Both processes need the same absolute workspace and private state directory.
   Match `gui-bridge.json` keys `workspace` and `state_dir` to sidecar variables
   `NX_MCP_WORKSPACE` and `NX_MCP_STATE_DIR`. Environment overrides take priority.
   For MSIX clients choose a user-only directory outside AppData. Never copy
   the descriptor or token into chat. Running the DLL again toggles it off.
2. Confirm the user's work part, its units and the intended changes before
   writing. The workspace limits file paths, but editing acts on the current
   work part. Coordinate with the user to avoid simultaneous edits. Recheck
   the part ID and refresh object lists after user activity or reconnection.
   Stop if the target changed. Follow the [modeling checks](../nx-modeling/SKILL.md).
3. While an NX command or dialog owns the UI, a request can remain queued.
   Let the user finish the dialog. Do not send duplicate writes. After
   `NX_MAIN_THREAD_UNAVAILABLE` with `not_started`, recheck the target after
   NX becomes idle before retrying. For an unknown execution state, inspect
   the part and reconcile changes before deciding how to proceed.
4. Use `nx_undo` only for a confirmed MCP operation on the same work part.
   The panel's **Undo plate** has separate history. If intervening edits or
   undo ownership are uncertain, stop and review NX history with the user.
   Refresh IDs after undo. Discard-close loses all unsaved changes. Reserve
   it for owned disposable parts or explicit permission to discard changes.
   Never run acceptance against a shared working session.
