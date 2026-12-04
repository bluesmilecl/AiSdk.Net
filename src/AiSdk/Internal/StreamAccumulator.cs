using System.Text;
using System.Text.Json;

namespace AiSdk.Internal;

/// <summary>Rebuilds a <see cref="LanguageModelResult"/> from the parts of a stream.</summary>
public sealed class StreamAccumulator
{
    private readonly List<object> _blocks = [];
    private readonly Dictionary<string, Block> _text = [];
    private readonly Dictionary<string, Block> _reasoning = [];

    public FinishReason FinishReason { get; private set; } = FinishReason.Unknown;

    public Usage Usage { get; private set; } = Usage.Empty;

    public ResponseMetadata? Response { get; private set; }

    public IReadOnlyDictionary<string, JsonElement>? ProviderMetadata { get; private set; }

    public void Add(StreamPart part)
    {
        switch (part)
        {
            case TextDeltaPart t:
                GetOrAdd(_text, t.Id).Builder.Append(t.Delta);
                break;
            case ReasoningDeltaPart r:
                GetOrAdd(_reasoning, r.Id).Builder.Append(r.Delta);
                break;
            case ReasoningEndPart e:
                GetOrAdd(_reasoning, e.Id).Metadata = e.ProviderMetadata;
                break;
            case ToolCallStreamPart c:
                _blocks.Add(c.ToolCall);
                break;
            case ToolResultStreamPart r:
                _blocks.Add(r.ToolResult);
                break;
            case SourceStreamPart src:
                _blocks.Add(src.Source);
                break;
            case ContentStreamPart cp:
                _blocks.Add(cp.Content);
                break;
            case ResponseMetadataPart m:
                Response = m.Metadata;
                break;
            case ModelFinishPart f:
                FinishReason = f.FinishReason;
                Usage = f.Usage;
                ProviderMetadata = f.ProviderMetadata;
                break;
        }
    }

    public IReadOnlyList<ContentPart> BuildContent()
    {
        var content = new List<ContentPart>();
        foreach (var block in _blocks)
        {
            switch (block)
            {
                case Block { IsReasoning: true } r:
                    content.Add(new ReasoningPart(r.Builder.ToString()) { ProviderMetadata = r.Metadata });
                    break;
                case Block t:
                    if (t.Builder.Length > 0)
                    {
                        content.Add(new TextPart(t.Builder.ToString()));
                    }

                    break;
                case ContentPart part:
                    content.Add(part);
                    break;
            }
        }

        return content;
    }

    public LanguageModelResult Build() => new()
    {
        Content = BuildContent(),
        FinishReason = FinishReason,
        Usage = Usage,
        Response = Response,
        ProviderMetadata = ProviderMetadata,
    };

    private Block GetOrAdd(Dictionary<string, Block> map, string id)
    {
        if (!map.TryGetValue(id, out var block))
        {
            block = new Block { IsReasoning = ReferenceEquals(map, _reasoning) };
            map[id] = block;
            _blocks.Add(block);
        }

        return block;
    }

    private sealed class Block
    {
        public StringBuilder Builder { get; } = new();

        public bool IsReasoning { get; init; }

        public IReadOnlyDictionary<string, JsonElement>? Metadata { get; set; }
    }
}
