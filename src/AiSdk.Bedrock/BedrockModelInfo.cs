using System.Globalization;
using System.Text.RegularExpressions;

namespace AiSdk.Bedrock;

/// <summary>
/// What a Bedrock model id reveals (also inside an inference profile id such as <c>us.anthropic.…</c> or a foundation
/// model ARN): the family and, for Claude, the tier and the version. An application inference profile ARN reveals
/// nothing, so the family comes from the hint (<see cref="BedrockProviderOptions.ModelFamily"/>).
/// </summary>
internal sealed partial class BedrockModelInfo
{
    private BedrockModelInfo(BedrockModelFamily family, string? tier, int major, int minor)
    {
        Family = family;
        Tier = tier;
        Major = major;
        Minor = minor;
    }

    public BedrockModelFamily Family { get; }

    /// <summary>Claude tier in upper case (<c>OPUS</c>, <c>SONNET</c>, <c>HAIKU</c>, <c>FABLE</c>, <c>MYTHOS</c>), or null if unknown.</summary>
    public string? Tier { get; }

    public int Major { get; }

    public int Minor { get; }

    private bool IsFrontier => Tier is "FABLE" or "MYTHOS";

    /// <summary>The model rejects <c>temperature</c>, <c>topP</c> and <c>topK</c> (or any value other than the default).</summary>
    public bool RejectsSamplingParameters => IsFrontier || (Tier == "OPUS" && AtLeast(4, 7)) || (Tier == "SONNET" && AtLeast(5, 0)) || (Tier == "HAIKU" && AtLeast(5, 0));

    /// <summary>The model only accepts adaptive reasoning: a token budget is a validation error.</summary>
    public bool RejectsThinkingBudget => RejectsSamplingParameters;

    /// <summary>The model rejects a forced tool choice (<c>any</c> or a named tool).</summary>
    public bool RejectsForcedToolChoice => (IsFrontier && AtLeast(5, 1)) || (Tier is "OPUS" or "SONNET" && AtLeast(5, 5));

    /// <summary>On Bedrock the model reasons by default and only accepts a forced tool choice with reasoning turned off.</summary>
    public bool ForcedToolChoiceNeedsThinkingDisabled => Tier == "SONNET" && Major == 5 && Minor == 0;

    public static BedrockModelInfo Parse(string modelId, BedrockModelFamily hint)
    {
        var id = modelId.ToUpperInvariant();
        var family = id.Contains("ANTHROPIC.", StringComparison.Ordinal) ? BedrockModelFamily.Anthropic
            : id.Contains("AMAZON.NOVA", StringComparison.Ordinal) ? BedrockModelFamily.AmazonNova
            : hint == BedrockModelFamily.Auto ? BedrockModelFamily.Other
            : hint;
        if (family != BedrockModelFamily.Anthropic || ClaudeVersion().Match(id) is not { Success: true } match)
        {
            return new BedrockModelInfo(family, null, 0, 0);
        }

        var minor = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        return new BedrockModelInfo(family, match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), minor);
    }

    /// <summary>
    /// True if the id names no model: the last segment has no <c>provider.model</c> form, as in the id or ARN of an
    /// application inference profile, a prompt router or an imported or provisioned model.
    /// </summary>
    public static bool IsOpaque(string modelId) => !modelId[(modelId.LastIndexOf('/') + 1)..].Contains('.', StringComparison.Ordinal);

    private bool AtLeast(int major, int minor) => Major > major || (Major == major && Minor >= minor);

    /// <summary>
    /// Claude ids since Claude 4: <c>claude-opus-4-7</c>, <c>claude-sonnet-4-5-20250929-v1:0</c>, <c>claude-fable-5</c>.
    /// The minor version has one or two digits, so the date of <c>claude-sonnet-4-20250514</c> is not taken for one.
    /// Older ids (<c>claude-3-7-sonnet</c>) do not match: no rule here applies to them.
    /// </summary>
    [GeneratedRegex(@"CLAUDE-(OPUS|SONNET|HAIKU|FABLE|MYTHOS)-(\d{1,2})(?!\d)(?:-(\d{1,2})(?!\d))?", RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeVersion();
}
