# Secure Credential and Approval Storage

## Provider credentials

`WindowsCredentialManagerSecretStore` implements the Core `ISecretStore` contract with Windows Credential Manager generic credentials.

- Credentials are stored under the current Windows user's credential profile.
- The vault target is namespaced as `AIOrchestrator/<opaque-guid>`; callers persist only the returned opaque reference.
- Credential blobs are UTF-8 and are limited to the Windows generic-credential blob limit (2,560 bytes).
- Store, retrieve, and delete use the Windows `CredWriteW`, `CredReadW`, and `CredDeleteW` APIs.
- The managed input/output contract uses `string`, so plaintext necessarily exists briefly in process memory during calls. The implementation clears temporary UTF-8 byte buffers and unmanaged write buffers; it cannot erase immutable .NET strings.
- The implementation refuses to run on non-Windows platforms. Do not replace it with plaintext file storage as a development fallback.

Credential Manager protects stored blobs using Windows' per-user credential protection. It does not protect a credential from malware or a process already running as the same user. Do not log secrets, include them in exceptions, or put them in provider-account JSON.

## Durable approvals

`JsonApprovalService` implements `IApprovalService` with a versioned JSON document.

- It persists action ID, SHA-256 action fingerprint, action kind, target, human-readable summary, request time, expiry, state, and decision time.
- It deliberately does not persist prompts, source files, provider payloads, access tokens, or API keys.
- Writes use a temporary file in the same directory, flush the file, and atomically replace the store.
- A named mutex serializes read/modify/write operations between application processes using the same normalized path.
- Duplicate action IDs and repeat decisions are rejected. Expired approvals cannot authorize an invocation.
- Unsupported schemas, malformed JSON, invalid records, and I/O errors fail closed. The service never resets a corrupt store to an empty approval set.

Use a per-user path beneath `%LOCALAPPDATA%\AIOrchestrator` (for example `approvals.json`). Keep the directory private to the signed-in Windows user and do not place the file on a shared/network location. The service accepts a path rather than silently choosing a location so the application composition root can control its data directory and permissions.

The store is durable application state, not a tamper-proof external audit service. A local administrator or a process with the user's permissions can modify local files. The invocation coordinator must continue to re-check the exact action fingerprint and billing policy immediately before provider execution.

## Validation

The CI workflow runs the full solution on Ubuntu and Windows. The Windows job exercises an actual Credential Manager write/read/delete round trip; the non-Windows test run validates platform guards and input validation only.
