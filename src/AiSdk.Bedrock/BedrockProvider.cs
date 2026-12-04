using System.Text;
using System.Text.Json.Nodes;
using AiSdk.Http;

namespace AiSdk.Bedrock;

/// <summary>Amazon Bedrock provider options.</summary>
public sealed class BedrockProviderOptions
{
    /// <summary>Region, e.g. <c>us-east-1</c>. If null, <c>AWS_REGION</c> or <c>AWS_DEFAULT_REGION</c> is used.</summary>
    public string? Region { get; set; }

    /// <summary>
    /// Bedrock API key (Bearer token). If null, <c>AWS_BEARER_TOKEN_BEDROCK</c> is used;
    /// if that does not exist either, requests are signed with SigV4 using <see cref="Credentials"/>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Dynamic Bedrock API key, for short-term keys (they expire after 12 hours at most) or keys kept in a secrets
    /// manager. Called on every request; takes precedence over <see cref="ApiKey"/>.
    /// </summary>
    public Func<CancellationToken, ValueTask<string>>? ApiKeyProvider { get; set; }

    /// <summary>Fixed credentials (if null, they are read from the AWS environment variables).</summary>
    public AwsCredentials? Credentials { get; set; }

    /// <summary>
    /// Dynamic credentials provider (IAM roles, SSO, the AWS SDK...). Takes precedence over
    /// <see cref="Credentials"/>.
    /// </summary>
    public Func<CancellationToken, ValueTask<AwsCredentials>>? CredentialsProvider { get; set; }

    /// <summary>
    /// Base URL of the runtime endpoint. If null, <c>AWS_ENDPOINT_URL_BEDROCK_RUNTIME</c> is used (a VPC endpoint or a
    /// proxy, as in the AWS SDKs) and, without it, <c>https://bedrock-runtime.{region}.amazonaws.com</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Base URL of the agent runtime endpoint, used by reranking. If null, <c>AWS_ENDPOINT_URL_BEDROCK_AGENT_RUNTIME</c>
    /// is used and, without it, <c>https://bedrock-agent-runtime.{region}.amazonaws.com</c>.
    /// </summary>
    public string? AgentRuntimeBaseUrl { get; set; }

    /// <summary>Gets or sets additional headers sent with every request.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    public string Name { get; set; } = "bedrock";

    public HttpClient? HttpClient { get; set; }

    /// <summary>Clock used for signing (for tests).</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Gets or sets how prompt cache checkpoints (<c>cachePoint</c>) are added to Converse requests. Opt-in: defaults to
    /// <see cref="BedrockPromptCaching.Disabled"/> (the request bodies of 1.0). Set <see cref="BedrockPromptCaching.Auto"/>
    /// to add checkpoints after the tool definitions, after the system prompt and at the end of the last two user turns,
    /// only on models that accept them (Claude 3.5 Haiku, 3.7 Sonnet and later; Amazon Nova on the system prompt and
    /// messages). Cached input tokens cost a fraction of regular ones; the first write of a prefix costs more (1.25x for
    /// 5 minutes), so caching pays off as soon as a prefix is reused, as in agent loops. Can be overridden per request
    /// with <see cref="BedrockOptions.Create(BedrockRequestOptions)"/>.
    /// </summary>
    public BedrockPromptCaching PromptCaching { get; set; } = BedrockPromptCaching.Disabled;

    /// <summary>
    /// Gets or sets the lifetime of the cache checkpoints. <see cref="BedrockPromptCacheTtl.OneHour"/> (Claude 4.5 and
    /// later on Bedrock) keeps entries across longer pauses but costs 2x to write; the default 5 minutes is refreshed
    /// for free by every request that reads it.
    /// </summary>
    public BedrockPromptCacheTtl PromptCacheTtl { get; set; } = BedrockPromptCacheTtl.FiveMinutes;

