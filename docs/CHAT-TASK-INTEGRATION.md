# Unified chat and task integration

## Current scope

The WinUI **Chat & tasks** page is local-first and backed by installed Ollama text models. When the user explicitly enables session-only cloud consent, it can also list OpenRouter models whose exact `:free` model ID, zero-priced catalogue and Free-tier key quota pass live checks. Cloud models are not selected implicitly. See [OPENROUTER-FREE-TIER.md](OPENROUTER-FREE-TIER.md) for the account and pricing gate.

A user selects one exact primary provider/model for each turn. The chat request is constrained to that exact pair; an identical model ID from another provider cannot substitute for the primary selection. When the primary is local Ollama, the user may separately enable the default-off **OpenRouter fallback** control and select one exact verified OpenRouter `:free` model. This requires both the existing session-only cloud consent and the separate fallback selection. The resulting plan contains only the chosen local primary and that one exact cloud candidate; no other connected provider can be substituted. Requests use `LocalTaskExecutionService`, `DefaultProviderRouter`, and `ProviderInvocationCoordinator` with `UsagePolicyMode.FreeOnly`. The Ollama adapter accepts loopback HTTP only; OpenRouter uses HTTPS and must pass the account, price, model and live quota gates in [OPENROUTER-FREE-TIER.md](OPENROUTER-FREE-TIER.md).

The selected primary must still be present and eligible during current candidate discovery. A missing model or a primary route already unhealthy or ineligible at planning time does not trigger a cloud fallback. During last-mile invocation, fallback may occur only when the local health preflight proves Ollama unavailable before inference dispatch, or the adapter classifies an equivalent failure as `NotDispatched + Transient`, and no output chunk has been emitted. Ambiguous transport outcomes, non-rate-limit provider responses, partial output, account/credential/quota failures and unclassified exceptions stop the request. An OpenRouter 429 does not switch providers or trigger an automatic retry. Instead, the host may offer one separately user-confirmed wait for the exact OpenRouter account, credential reference and `:free` model that returned 429. The protected checkpoint is provider-bound and the wait worker rechecks session cloud consent, account identity, credential availability, the exact model's current zero pricing and capabilities, and fresh positive quota before one FreeOnly replay. If consent is off when due, the wait moves to Needs Attention; the user must re-enable session consent and explicitly requeue it. A second 429 or an indeterminate resumed dispatch stops permanently without another retry. Local Ollama 429 remains a user-confirmed local wait. This scoped opt-in does not enable broad cloud fallback, cloud task resumption, image input, tool execution, GitHub actions, or project indexing. Existing bounded text attachments remain supported; if the OpenRouter primary or fallback actually handles the turn, attachment text and session transcript content are included in the cloud prompt. Transcript state remains in memory for the current app session and is not written to SQLite or operational logs.

## Structured assistant protocol

Chat requests use JSON mode (Ollama's local JSON mode or OpenRouter's OpenAI-compatible `response_format`) and a strict response envelope:

- Normal response: `{"type":"message","text":"..."}`
- Wait proposal: `{"type":"wait","delaySeconds":120,"explanation":"..."}`

The parser accepts only the expected properties and bounded types. The delay must be between 5 seconds and 7 days; the explanation is limited to 500 characters. Malformed JSON, plain text, unknown properties, invalid delay values, or any other shape are displayed as ordinary response text. They never create a task, checkpoint, approval, wait, provider choice, or permission.

The model cannot supply TaskId, dependency ID, provider ID, policy, checkpoint reference, or approval decision. Those values are created by the host. A valid wait suggestion is only a proposal and is shown to the user in a confirmation dialog. Declining it deletes the newly created protected checkpoint. Accepting it persists the wait in SQLite.

## Protected retry path

