using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using SkiaSharp;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class BrokerClientTests
{
    [Fact]
    public async Task CaptureAcknowledgesOnlyAfterReceivingAndValidatingTheImage()
    {
        var bytes = Png();
        var captureId = Guid.NewGuid().ToString();
        var requests = new List<string>();
        using var http = new HttpClient(new CaptureHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            if (requests.Count == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes),
                };
                response.Content.Headers.ContentType = new("image/png");
                response.Headers.Add("X-Capture-Id", captureId);
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));

        var image = await CreateClient(http).CaptureAsync("session", "command");

        Assert.Equal(bytes, image.Bytes);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(
        [
            "/internal/sessions/session/capture",
            $"/internal/sessions/session/commands/command/captures/{captureId}/ack",
        ], requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task InvalidCaptureResponsesAreNotAcknowledged(bool identifyCapture, bool corruptImage)
    {
        var requests = 0;
        using var http = new HttpClient(new CaptureHandler(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(corruptImage ? [1, 2, 3] : Png()),
            };
            response.Content.Headers.ContentType = new("image/png");
            if (identifyCapture) response.Headers.Add("X-Capture-Id", Guid.NewGuid().ToString());
            return response;
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateClient(http).CaptureAsync("session", "command"));

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FailedAcknowledgementDoesNotReturnAnImageForModelProcessing()
    {
        var requests = 0;
        using var http = new HttpClient(new CaptureHandler(_ =>
        {
            if (++requests > 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Png()),
            };
            response.Content.Headers.ContentType = new("image/png");
            response.Headers.Add("X-Capture-Id", Guid.NewGuid().ToString());
            return response;
        }));

        var error = await Assert.ThrowsAsync<BrokerException>(() =>
            CreateClient(http).CaptureAsync("session", "command"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(2, requests);
    }

    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(4, 4);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class CaptureHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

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
