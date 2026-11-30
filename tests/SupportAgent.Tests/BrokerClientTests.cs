using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class BrokerClientTests
{
    [Fact]
    public async Task NoContentWithoutContentLengthDoesNotParseJson()
    {
        using var content = new UnknownLengthContent("");
        Assert.Null(content.Headers.ContentLength);
        using var http = new HttpClient(new ResponseHandler(
            HttpStatusCode.NoContent, content));

        var result = await CreateClient(http).PostAsync("/complete", new { });

        Assert.Equal(JsonValueKind.Undefined, result.ValueKind);
    }

    [Fact]
    public async Task JsonWithoutContentLengthIsParsed()
    {
        using var http = new HttpClient(new ResponseHandler(
            HttpStatusCode.OK, new UnknownLengthContent("""{"status":"running"}""")));

        var result = await CreateClient(http).PostAsync("/claim", new { });

        Assert.Equal("running", result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task MalformedJsonIsNotTreatedAsSuccessfulEmptyResponse()
    {
        using var http = new HttpClient(new ResponseHandler(
            HttpStatusCode.OK, new UnknownLengthContent("not json")));

        await Assert.ThrowsAnyAsync<JsonException>(() =>
            CreateClient(http).PostAsync("/claim", new { }));
    }

    [Fact]
    public async Task CapturedPageCarriesTextAndImage()
    {
        using var content = new StringContent(
            """{"image":"aGVsbG8=","contentType":"image/png","pageText":"Visible content","overview":"d29ybGQ="}""",
            Encoding.UTF8, "application/json");
        using var http = new HttpClient(new ResponseHandler(HttpStatusCode.OK, content));

        var result = await CreateClient(http).CaptureAsync("/capture", new { });

        Assert.Equal("hello", Encoding.UTF8.GetString(result.Bytes));
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal("Visible content", result.PageText);
        Assert.Equal("world", Encoding.UTF8.GetString(result.Overview!));
    }

    [Fact]
    public async Task ExistingBinaryCapturesRemainSupported()
    {
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        using var http = new HttpClient(new ResponseHandler(HttpStatusCode.OK, content));

        var result = await CreateClient(http).CaptureAsync("/capture", new { });

        Assert.Equal(new byte[] { 1, 2, 3 }, result.Bytes);
        Assert.Null(result.PageText);
    }

    private static BrokerClient CreateClient(HttpClient http) => new(
        http,
        new AgentSettings(
            "tenant", "api", new Uri("http://localhost"),
            new Uri("https://model.example"), "model",
            new Uri("https://companion.example"), true, "test-token", "bot"),
        new UnusedCredential());

    private sealed class ResponseHandler(
        HttpStatusCode status, HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private sealed class UnknownLengthContent(string body) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(
            Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(body)).AsTask();
    }

    private sealed class UnusedCredential : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Local requests must not acquire tokens.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Local requests must not acquire tokens.");
    }
}