For an accepted wait:
1. The host binds the current request and conversation context to a new task ID and the selected provider and exact model ID. Cloud selection is passed explicitly; an identical model ID from another provider cannot substitute for the user's selection.
2. The checkpoint payload is protected using Windows DPAPI CurrentUser. SQLite stores only scheduling metadata and an opaque checkpoint reference.
3. At the due time, the background worker currently performs a fresh read-only check of the Ollama daemon and selected model.
4. Local replay re-enters the normal FreeOnly execution path and is constrained to the original local Ollama provider/model. A separate checkpoint format exists only for an explicitly user-confirmed OpenRouter HTTP 429: it binds the exact OpenRouter provider, account ID, opaque credential reference, model ID and original structured text request. Before replay, the dependency probe requires session cloud consent and revalidates the same connected account/key, the exact zero-priced `:free` model, and fresh verified positive quota. The executor then re-enters the normal FreeOnly route and last-mile invocation gate, constrained to that exact account/model. If consent was lost before the resume starts, the wait moves to Needs Attention; after the user re-enables cloud consent, only the exact consent-blocked state can be manually requeued. A second 429, any possibly-dispatched or indeterminate outcome, a changed account/key, a missing model, or a failed result persistence never triggers another automatic retry or a model substitution.
5. The result is saved as a separately DPAPI-protected payload. The wait queue exposes a **View replay result** action for completed tasks; the UI loads by exact TaskId and checkpoint-reference pair and clears the returned byte buffer after display.

The executor retains its at-most-once dispatch behavior. If a replay was interrupted after its durable Started claim, the app moves it to Needs Attention rather than automatically dispatching it again.

## Data handling and limitations

With an Ollama selection and fallback disabled, prompts remain on the configured loopback endpoint. If the user selects OpenRouter as primary or enables the separate fallback control and that exact fallback is actually used, prompts, transcripts and included attachment content are sent to OpenRouter and its selected upstream host; review both parties' data handling policies before sending sensitive content. Prompts are not written to operational logs or the SQLite metadata database. Local Ollama waits may be checkpointed and resumed after user confirmation. A user-confirmed OpenRouter 429 retry also stores the exact cloud request snapshot, including bounded conversation context and serialized attachment text, inside a Windows DPAPI CurrentUser-protected checkpoint; SQLite contains only an account/model/credential-reference hash dependency, state, timing and an opaque checkpoint reference. The raw API key is never copied into the checkpoint. OpenRouter session consent is not persisted: a due cloud wait requires the user to enable it again after a restart. Local checkpoints remain DPAPI-protected on disk. DPAPI CurrentUser protects against other Windows profiles, not malicious code running as the same user.

The transcript is session-only. Completed replay results remain protected at rest, but a result-retention and deletion interface is not yet included. A replay that returns another wait envelope is shown as a suggestion in the result viewer; unattended follow-up waits are not scheduled automatically and require a new, explicit user interaction.

No paid model, Copilot credit, trial, overage, or paid fallback is enabled by this feature. The optional cloud fallback is limited to the exact user-selected OpenRouter `:free` model and the existing FreeOnly account/price/quota checks. The opt-in OpenRouter route is a cloud API path but remains restricted to an officially flagged Free-tier key, positive daily allowance, exact `:free` model ID and zero-priced model catalogue entry.


## Collaborative local roles

The Chat & tasks page includes a sequential four-role run on the currently selected verified-free local Ollama model:

1. **Planner** decomposes the task into steps, dependencies, acceptance criteria, and risks.
2. **Implementer** produces a concrete design and proposed implementation outline or snippets; it does not edit repository files.
3. **Reviewer** independently critiques the preceding outputs for correctness, security, privacy, cost, failure handling, and maintainability.
4. **Tester** proposes unit/integration/edge-case validation and acceptance criteria; it does not execute commands or tests.

All four roles use the exact same selected local model through the normal LocalTaskExecutionService with FreeOnly routing. No cloud provider, paid model, automatic fallback, or external agent API is used. Each role is a separate model invocation with a fixed maximum of 1,536 output tokens. The run is limited to four roles, an 8,000-character task, 8,000 characters per role, and 28,000 total output characters. The user can cancel between or during roles; a failed or canceled role stops later roles, and no automatic retry occurs.

Each role receives the original task, the same optional user-supplied project context (up to 4,000 characters), and bounded previous role outputs as untrusted data. The context field is intended for relevant architecture, constraints, conventions, or selected source excerpts; users should not paste secrets. This is explicit text supplied by the user, not automatic repository indexing or filesystem access. The in-memory result includes a session ID, sequence, role, model, and start/completion timestamps. Outputs are shown incrementally and are not written to SQLite or operational logs. The session is ephemeral and disappears when the app closes.

This is a proposal/review workflow, not an autonomous coding agent: roles cannot call tools, edit files, run tests, push commits, create pull requests, dispatch workflows, or approve actions. Any suggested command or test remains a recommendation for the user to inspect and explicitly run through the separate bounded test runner. Ollama inference still consumes local hardware, electricity, and storage; no cloud or API charges are incurred by this feature.
