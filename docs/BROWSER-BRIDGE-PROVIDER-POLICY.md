# Browser Bridge provider automation eligibility

**Review date:** 2026-12-22

This is an engineering eligibility review, not legal advice. It determines whether AIOrchestrator should ship an adapter that programmatically fills a consumer chat composer and reads the rendered assistant output.

## Decision rule

A provider adapter is enabled only when at least one of the following is documented:

1. The provider explicitly permits this exact type of user-authorized browser automation and programmatic output extraction in its current terms or product documentation; or
2. The provider has granted written permission covering the intended personal/local integration.

A generic statement that a user may use a website, that a service has a free tier, or that a browser extension can technically access the page is not permission for automated interaction.

Every adapter must also respect provider usage limits, robots or machine-readable directives where applicable, account entitlements, CAPTCHAs, queues, and other access controls. It must not bypass or conceal restrictions.

## Reviewed provider positions

| Provider | Evidence reviewed | Engineering decision |
|---|---|---|
| OpenAI / ChatGPT | [OpenAI Terms of Use](https://openai.com/policies/terms-of-use/) prohibit automatically or programmatically extracting data or Output, and prohibit interfering with services or circumventing restrictions. | **Do not automate ChatGPT web UI or extract its responses.** |
| Anthropic / Claude | [Anthropic Consumer Terms](https://assets.claude.com/cd099a54334ea9929bbd4747c17a95fdfe654021.pdf) prohibit access through automated or non-human means, except via an Anthropic API key or where Anthropic explicitly permits it. | **Do not automate Claude web UI without explicit permission.** |
| Perplexity | [Perplexity Terms of Service](https://www.perplexity.ai/en-GB/hub/legal/terms-of-service) prohibit automation software, bots, scripts, and automated extraction/scraping of service content. | **Do not automate Perplexity web UI.** |
| Qwen | [Qwen Terms of Service](https://qwen.ai/termsservice) prohibit automated interaction with or extraction of service information, data, and outputs. | **Do not automate Qwen Chat.** |
| Mistral / Le Chat | [Mistral EEA Consumer Terms](https://legal.mistral.ai/terms/eu-consumers-terms-of-service/) restrict extracting content by methods other than those permitted through Mistral products and restrict unauthorized integration with third-party products. The reviewed text does not clearly authorize a DOM-driven bridge. | **Not cleared; require explicit written permission or clearer official authorization.** |
| Duck.ai | [Duck.ai Privacy Terms](https://duckduckgo.com/duckai/privacy-terms) prohibit automated querying and developing or offering AI services. | **Do not automate Duck.ai.** |
| Meta AI | [Meta's anti-scraping statement](https://www.meta.com/actions/privacy-progress/) says automation to access or collect data from Meta platforms without permission violates its terms. | **Not cleared; require explicit permission.** |
| Gemini | [Google Terms of Service](https://www.about.google/policies/terms/) prohibit automated access where it violates machine-readable instructions. The applicable Gemini web-app directives were not verified in this review. | **Not cleared until the exact Gemini web-app directives and applicable terms are checked.** |
| Microsoft Copilot | The reviewed Microsoft Services Agreement material did not establish explicit permission for a third-party extension to automate Copilot web chat and extract its outputs. | **Not cleared; require explicit permission or product-specific documentation.** |
| Kimi | No authoritative, current permission for the proposed browser automation was established in this review. | **Not cleared.** |
| Z.ai / GLM | No authoritative, current permission for the proposed browser automation was established in this review. | **Not cleared.** |

## Current implementation consequence

- The ChatGPT DOM adapter has been removed.
- The extension manifest has no provider website host permissions and no content scripts.
- The extension performs only a local Native Messaging handshake.
- No browser provider appears in the AIOrchestrator Chat model selector.
- The desktop transport can be enabled in Settings for connection testing, but it does not send prompts to any provider website.
- Existing Ollama and official API provider integrations remain unchanged.

## Checklist before adding any adapter

- [ ] Record the current official terms and effective date.
- [ ] Identify the exact clause or written authorization permitting automated UI interaction and output extraction.
- [ ] Check the provider's robots.txt and other machine-readable instructions where applicable.
- [ ] Confirm that the adapter does not bypass login, CAPTCHA, queue, subscription, or usage-limit controls.
- [ ] Confirm the free-tier/account limits and how the UI will disclose them.
- [ ] Add only the provider's exact host permission and content-script match.
- [ ] Avoid broad browser permissions, credential extraction, and remote relays.
- [ ] Add tests for new-chat creation, continuation, response completion, tab mismatch, rate-limit errors, and cancellation/unknown outcomes.
- [ ] Re-review the provider's terms before each production release.

If no adapter passes this checklist, Browser Bridge remains a transport scaffold and the user should use the provider's official API or another explicitly supported integration instead.
