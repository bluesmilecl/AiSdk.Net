using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiSdk.Http;
using AiSdk.Internal;

namespace AiSdk.Bedrock;

/// <summary>Model over the Bedrock Converse API (<c>/converse</c> and <c>/converse-stream</c>).</summary>
public sealed class BedrockConverseLanguageModel : ILanguageModel
{
    public const string SignatureKey = "bedrock.signature";
    public const string RedactedContentKey = "bedrock.redactedContent";

    /// <summary>Provider metadata of a result: the stop reason as Bedrock reports it (e.g. <c>guardrail_intervened</c>).</summary>
    public const string StopReasonKey = "bedrock.stopReason";

    /// <summary>Provider metadata of a result: the guardrail assessment and the model a prompt router invoked (<c>trace</c>).</summary>
    public const string TraceKey = "bedrock.trace";

    /// <summary>Provider metadata of a result: <c>metrics</c> (<c>latencyMs</c>).</summary>
    public const string MetricsKey = "bedrock.metrics";

    /// <summary>Provider metadata of a result: the service tier that served the request.</summary>
    public const string ServiceTierKey = "bedrock.serviceTier";

    /// <summary>Provider metadata of a result: the latency mode that served the request (<c>performanceConfig</c>).</summary>
    public const string PerformanceConfigKey = "bedrock.performanceConfig";

    /// <summary>Provider metadata of a result: the fields requested with <c>additionalModelResponseFieldPaths</c>.</summary>
    public const string AdditionalModelResponseFieldsKey = "bedrock.additionalModelResponseFields";

    /// <summary>Provider metadata of a result: cache writes by lifetime (<c>usage.cacheDetails</c>).</summary>
    public const string CacheDetailsKey = "bedrock.cacheDetails";

    /// <summary>Provider metadata of a text generated with document citations: the citations that support it.</summary>
    public const string CitationsKey = "bedrock.citations";

    /// <summary>
    /// Provider metadata of an image or a file given as an <c>s3://</c> URL: the AWS account that owns the bucket, when
    /// it is not the caller's (<c>s3Location.bucketOwner</c>).
    /// </summary>
    public const string BucketOwnerKey = "bedrock.bucketOwner";

    /// <summary>Key of <c>ProviderOptions["bedrock"]</c> that overrides the prompt caching mode for one request.</summary>
    internal const string PromptCachingOption = "promptCaching";

    /// <summary>Key of <c>ProviderOptions["bedrock"]</c> that overrides the prompt cache lifetime for one request.</summary>
    internal const string PromptCacheTtlOption = "promptCacheTtl";

    /// <summary>Key of <c>ProviderOptions["bedrock"]</c> that overrides how a JSON response format is requested.</summary>
    internal const string StructuredOutputOption = "structuredOutput";

    /// <summary>Key of <c>ProviderOptions["bedrock"]</c> with the reasoning configuration (<c>type</c>, <c>budgetTokens</c>, <c>display</c>).</summary>
    internal const string ThinkingOption = "thinking";

    /// <summary>Key of <c>ProviderOptions["bedrock"]</c> that enables citations on the documents of the request.</summary>
    internal const string DocumentCitationsOption = "documentCitations";

    /// <summary>Maximum number of cache checkpoints per Converse request.</summary>
    private const int MaxCachePoints = 4;

    private readonly BedrockProvider _provider;
    private readonly BedrockModelFamily _family;

    internal BedrockConverseLanguageModel(string modelId, BedrockProvider provider, BedrockModelFamily family = BedrockModelFamily.Auto)
    {
        ModelId = modelId;
        _provider = provider;
        _family = family;
    }

    public string Provider => _provider.Name;

    public string ModelId { get; }

    public async Task<LanguageModelResult> GenerateAsync(LanguageModelRequest request, CancellationToken cancellationToken = default)
    {
        var (body, warnings) = BuildBody(request, ModelId, _provider.PromptCaching, _provider.PromptCacheTtl, _family, _provider.StructuredOutput);

        // streamProcessingMode solo existe en ConverseStream: en Converse sería un error de validación.
        (body["guardrailConfig"] as JsonObject)?.Remove("streamProcessingMode");
        using var http = await _provider.CreateRequestAsync(_provider.ModelUrl(ModelId, "converse"), body, stream: false, cancellationToken, request.Headers).ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(_provider.Http, http, stream: false, cancellationToken).ConfigureAwait(false);
        var json = await ProviderHttp.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseResponse(json, RequestId(response), ModelId) with { Warnings = warnings };
    }

