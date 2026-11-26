using System.Net;
using System.Net.Http.Json;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class DelegatedGraphClientTests
{
    [Fact]
    public async Task ProfilesUseRequestSpecificTokensAndTheFixedMeEndpoint()
    {
        var requests = new List<(HttpMethod Method, string? Uri, string? Authorization)>();
        using var http = new HttpClient(new ResponseHandler((request, _) =>
        {
            requests.Add((request.Method, request.RequestUri?.AbsoluteUri,
                request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new GraphProfile("USER-ID", "Ada")),
            });
        }));
        var client = new DelegatedGraphClient(http);

        var first = await client.GetProfileAsync("token-A", "user-id", CancellationToken.None);
        var second = await client.GetProfileAsync("token-B", "user-id", CancellationToken.None);

        Assert.Equal(new GraphProfile("USER-ID", "Ada"), first);
        Assert.Equal(first, second);
        Assert.Equal(
            [
                (HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=id,displayName",
                    "Bearer token-A"),
                (HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=id,displayName",
                    "Bearer token-B"),
            ], requests);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData("""{"id":"another-user","displayName":"Ada"}""")]
    [InlineData("""{"displayName":"Ada"}""")]
    [InlineData("""{"id":"user-id","displayName":" "}""")]
    [InlineData("null")]
    public async Task InvalidProfilesRejectTheSignedInUser(string body)
    {
        using var http = new HttpClient(new ResponseHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            })));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new DelegatedGraphClient(http).GetProfileAsync(
                "token", "user-id", CancellationToken.None));
    }

    [Fact]
    public async Task GraphFailurePreservesTheHttpStatus()
    {
        using var http = new HttpClient(new ResponseHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new DelegatedGraphClient(http).GetProfileAsync(
                "token", "user-id", CancellationToken.None));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task CancellationReachesTheInFlightGraphRequest()
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new HttpClient(new ResponseHandler(async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("A canceled request must not complete.");
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DelegatedGraphClient(http).GetProfileAsync(
                "token", "user-id", cancellation.Token));
    }

    private sealed class ResponseHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
