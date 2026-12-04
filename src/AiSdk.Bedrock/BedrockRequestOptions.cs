using System.Text.Json.Nodes;

namespace AiSdk.Bedrock;

/// <summary>
/// Model family behind a Bedrock model id. It decides the family-specific parts of a Converse request: where prompt
/// cache checkpoints go, how <see cref="BedrockThinking"/> is sent and which parameters the model rejects.
/// </summary>
public enum BedrockModelFamily
{
    /// <summary>Detected from the model id (<c>anthropic.…</c>, <c>amazon.nova…</c>, also inside inference profiles).</summary>
    Auto,

    /// <summary>Anthropic Claude.</summary>
    Anthropic,

    /// <summary>Amazon Nova.</summary>
    AmazonNova,

    /// <summary>Any other model (Llama, Mistral, Cohere…): no family-specific behaviour.</summary>
    Other,
}

/// <summary>How a JSON response format (<c>Output.Object&lt;T&gt;</c>, <c>GenerateObject</c>) is requested from Bedrock.</summary>
public enum BedrockStructuredOutput
{
    /// <summary>
    /// The schema is requested with an instruction in the system prompt and the output is validated when it is parsed.
    /// Works with every Converse model (the default).
    /// </summary>
    Instruction,

    /// <summary>
    /// Native structured output: the schema is sent in <c>outputConfig.textFormat</c> and tools marked as strict send
    /// <c>strict: true</c>, so the model can only produce JSON that conforms to the schema. Only for models that support
    /// structured output on Bedrock; others answer with a <c>ValidationException</c>.
    /// </summary>
    Native,
}

/// <summary>Reasoning ("thinking") configuration of a Bedrock Converse request.</summary>
public sealed class BedrockThinking
{
    private BedrockThinking(string type) => Type = type;

    /// <summary>Gets a configuration that turns reasoning off.</summary>
    public static BedrockThinking Disabled { get; } = new("disabled");

    internal string Type { get; }

    internal int? BudgetTokens { get; private init; }

    internal string? Display { get; private init; }

    /// <summary>
    /// The model decides how much to reason (Claude 4.6 and later; the only mode Claude Opus 4.7 and later accept). The
    /// depth is steered with <see cref="BedrockRequestOptions.Effort"/>. On Amazon Nova it enables reasoning.
    /// </summary>
    /// <param name="display"><c>summarized</c> to receive a readable summary of the reasoning, or <c>omitted</c>.</param>
    public static BedrockThinking Adaptive(string? display = null) => new("adaptive") { Display = display };

    /// <summary>
    /// Reasoning with a fixed token budget (Claude models before 4.7). The maximum output tokens of the request must be
    /// larger than the budget. On models that only accept adaptive reasoning it is sent as adaptive, with a warning.
    /// </summary>
    /// <param name="budgetTokens">Tokens the model may spend reasoning (1,024 or more).</param>
    /// <param name="display"><c>summarized</c> to receive a readable summary of the reasoning, or <c>omitted</c>.</param>
    public static BedrockThinking Budget(int budgetTokens, string? display = null) =>
        new("enabled") { BudgetTokens = budgetTokens, Display = display };

    internal JsonObject ToJson()
    {
        var json = new JsonObject { ["type"] = Type };
        if (BudgetTokens is { } budget)
        {
            json["budgetTokens"] = budget;
        }

        if (Display is not null)
        {
            json["display"] = Display;
        }

        return json;
    }
}

/// <summary>Amazon Bedrock Guardrail applied to a Converse request.</summary>
public sealed class BedrockGuardrail
{
    /// <summary>Gets or sets the guardrail id or ARN.</summary>
    public required string Identifier { get; set; }

    /// <summary>Gets or sets the guardrail version (a number, or <c>DRAFT</c>).</summary>
    public required string Version { get; set; }

    /// <summary>
    /// Gets or sets the trace mode: <c>enabled</c>, <c>enabled_full</c> or <c>disabled</c>. With a trace, the assessment
    /// comes back in the provider metadata (<see cref="BedrockConverseLanguageModel.TraceKey"/>).
    /// </summary>
    public string? Trace { get; set; }

    /// <summary>
    /// Gets or sets how the guardrail processes a streamed response: <c>sync</c> (chunks are held until they are
    /// assessed) or <c>async</c> (chunks are sent at once and assessed in the background). Streaming only.
    /// </summary>
    public string? StreamProcessingMode { get; set; }
}

/// <summary>Per-request options of the Bedrock Converse API; see <see cref="BedrockOptions.Create(BedrockRequestOptions)"/>.</summary>
public sealed class BedrockRequestOptions
{
    /// <summary>Gets or sets the prompt caching mode; overrides <see cref="BedrockProviderOptions.PromptCaching"/>.</summary>
    public BedrockPromptCaching? PromptCaching { get; set; }

