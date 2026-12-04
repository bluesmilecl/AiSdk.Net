using AiSdk.Http;

namespace AiSdk.Bedrock;

/// <summary>
/// HTTP handler that signs every request with AWS Signature Version 4. It lets a client that only knows API keys
/// call an AWS endpoint with IAM credentials: for example, the Anthropic provider against the Messages API endpoint
/// of Claude in Amazon Bedrock (<c>https://bedrock-mantle.{region}.api.aws/anthropic/v1</c>, service
/// <c>bedrock-mantle</c>). The <c>x-api-key</c> and <c>Authorization</c> headers the client added are removed: the
/// signature replaces them.
/// </summary>
public sealed class AwsSigV4Handler : DelegatingHandler
{
    private readonly string _region;
    private readonly string _service;
    private readonly Func<CancellationToken, ValueTask<AwsCredentials>>? _credentialsProvider;

    /// <summary>Creates the handler.</summary>
    /// <param name="region">AWS region of the endpoint, e.g. <c>us-east-1</c>.</param>
    /// <param name="service">Signing name of the service, e.g. <c>bedrock-mantle</c> or <c>bedrock</c>.</param>
    /// <param name="credentialsProvider">
    /// Credentials for each request (IAM roles, SSO, the AWS SDK...). If null, the AWS environment variables are read.
    /// </param>
    /// <param name="innerHandler">Handler that sends the signed request (the SDK default if null).</param>
    public AwsSigV4Handler(
        string region,
        string service,
        Func<CancellationToken, ValueTask<AwsCredentials>>? credentialsProvider = null,
        HttpMessageHandler? innerHandler = null)
        : base(innerHandler ?? ProviderHttp.CreateDefaultHandler())
    {
        ArgumentException.ThrowIfNullOrEmpty(region);
        ArgumentException.ThrowIfNullOrEmpty(service);
        _region = region;
        _service = service;
        _credentialsProvider = credentialsProvider;
    }

    /// <summary>Clock used for signing (for tests).</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var credentials = _credentialsProvider is not null
            ? await _credentialsProvider(cancellationToken).ConfigureAwait(false)
            : AwsCredentials.FromEnvironment() ?? throw new AiSdkException(Resources.Strings.AwsCredentialsMissing);
        request.Headers.Remove("x-api-key");
        AwsSigV4.Sign(request, body, _region, _service, credentials, Clock());
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
