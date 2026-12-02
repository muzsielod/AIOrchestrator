# Explicit paid-call approval requests

The Approval Center can create a pending request for a paid or uncertain-cost provider operation. The request records only the provider/model target, a short user-supplied reason, an optional estimated amount/currency, a five-minute expiry, and an exact SHA-256 action fingerprint. It must not contain prompts, source files, credentials, or provider payloads.

## User flow

1. The user enters the provider, exact model identifier, reason, and optional cost estimate.
2. When an estimate is supplied, the user must also supply a three-letter currency code. An omitted estimate is labelled **UNKNOWN — not verified free**.
3. The app displays a confirmation dialog. Confirming creates a pending approval record; it does not call a provider.
4. The user separately reviews the record in the Approval Center and may approve or reject it. The decision applies only to the exact fingerprint and expires after five minutes.
5. Approving the record records consent only. It does not execute inference, change provider billing settings, activate credits/trials/overages, or authorize a different request.

## Important implementation boundary

No cloud provider execution adapter is connected to this generic request flow. The form does not pass an approval token to an inference service. Existing Gemini and OpenAI one-use inference operations remain separate services with their own exact request fingerprints and last-mile identity/model checks. A future executor must revalidate account identity, entitlement, current model price, quota, billing/overage settings and the exact action immediately before invocation, and must fail closed if any evidence is missing. Generic approval alone must never bypass FreeOnly or the last-mile invocation gate.