    /// <summary>
    /// Gets or sets the family of the models whose id names no model: application inference profiles (id or ARN),
    /// prompt routers, imported and provisioned models. Without it those models get no family-specific behaviour (no
    /// automatic prompt caching, no <see cref="BedrockThinking"/>). It does not apply to ids that name a model
    /// (<c>anthropic.…</c>, <c>meta.…</c>). Can also be given per model with
    /// <see cref="BedrockProvider.Converse(string, BedrockModelFamily)"/>.
    /// </summary>
    public BedrockModelFamily ModelFamily { get; set; } = BedrockModelFamily.Auto;

    /// <summary>
    /// Gets or sets how a JSON response format is requested. Defaults to <see cref="BedrockStructuredOutput.Instruction"/>
    /// (the request bodies of 1.0). Can be overridden per request with <see cref="BedrockOptions.Create(BedrockRequestOptions)"/>.
    /// </summary>
    public BedrockStructuredOutput StructuredOutput { get; set; } = BedrockStructuredOutput.Instruction;
}

/// <summary>How prompt cache checkpoints (<c>cachePoint</c>) are added to Bedrock Converse requests.</summary>
public enum BedrockPromptCaching
{
    /// <summary>
    /// Adds checkpoints only on models known to support them (Claude, and Amazon Nova without tools); other models,
    /// where a checkpoint would be a <c>ValidationException</c>, are left untouched. The recommended way to enable it.
    /// </summary>
    Auto,

    /// <summary>Always adds checkpoints after the tools, the system prompt and the last user turns.</summary>
    Enabled,

    /// <summary>Never adds checkpoints (the default).</summary>
    Disabled,
}

/// <summary>Lifetime of Bedrock prompt cache checkpoints.</summary>
public enum BedrockPromptCacheTtl
{
    /// <summary>5 minutes (the default; the <c>ttl</c> field is omitted).</summary>
    FiveMinutes,

    /// <summary>1 hour (<c>"ttl": "1h"</c>); supported by Claude 4.5 and later models on Bedrock.</summary>
    OneHour,
}

/// <summary>Typed builder of <see cref="ProviderOptions"/> for Amazon Bedrock.</summary>
public static class BedrockOptions
{
    /// <summary>Creates per-request Bedrock options.</summary>
    /// <param name="promptCaching">Overrides <see cref="BedrockProviderOptions.PromptCaching"/> for this request.</param>
    /// <param name="promptCacheTtl">Overrides <see cref="BedrockProviderOptions.PromptCacheTtl"/> for this request.</param>
    public static ProviderOptions Create(BedrockPromptCaching? promptCaching = null, BedrockPromptCacheTtl? promptCacheTtl = null)
    {
        var obj = new JsonObject();
        if (promptCaching is { } caching)
        {
            obj[BedrockConverseLanguageModel.PromptCachingOption] = caching.ToString();
        }

        if (promptCacheTtl is { } ttl)
        {
            obj[BedrockConverseLanguageModel.PromptCacheTtlOption] = ttl.ToString();
        }

        return new ProviderOptions { ["bedrock"] = obj };
    }

