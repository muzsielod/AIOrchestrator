# Provider Authentication and Account Connections

## User experience
The Providers screen offers a Connect action per provider and explains the actual supported method:
- Official OAuth/device flow, if supported for third-party desktop clients.
- API key entry, if the official developer API uses keys.
- Local endpoint configuration for Ollama.

Do not imply every consumer subscription can be connected to an external application.

## Mandatory rules
1. Never collect provider account passwords.
2. Never copy browser session cookies or reuse private web-app sessions.
3. Use only documented provider OAuth/device authorization or official API credentials.
4. Follow published API terms and supported scopes.
5. Explain whether API billing is separate from the consumer subscription.
6. Allow disconnect/revoke and credential replacement.

## Provider expectations

### OpenAI
Use official API authentication for API requests. ChatGPT consumer subscription access is separate from API billing. Do not assume ChatGPT Free/Plus/Pro usage grants API access. Add third-party authorization only if current public documentation explicitly supports the use case.

### Anthropic Claude
Use Anthropic API authentication for third-party application integration. Do not route requests using Claude.ai consumer session credentials or browser cookies.

### Google Gemini
Use Google-supported developer authentication and Gemini API credentials. OAuth availability and API access depend on the specific product and authorization flow. Do not assume consumer Gemini subscription benefits transfer to the API.

### DeepSeek, Groq and Mistral
Use official developer API credentials and documented endpoints. Consumer web-app sessions are not an integration method.

### Ollama
Connect to a local Ollama endpoint. No cloud account is required.

## Adapter contract
Each adapter exposes supported authentication methods, credential validation, model discovery where available, model-specific capabilities, text/streaming requests, file/image support, usage metadata, quota confidence and structured error classification.

## Quota confidence
- Verified: returned by an official quota endpoint or authoritative response metadata.
- Estimated: inferred from observed usage and clearly labeled.
- Unknown: provider does not expose sufficient information.

Never fabricate remaining free messages or reset times.
