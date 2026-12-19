# Managed script settings over MCP

These changes add one opt-in, local Windows adapter for OKWW-DualPC 1.0.0. Keep tool discovery compact by extending the existing read and write configuration tools. Do not add a file editor, path override, package trust enrollment endpoint, arbitrary arguments, or an automatic run-on-save.

* A trusted local administrator enrolls a specific channel, stable task, adapter package version and reviewed entry digest out of band. Unenrolled tasks behave as before. Do not auto-enroll scripts by name.
* Read shows the typed schema and current values. Write is preview, exact one-time confirmation, compare-and-save, and explicit rollback to the prior allowed value. Saving never starts a script. The one supported field chooses an already-supported Tacet domain; solvent, accounts/credentials, command lines and paths are not editable.
* Build the conditional queue with a frozen profile. Its existing binding digest includes the managed settings revision; a stale start is rejected. Only the frozen command copy receives the fixed typed argument contract. The enrolled adapter must refuse missing or invalid arguments.
* Verify the real C# handler with an isolated harmless fixture and an exact-revision output. The live program and games must remain untouched. Report build, fixture, and live-install status separately.

## Version 1 contract

Use a separately approved, owner-controlled local executable that implements the
argument contract. The enrollment is local controller configuration, not an MCP
tool argument. Each controller has one list of an initial maximum of 32
entries. An example shape (not a working or auto-enabled enrollment):

```json
{
  "managed_script_profiles": [
    {
      "channel_id": "<local-channel-id>",
      "task_id": "<existing-stable-task-id>",
      "script_id": "okww-dualpc",
      "preset_id": "daily-activity-v1",
      "package_version": "1.0.0",
      "entry_sha256": "<reviewed wrapper SHA-256>",
      "domain": "chenxin",
      "revision_sequence": 0
    }
  ]
}
```

Keep the bound task's normal arguments empty, and do not attach side-effect
cleanup, subtasks, or other launch modes. The enrolled wrapper must accept only
the exact three arguments printed by the versioned contract and refuse missing
or invalid arguments, including on launches outside the conditional queue.
The queue checks the binding and pins the known enumerated value and revision
inside its frozen command. The profile is not an executable or environment
customization by MCP.

1. Read using `yomori_config`, section `script_settings`, with exact
   `channel_id`, `task_id`, `script_id`, and `preset_id`.
2. Use `yomori_config_edit`, action `script_settings_update`, the same
   identifiers plus `expected_revision` and `patch: {"tacet_domain":"fangqing-xifeng"}`.
3. Repeat the identical request including the one-time `confirmation`.
   A config or task change makes the approval stale. Compare the returned
   revision before performing a separate conditional queue snapshot.
4. To restore the previous domain, use `script_settings_rollback` with
   the same identifiers and latest revision (no patch); then confirm.
   Restoring a value advances the revision instead of reviving an obsolete one.

Mutations use the configured localhost Bearer and the existing allow-control
setting. No tool allows arbitrary paths, commands, credentials, paid-item
settings, package authorization, or external script downloads through this API.

The entry and its ancestor directories must be protected against writes from
other accounts. The controller checks the digest and rejects links, streams and
reparse paths at planning and immediately before sending. That is defense in
depth, not authorization against a local administrator or another account
that can replace the executable after checking. Do not enroll an executable
in a shared writable or download directory. The original OKWW workbench does
not implement this Yomori argument contract by itself.

The Windows test links the C# MCP handlers, calls them over an isolated
loopback transport, and exercises a harmless Windows process with the exact
approved value and revision. It does not run the actual OKWW game task or
start the installed WinUI instance.