    /// <summary>
    /// Creates per-request Bedrock options: reasoning, effort, guardrails, service tier, native structured output,
    /// prompt caching and the model-specific fields of the Converse API.
    /// </summary>
    public static ProviderOptions Create(BedrockRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var obj = new JsonObject();
        if (options.PromptCaching is { } caching)
        {
            obj[BedrockConverseLanguageModel.PromptCachingOption] = caching.ToString();
        }

        if (options.PromptCacheTtl is { } ttl)
        {
            obj[BedrockConverseLanguageModel.PromptCacheTtlOption] = ttl.ToString();
        }

        if (options.StructuredOutput is { } structuredOutput)
        {
            obj[BedrockConverseLanguageModel.StructuredOutputOption] = structuredOutput.ToString();
        }

        if (options.DocumentCitations is { } citations)
        {
            obj[BedrockConverseLanguageModel.DocumentCitationsOption] = citations;
        }

        if (options.Thinking is { } thinking)
        {
            obj[BedrockConverseLanguageModel.ThinkingOption] = thinking.ToJson();
        }

        if (options.Effort is { } effort)
        {
            obj["outputConfig"] = new JsonObject { ["effort"] = effort };
        }

        if (options.Guardrail is { } guardrail)
        {
            var config = new JsonObject { ["guardrailIdentifier"] = guardrail.Identifier, ["guardrailVersion"] = guardrail.Version };
            if (guardrail.Trace is not null)
            {
                config["trace"] = guardrail.Trace;
            }

            if (guardrail.StreamProcessingMode is not null)
            {
                config["streamProcessingMode"] = guardrail.StreamProcessingMode;
            }

            obj["guardrailConfig"] = config;
        }

        if (options.ServiceTier is { } serviceTier)
        {
            obj["serviceTier"] = new JsonObject { ["type"] = serviceTier };
        }

        if (options.Latency is { } latency)
        {
            obj["performanceConfig"] = new JsonObject { ["latency"] = latency };
        }

        if (options.RequestMetadata is { Count: > 0 } metadata)
        {
            obj["requestMetadata"] = new JsonObject(metadata.Select(m => new KeyValuePair<string, JsonNode?>(m.Key, m.Value)));
        }

        var additional = options.AdditionalModelRequestFields?.DeepClone().AsObject();
        if (options.AnthropicBetas is { Count: > 0 } betas)
        {
            additional ??= [];
            additional["anthropic_beta"] = new JsonArray(betas.Select(b => (JsonNode?)b).ToArray());
        }

        if (additional is not null)
        {
            obj["additionalModelRequestFields"] = additional;
        }

        if (options.AdditionalModelResponseFieldPaths is { Count: > 0 } paths)
        {
            obj["additionalModelResponseFieldPaths"] = new JsonArray(paths.Select(p => (JsonNode?)p).ToArray());
        }

        return new ProviderOptions { ["bedrock"] = obj };
    }
}

/// <summary>
/// Amazon Bedrock provider over the Converse API: a single format for Claude, Llama,
/// Mistral, Amazon Nova, Cohere and other Bedrock models; plus embeddings and reranking.
/// </summary>
public sealed class BedrockProvider : IProvider
{
    private readonly BedrockProviderOptions _options;

    public BedrockProvider(BedrockProviderOptions? options = null) => _options = options ?? new BedrockProviderOptions();

    public BedrockProvider(Action<BedrockProviderOptions> configure)
    {
        _options = new BedrockProviderOptions();
        configure(_options);
    }

    public static BedrockProvider Default { get; } = new();

    public string Name => _options.Name;

    /// <summary>
    /// Bedrock model by its id or inference profile, e.g.
    /// <c>"us.anthropic.claude-sonnet-4-5-20250929-v1:0"</c> or <c>"amazon.nova-pro-v1:0"</c>.
    /// </summary>
    public ILanguageModel Converse(string modelId) =>
        new BedrockConverseLanguageModel(modelId, this, BedrockModelInfo.IsOpaque(modelId) ? _options.ModelFamily : BedrockModelFamily.Auto);

    /// <summary>
    /// Bedrock model whose id does not reveal its family, e.g. an application inference profile ARN that points to a
    /// Claude model: <c>bedrock.Converse(profileArn, BedrockModelFamily.Anthropic)</c>.
    /// </summary>
    public ILanguageModel Converse(string modelId, BedrockModelFamily family) => new BedrockConverseLanguageModel(modelId, this, family);

    public ILanguageModel LanguageModel(string modelId) => Converse(modelId);

    public ILanguageModel this[string modelId] => Converse(modelId);

    /// <summary>Embeddings: <c>amazon.titan-embed-text-v2:0</c> or <c>cohere.embed-multilingual-v3</c>.</summary>
    public IEmbeddingModel Embedding(string modelId = "amazon.titan-embed-text-v2:0", int? dimensions = null) =>
        new BedrockEmbeddingModel(modelId, new BedrockEmbeddingOptions { Dimensions = dimensions }, this);

    /// <summary>
    /// Embeddings with options, e.g. the Cohere model that embeds search queries:
    /// <c>bedrock.EmbeddingModel("cohere.embed-multilingual-v3", new() { InputType = BedrockEmbeddingInputType.Query })</c>.
    /// </summary>
    public IEmbeddingModel EmbeddingModel(string modelId, BedrockEmbeddingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new BedrockEmbeddingModel(modelId, options, this);
    }

