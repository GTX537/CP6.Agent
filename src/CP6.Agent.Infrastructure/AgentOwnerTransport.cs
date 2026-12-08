using System.Net;
using System.Net.Http.Headers;

namespace CP6.Agent.Infrastructure;

/// <summary>仅记录 HTTP 观察结果。无响应时保留未知，回查 404 不证明无效果。</summary>
public readonly record struct AgentHttpObservation(HttpStatusCode? StatusCode, ReadOnlyMemory<byte> Body);

public sealed class AgentOwnerTransport : IDisposable
{
    private readonly Uri dispatch;
    private readonly Uri original;
    private readonly HttpClient client;

    public AgentOwnerTransport(Uri dispatch, Uri original, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        if (!IsAllowedEndpoint(dispatch) || !IsAllowedEndpoint(original) || dispatch == original ||
            dispatch.GetLeftPart(UriPartial.Authority) != original.GetLeftPart(UriPartial.Authority))
        {
            throw new ArgumentException("发送与回查须绑定同一 Owner 的两个独立端点。");
        }

        this.dispatch = dispatch;
        this.original = original;
        client = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    public Task<AgentHttpObservation> SendOnceAsync(string intent, ReadOnlyMemory<byte> body,
        AuthenticationHeaderValue authorization, DateTimeOffset authorizationExpiresAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (authorizationExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("发送授权已过期。");
        return ExchangeAsync(HttpMethod.Post, dispatch, intent, authorization, body, cancellationToken);
    }

    public Task<AgentHttpObservation> ReadOriginalAsync(string intent, AuthenticationHeaderValue authorization,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExchangeAsync(HttpMethod.Get, original, intent, authorization, null, cancellationToken);
    }

    private async Task<AgentHttpObservation> ExchangeAsync(HttpMethod method, Uri endpoint, string intent,
        AuthenticationHeaderValue authorization, ReadOnlyMemory<byte>? payload, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        ArgumentNullException.ThrowIfNull(authorization);
        using var message = new HttpRequestMessage(method, endpoint)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        message.Headers.Authorization = authorization;
        message.Headers.Add("Idempotency-Key", intent);
        if (payload is { } body)
        {
            message.Content = new ByteArrayContent(body.ToArray());
            message.Content.Headers.ContentType = new("application/json");
        }

        try
        {
            using var response = await client.SendAsync(message, cancellationToken);
            var received = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return new(response.StatusCode, received);
        }
        catch (HttpRequestException)
        {
            return new(null, ReadOnlyMemory<byte>.Empty);
        }
        catch (OperationCanceledException)
        {
            return new(null, ReadOnlyMemory<byte>.Empty);
        }
    }

    private static bool IsAllowedEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Fragment) &&
        (endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback));

    public void Dispose() => client.Dispose();
}
