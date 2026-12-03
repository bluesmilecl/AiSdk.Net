using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiSdk.Bedrock;
using AiSdk.Internal;

namespace AiSdk.Tests;

/// <summary>Prompt caching en Bedrock Converse: checkpoints (cachePoint) por modelo y lectura del uso de caché.</summary>
public class BedrockPromptCachingTests
{
    private const string CachedUsage = """{"output":{"message":{"role":"assistant","content":[{"text":"ok"}]}},"stopReason":"end_turn","usage":{"inputTokens":10,"outputTokens":5,"cacheReadInputTokens":2000,"cacheWriteInputTokens":300}}""";

    private static (BedrockProvider, FakeHandler) Create(Action<BedrockProviderOptions>? configure = null)
    {
        var handler = new FakeHandler();
        var options = new BedrockProviderOptions { Region = "us-east-1", ApiKey = "k", HttpClient = new HttpClient(handler), PromptCaching = BedrockPromptCaching.Auto };
        configure?.Invoke(options);
        return (new BedrockProvider(options), handler);
    }

    private static LanguageModelRequest Conversation(ProviderOptions? providerOptions = null) => new()
    {
        Messages =
        [
            ModelMessage.System("Eres un analista de expedientes."),
            ModelMessage.User("Lee el expediente"),
            ModelMessage.Assistant(new ToolCallPart("tu_1", "leer", JsonElement.Parse("""{"id":1}"""))),
            ModelMessage.Tool(new ToolResultPart("tu_1", "leer", JsonSerializer.SerializeToElement("contenido largo del expediente"))),
        ],
        Tools = [new ToolDefinition("leer", "Lee un documento", JsonSchema.For<ReadInput>())],
        ProviderOptions = providerOptions,
    };

    private static List<JsonObject> CachePoints(JsonNode? section) =>
        (section as JsonArray ?? []).OfType<JsonObject>().Where(b => b["cachePoint"] is not null).Select(b => (JsonObject)b["cachePoint"]!).ToList();

    private static int CountCachePoints(JsonObject body) => body.ToJsonString().Split("\"cachePoint\"").Length - 1;

    private static async Task<(JsonObject Body, LanguageModelResult Result)> SendAsync(BedrockProvider bedrock, FakeHandler handler, string model, LanguageModelRequest request)
    {
        handler.Json(CachedUsage);
        var result = await bedrock.Converse(model).GenerateAsync(request, TestContext.Current.CancellationToken);
        return (handler.Requests[^1].Body, result);
    }

    [Fact]
    public async Task PromptCachingIsOptInSoTheDefaultRequestIsUnchanged()
    {
        var handler = new FakeHandler();
        var bedrock = new BedrockProvider(new BedrockProviderOptions { Region = "us-east-1", ApiKey = "k", HttpClient = new HttpClient(handler) });
        Assert.Equal(BedrockPromptCaching.Disabled, new BedrockProviderOptions().PromptCaching);
        var (body, result) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-5-5", Conversation());
        Assert.Equal(0, CountCachePoints(body));
        Assert.Equal(2310, result.Usage.InputTokens); // el uso de caché se lee igual (p. ej. caché automática del modelo)
    }