    public IEmbeddingModel EmbeddingModel(string modelId) => Embedding(modelId);

    /// <summary>
    /// Reranking with the Bedrock Rerank API: <c>cohere.rerank-v3-5:0</c> or <c>amazon.rerank-v1:0</c> (a model id or a
    /// model ARN). The Rerank API belongs to the agent runtime endpoint: check that the model is available in the region
    /// and that the credentials are allowed to call <c>bedrock:Rerank</c>.
    /// </summary>
    public IRerankingModel Reranking(string modelId = "cohere.rerank-v3-5:0") => new BedrockRerankingModel(modelId, this);

    public IRerankingModel RerankingModel(string modelId) => Reranking(modelId);

    internal HttpClient Http => _options.HttpClient ?? ProviderHttp.DefaultClient;

    internal BedrockPromptCaching PromptCaching => _options.PromptCaching;

    internal BedrockPromptCacheTtl PromptCacheTtl => _options.PromptCacheTtl;

    internal BedrockStructuredOutput StructuredOutput => _options.StructuredOutput;

    /// <summary>AWS partition of the region, for ARNs.</summary>
    internal string Partition =>
        Region.StartsWith("us-gov-", StringComparison.Ordinal) ? "aws-us-gov"
        : Region.StartsWith("cn-", StringComparison.Ordinal) ? "aws-cn"
        : "aws";

    internal string Region =>
        _options.Region
        ?? Environment.GetEnvironmentVariable("AWS_REGION")
        ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION")
        ?? throw new AiSdkException(Resources.Strings.RegionMissing);

    internal Uri ModelUrl(string modelId, string action) =>
        new($"{RuntimeBaseUrl.TrimEnd('/')}/model/{Uri.EscapeDataString(modelId)}/{action}");

    internal Uri AgentRuntimeUrl(string path) => new($"{AgentRuntimeBaseUrl.TrimEnd('/')}/{path}");

    private string RuntimeBaseUrl =>
        _options.BaseUrl
        ?? NonEmpty(Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL_BEDROCK_RUNTIME"))
        ?? $"https://bedrock-runtime.{Region}.amazonaws.com";

    private string AgentRuntimeBaseUrl =>
        _options.AgentRuntimeBaseUrl
        ?? NonEmpty(Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL_BEDROCK_AGENT_RUNTIME"))
        ?? $"https://bedrock-agent-runtime.{Region}.amazonaws.com";

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>Sets a request header, replacing its value: the headers of the request win over those of the provider.</summary>
    private static void SetHeader(HttpRequestMessage request, string name, string value)
    {
        try
        {
            request.Headers.Remove(name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            // No es una cabecera de petición (p. ej. Content-Type) o el nombre no es válido: se ignora.
            return;
        }

        request.Headers.TryAddWithoutValidation(name, value);
    }

    /// <summary>
    /// Creates the POST request with the JSON body, the headers of the provider and of the request, and authenticates
    /// it (API key or SigV4).
    /// </summary>
    internal async Task<HttpRequestMessage> CreateRequestAsync(
        Uri url,
        JsonObject body,
        bool stream,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Accept", stream ? "application/vnd.amazon.eventstream" : "application/json");
        foreach (var (name, value) in _options.Headers.Concat(headers ?? new Dictionary<string, string>()))
        {
            SetHeader(request, name, value);
        }

        var apiKey = _options.ApiKeyProvider is not null
            ? await _options.ApiKeyProvider(cancellationToken).ConfigureAwait(false)
            : _options.ApiKey ?? Environment.GetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK");
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            return request;
        }

        var credentials = _options.CredentialsProvider is not null
            ? await _options.CredentialsProvider(cancellationToken).ConfigureAwait(false)
            : _options.Credentials ?? AwsCredentials.FromEnvironment()
              ?? throw new AiSdkException(Resources.Strings.CredentialsMissing);
        AwsSigV4.Sign(request, bytes, Region, "bedrock", credentials, _options.Clock());
        return request;
    }
}