    public async IAsyncEnumerable<StreamPart> StreamAsync(LanguageModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (body, _) = BuildBody(request, ModelId, _provider.PromptCaching, _provider.PromptCacheTtl, _family, _provider.StructuredOutput);
        using var http = await _provider.CreateRequestAsync(_provider.ModelUrl(ModelId, "converse-stream"), body, stream: true, cancellationToken, request.Headers).ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(_provider.Http, http, stream: true, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var requestId = RequestId(response);
        yield return new ResponseMetadataPart(new ResponseMetadata(requestId, ModelId, DateTimeOffset.UtcNow));

        var tools = new Dictionary<int, (string Id, string Name, StringBuilder Input)>();
        var signatures = new Dictionary<int, string>();
        var redacted = new Dictionary<int, string>();
        var reasoningBlocks = new HashSet<int>();
        var finish = FinishReason.Unknown;
        var usage = Usage.Empty;
        var metadata = new Dictionary<string, JsonElement>();

        await foreach (var message in AwsEventStream.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            if (message.MessageType == "exception" || message.MessageType == "error")
            {
                var text = message.PayloadText;
                var detail = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text;
                var type = message.ExceptionType ?? message.Headers.GetValueOrDefault(":error-code") ?? "error";
                yield return new ErrorPart(new ApiCallException($"{type}: {detail}", StreamErrorStatus(type), text, http.RequestUri));
                yield break;
            }

            if (JsonNode.Parse(message.Payload) is not JsonObject evt)
            {
                continue;
            }

            var index = (int?)evt["contentBlockIndex"] ?? 0;
            switch (message.EventType)
            {
                case "contentBlockStart":
                    if (evt["start"]?["toolUse"] is JsonObject start)
                    {
                        var entry = ((string?)start["toolUseId"] ?? Guid.NewGuid().ToString("N"), (string?)start["name"] ?? string.Empty, new StringBuilder());
                        tools[index] = entry;
                        yield return new ToolInputStartPart(entry.Item1, entry.Item2);
                    }

                    break;

                case "contentBlockDelta":
                    var delta = evt["delta"] as JsonObject ?? [];
                    if ((string?)delta["text"] is { Length: > 0 } textDelta)
                    {
                        yield return new TextDeltaPart($"text-{index}", textDelta);
                    }
                    else if (delta["toolUse"]?["input"] is JsonValue inputValue && tools.TryGetValue(index, out var tool))
                    {
                        var partial = inputValue.GetValue<string>();
                        tool.Input.Append(partial);
                        yield return new ToolInputDeltaPart(tool.Id, partial);
                    }
                    else if (delta["reasoningContent"] is JsonObject reasoning)
                    {
                        reasoningBlocks.Add(index);
                        if ((string?)reasoning["text"] is { Length: > 0 } reasoningText)
                        {
                            yield return new ReasoningDeltaPart($"reasoning-{index}", reasoningText);
                        }

                        if ((string?)reasoning["signature"] is { } signature)
                        {
                            signatures[index] = signature;
                        }

                        if ((string?)reasoning["redactedContent"] is { } redactedContent)
                        {
                            redacted[index] = redactedContent;
                        }
                    }

                    break;

                case "contentBlockStop":
                    if (tools.Remove(index, out var finished))
                    {
                        var ok = JsonUtil.TryParseElement(finished.Input.ToString(), out var input);
                        yield return new ToolCallStreamPart(new ToolCallPart(finished.Id, finished.Name, input) { InvalidInput = !ok });
                    }
                    else if (reasoningBlocks.Remove(index))
                    {
                        yield return new ReasoningEndPart($"reasoning-{index}")
                        {
                            ProviderMetadata = ReasoningMetadata(signatures.GetValueOrDefault(index), redacted.GetValueOrDefault(index)),
                        };
                    }

                    break;

                case "messageStop":
                    finish = MapStopReason((string?)evt["stopReason"]);
                    AddMetadata(metadata, StopReasonKey, evt["stopReason"]);
                    AddMetadata(metadata, AdditionalModelResponseFieldsKey, evt["additionalModelResponseFields"]);
                    break;

                case "metadata":
                    if (evt["usage"] is JsonObject u)
                    {
                        usage = ParseUsage(u);
                    }

                    AddResponseMetadata(metadata, evt);

                    // Con un prompt router, el modelo que respondió recién se conoce al final.
                    if ((string?)evt["trace"]?["promptRouter"]?["invokedModelId"] is { } invokedModelId)
                    {
                        yield return new ResponseMetadataPart(new ResponseMetadata(requestId, invokedModelId, DateTimeOffset.UtcNow));
                    }

                    break;
            }
        }

        yield return new ModelFinishPart(finish, usage) { ProviderMetadata = metadata.Count > 0 ? metadata : null };
    }

    private static string? RequestId(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-amzn-requestid", out var values) ? values.FirstOrDefault() : null;

    /// <summary>
    /// HTTP status equivalent to an exception event of the stream, which decides whether it is retried: a validation
    /// or permissions error is not; throttling, timeouts and service errors are. <c>modelStreamErrorException</c> stays
    /// retryable (500): Bedrock asks to retry it.
    /// </summary>
    private static int StreamErrorStatus(string type)
    {
        var name = type.ToUpperInvariant();
        return name switch
        {
            _ when name.Contains("VALIDATION", StringComparison.Ordinal) => 400,
            _ when name.Contains("ACCESSDENIED", StringComparison.Ordinal) => 403,
            _ when name.Contains("RESOURCENOTFOUND", StringComparison.Ordinal) => 404,
            _ when name.Contains("MODELTIMEOUT", StringComparison.Ordinal) => 408,
            _ when name.Contains("THROTTLING", StringComparison.Ordinal) || name.Contains("MODELNOTREADY", StringComparison.Ordinal) => 429,
            _ when name.Contains("SERVICEUNAVAILABLE", StringComparison.Ordinal) => 503,
            _ => 500,
        };
    }

    // ------------------------------------------------------------------
    // Petición
    // ------------------------------------------------------------------

    internal static (JsonObject Body, List<string> Warnings) BuildBody(
        LanguageModelRequest request,
        string modelId = "",
        BedrockPromptCaching caching = BedrockPromptCaching.Disabled,
        BedrockPromptCacheTtl cacheTtl = BedrockPromptCacheTtl.FiveMinutes,
        BedrockModelFamily family = BedrockModelFamily.Auto,
        BedrockStructuredOutput structuredOutput = BedrockStructuredOutput.Instruction)
    {
        var warnings = new List<string>();
        var model = BedrockModelInfo.Parse(modelId, family);

        // Las opciones propias (caché, salida estructurada, razonamiento, citas) no van al cuerpo: el resto de
        // ProviderOptions["bedrock"] sí, tal cual, al final.
        var extra = request.ProviderOptions?.For("bedrock")?.DeepClone().AsObject();
        if (TakeEnum<BedrockPromptCaching>(extra, PromptCachingOption) is { } requestCaching)
        {
            caching = requestCaching;
        }

        if (TakeEnum<BedrockPromptCacheTtl>(extra, PromptCacheTtlOption) is { } requestTtl)
        {
            cacheTtl = requestTtl;
        }

        if (TakeEnum<BedrockStructuredOutput>(extra, StructuredOutputOption) is { } requestStructuredOutput)
        {
            structuredOutput = requestStructuredOutput;
        }

        var thinking = extra?[ThinkingOption] as JsonObject;
        extra?.Remove(ThinkingOption);
        var citations = extra?[DocumentCitationsOption] is JsonValue citationsValue && citationsValue.TryGetValue<bool>(out var enabled) && enabled;
        extra?.Remove(DocumentCitationsOption);

        var body = new JsonObject { ["messages"] = ConvertMessages(request.Messages, citations) };

        var system = new JsonArray();
        foreach (var message in request.Messages.Where(m => m.Role == ChatRole.System))
        {
            system.Add(new JsonObject { ["text"] = message.Text });
        }

        // Con salida estructurada nativa el esquema va en outputConfig.textFormat; si no (o sin esquema), se pide por
        // instrucción y la salida se valida al parsear (Output.Object<T>).
        var native = structuredOutput == BedrockStructuredOutput.Native;
        if (request.ResponseFormat is { Type: ResponseFormatType.Json } format)
        {
            if (native && format.Schema is { } nativeSchema)
            {
                var jsonSchema = new JsonObject { ["schema"] = JsonSchema.ToStrict(nativeSchema).GetRawText() };
                if (format.Name is not null)
                {
                    jsonSchema["name"] = format.Name;
                }

                if (format.Description is not null)
                {
                    jsonSchema["description"] = format.Description;
                }

                body["outputConfig"] = new JsonObject
                {
                    ["textFormat"] = new JsonObject { ["type"] = "json_schema", ["structure"] = new JsonObject { ["jsonSchema"] = jsonSchema } },
                };
            }
            else
            {
                var instruction = format.Schema is { } schema
                    ? string.Format(CultureInfo.CurrentCulture, Resources.Strings.Converse_JsonSchemaInstruction, schema.GetRawText())
                    : Resources.Strings.Converse_JsonInstruction;
                system.Add(new JsonObject { ["text"] = instruction });
            }
        }

        if (system.Count > 0)
        {
            body["system"] = system;
        }

        var inference = new JsonObject();
        if (request.MaxOutputTokens is { } max)
        {
            inference["maxTokens"] = max;
        }

        if (request.Temperature is { } temperature)
        {
            inference["temperature"] = temperature;
        }

        if (request.TopP is { } topP)
        {
            inference["topP"] = topP;
        }

        if (request.StopSequences is { Count: > 0 } stop)
        {
            inference["stopSequences"] = new JsonArray(stop.Select(s => (JsonNode?)s).ToArray());
        }

        if (request.TopK is not null || request.Seed is not null || request.PresencePenalty is not null || request.FrequencyPenalty is not null)
        {
            warnings.Add(Resources.Strings.Converse_SamplingOptionsNotSupported);
        }

        var additional = new JsonObject();
        var userSetThinking = thinking is not null || extra?["additionalModelRequestFields"]?["thinking"] is not null;
        AddThinking(thinking, model, modelId, extra, additional, warnings);

        // Claude rechaza temperature y topP mientras razona, y los modelos recientes los rechazan siempre: se omiten
        // con una advertencia en vez de dejar que la petición falle con un error de validación.
        var reasons = (string?)additional["thinking"]?["type"] is "enabled" or "adaptive";
        if ((model.RejectsSamplingParameters || reasons) && (inference.Remove("temperature") | inference.Remove("topP")))
        {
            warnings.Add(string.Format(
                CultureInfo.CurrentCulture,
                model.RejectsSamplingParameters ? Resources.Strings.Converse_SamplingRemovedForModel : Resources.Strings.Converse_SamplingRemovedForThinking,
                modelId));
        }

        if (inference.Count > 0)
        {
            body["inferenceConfig"] = inference;
        }

        var functionTools = request.Tools?.Where(t => !t.IsProviderTool).ToList() ?? [];
        if (request.Tools?.Any(t => t.IsProviderTool) == true)
        {
            warnings.Add(Resources.Strings.Converse_ProviderToolsSkipped);
        }

        if (functionTools.Count > 0)
        {
            var toolConfig = new JsonObject
            {
                ["tools"] = new JsonArray(functionTools.Select(t =>
                {
                    var strict = native && t.Strict;
                    var spec = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["inputSchema"] = new JsonObject { ["json"] = JsonUtil.ToNode(strict ? JsonSchema.ToStrict(t.InputSchema) : t.InputSchema) },
                    };
                    if (t.Description is not null)
                    {
                        spec["description"] = t.Description;
                    }

                    if (strict)
                    {
                        spec["strict"] = true;
                    }

                    return (JsonNode?)new JsonObject { ["toolSpec"] = spec };
                }).ToArray()),
            };

            var forced = request.ToolChoice?.Kind is ToolChoiceKind.Required or ToolChoiceKind.Tool;
            if (forced && model.RejectsForcedToolChoice)
            {
                // El modelo no admite forzar una herramienta: con auto la petición funciona y la instrucción decide.
                warnings.Add(string.Format(CultureInfo.CurrentCulture, Resources.Strings.Converse_ForcedToolChoiceNotSupported, modelId));
                forced = false;
            }

            switch (forced ? request.ToolChoice?.Kind : null)
            {
                case ToolChoiceKind.Required:
                    toolConfig["toolChoice"] = new JsonObject { ["any"] = new JsonObject() };
                    break;
                case ToolChoiceKind.Tool:
                    toolConfig["toolChoice"] = new JsonObject { ["tool"] = new JsonObject { ["name"] = request.ToolChoice!.ToolName } };
                    break;
            }

            if (request.ToolChoice?.Kind == ToolChoiceKind.None)
            {
                // Bedrock exige toolConfig si el historial tiene llamadas a herramientas: se mantiene en modo auto.
                warnings.Add(Resources.Strings.Converse_ToolChoiceNoneNotSupported);
            }

            if (forced && model.ForcedToolChoiceNeedsThinkingDisabled && !userSetThinking)
            {
                additional["thinking"] = new JsonObject { ["type"] = "disabled" };
                warnings.Add(string.Format(CultureInfo.CurrentCulture, Resources.Strings.Converse_ThinkingDisabledForToolChoice, modelId));
            }

            body["toolConfig"] = toolConfig;
        }

        if (additional.Count > 0)
        {
            body["additionalModelRequestFields"] = additional;
        }

        AddCachePoints(body, CacheTargetsFor(modelId, caching, model.Family), cacheTtl);
        JsonUtil.DeepMerge(body, extra);
        return (body, warnings);
    }

    /// <summary>Reads and removes an enum option of <c>ProviderOptions["bedrock"]</c> that must not reach the body.</summary>
    private static T? TakeEnum<T>(JsonObject? extra, string key)
        where T : struct, Enum
    {
        if (extra is null || !extra.Remove(key, out var node))
        {
            return null;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text) && Enum.TryParse<T>(text, ignoreCase: true, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Translates the reasoning configuration to the model family: Claude takes <c>thinking</c> and Amazon Nova
    /// <c>reasoningConfig</c>, both inside <c>additionalModelRequestFields</c>.
    /// </summary>
    private static void AddThinking(JsonObject? thinking, BedrockModelInfo model, string modelId, JsonObject? extra, JsonObject additional, List<string> warnings)
    {
        if (thinking is null)
        {
            return;
        }

        var type = (string?)thinking["type"] ?? "adaptive";
        switch (model.Family)
        {
            case BedrockModelFamily.Anthropic:
                var claude = new JsonObject { ["type"] = type };
                if (type == "enabled" && model.RejectsThinkingBudget)
                {
                    claude["type"] = "adaptive";
                    warnings.Add(string.Format(CultureInfo.CurrentCulture, Resources.Strings.Converse_ThinkingBudgetNotSupported, modelId));
                }
                else if (type == "enabled")
                {
                    claude["budget_tokens"] = (int?)thinking["budgetTokens"] ?? 1024;
                }

                if (type != "disabled" && (string?)thinking["display"] is { } display)
                {
                    claude["display"] = display;
                }

                additional["thinking"] = claude;
                break;

            case BedrockModelFamily.AmazonNova:
                var nova = new JsonObject { ["type"] = type == "disabled" ? "disabled" : "enabled" };
                if (type != "disabled")
                {
                    // En Nova el esfuerzo es el del razonamiento: no va en outputConfig.
                    var outputConfig = extra?["outputConfig"] as JsonObject;
                    nova["maxReasoningEffort"] = (string?)outputConfig?["effort"] ?? "medium";
                    outputConfig?.Remove("effort");
                    if (outputConfig is { Count: 0 })
                    {
                        extra!.Remove("outputConfig");
                    }
                }

                additional["reasoningConfig"] = nova;
                break;

            default:
                warnings.Add(string.Format(CultureInfo.CurrentCulture, Resources.Strings.Converse_ThinkingFamilyUnknown, modelId));
                break;
        }
    }

    /// <summary>Sections of a Converse request that accept a <c>cachePoint</c> for a model.</summary>
    [Flags]
    internal enum CacheTargets
    {
        None = 0,
        Tools = 1,
        System = 2,
        Messages = 4,

        /// <summary>The model accepts <c>"ttl": "1h"</c>.</summary>
        LongTtl = 8,
        All = Tools | System | Messages | LongTtl,
    }

    /// <summary>
    /// Where checkpoints go for <paramref name="modelId"/> (also an inference profile such as <c>us.anthropic.…</c> or
    /// a foundation model ARN). With <see cref="BedrockPromptCaching.Auto"/>, only models that accept them: an
    /// unsupported field returns a <c>ValidationException</c>. <paramref name="family"/> is the family the caller
    /// declared, used when the id does not reveal it.
    /// </summary>
    internal static CacheTargets CacheTargetsFor(string modelId, BedrockPromptCaching caching, BedrockModelFamily family = BedrockModelFamily.Auto)
    {
        if (caching == BedrockPromptCaching.Disabled)
        {
            return CacheTargets.None;
        }

        if (caching == BedrockPromptCaching.Enabled)
        {
            return CacheTargets.All;
        }

        var id = modelId.ToUpperInvariant();
        if (id.Contains("ANTHROPIC.CLAUDE", StringComparison.Ordinal))
        {
            // Claude 3 (Haiku, Sonnet, Opus), Claude 3.5 Sonnet, Claude 2 and Instant do not support prompt caching on Bedrock.
            string[] legacy = ["CLAUDE-INSTANT", "CLAUDE-V2", "CLAUDE-3-HAIKU", "CLAUDE-3-SONNET", "CLAUDE-3-OPUS", "CLAUDE-3-5-SONNET"];
            return legacy.Any(l => id.Contains("ANTHROPIC." + l, StringComparison.Ordinal)) ? CacheTargets.None : CacheTargets.All;
        }

        // Amazon Nova: checkpoints in system and messages (not in tools) and only the 5-minute TTL.
        if (id.Contains("AMAZON.NOVA", StringComparison.Ordinal))
        {
            return CacheTargets.System | CacheTargets.Messages;
        }

        // The id reveals nothing (an application inference profile ARN): the declared family decides.
        return family switch
        {
            BedrockModelFamily.Anthropic => CacheTargets.All,
            BedrockModelFamily.AmazonNova => CacheTargets.System | CacheTargets.Messages,
            _ => CacheTargets.None,
        };
    }

    /// <summary>
    /// Adds up to <see cref="MaxCachePoints"/> checkpoints, in the order Bedrock evaluates the prefix
    /// (<c>tools</c> → <c>system</c> → <c>messages</c>): after the tool definitions, after the system prompt, at the end of
    /// the last user turn (the next request reads the whole conversation so far) and at the end of the previous user
    /// turn (it guarantees a read even when the last turn added many blocks; Bedrock only looks ~20 blocks back from a
    /// checkpoint). A checkpoint whose prefix is below the model's minimum (512 to 4,096 tokens) is ignored by Bedrock.
    /// </summary>
    private static void AddCachePoints(JsonObject body, CacheTargets targets, BedrockPromptCacheTtl ttl)
    {
        if (targets == CacheTargets.None)
        {
            return;
        }

        var longTtl = ttl == BedrockPromptCacheTtl.OneHour && targets.HasFlag(CacheTargets.LongTtl);
        JsonObject CachePoint()
        {
            var point = new JsonObject { ["type"] = "default" };
            if (longTtl)
            {
                point["ttl"] = "1h";
            }

            return new JsonObject { ["cachePoint"] = point };
        }

        var used = 0;
        if (targets.HasFlag(CacheTargets.Tools) && body["toolConfig"]?["tools"] is JsonArray { Count: > 0 } tools)
        {
            tools.Add(CachePoint());
            used++;
        }

        if (targets.HasFlag(CacheTargets.System) && body["system"] is JsonArray { Count: > 0 } system)
        {
            system.Add(CachePoint());
            used++;
        }

        if (targets.HasFlag(CacheTargets.Messages) && body["messages"] is JsonArray messages)
        {
            // El último turno del usuario y el anterior (o solo el último si no quedan checkpoints).
            var userTurns = messages.OfType<JsonObject>()
                .Where(m => (string?)m["role"] == "user" && m["content"] is JsonArray { Count: > 0 })
                .Reverse()
                .Take(Math.Min(2, MaxCachePoints - used))
                .ToList();
            foreach (var turn in userTurns)
            {
                ((JsonArray)turn["content"]!).Add(CachePoint());
            }
        }
    }

    private static JsonArray ConvertMessages(IReadOnlyList<ModelMessage> messages, bool citations)
    {
        var result = new JsonArray();
        JsonObject? current = null;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                continue;
            }

            var role = message.Role == ChatRole.Assistant ? "assistant" : "user";
            var blocks = message.Content.Select(p => ConvertPart(p, citations)).OfType<JsonObject>().ToList();
            if (blocks.Count == 0)
            {
                continue;
            }

            if (current is not null && (string?)current["role"] == role)
            {
                var content = (JsonArray)current["content"]!;
                blocks.ForEach(content.Add);
            }
            else
            {
                current = new JsonObject { ["role"] = role, ["content"] = new JsonArray(blocks.Cast<JsonNode?>().ToArray()) };
                result.Add(current);
            }
        }

        return result;
    }

    private static string? Meta(ContentPart part, string key) =>
        part.ProviderMetadata?.TryGetValue(key, out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonObject? ConvertPart(ContentPart part, bool citations)
    {
        switch (part)
        {
            case TextPart { Text.Length: > 0 } t:
                return new JsonObject { ["text"] = t.Text };

            case ImagePart i:
                return new JsonObject
                {
                    ["image"] = new JsonObject
                    {
                        ["format"] = Format(i.MediaType),
                        ["source"] = Source(i, i.Data, i.Url) ?? throw new NotSupportedException(Resources.Strings.Converse_ImagesAsBytesOnly),
                    },
                };

            // Un FilePart con una imagen o un vídeo no es un documento: va en su propio tipo de bloque.
            case FilePart f when f.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                return new JsonObject
                {
                    ["image"] = new JsonObject
                    {
                        ["format"] = Format(f.MediaType),
                        ["source"] = Source(f, f.Data, f.Url) ?? throw new NotSupportedException(Resources.Strings.Converse_ImagesAsBytesOnly),
                    },
                };

            case FilePart f when f.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase):
                return new JsonObject
                {
                    ["video"] = new JsonObject
                    {
                        ["format"] = VideoFormat(f.MediaType),
                        ["source"] = Source(f, f.Data, f.Url) ?? throw new NotSupportedException(Resources.Strings.Converse_DocumentsAsBytesOnly),
                    },
                };

            case FilePart f:
                var document = new JsonObject
                {
                    ["format"] = Format(f.MediaType),
                    ["name"] = DocumentName(f.Filename ?? (f.Url?.Segments.LastOrDefault() is { } segment ? Uri.UnescapeDataString(segment) : null)),
                    ["source"] = Source(f, f.Data, f.Url) ?? throw new NotSupportedException(Resources.Strings.Converse_DocumentsAsBytesOnly),
                };
                if (citations)
                {
                    document["citations"] = new JsonObject { ["enabled"] = true };
                }

                return new JsonObject { ["document"] = document };

            case ReasoningPart r when Meta(r, RedactedContentKey) is { } redactedContent:
                return new JsonObject { ["reasoningContent"] = new JsonObject { ["redactedContent"] = redactedContent } };

            case ReasoningPart r when Meta(r, SignatureKey) is { } signature:
                return new JsonObject
                {
                    ["reasoningContent"] = new JsonObject { ["reasoningText"] = new JsonObject { ["text"] = r.Text, ["signature"] = signature } },
                };

            case ToolCallPart { ProviderExecuted: false } c:
                return new JsonObject { ["toolUse"] = new JsonObject { ["toolUseId"] = c.ToolCallId, ["name"] = c.ToolName, ["input"] = JsonUtil.ToNode(c.Input) } };

            case ToolResultPart { ProviderExecuted: false } r:
                JsonObject content = r.Output.ValueKind switch
                {
                    JsonValueKind.String => new JsonObject { ["text"] = r.Output.GetString() },
                    JsonValueKind.Object => new JsonObject { ["json"] = JsonUtil.ToNode(r.Output) },
                    _ => new JsonObject { ["json"] = new JsonObject { ["result"] = JsonUtil.ToNode(r.Output) } },
                };
                var toolResult = new JsonObject { ["toolUseId"] = r.ToolCallId, ["content"] = new JsonArray(content) };
                if (r.IsError)
                {
                    toolResult["status"] = "error";
                }

                return new JsonObject { ["toolResult"] = toolResult };

            // Bloque de Converse tal cual (guardContent, searchResult, un cachePoint propio...).
            case RawProviderPart { Provider: "bedrock", Data.ValueKind: JsonValueKind.Object } raw:
                return JsonUtil.ToNode(raw.Data) as JsonObject;

            default:
                return null;
        }
    }

    /// <summary>Source of an image, a document or a video: the bytes, or an object in Amazon S3 (<c>s3://bucket/key</c>).</summary>
    private static JsonObject? Source(ContentPart part, byte[]? data, Uri? url)
    {
        if (data is not null)
        {
            return new JsonObject { ["bytes"] = Convert.ToBase64String(data) };
        }

        if (url is not { Scheme: "s3" })
        {
            return null;
        }

        var location = new JsonObject { ["uri"] = url.OriginalString };
        if (Meta(part, BucketOwnerKey) is { } owner)
        {
            location["bucketOwner"] = owner;
        }

        return new JsonObject { ["s3Location"] = location };
    }

    private static string VideoFormat(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "video/quicktime" => "mov",
        "video/x-matroska" => "mkv",
        "video/x-flv" => "flv",
        "video/x-ms-wmv" => "wmv",
        "video/3gpp" => "three_gp",
        var other => other.Split('/').Last(),
    };

    private static string Format(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => "jpeg",
        "image/png" => "png",
        "image/gif" => "gif",
        "image/webp" => "webp",
        "application/pdf" => "pdf",
        "text/plain" => "txt",
        "text/csv" => "csv",
        "text/html" => "html",
        "text/markdown" => "md",
        "application/msword" => "doc",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "docx",
        "application/vnd.ms-excel" => "xls",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "xlsx",
        var other => other.Split('/').Last(),
    };

    /// <summary>Bedrock only allows letters, numbers, spaces, hyphens, parentheses and square brackets in the name.</summary>
    private static string DocumentName(string? filename)
    {
        var name = Path.GetFileNameWithoutExtension(filename ?? "documento");
        var clean = new string(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '(' or ')' or '[' or ']' ? c : ' ').ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > 0 ? clean : "documento";
    }

    // ------------------------------------------------------------------
    // Respuesta
    // ------------------------------------------------------------------

    internal static LanguageModelResult ParseResponse(JsonObject json, string? requestId = null, string? modelId = null)
    {
        var content = new List<ContentPart>();
        foreach (var block in (json["output"]?["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)block["text"] is { } text)
            {
                content.Add(new TextPart(text));
            }
            else if (block["toolUse"] is JsonObject toolUse)
            {
                content.Add(new ToolCallPart(
                    (string?)toolUse["toolUseId"] ?? Guid.NewGuid().ToString("N"),
                    (string?)toolUse["name"] ?? string.Empty,
                    toolUse["input"] is { } input ? JsonSerializer.SerializeToElement(input) : JsonUtil.EmptyObject));
            }
            else if (block["reasoningContent"] is JsonObject reasoning)
            {
                var reasoningText = reasoning["reasoningText"] as JsonObject;
                content.Add(new ReasoningPart((string?)reasoningText?["text"] ?? string.Empty)
                {
                    ProviderMetadata = ReasoningMetadata((string?)reasoningText?["signature"], (string?)reasoning["redactedContent"]),
                });
            }
            else if (block["citationsContent"] is JsonObject cited)
            {
                // Texto generado con citas de documentos: el texto va en content y las citas que lo sostienen, aparte.
                var citedText = string.Concat((cited["content"] as JsonArray ?? []).Select(c => (string?)c?["text"]));
                content.Add(new TextPart(citedText)
                {
                    ProviderMetadata = cited["citations"] is JsonArray { Count: > 0 } citations
                        ? new Dictionary<string, JsonElement> { [CitationsKey] = JsonSerializer.SerializeToElement(citations) }
                        : null,
                });
            }
        }

        var metadata = new Dictionary<string, JsonElement>();
        AddMetadata(metadata, StopReasonKey, json["stopReason"]);
        AddMetadata(metadata, AdditionalModelResponseFieldsKey, json["additionalModelResponseFields"]);
        AddResponseMetadata(metadata, json);

        return new LanguageModelResult
        {
            Content = content,
            FinishReason = MapStopReason((string?)json["stopReason"]),
            Usage = json["usage"] is JsonObject u ? ParseUsage(u) : Usage.Empty,

            // Con un prompt router, el modelo que respondió es el que el router eligió.
            Response = new ResponseMetadata(requestId, (string?)json["trace"]?["promptRouter"]?["invokedModelId"] ?? modelId, DateTimeOffset.UtcNow),
            ProviderMetadata = metadata.Count > 0 ? metadata : null,
        };
    }

    /// <summary>Metadatos que Converse entrega en la respuesta y ConverseStream en su evento <c>metadata</c>.</summary>
    private static void AddResponseMetadata(Dictionary<string, JsonElement> metadata, JsonObject json)
    {
        AddMetadata(metadata, TraceKey, json["trace"]);
        AddMetadata(metadata, MetricsKey, json["metrics"]);
        AddMetadata(metadata, ServiceTierKey, json["serviceTier"]?["type"]);
        AddMetadata(metadata, PerformanceConfigKey, json["performanceConfig"]);
        AddMetadata(metadata, CacheDetailsKey, json["usage"]?["cacheDetails"]);
    }

    private static void AddMetadata(Dictionary<string, JsonElement> metadata, string key, JsonNode? node)
    {
        if (node is not null)
        {
            metadata[key] = JsonSerializer.SerializeToElement(node);
        }
    }

    private static Dictionary<string, JsonElement>? ReasoningMetadata(string? signature, string? redactedContent)
    {
        var metadata = new Dictionary<string, JsonElement>();
        if (signature is not null)
        {
            metadata[SignatureKey] = JsonSerializer.SerializeToElement(signature);
        }

        if (redactedContent is not null)
        {
            metadata[RedactedContentKey] = JsonSerializer.SerializeToElement(redactedContent);
        }

        return metadata.Count > 0 ? metadata : null;
    }

    /// <summary>
    /// With prompt caching, Bedrock's <c>inputTokens</c> only counts the tokens not read from or written to the cache:
    /// <see cref="Usage.InputTokens"/> is the total (as with the other providers) and the cache parts go apart.
    /// </summary>
    private static Usage ParseUsage(JsonObject u)
    {
        var input = (int?)u["inputTokens"];
        var cacheRead = (int?)u["cacheReadInputTokens"];
        var cacheWrite = (int?)u["cacheWriteInputTokens"];
        return new Usage
        {
            InputTokens = input is null && cacheRead is null && cacheWrite is null ? null : (input ?? 0) + (cacheRead ?? 0) + (cacheWrite ?? 0),
            OutputTokens = (int?)u["outputTokens"],
            CachedInputTokens = cacheRead,
            CacheWriteInputTokens = cacheWrite,
        };
    }

    private static FinishReason MapStopReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => FinishReason.Stop,
        "tool_use" => FinishReason.ToolCalls,
        "max_tokens" or "model_context_window_exceeded" => FinishReason.Length,
        "guardrail_intervened" or "content_filtered" => FinishReason.ContentFilter,
        null => FinishReason.Unknown,
        _ => FinishReason.Other,
    };
}

/// <summary>Embeddings on Bedrock (<c>/invoke</c>): Amazon Titan Text Embeddings and Cohere Embed.</summary>
public sealed class BedrockEmbeddingModel : IEmbeddingModel
{
    private readonly BedrockProvider _provider;
    private readonly BedrockEmbeddingOptions _options;

    internal BedrockEmbeddingModel(string modelId, BedrockEmbeddingOptions options, BedrockProvider provider)
    {
        ModelId = modelId;
        _options = options;
        _provider = provider;
    }

    public string Provider => _provider.Name;

    public string ModelId { get; }

    private bool IsCohere => ModelId.Contains("cohere.embed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Titan Text Embeddings G1 (<c>amazon.titan-embed-text-v1</c>) only accepts <c>inputText</c>.</summary>
    private bool IsTitanV1 =>
        ModelId.Contains("titan-embed-text-v1", StringComparison.OrdinalIgnoreCase) || ModelId.Contains("titan-embed-g1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Titan: one text per call; Cohere: up to 96.</summary>
    public int? MaxEmbeddingsPerCall => IsCohere ? 96 : 1;

    public async Task<EmbeddingModelResult> EmbedAsync(IReadOnlyList<string> values, CancellationToken cancellationToken = default)
    {
        if (IsCohere)
        {
            var request = new JsonObject
            {
                ["texts"] = new JsonArray(values.Select(v => (JsonNode?)v).ToArray()),
                ["input_type"] = _options.InputType switch
                {
                    BedrockEmbeddingInputType.Query => "search_query",
                    BedrockEmbeddingInputType.Classification => "classification",
                    BedrockEmbeddingInputType.Clustering => "clustering",
                    _ => "search_document",
                },
            };
            if (_options.Truncate is not null)
            {
                request["truncate"] = _options.Truncate;
            }

            if (_options.Dimensions is { } outputDimension)
            {
                request["output_dimension"] = outputDimension;
            }

            var json = await InvokeAsync(request, cancellationToken).ConfigureAwait(false);

            // Embed v3 devuelve los vectores como lista; v4 (y v3 con embedding_types), agrupados por tipo.
            var floats = json["embeddings"] as JsonArray ?? json["embeddings"]?["float"] as JsonArray ?? [];
            var vectors = floats.Select(e => (e as JsonArray ?? []).Select(x => (float)x!).ToArray()).ToList();
            return new EmbeddingModelResult(vectors, null);
        }

        var embeddings = new List<float[]>();
        var tokens = 0;
        foreach (var value in values)
        {
            var body = new JsonObject { ["inputText"] = value };
            if (!IsTitanV1)
            {
                body["normalize"] = _options.Normalize ?? true;
                if (_options.Dimensions is { } d)
                {
                    body["dimensions"] = d;
                }
            }

            var json = await InvokeAsync(body, cancellationToken).ConfigureAwait(false);
            embeddings.Add((json["embedding"] as JsonArray ?? []).Select(x => (float)x!).ToArray());
            tokens += (int?)json["inputTextTokenCount"] ?? 0;
        }

        return new EmbeddingModelResult(embeddings, new EmbeddingUsage(tokens));
    }

    private async Task<JsonObject> InvokeAsync(JsonObject body, CancellationToken cancellationToken)
    {
        using var http = await _provider.CreateRequestAsync(_provider.ModelUrl(ModelId, "invoke"), body, stream: false, cancellationToken).ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(_provider.Http, http, stream: false, cancellationToken).ConfigureAwait(false);
        return await ProviderHttp.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
    }
}
