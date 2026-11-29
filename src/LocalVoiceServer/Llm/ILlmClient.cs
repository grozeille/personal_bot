using System.Text.Json;

namespace LocalVoiceServer.Llm;

public sealed record ToolDeclaration(
    string Name,
    string Description,
    JsonElement? ParametersSchema,
    bool NonBlocking = false);

public sealed record LlmToolCall(
    string Id,
    string Name,
    Dictionary<string, object?> Args,
    string? ThoughtSignature = null);

public sealed record LlmMessage(
    string Role,
    string Content,
    IReadOnlyList<byte[]>? Images = null,
    IReadOnlyList<LlmToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record LlmRequest(
    string SystemPrompt,
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<ToolDeclaration> Tools);

public sealed record LlmResponse(
    string Text,
    IReadOnlyList<LlmToolCall> ToolCalls,
    string ProviderUsed);

public interface ILlmClient
{
    string Name { get; }
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct);
}
