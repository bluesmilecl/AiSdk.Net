using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiSdk.Anthropic;
using AiSdk.Bedrock;

namespace AiSdk.Tests;

/// <summary>
/// Bedrock Converse más allá del caso básico: opciones tipadas por petición, razonamiento según la familia del modelo,
/// reglas por modelo (parámetros que el modelo rechaza), salida estructurada nativa, contenido en S3, citas, metadatos
/// de la respuesta, embeddings, reranking y firma SigV4 para otros clientes.
/// </summary>
public class BedrockConverseOptionsTests
{
    private const string Ok = """{"output":{"message":{"role":"assistant","content":[{"text":"ok"}]}},"stopReason":"end_turn","usage":{"inputTokens":1,"outputTokens":1}}""";

    private const string ProfileArn = "arn:aws:bedrock:us-east-1:111122223333:application-inference-profile/abc123";

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static (BedrockProvider, FakeHandler) Create(Action<BedrockProviderOptions>? configure = null)
    {
        var handler = new FakeHandler();
        var options = new BedrockProviderOptions { Region = "us-east-1", ApiKey = "k", HttpClient = new HttpClient(handler) };
        configure?.Invoke(options);
        return (new BedrockProvider(options), handler);
    }

    private static LanguageModelRequest Request(BedrockRequestOptions? options = null) => new()
    {
        Messages = [ModelMessage.System("Eres un analista."), ModelMessage.User("Hola")],
        ProviderOptions = options is null ? null : BedrockOptions.Create(options),
    };

    private static async Task<(JsonObject Body, LanguageModelResult Result)> SendAsync(
        BedrockProvider bedrock, FakeHandler handler, string model, LanguageModelRequest request, string response = Ok)
    {
        handler.Json(response);
        var result = await bedrock.Converse(model).GenerateAsync(request, TestContext.Current.CancellationToken);
        return (handler.Requests[^1].Body, result);
    }

    /// <summary>Cuerpo y advertencias de una petición a <paramref name="model"/>, tal como sale por HTTP.</summary>
    private static async Task<(JsonObject Body, IReadOnlyList<string> Warnings)> BuildAsync(string model, LanguageModelRequest request)
    {
        var (bedrock, handler) = Create();
        var (body, result) = await SendAsync(bedrock, handler, model, request);
        return (body, result.Warnings ?? []);
    }

    private static byte[] Event(string type, string json) =>
        AwsEventStream.Encode(new Dictionary<string, string> { [":event-type"] = type, [":message-type"] = "event", [":content-type"] = "application/json" }, Encoding.UTF8.GetBytes(json));

    // ------------------------------------------------------------------
    // Opciones por petición
    // ------------------------------------------------------------------

