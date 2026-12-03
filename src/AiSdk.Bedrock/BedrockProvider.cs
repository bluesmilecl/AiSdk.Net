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

    /// <summary>Fixed credentials (if null, they are read from the AWS environment variables).</summary>
    public AwsCredentials? Credentials { get; set; }

    /// <summary>
    /// Dynamic credentials provider (IAM roles, SSO, the AWS SDK...). Takes precedence over
    /// <see cref="Credentials"/>.
    /// </summary>
    public Func<CancellationToken, ValueTask<AwsCredentials>>? CredentialsProvider { get; set; }

    /// <summary>Base URL (defaults to <c>https://bedrock-runtime.{region}.amazonaws.com</c>).</summary>
    public string? BaseUrl { get; set; }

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
    /// with <see cref="BedrockOptions.Create"/>.
    /// </summary>
    public BedrockPromptCaching PromptCaching { get; set; } = BedrockPromptCaching.Disabled;

    /// <summary>
    /// Gets or sets the lifetime of the cache checkpoints. <see cref="BedrockPromptCacheTtl.OneHour"/> (Claude 4.5 and
    /// later on Bedrock) keeps entries across longer pauses but costs 2x to write; the default 5 minutes is refreshed
    /// for free by every request that reads it.
    /// </summary>
    public BedrockPromptCacheTtl PromptCacheTtl { get; set; } = BedrockPromptCacheTtl.FiveMinutes;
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
}

/// <summary>
/// Amazon Bedrock provider over the Converse API: a single format for Claude, Llama,
/// Mistral, Amazon Nova, Cohere and other Bedrock models.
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
    public ILanguageModel Converse(string modelId) => new BedrockConverseLanguageModel(modelId, this);

    public ILanguageModel LanguageModel(string modelId) => Converse(modelId);

    public ILanguageModel this[string modelId] => Converse(modelId);

    /// <summary>Embeddings: <c>amazon.titan-embed-text-v2:0</c> or <c>cohere.embed-multilingual-v3</c>.</summary>
    public IEmbeddingModel Embedding(string modelId = "amazon.titan-embed-text-v2:0", int? dimensions = null) =>
        new BedrockEmbeddingModel(modelId, dimensions, this);

    public IEmbeddingModel EmbeddingModel(string modelId) => Embedding(modelId);

    internal HttpClient Http => _options.HttpClient ?? ProviderHttp.DefaultClient;

    internal BedrockPromptCaching PromptCaching => _options.PromptCaching;

    internal BedrockPromptCacheTtl PromptCacheTtl => _options.PromptCacheTtl;

    internal string Region =>
        _options.Region
        ?? Environment.GetEnvironmentVariable("AWS_REGION")
        ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION")
        ?? throw new AiSdkException(Resources.Strings.RegionMissing);

    internal Uri ModelUrl(string modelId, string action) =>
        new($"{(_options.BaseUrl ?? $"https://bedrock-runtime.{Region}.amazonaws.com").TrimEnd('/')}/model/{Uri.EscapeDataString(modelId)}/{action}");

    /// <summary>Creates the POST request with the JSON body and authenticates it (API key or SigV4).</summary>
    internal async Task<HttpRequestMessage> CreateRequestAsync(Uri url, JsonObject body, bool stream, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Accept", stream ? "application/vnd.amazon.eventstream" : "application/json");

        var apiKey = _options.ApiKey ?? Environment.GetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK");
        if (!string.IsNullOrEmpty(apiKey))
        {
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