    [Fact]
    public async Task ClaudeCachesToolsSystemAndTheLastTwoUserTurnsWhenEnabled()
    {
        var (bedrock, handler) = Create();
        var (body, result) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-5-5", Conversation());

        // Orden en que Bedrock evalúa el prefijo: tools → system → messages, cada uno cerrado por un checkpoint.
        var tools = body["toolConfig"]!["tools"]!.AsArray();
        Assert.Equal("leer", (string?)tools[0]!["toolSpec"]!["name"]);
        Assert.Equal("default", (string?)tools[^1]!["cachePoint"]!["type"]);
        Assert.Equal("default", (string?)body["system"]!.AsArray()[^1]!["cachePoint"]!["type"]);

        var messages = body["messages"]!.AsArray();
        Assert.Equal(3, messages.Count); // user, assistant (toolUse), user (toolResult)
        Assert.NotNull(messages[0]!["content"]!.AsArray()[^1]!["cachePoint"]);   // turno anterior del usuario
        Assert.Empty(CachePoints(messages[1]!["content"]));                        // el asistente no lleva checkpoint
        var last = messages[2]!["content"]!.AsArray();
        Assert.NotNull(last[0]!["toolResult"]);
        Assert.NotNull(last[^1]!["cachePoint"]);                                   // la conversación completa queda en caché
        Assert.Equal(4, CountCachePoints(body));                                   // máximo de Bedrock por petición
        Assert.DoesNotContain("ttl", body.ToJsonString(), StringComparison.Ordinal); // 5 minutos: el campo se omite

        // Con caché, inputTokens de Bedrock solo cuenta lo no cacheado: el total incluye lectura y escritura.
        Assert.Equal(2310, result.Usage.InputTokens);
        Assert.Equal(2000, result.Usage.CachedInputTokens);
        Assert.Equal(300, result.Usage.CacheWriteInputTokens);
    }

    [Fact]
    public async Task AFirstTurnWithoutToolsGetsSystemAndMessageCheckpoints()
    {
        var (bedrock, handler) = Create();
        var (body, _) = await SendAsync(bedrock, handler, "anthropic.claude-opus-5-5", new LanguageModelRequest
        {
            Messages = [ModelMessage.System("Instrucciones fijas"), ModelMessage.User("Hola")],
        });

        Assert.Single(CachePoints(body["system"]));
        Assert.Single(CachePoints(body["messages"]![0]!["content"]));
        Assert.Null(body["toolConfig"]);
        Assert.Equal(2, CountCachePoints(body));
    }

    [Theory]
    [InlineData("us.anthropic.claude-haiku-4-5-20251001-v1:0")]
    [InlineData("global.anthropic.claude-sonnet-4-5-20250929-v1:0")]
    [InlineData("anthropic.claude-3-7-sonnet-20250219-v1:0")]
    [InlineData("anthropic.claude-3-5-haiku-20241022-v1:0")]
    [InlineData("arn:aws:bedrock:us-east-1::foundation-model/anthropic.claude-fable-5-2")]
    public async Task SupportedClaudeModelsAreCachedAutomatically(string model)
    {
        var (bedrock, handler) = Create();
        var (body, _) = await SendAsync(bedrock, handler, model, Conversation());
        Assert.Equal(4, CountCachePoints(body));
    }

    [Theory]
    [InlineData("anthropic.claude-3-haiku-20240307-v1:0")]
    [InlineData("anthropic.claude-3-5-sonnet-20241022-v2:0")]
    [InlineData("us.meta.llama3-3-70b-instruct-v1:0")]
    [InlineData("mistral.mistral-large-2407-v1:0")]
    [InlineData("arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123")]
    public async Task ModelsWithoutPromptCachingGetNoCheckpointsInAutoMode(string model)
    {
        // Un cachePoint en un modelo que no lo admite devuelve ValidationException: en Auto no se envía.
        var (bedrock, handler) = Create();
        var (body, _) = await SendAsync(bedrock, handler, model, Conversation());
        Assert.Equal(0, CountCachePoints(body));
    }

    [Fact]
    public async Task NovaCachesSystemAndMessagesButNotToolsAndNeverSendsTheLongTtl()
    {
        var (bedrock, handler) = Create(o => o.PromptCacheTtl = BedrockPromptCacheTtl.OneHour);
        var (body, _) = await SendAsync(bedrock, handler, "us.amazon.nova-pro-v1:0", Conversation());

        Assert.Empty(CachePoints(body["toolConfig"]!["tools"]));
        Assert.Single(CachePoints(body["system"]));
        Assert.Equal(3, CountCachePoints(body)); // system + los dos turnos del usuario
        Assert.DoesNotContain("ttl", body.ToJsonString(), StringComparison.Ordinal); // Nova solo admite 5 minutos
    }

