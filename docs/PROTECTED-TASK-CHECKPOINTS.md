# Protected task checkpoints

## Storage contract

Suspended task content is stored through `ITaskCheckpointStore`, separately from SQLite scheduling metadata. The wait queue retains only an opaque 32-character GUID reference.

## Windows implementation

`WindowsDpapiTaskCheckpointStore` protects each checkpoint using Windows DPAPI with the default CurrentUser scope. A different Windows user cannot decrypt the checkpoint. Files are stored under the application's local data directory in a dedicated `Checkpoints` folder, with `.dpapi` extension.

- Plaintext is never written to checkpoint files.
- Writes use a unique temporary file, write-through flushing, and atomic rename.
- The implementation limits plaintext to 10 MiB and validates ciphertext size before decryption.
- Checkpoint references are strictly parsed GUIDs; path traversal strings are rejected.
- DPAPI integrity verification rejects modified ciphertext.
- In-memory plaintext and ciphertext buffers are cleared on a best-effort basis.
- Missing checkpoints return null; deleting an absent checkpoint is idempotent.

The files inherit the current user's LocalAppData directory ACL. DPAPI CurrentUser protects confidentiality and integrity, but this is not protection against malware or a process already running as the same Windows user. It is not a substitute for application-level authorization.

## Ownership and lifecycle

Callers own the byte arrays returned by `LoadAsync` and should clear them after use. The checkpoint store does not decide when a task is complete or delete checkpoints automatically. The task lifecycle owner must delete the checkpoint after a durable terminal transition, and must handle orphaned checkpoint cleanup.

This implementation is Windows-only. It does not activate automatic resume by itself and does not add provider probes or a task resumer. Those components must still re-enter the normal invocation and billing/approval gate.