    [Fact]
    public async Task RequestOptionsMapToTheConverseFields()
    {
        var (bedrock, handler) = Create();
        var options = new BedrockRequestOptions
        {
            Effort = "high",
            Guardrail = new BedrockGuardrail { Identifier = "gr-1", Version = "3", Trace = "enabled", StreamProcessingMode = "async" },
            ServiceTier = "priority",
            Latency = "optimized",
            RequestMetadata = new Dictionary<string, string> { ["tenant"] = "mop" },
            AnthropicBetas = ["beta-x"],
            AdditionalModelRequestFields = new JsonObject { ["top_k"] = 40 },
            AdditionalModelResponseFieldPaths = ["/stop_sequence"],
        };

        var (body, _) = await SendAsync(bedrock, handler, "anthropic.claude-sonnet-4-5-20250929-v1:0", Request(options));

        Assert.Equal("high", (string?)body["outputConfig"]!["effort"]);
        Assert.Equal("gr-1", (string?)body["guardrailConfig"]!["guardrailIdentifier"]);
        Assert.Equal("3", (string?)body["guardrailConfig"]!["guardrailVersion"]);
        Assert.Equal("enabled", (string?)body["guardrailConfig"]!["trace"]);
        Assert.Null(body["guardrailConfig"]!["streamProcessingMode"]); // solo existe en ConverseStream
        Assert.Equal("priority", (string?)body["serviceTier"]!["type"]);
        Assert.Equal("optimized", (string?)body["performanceConfig"]!["latency"]);
        Assert.Equal("mop", (string?)body["requestMetadata"]!["tenant"]);
        Assert.Equal("beta-x", (string?)body["additionalModelRequestFields"]!["anthropic_beta"]![0]);
        Assert.Equal(40, (int?)body["additionalModelRequestFields"]!["top_k"]);
        Assert.Equal("/stop_sequence", (string?)body["additionalModelResponseFieldPaths"]![0]);

        handler.Bytes([.. Event("messageStop", """{"stopReason":"end_turn"}""")], "application/vnd.amazon.eventstream");
        await foreach (var _ in bedrock.Converse("anthropic.claude-sonnet-4-5-20250929-v1:0").StreamAsync(Request(options), TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal("async", (string?)handler.Requests[^1].Body["guardrailConfig"]!["streamProcessingMode"]);
    }

    [Fact]
    public async Task ProviderAndRequestHeadersAreSentAndTheApiKeyCanBeDynamic()
    {
        var keys = new Queue<string>(["key-1", "key-2", "key-3"]);
        var (bedrock, handler) = Create(o =>
        {
            o.ApiKey = null;
            o.ApiKeyProvider = _ => ValueTask.FromResult(keys.Dequeue());
            o.Headers["x-team"] = "datos";
        });
        var request = Request() with { Headers = new Dictionary<string, string> { ["x-trace"] = "abc" } };

        await SendAsync(bedrock, handler, "amazon.nova-lite-v1:0", request);
        await SendAsync(bedrock, handler, "amazon.nova-lite-v1:0", request);

        var first = handler.Requests[0].Request;
        Assert.Equal("Bearer key-1", first.Headers.GetValues("Authorization").Single());
        Assert.Equal("datos", first.Headers.GetValues("x-team").Single());
        Assert.Equal("abc", first.Headers.GetValues("x-trace").Single());

        // Las cabeceras de la petición reemplazan a las del proveedor, y una que no es de petición se ignora.
        await SendAsync(bedrock, handler, "amazon.nova-lite-v1:0", Request() with { Headers = new Dictionary<string, string> { ["x-team"] = "otro", ["Content-Type"] = "text/plain" } });
        Assert.Equal("otro", handler.Requests[2].Request.Headers.GetValues("x-team").Single());
        Assert.Equal("application/json", handler.Requests[2].Request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("Bearer key-2", handler.Requests[1].Request.Headers.GetValues("Authorization").Single());
    }

    // ------------------------------------------------------------------
    // Razonamiento
    // ------------------------------------------------------------------

    [Fact]
    public async Task ClaudeThinkingGoesInAdditionalModelRequestFieldsAndDropsSamplingParameters()
    {
        var (bedrock, handler) = Create();
        var request = Request(new BedrockRequestOptions { Thinking = BedrockThinking.Adaptive("summarized"), Effort = "medium" }) with { Temperature = 0.2, TopP = 0.9, MaxOutputTokens = 4000 };

        var (body, result) = await SendAsync(bedrock, handler, "us.anthropic.claude-opus-4-6-v1", request);

        var thinking = body["additionalModelRequestFields"]!["thinking"]!;
        Assert.Equal("adaptive", (string?)thinking["type"]);
        Assert.Equal("summarized", (string?)thinking["display"]);
        Assert.Equal("medium", (string?)body["outputConfig"]!["effort"]);
        Assert.Null(body["thinking"]); // la opción propia no llega al cuerpo
        Assert.Null(body["inferenceConfig"]!["temperature"]);
        Assert.Null(body["inferenceConfig"]!["topP"]);
        Assert.Equal(4000, (int?)body["inferenceConfig"]!["maxTokens"]);
        Assert.Contains(result.Warnings!, w => w.Contains("temperature", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThinkingBudgetIsSentToOlderClaudeAndBecomesAdaptiveWhereTheModelRejectsIt()
    {
        var (bedrock, handler) = Create();
        var request = Request(new BedrockRequestOptions { Thinking = BedrockThinking.Budget(2048) });

        var (older, olderResult) = await SendAsync(bedrock, handler, "anthropic.claude-haiku-4-5-20251001-v1:0", request);
        var (newer, newerResult) = await SendAsync(bedrock, handler, "global.anthropic.claude-opus-5-5", request);

        Assert.Equal("enabled", (string?)older["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Equal(2048, (int?)older["additionalModelRequestFields"]!["thinking"]!["budget_tokens"]);
        Assert.Empty(olderResult.Warnings!);
        Assert.Equal("adaptive", (string?)newer["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Null(newer["additionalModelRequestFields"]!["thinking"]!["budget_tokens"]);
        Assert.Single(newerResult.Warnings!);
    }

    [Fact]
    public async Task NovaThinkingUsesReasoningConfigWithTheEffort()
    {
        var (bedrock, handler) = Create();
        var request = Request(new BedrockRequestOptions { Thinking = BedrockThinking.Adaptive(), Effort = "low" });

        var (body, _) = await SendAsync(bedrock, handler, "us.amazon.nova-2-lite-v1:0", request);

        Assert.Equal("enabled", (string?)body["additionalModelRequestFields"]!["reasoningConfig"]!["type"]);
        Assert.Equal("low", (string?)body["additionalModelRequestFields"]!["reasoningConfig"]!["maxReasoningEffort"]);
        Assert.Null(body["outputConfig"]);
        Assert.Null(body["additionalModelRequestFields"]!["thinking"]);
    }

    [Fact]
    public async Task AnApplicationInferenceProfileNeedsTheFamilyToGetFamilySpecificBehaviour()
    {
        var (bedrock, handler) = Create(o => o.PromptCaching = BedrockPromptCaching.Auto);
        var request = Request(new BedrockRequestOptions { Thinking = BedrockThinking.Adaptive() });

        var (unknown, unknownResult) = await SendAsync(bedrock, handler, ProfileArn, request);
        handler.Json(Ok);
        await bedrock.Converse(ProfileArn, BedrockModelFamily.Anthropic).GenerateAsync(request, TestContext.Current.CancellationToken);
        var declared = handler.Requests[^1].Body;

        Assert.Null(unknown["additionalModelRequestFields"]);
        Assert.DoesNotContain("cachePoint", unknown.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(unknownResult.Warnings!, w => w.Contains("ModelFamily", StringComparison.Ordinal));
        Assert.Equal("adaptive", (string?)declared["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Contains("cachePoint", declared.ToJsonString(), StringComparison.Ordinal);

        // También se puede declarar una vez, en el proveedor: vale para los id que no nombran un modelo y solo para esos.
        var (withDefault, defaultHandler) = Create(o =>
        {
            o.ModelFamily = BedrockModelFamily.Anthropic;
            o.PromptCaching = BedrockPromptCaching.Auto;
        });
        var (body, _) = await SendAsync(withDefault, defaultHandler, ProfileArn, request);
        var (shortId, _) = await SendAsync(withDefault, defaultHandler, "abc123", request);
        var (llama, llamaResult) = await SendAsync(withDefault, defaultHandler, "us.meta.llama3-3-70b-instruct-v1:0", request);
        Assert.Equal("adaptive", (string?)body["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Equal("adaptive", (string?)shortId["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Null(llama["additionalModelRequestFields"]);
        Assert.DoesNotContain("cachePoint", llama.ToJsonString(), StringComparison.Ordinal);
        Assert.Single(llamaResult.Warnings!);
    }

    // ------------------------------------------------------------------
    // Reglas por modelo
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("global.anthropic.claude-opus-4-7", true)]
    [InlineData("us.anthropic.claude-opus-5-5", true)]
    [InlineData("global.anthropic.claude-sonnet-5", true)]
    [InlineData("anthropic.claude-haiku-5-5", true)]
    [InlineData("us.anthropic.claude-fable-5-2", true)]
    [InlineData("anthropic.claude-opus-4-6-v1", false)]
    [InlineData("anthropic.claude-sonnet-4-5-20250929-v1:0", false)]
    [InlineData("anthropic.claude-sonnet-4-20250514-v1:0", false)] // la fecha no es la versión menor
    [InlineData("anthropic.claude-haiku-4-5-20251001-v1:0", false)]
    [InlineData("anthropic.claude-3-7-sonnet-20250219-v1:0", false)]
    [InlineData("amazon.nova-pro-v1:0", false)]
    [InlineData(ProfileArn, false)]
    public async Task SamplingParametersAreOnlyDroppedForModelsThatRejectThem(string model, bool dropped)
    {
        var request = Request() with { Temperature = 0.3, TopP = 0.8 };

        var (body, warnings) = await BuildAsync(model, request);

        Assert.Equal(dropped, body["inferenceConfig"] is null);
        Assert.Equal(dropped ? 1 : 0, warnings.Count);
        if (!dropped)
        {
            Assert.Equal(0.3, (double?)body["inferenceConfig"]!["temperature"]);
            Assert.Equal(0.8, (double?)body["inferenceConfig"]!["topP"]);
        }
    }

    [Fact]
    public async Task AForcedToolChoiceFollowsWhatEachModelAccepts()
    {
        var request = Request() with
        {
            Tools = [new ToolDefinition("get_weather", "clima", JsonSchema.For<WeatherInput>())],
            ToolChoice = ToolChoice.Required,
        };

        var (accepts, acceptsWarnings) = await BuildAsync("us.anthropic.claude-opus-5", request);
        var (rejects, rejectsWarnings) = await BuildAsync("global.anthropic.claude-fable-5-2", request);
        var (needsOff, needsOffWarnings) = await BuildAsync("us.anthropic.claude-sonnet-5", request);
        var thinking = request with { ProviderOptions = BedrockOptions.Create(new BedrockRequestOptions { Thinking = BedrockThinking.Disabled }) };
        var (explicitOff, explicitWarnings) = await BuildAsync("us.anthropic.claude-sonnet-5", thinking);

        Assert.NotNull(accepts["toolConfig"]!["toolChoice"]!["any"]);
        Assert.Null(accepts["additionalModelRequestFields"]);
        Assert.Empty(acceptsWarnings);

        Assert.Null(rejects["toolConfig"]!["toolChoice"]); // auto
        Assert.Single(rejectsWarnings);

        Assert.NotNull(needsOff["toolConfig"]!["toolChoice"]!["any"]);
        Assert.Equal("disabled", (string?)needsOff["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Single(needsOffWarnings);

        Assert.Equal("disabled", (string?)explicitOff["additionalModelRequestFields"]!["thinking"]!["type"]);
        Assert.Empty(explicitWarnings); // ya lo pidió quien llama
    }

    // ------------------------------------------------------------------
    // Salida estructurada nativa
    // ------------------------------------------------------------------

    [Fact]
    public async Task NativeStructuredOutputSendsTheSchemaAndStrictTools()
    {
        var (bedrock, handler) = Create(o => o.StructuredOutput = BedrockStructuredOutput.Native);
        var request = Request() with
        {
            ResponseFormat = new ResponseFormat { Type = ResponseFormatType.Json, Schema = JsonSchema.For<WeatherInput>(), Name = "clima" },
            Tools = [new ToolDefinition("get_weather", "clima", JsonSchema.For<WeatherInput>()) { Strict = true }, new ToolDefinition("otra", null, JsonSchema.For<WeatherInput>())],
        };

        var (body, _) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-4-5-20250929-v1:0", request);
        var (instruction, _) = await SendAsync(bedrock, handler, "us.anthropic.claude-sonnet-4-5-20250929-v1:0", request with
        {
            ProviderOptions = BedrockOptions.Create(new BedrockRequestOptions { StructuredOutput = BedrockStructuredOutput.Instruction }),
        });

        var format = body["outputConfig"]!["textFormat"]!;
        Assert.Equal("json_schema", (string?)format["type"]);
        Assert.Equal("clima", (string?)format["structure"]!["jsonSchema"]!["name"]);
        var schema = JsonNode.Parse((string)format["structure"]!["jsonSchema"]!["schema"]!)!; // el esquema viaja como texto
        Assert.Equal("object", (string?)schema["type"]);
        Assert.False((bool)schema["additionalProperties"]!);
        Assert.Single((JsonArray)body["system"]!); // sin instrucción de JSON
        Assert.True((bool)body["toolConfig"]!["tools"]![0]!["toolSpec"]!["strict"]!);
        Assert.Null(body["toolConfig"]!["tools"]![1]!["toolSpec"]!["strict"]);

        Assert.Null(instruction["outputConfig"]);
        Assert.Equal(2, ((JsonArray)instruction["system"]!).Count);
        Assert.Null(instruction["toolConfig"]!["tools"]![0]!["toolSpec"]!["strict"]);
    }

    // ------------------------------------------------------------------
    // Contenido
    // ------------------------------------------------------------------

    [Fact]
    public async Task ImagesVideosAndDocumentsMapToTheirBlocksFromBytesOrS3()
    {
        var owner = new Dictionary<string, JsonElement> { [BedrockConverseLanguageModel.BucketOwnerKey] = JsonSerializer.SerializeToElement("111122223333") };
        var request = new LanguageModelRequest
        {
            Messages =
            [
                ModelMessage.User(
                    new ImagePart { Url = new Uri("s3://bucket/fotos/plano.png"), MediaType = "image/png", ProviderMetadata = owner },
                    new FilePart { Data = [1, 2, 3], MediaType = "image/jpeg" },
                    new FilePart { Data = [4, 5], MediaType = "video/quicktime" },
                    new FilePart { Url = new Uri("s3://bucket/videos/obra.mp4"), MediaType = "video/mp4" },
                    new FilePart { Url = new Uri("s3://bucket/docs/informe final.pdf"), MediaType = "application/pdf" },
                    new FilePart { Data = [6], MediaType = "application/pdf", Filename = "bases.pdf" },
                    new RawProviderPart("bedrock", JsonSerializer.SerializeToElement(new { guardContent = new { text = new { text = "revisa esto" } } })),
                    new RawProviderPart("otro", JsonSerializer.SerializeToElement(new { x = 1 }))),
            ],
            ProviderOptions = BedrockOptions.Create(new BedrockRequestOptions { DocumentCitations = true }),
        };

        var (body, _) = await BuildAsync("amazon.nova-pro-v1:0", request);
        var content = (JsonArray)body["messages"]![0]!["content"]!;

        Assert.Equal(7, content.Count);
        Assert.Equal("s3://bucket/fotos/plano.png", (string?)content[0]!["image"]!["source"]!["s3Location"]!["uri"]);
        Assert.Equal("111122223333", (string?)content[0]!["image"]!["source"]!["s3Location"]!["bucketOwner"]);
        Assert.Equal("jpeg", (string?)content[1]!["image"]!["format"]);
        Assert.Equal("AQID", (string?)content[1]!["image"]!["source"]!["bytes"]);
        Assert.Equal("mov", (string?)content[2]!["video"]!["format"]);
        Assert.Equal("s3://bucket/videos/obra.mp4", (string?)content[3]!["video"]!["source"]!["s3Location"]!["uri"]);
        Assert.Equal("mp4", (string?)content[3]!["video"]!["format"]);
        Assert.Equal("pdf", (string?)content[4]!["document"]!["format"]);
        Assert.Equal("informe final", (string?)content[4]!["document"]!["name"]);
        Assert.Null(content[4]!["document"]!["source"]!["s3Location"]!["bucketOwner"]);
        Assert.True((bool)content[4]!["document"]!["citations"]!["enabled"]!);
        Assert.Equal("bases", (string?)content[5]!["document"]!["name"]);
        Assert.Equal("revisa esto", (string?)content[6]!["guardContent"]!["text"]!["text"]);
        Assert.Null(body["documentCitations"]);
    }

    [Fact]
    public async Task AnHttpUrlIsStillRejected()
    {
        var request = new LanguageModelRequest { Messages = [ModelMessage.User(ImagePart.FromUrl("https://example.com/a.png"))] };

        await Assert.ThrowsAsync<NotSupportedException>(() => BuildAsync("amazon.nova-pro-v1:0", request));
    }

    // ------------------------------------------------------------------
    // Respuesta
    // ------------------------------------------------------------------

    [Fact]
    public async Task TheResponseCarriesCitationsMetadataAndTheRequestId()
    {
        var (bedrock, handler) = Create();
        handler.Json(
            """
            {"output":{"message":{"role":"assistant","content":[
              {"citationsContent":{"content":[{"text":"El plazo es "},{"text":"de 30 días."}],"citations":[{"title":"bases","sourceContent":[{"text":"30 días corridos"}],"location":{"documentPage":{"documentIndex":0,"start":4,"end":4}}}]}},
              {"text":" Fin."}]}},
             "stopReason":"guardrail_intervened",
             "usage":{"inputTokens":5,"outputTokens":7,"cacheWriteInputTokens":100,"cacheDetails":[{"ttl":"1h","inputTokens":100}]},
             "metrics":{"latencyMs":321},
             "serviceTier":{"type":"priority"},
             "performanceConfig":{"latency":"optimized"},
             "additionalModelResponseFields":{"stop_sequence":null},
             "trace":{"guardrail":{"actionReason":"bloqueado"},"promptRouter":{"invokedModelId":"anthropic.claude-haiku-4-5-20251001-v1:0"}}}
            """,
            headers: new Dictionary<string, string> { ["x-amzn-requestid"] = "req-123" });

        var result = await bedrock.Converse("arn:aws:bedrock:us-east-1:111122223333:default-prompt-router/anthropic.claude:1").GenerateAsync(Request(), TestContext.Current.CancellationToken);

        var cited = Assert.IsType<TextPart>(result.Content[0]);
        Assert.Equal("El plazo es de 30 días.", cited.Text);
        Assert.Equal("bases", cited.ProviderMetadata![BedrockConverseLanguageModel.CitationsKey][0].GetProperty("title").GetString());
        Assert.Equal(" Fin.", Assert.IsType<TextPart>(result.Content[1]).Text);
        Assert.Equal(FinishReason.ContentFilter, result.FinishReason);
        Assert.Equal("req-123", result.Response!.Id);
        Assert.Equal("anthropic.claude-haiku-4-5-20251001-v1:0", result.Response.ModelId);

        var metadata = result.ProviderMetadata!;
        Assert.Equal("guardrail_intervened", metadata[BedrockConverseLanguageModel.StopReasonKey].GetString());
        Assert.Equal("bloqueado", metadata[BedrockConverseLanguageModel.TraceKey].GetProperty("guardrail").GetProperty("actionReason").GetString());
        Assert.Equal(321, metadata[BedrockConverseLanguageModel.MetricsKey].GetProperty("latencyMs").GetInt32());
        Assert.Equal("priority", metadata[BedrockConverseLanguageModel.ServiceTierKey].GetString());
        Assert.Equal("optimized", metadata[BedrockConverseLanguageModel.PerformanceConfigKey].GetProperty("latency").GetString());
        Assert.Equal("1h", metadata[BedrockConverseLanguageModel.CacheDetailsKey][0].GetProperty("ttl").GetString());
        Assert.True(metadata.ContainsKey(BedrockConverseLanguageModel.AdditionalModelResponseFieldsKey));
    }

    [Fact]
    public async Task TheStreamStartsWithTheResponseMetadata()
    {
        var (bedrock, handler) = Create();
        handler.Bytes(
            [.. Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"Hola"}}"""), .. Event("messageStop", """{"stopReason":"end_turn"}""")],
            "application/vnd.amazon.eventstream");

        var parts = new List<StreamPart>();
        await foreach (var part in bedrock.Converse("amazon.nova-lite-v1:0").StreamAsync(Request(), TestContext.Current.CancellationToken))
        {
            parts.Add(part);
        }

        var metadata = Assert.IsType<ResponseMetadataPart>(parts[0]).Metadata;
        Assert.Equal("amazon.nova-lite-v1:0", metadata.ModelId);
        Assert.IsType<ModelFinishPart>(parts[^1]);
    }

    [Fact]
    public async Task TheProviderMetadataReachesTheResultOfGenerateTextAndStreamText()
    {
        var (bedrock, handler) = Create();
        handler.Json(
            """
            {"output":{"message":{"role":"assistant","content":[{"text":"Hola"}]}},"stopReason":"guardrail_intervened",
             "usage":{"inputTokens":3,"outputTokens":1},"trace":{"guardrail":{"actionReason":"bloqueado"}}}
            """);
        handler.Bytes(
            [
                .. Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"Hola"}}"""),
                .. Event("messageStop", """{"stopReason":"guardrail_intervened"}"""),
                .. Event("metadata", """{"usage":{"inputTokens":3,"outputTokens":1},"metrics":{"latencyMs":210},"trace":{"guardrail":{"actionReason":"bloqueado"},"promptRouter":{"invokedModelId":"amazon.nova-micro-v1:0"}}}"""),
            ],
            "application/vnd.amazon.eventstream");
        var options = new GenerateTextOptions { Model = bedrock.Converse("amazon.nova-lite-v1:0"), Prompt = "Hola" };

        var generated = await Ai.GenerateTextAsync(options);
        var streamed = await Ai.StreamText(options).Result;

        Assert.Equal("guardrail_intervened", generated.ProviderMetadata![BedrockConverseLanguageModel.StopReasonKey].GetString());
        Assert.Equal("bloqueado", generated.Steps[0].ProviderMetadata![BedrockConverseLanguageModel.TraceKey].GetProperty("guardrail").GetProperty("actionReason").GetString());
        Assert.Equal("guardrail_intervened", streamed.ProviderMetadata![BedrockConverseLanguageModel.StopReasonKey].GetString());
        Assert.Equal(210, streamed.ProviderMetadata![BedrockConverseLanguageModel.MetricsKey].GetProperty("latencyMs").GetInt32());
        Assert.Equal("bloqueado", streamed.ProviderMetadata![BedrockConverseLanguageModel.TraceKey].GetProperty("guardrail").GetProperty("actionReason").GetString());
        Assert.Equal("amazon.nova-micro-v1:0", streamed.Response!.ModelId); // el modelo que eligió el router
    }

    [Theory]
    [InlineData("validationException", 400, false)]
    [InlineData("accessDeniedException", 403, false)]
    [InlineData("resourceNotFoundException", 404, false)]
    [InlineData("modelTimeoutException", 408, true)]
    [InlineData("throttlingException", 429, true)]
    [InlineData("modelNotReadyException", 429, true)]
    [InlineData("serviceUnavailableException", 503, true)]
    [InlineData("internalServerException", 500, true)]
    [InlineData("modelStreamErrorException", 500, true)]
    public async Task StreamExceptionsMapToTheStatusThatDecidesTheRetry(string type, int status, bool retryable)
    {
        var (bedrock, handler) = Create();
        handler.Bytes(
            AwsEventStream.Encode(
                new Dictionary<string, string> { [":message-type"] = "exception", [":exception-type"] = type },
                Encoding.UTF8.GetBytes("""{"message":"detalle"}""")),
            "application/vnd.amazon.eventstream");

        var parts = new List<StreamPart>();
        await foreach (var part in bedrock.Converse("amazon.nova-lite-v1:0").StreamAsync(Request(), TestContext.Current.CancellationToken))
        {
            parts.Add(part);
        }

        var error = Assert.IsType<ApiCallException>(Assert.IsType<ErrorPart>(parts[^1]).Error);

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(retryable, error.IsRetryable);
    }

    // ------------------------------------------------------------------
    // Embeddings y reranking
    // ------------------------------------------------------------------

    [Fact]
    public async Task EmbeddingOptionsReachEachModelInItsOwnFormat()
    {
        var (bedrock, handler) = Create();
        handler.Json("""{"embedding":[0.1],"inputTextTokenCount":2}""")
            .Json("""{"embedding":[0.2],"inputTextTokenCount":2}""")
            .Json("""{"embeddings":[[0.3,0.4]],"response_type":"embeddings_floats"}""")
            .Json("""{"embeddings":{"float":[[0.5,0.6]]},"response_type":"embeddings_by_type"}""");
        var ct = TestContext.Current.CancellationToken;

        await bedrock.Embedding("amazon.titan-embed-text-v1").EmbedAsync(["a"], ct);
        await bedrock.EmbeddingModel("amazon.titan-embed-text-v2:0", new BedrockEmbeddingOptions { Dimensions = 512, Normalize = false }).EmbedAsync(["a"], ct);
        var v3 = await bedrock.EmbeddingModel("cohere.embed-multilingual-v3", new BedrockEmbeddingOptions { InputType = BedrockEmbeddingInputType.Query, Truncate = "END" }).EmbedAsync(["consulta"], ct);
        var v4 = await bedrock.EmbeddingModel("cohere.embed-v4:0", new BedrockEmbeddingOptions { Dimensions = 1024 }).EmbedAsync(["documento"], ct);

        Assert.Equal("""{"inputText":"a"}""", handler.Requests[0].Body.ToJsonString()); // Titan G1 solo acepta inputText
        Assert.Equal(512, (int?)handler.Requests[1].Body["dimensions"]);
        Assert.False((bool)handler.Requests[1].Body["normalize"]!);
        Assert.Equal("search_query", (string?)handler.Requests[2].Body["input_type"]);
        Assert.Equal("END", (string?)handler.Requests[2].Body["truncate"]);
        Assert.Null(handler.Requests[2].Body["output_dimension"]);
        Assert.Equal([0.3f, 0.4f], v3.Embeddings[0]);
        Assert.Equal("search_document", (string?)handler.Requests[3].Body["input_type"]);
        Assert.Equal(1024, (int?)handler.Requests[3].Body["output_dimension"]);
        Assert.Equal([0.5f, 0.6f], v4.Embeddings[0]);
    }

    [Fact]
    public async Task RerankCallsTheAgentRuntimeAndFollowsThePages()
    {
        var handler = new FakeHandler();
        var bedrock = new BedrockProvider(new BedrockProviderOptions
        {
            Region = "us-west-2",
            Credentials = new AwsCredentials("AKID", "SECRET"),
            HttpClient = new HttpClient(handler),
            Clock = () => Now,
        });
        handler.Json("""{"results":[{"index":2,"relevanceScore":0.91}],"nextToken":"t1"}""")
            .Json("""{"results":[{"index":0,"relevanceScore":0.42}]}""");

        var result = await Ai.RerankAsync(bedrock.Reranking(), "plazo de la obra", ["uno", "dos", "tres"], topN: 2, cancellationToken: TestContext.Current.CancellationToken);

        var (request, body) = handler.Requests[0];
        Assert.Equal("https://bedrock-agent-runtime.us-west-2.amazonaws.com/rerank", request.RequestUri!.AbsoluteUri);
        Assert.Contains("/us-west-2/bedrock/aws4_request", request.Headers.GetValues("Authorization").Single(), StringComparison.Ordinal);
        Assert.Equal("TEXT", (string?)body["queries"]![0]!["type"]);
        Assert.Equal("plazo de la obra", (string?)body["queries"]![0]!["textQuery"]!["text"]);
        Assert.Equal(3, ((JsonArray)body["sources"]!).Count);
        Assert.Equal("INLINE", (string?)body["sources"]![1]!["type"]);
        Assert.Equal("TEXT", (string?)body["sources"]![1]!["inlineDocumentSource"]!["type"]);
        Assert.Equal("dos", (string?)body["sources"]![1]!["inlineDocumentSource"]!["textDocument"]!["text"]);
        var configuration = body["rerankingConfiguration"]!;
        Assert.Equal("BEDROCK_RERANKING_MODEL", (string?)configuration["type"]);
        Assert.Equal(2, (int?)configuration["bedrockRerankingConfiguration"]!["numberOfResults"]);
        Assert.Equal(
            "arn:aws:bedrock:us-west-2::foundation-model/cohere.rerank-v3-5:0",
            (string?)configuration["bedrockRerankingConfiguration"]!["modelConfiguration"]!["modelArn"]);
        Assert.Equal("t1", (string?)handler.Requests[1].Body["nextToken"]);
        Assert.Equal(["tres", "uno"], result.RerankedDocuments);
        Assert.Equal(0.91, result.Ranking[0].Score);
    }

    // ------------------------------------------------------------------
    // SigV4 para otros clientes
    // ------------------------------------------------------------------

    [Fact]
    public async Task TheSigV4HandlerLetsTheAnthropicProviderCallClaudeInAmazonBedrock()
    {
        var handler = new FakeHandler();
        handler.Json("""{"id":"msg_1","type":"message","role":"assistant","model":"anthropic.claude-opus-5-5","content":[{"type":"text","text":"Hola"}],"stop_reason":"end_turn","usage":{"input_tokens":3,"output_tokens":2}}""");
        var signer = new AwsSigV4Handler("us-east-1", "bedrock-mantle", _ => ValueTask.FromResult(new AwsCredentials("AKID", "SECRET", "TOKEN")), handler) { Clock = () => Now };
        var claude = new AnthropicProvider(o =>
        {
            o.BaseUrl = "https://bedrock-mantle.us-east-1.api.aws/anthropic/v1";
            o.ApiKey = "sigv4";
            o.HttpClient = new HttpClient(signer);
        });

        var result = await Ai.GenerateTextAsync(new GenerateTextOptions { Model = claude["anthropic.claude-opus-5-5"], Prompt = "Hola" });

        var request = handler.Requests[0].Request;
        Assert.Equal("Hola", result.Text);
        Assert.Equal("https://bedrock-mantle.us-east-1.api.aws/anthropic/v1/messages", request.RequestUri!.AbsoluteUri);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKID/20261204/us-east-1/bedrock-mantle/aws4_request", request.Headers.GetValues("Authorization").Single(), StringComparison.Ordinal);
        Assert.Equal("TOKEN", request.Headers.GetValues("x-amz-security-token").Single());
        Assert.False(request.Headers.Contains("x-api-key")); // la firma reemplaza a la clave
        Assert.Equal("anthropic.claude-opus-5-5", (string?)handler.Requests[0].Body["model"]);
    }
}