    /// <summary>Gets or sets the cache lifetime; overrides <see cref="BedrockProviderOptions.PromptCacheTtl"/>.</summary>
    public BedrockPromptCacheTtl? PromptCacheTtl { get; set; }

    /// <summary>Gets or sets how a JSON response format is requested; overrides <see cref="BedrockProviderOptions.StructuredOutput"/>.</summary>
    public BedrockStructuredOutput? StructuredOutput { get; set; }

    /// <summary>
    /// Gets or sets the reasoning configuration. On Claude it is sent as <c>additionalModelRequestFields.thinking</c>
    /// and <c>temperature</c> and <c>topP</c> are left out (Claude rejects them while it reasons); on Amazon Nova, as
    /// <c>additionalModelRequestFields.reasoningConfig</c>.
    /// </summary>
    public BedrockThinking? Thinking { get; set; }

    /// <summary>
    /// Gets or sets the effort: <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>
    /// (<c>outputConfig.effort</c>). On Amazon Nova with <see cref="Thinking"/> it is the reasoning effort
    /// (<c>low</c>, <c>medium</c> or <c>high</c>).
    /// </summary>
    public string? Effort { get; set; }

    /// <summary>Gets or sets the guardrail to apply (<c>guardrailConfig</c>).</summary>
    public BedrockGuardrail? Guardrail { get; set; }

    /// <summary>Gets or sets the service tier: <c>default</c>, <c>priority</c>, <c>flex</c> or <c>reserved</c>.</summary>
    public string? ServiceTier { get; set; }

    /// <summary>Gets or sets the latency mode: <c>standard</c> or <c>optimized</c> (<c>performanceConfig.latency</c>).</summary>
    public string? Latency { get; set; }

    /// <summary>
    /// Gets or sets up to 16 key-value pairs written to the model invocation logs (<c>requestMetadata</c>), to attribute
    /// requests to a tenant, a user or a feature.
    /// </summary>
    public IReadOnlyDictionary<string, string>? RequestMetadata { get; set; }

    /// <summary>
    /// Gets or sets whether the documents of the request can be cited (<c>citations.enabled</c> on every document).
    /// The citations of each text come back in its provider metadata
    /// (<see cref="BedrockConverseLanguageModel.CitationsKey"/>).
    /// </summary>
    public bool? DocumentCitations { get; set; }

    /// <summary>Gets or sets Anthropic beta features (<c>additionalModelRequestFields.anthropic_beta</c>).</summary>
    public IReadOnlyList<string>? AnthropicBetas { get; set; }

    /// <summary>
    /// Gets or sets model-specific request fields that Converse does not model
    /// (<c>additionalModelRequestFields</c>), e.g. <c>top_k</c>.
    /// </summary>
    public JsonObject? AdditionalModelRequestFields { get; set; }

    /// <summary>
    /// Gets or sets JSON Pointers of model-specific response fields to return
    /// (<c>additionalModelResponseFieldPaths</c>, e.g. <c>/stop_sequence</c>); they come back in the provider metadata
    /// (<see cref="BedrockConverseLanguageModel.AdditionalModelResponseFieldsKey"/>).
    /// </summary>
    public IReadOnlyList<string>? AdditionalModelResponseFieldPaths { get; set; }
}

/// <summary>What a text is embedded for; retrieval models embed queries and documents differently.</summary>
public enum BedrockEmbeddingInputType
{
    /// <summary>A document to store and search later (the default).</summary>
    Document,

    /// <summary>A search query to compare against stored documents.</summary>
    Query,

    /// <summary>Input of a text classifier.</summary>
    Classification,

    /// <summary>Input of a clustering algorithm.</summary>
    Clustering,
}

/// <summary>Options of a Bedrock embedding model.</summary>
public sealed class BedrockEmbeddingOptions
{
    /// <summary>
    /// Gets or sets the vector size: 1024, 512 or 256 on Titan Text Embeddings V2; 256, 512, 1024 or 1536 on Cohere Embed
    /// v4. Other models have a fixed size.
    /// </summary>
    public int? Dimensions { get; set; }

    /// <summary>Gets or sets whether Titan V2 normalizes the vectors (true if null, as Bedrock does).</summary>
    public bool? Normalize { get; set; }

    /// <summary>
    /// Gets or sets what the texts are embedded for (Cohere Embed): use <see cref="BedrockEmbeddingInputType.Query"/>
    /// for the model that embeds search queries and <see cref="BedrockEmbeddingInputType.Document"/> for the one that
    /// indexes documents.
    /// </summary>
    public BedrockEmbeddingInputType InputType { get; set; } = BedrockEmbeddingInputType.Document;

    /// <summary>
    /// Gets or sets how Cohere Embed handles a text longer than the model accepts: <c>NONE</c> (an error), or
    /// <c>START</c>/<c>END</c> on v3 and <c>LEFT</c>/<c>RIGHT</c> on v4.
    /// </summary>
    public string? Truncate { get; set; }
}
