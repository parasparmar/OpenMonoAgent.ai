using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Llm;

/// <summary>
/// DeepSeek V4 thinking mode: with tools in the request, every earlier assistant message must
/// carry reasoning_content or the API answers 400
/// (https://api-docs.deepseek.com/guides/thinking_mode).
/// </summary>
public class DeepSeekRequestTests
{
    private static readonly JsonElement Tools = JsonDocument.Parse(
        """[{"type":"function","function":{"name":"FileRead","parameters":{"type":"object"}}}]""").RootElement;

    private static List<Message> History() =>
    [
        new() { Role = MessageRole.User, Content = "read a.txt" },
        new()
        {
            Role = MessageRole.Assistant,
            ThinkingContent = "I should read the file.",
            ToolCalls = [new ToolCall { Id = "c1", Name = "FileRead", Arguments = "{}" }],
        },
        new() { Role = MessageRole.Tool, ToolCallId = "c1", ToolName = "FileRead", Content = "data" },
        new() { Role = MessageRole.Assistant, Content = "It says data.", ThinkingContent = "Summarise it." },
        new() { Role = MessageRole.User, Content = "thanks" },
    ];

    private static JsonElement Build(string model, List<Message> messages, JsonElement? tools, LlmOptions? options = null) =>
        JsonDocument.Parse(JsonSerializer.Serialize(
            OpenAiCompatClient.BuildRequestBody(messages, tools, options ?? new LlmOptions(), model))).RootElement;

    [Theory]
    [InlineData("deepseek-flash")]
    [InlineData("deepseek-v4-pro")]
    [InlineData("deepseek/deepseek-v4.1-flash")]
    public void WithTools_ReturnsReasoningOnEveryAssistantMessage(string model)
    {
        var messages = Build(model, History(), Tools).GetProperty("messages");

        messages[1].GetProperty("reasoning_content").GetString().Should().Be("I should read the file.");
        messages[1].GetProperty("tool_calls").GetArrayLength().Should().Be(1);
        messages[3].GetProperty("reasoning_content").GetString().Should().Be("Summarise it.");
        messages[0].TryGetProperty("reasoning_content", out _).Should().BeFalse();
        messages[2].TryGetProperty("reasoning_content", out _).Should().BeFalse();
    }

    [Fact]
    public void WithTools_MissingReasoning_SendsPlaceholder()
    {
        // e.g. the session switched to DeepSeek after turns on a model that did not think
        var history = History().Select(m => m with { ThinkingContent = null }).ToList();

        var messages = Build("deepseek-flash", history, Tools).GetProperty("messages");

        messages[1].GetProperty("reasoning_content").GetString().Should().NotBeNullOrWhiteSpace();
        messages[3].GetProperty("reasoning_content").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("Qwen3.8-27B")]
    [InlineData("deepseek-coder-v2")]
    [InlineData("gpt-4o")]
    public void OtherModels_AreUnchanged(string model)
    {
        var body = Build(model, History(), Tools);

        body.GetProperty("messages")[1].TryGetProperty("reasoning_content", out _).Should().BeFalse();
        body.TryGetProperty("top_k", out _).Should().BeTrue();
        body.TryGetProperty("min_p", out _).Should().BeTrue();
        body.TryGetProperty("repetition_penalty", out _).Should().BeTrue();
    }

    [Fact]
    public void WithoutTools_ReasoningIsNotSent()
        => Build("deepseek-flash", History(), null).GetProperty("messages")[1]
            .TryGetProperty("reasoning_content", out _).Should().BeFalse();

    [Fact]
    public void LocalOnlyFields_AreLeftOut_AndThinkingOffStillReachesTheApi()
    {
        var body = Build("deepseek-flash", History(), Tools, new LlmOptions { EnableThinking = false });

        foreach (var field in new[] { "top_k", "min_p", "repetition_penalty", "chat_template_kwargs" })
            body.TryGetProperty(field, out _).Should().BeFalse(field);
        body.GetProperty("reasoning_effort").GetString().Should().Be("none");
    }

    [Fact]
    public void SchemaOutput_UsesJsonObject()
    {
        var schema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        var body = Build("deepseek-flash", History(), null, new LlmOptions { ResponseFormatSchema = schema });

        body.GetProperty("response_format").GetProperty("type").GetString().Should().Be("json_object");
        body.GetProperty("response_format").TryGetProperty("json_schema", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ToolRoundTrip_AgainstServerEnforcingTheRule_Succeeds()
    {
        using var http = new HttpClient(new StrictDeepSeekHandler());
        using var client = new OpenAiCompatClient(
            new LlmConfig { Endpoint = "https://api.deepseek.com", Model = "deepseek-flash" }, http);
        var history = new List<Message> { new() { Role = MessageRole.User, Content = "read a.txt" } };

        var first = await Drain(client, history);
        history.Add(new Message
        {
            Role = MessageRole.Assistant,
            ThinkingContent = string.Concat(first.Select(c => c.ThinkingDelta)),
            ToolCalls = [first.Single(c => c.ToolCallDelta is not null).ToolCallDelta!],
        });
        history.Add(new Message { Role = MessageRole.Tool, ToolCallId = "c1", ToolName = "FileRead", Content = "data" });
        var second = await Drain(client, history);

        string.Concat(second.Select(c => c.TextDelta)).Should().Be("done");
    }

    private static async Task<List<StreamChunk>> Drain(OpenAiCompatClient client, List<Message> messages)
    {
        var chunks = new List<StreamChunk>();
        await foreach (var c in client.StreamChatAsync(messages, Tools, new LlmOptions(), CancellationToken.None))
            chunks.Add(c);
        return chunks;
    }

    /// <summary>Applies the documented rule: tools present + assistant message without reasoning = 400.</summary>
    private sealed class StrictDeepSeekHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var assistants = doc.RootElement.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("role").GetString() == "assistant").ToList();
            if (assistants.Any(m => !m.TryGetProperty("reasoning_content", out var r) || string.IsNullOrEmpty(r.GetString())))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"The reasoning_content in the thinking mode must be passed back to the API.","type":"invalid_request_error"}}"""),
                };

            var sse = assistants.Count == 0
                ? """
                  data: {"choices":[{"delta":{"reasoning_content":"I should read it."}}]}

                  data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"FileRead","arguments":"{}"}}]}}]}

                  data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

                  data: [DONE]

                  """
                : """
                  data: {"choices":[{"delta":{"content":"done"},"finish_reason":"stop"}]}

                  data: [DONE]

                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
