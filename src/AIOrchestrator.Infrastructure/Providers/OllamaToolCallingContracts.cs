using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Providers;

public sealed record OllamaAgentToolDefinition(
    string Name,
    string Description,
    JsonElement Parameters);

public sealed record OllamaAgentToolCall(
    string Name,
    JsonElement Arguments,
    int Index);

public sealed record OllamaAgentChatMessage(
    string Role,
    string Content,
    IReadOnlyList<OllamaAgentToolCall>? ToolCalls = null,
    string? ToolName = null);

public sealed record OllamaAgentChatResponse(
    OllamaAgentChatMessage Message,
    string? DoneReason,
    long? PromptTokens,
    long? CompletionTokens);