    [Fact]
    public async Task OneHourTtlGoesOnEveryClaudeCheckpoint()
    {
        var (bedrock, handler) = Create(o => o.PromptCacheTtl = BedrockPromptCacheTtl.OneHour);
        var (body, _) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-5-5", Conversation());

        var points = new[] { body["toolConfig"]!["tools"], body["system"] }
            .Concat(body["messages"]!.AsArray().Select(m => m!["content"]))
            .SelectMany(CachePoints)
            .ToList();
        Assert.Equal(4, points.Count);
        Assert.All(points, p => Assert.Equal("1h", (string?)p["ttl"])); // misma TTL en todos: no rompe el orden (largas primero)
    }

    [Fact]
    public async Task CachingCanBeDisabledOrForcedPerProviderAndPerRequest()
    {
        var (disabled, disabledHandler) = Create(o => o.PromptCaching = BedrockPromptCaching.Disabled);
        Assert.Equal(0, CountCachePoints((await SendAsync(disabled, disabledHandler, "us.anthropic.claude-sonnet-5-5", Conversation())).Body));

        // Por petición: se activa en un perfil de inferencia de aplicación (Auto no reconoce el modelo detrás del ARN).
        var (bedrock, handler) = Create(o => o.PromptCaching = BedrockPromptCaching.Disabled);
        var forced = (await SendAsync(bedrock, handler, "arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123",
            Conversation(BedrockOptions.Create(BedrockPromptCaching.Enabled, BedrockPromptCacheTtl.OneHour)))).Body;
        Assert.Equal(4, CountCachePoints(forced));
        Assert.Contains("\"ttl\":\"1h\"", forced.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(forced["promptCaching"]); // las opciones de caché no viajan en el cuerpo
        Assert.Null(forced["promptCacheTtl"]);

        // Y se desactiva en una petición puntual aunque el proveedor lo tenga activado.
        var (enabled, enabledHandler) = Create();
        var off = (await SendAsync(enabled, enabledHandler, "us.anthropic.claude-sonnet-5-5", Conversation(BedrockOptions.Create(BedrockPromptCaching.Disabled)))).Body;
        Assert.Equal(0, CountCachePoints(off));
    }

    [Fact]
    public async Task OtherBedrockProviderOptionsAreStillMerged()
    {
        var (bedrock, handler) = Create();
        var options = BedrockOptions.Create(BedrockPromptCaching.Disabled);
        options["bedrock"]!["additionalModelRequestFields"] = new JsonObject { ["top_k"] = 5 };
        var (body, _) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-5-5", Conversation(options));
        Assert.Equal(5, (int?)body["additionalModelRequestFields"]!["top_k"]);
        Assert.Equal(0, CountCachePoints(body));
    }

    [Fact]
    public async Task StreamingReadsTheCacheUsageFromTheMetadataEvent()
    {
        static byte[] Event(string type, string json) =>
            AwsEventStream.Encode(new Dictionary<string, string> { [":event-type"] = type, [":message-type"] = "event", [":content-type"] = "application/json" }, Encoding.UTF8.GetBytes(json));

        var (bedrock, handler) = Create();
        handler.Bytes(
        [
            .. Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"ok"}}"""),
            .. Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            .. Event("messageStop", """{"stopReason":"end_turn"}"""),
            .. Event("metadata", """{"usage":{"inputTokens":7,"outputTokens":3,"cacheReadInputTokens":1500,"cacheWriteInputTokens":0}}"""),
        ], "application/vnd.amazon.eventstream");

        var accumulator = new StreamAccumulator();
        await foreach (var part in bedrock.Converse("us.anthropic.claude-sonnet-5-5").StreamAsync(Conversation(), TestContext.Current.CancellationToken))
        {
            accumulator.Add(part);
        }

        var usage = accumulator.Build().Usage;
        Assert.Equal(1507, usage.InputTokens);
        Assert.Equal(1500, usage.CachedInputTokens);
        Assert.Equal(0, usage.CacheWriteInputTokens);
        Assert.Equal(4, CountCachePoints(handler.Requests[0].Body));
    }

    private sealed record ReadInput(int Id);
}
