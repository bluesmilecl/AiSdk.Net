using System.Text.Json.Nodes;
using AiSdk.Http;

namespace AiSdk.Bedrock;

/// <summary>
/// Reranking with the Bedrock Rerank API (<c>POST /rerank</c> on the agent runtime endpoint): Cohere Rerank and
/// Amazon Rerank.
/// </summary>
public sealed class BedrockRerankingModel : IRerankingModel
{
    /// <summary>Maximum number of documents per Rerank request.</summary>
    public const int MaxDocumentsPerCall = 1000;

    /// <summary>Pages of results read at most; the API pages long rankings with <c>nextToken</c>.</summary>
    private const int MaxPages = 50;

    private readonly BedrockProvider _provider;

    internal BedrockRerankingModel(string modelId, BedrockProvider provider)
    {
        ModelId = modelId;
        _provider = provider;
    }

    public string Provider => _provider.Name;

    public string ModelId { get; }

    public async Task<RerankModelResult> RerankAsync(RerankModelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Documents.Count == 0)
        {
            return new RerankModelResult([]);
        }

        var modelConfiguration = new JsonObject
        {
            ["modelArn"] = ModelId.StartsWith("arn:", StringComparison.OrdinalIgnoreCase)
                ? ModelId
                : $"arn:{_provider.Partition}:bedrock:{_provider.Region}::foundation-model/{ModelId}",
        };
        if (request.ProviderOptions?.For("bedrock")?["additionalModelRequestFields"] is JsonObject additional)
        {
            modelConfiguration["additionalModelRequestFields"] = additional.DeepClone();
        }

        var body = new JsonObject
        {
            ["queries"] = new JsonArray(new JsonObject { ["type"] = "TEXT", ["textQuery"] = new JsonObject { ["text"] = request.Query } }),
            ["sources"] = new JsonArray(request.Documents.Select(d => (JsonNode?)new JsonObject
            {
                ["type"] = "INLINE",
                ["inlineDocumentSource"] = new JsonObject { ["type"] = "TEXT", ["textDocument"] = new JsonObject { ["text"] = d } },
            }).ToArray()),
            ["rerankingConfiguration"] = new JsonObject
            {
                ["type"] = "BEDROCK_RERANKING_MODEL",
                ["bedrockRerankingConfiguration"] = new JsonObject
                {
                    ["modelConfiguration"] = modelConfiguration,
                    ["numberOfResults"] = Math.Clamp(request.TopN ?? request.Documents.Count, 1, request.Documents.Count),
                },
            },
        };

        var ranking = new List<RerankScore>();
        for (var page = 0; page < MaxPages; page++)
        {
            using var http = await _provider.CreateRequestAsync(_provider.AgentRuntimeUrl("rerank"), body, stream: false, cancellationToken).ConfigureAwait(false);
            using var response = await ProviderHttp.SendAsync(_provider.Http, http, stream: false, cancellationToken).ConfigureAwait(false);
            var json = await ProviderHttp.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            ranking.AddRange((json["results"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(r => new RerankScore((int?)r["index"] ?? -1, (double?)r["relevanceScore"] ?? 0)));
            if ((string?)json["nextToken"] is not { Length: > 0 } nextToken)
            {
                break;
            }

            body["nextToken"] = nextToken;
        }

        return new RerankModelResult(ranking);
    }
}
