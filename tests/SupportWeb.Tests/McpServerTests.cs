using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SkiaSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class McpServerTests
{
    [Fact]
    public async Task McpEndpointRequiresServiceAuthListsCaptureToolAndDeletesBlobOnConsume()
    {
        var tenantId = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid().ToString();
        var screenshots = new MemoryScreenshotStore();
        var broker = new Broker(
            new MemorySessionStore(), tenantId, screenshots, TimeSpan.FromSeconds(5));
        const string serviceToken = "test-service-token";

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(broker);
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "TeamsSupportBrokerMcp", Version = "1.0.0" };
        })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<ScreenCaptureMcpTools>();

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/internal"))
            {
                var auth = context.Request.Headers.Authorization.ToString();
                if (!string.Equals(auth, $"Bearer {serviceToken}", StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }

            await next();
        });
        app.MapMcp("/internal/mcp");
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        var endpoint = new Uri(new Uri(address), "/internal/mcp");

        using var http = new HttpClient();
        using var unauthResponse = await http.PostAsync(endpoint, new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = $"Bearer {serviceToken}",
                },
            },
            http,
            ownsHttpClient: false);

        await using var client = await McpClient.CreateAsync(transport);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "capture_shared_screen");

        var owner = new Owner(tenantId, userId);
        var initial = await BindAsync(broker, tenantId, userId, "/share", false);
        await broker.PairAsync(owner, Property(initial, "pairingCode"));
        await broker.ClaimAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"));
        await broker.CompleteAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"),
            "Open the companion.");
        await broker.SharingAsync(owner, true);

        var analyze = await BindAsync(broker, tenantId, userId, "/analyse", true);
        var sessionId = Property(analyze, "sessionId");
        var commandId = Property(analyze, "commandId");
        await broker.ClaimAsync(sessionId, commandId);

        var png = ValidPng();
        var captureTask = client.CallToolAsync(
            "capture_shared_screen",
            new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["commandId"] = commandId,
            });

        JsonElement pending = default;
        for (var i = 0; i < 40; i++)
        {
            var session = JsonSerializer.SerializeToElement(
                await broker.SessionAsync(owner), JsonDefaults.Options);
            if (session.TryGetProperty("pendingCapture", out var found) &&
                found.ValueKind == JsonValueKind.Object)
            {
                pending = found;
                break;
            }

            await Task.Delay(25);
        }

        Assert.Equal(JsonValueKind.Object, pending.ValueKind);
        await broker.UploadAsync(
            owner,
            pending.GetProperty("id").GetString()!,
            pending.GetProperty("generation").GetInt32(),
            png,
            "image/png",
            pageText: "Sign-in failed",
            overview: png);

        var toolResult = await captureTask;
        Assert.NotEqual(true, toolResult.IsError);
        var images = toolResult.Content.OfType<ImageContentBlock>().ToList();
        Assert.Equal(2, images.Count);
        Assert.All(images, image =>
        {
            Assert.Equal("image/png", image.MimeType);
            Assert.Equal(png, image.DecodedData.ToArray());
        });
        Assert.Equal("Sign-in failed",
            Assert.Single(toolResult.Content.OfType<TextContentBlock>()).Text);
        Assert.Empty(screenshots.Frames);
    }

    private static Task<object> BindAsync(
        Broker broker,
        string tenantId,
        string userId,
        string text,
        bool analyze) =>
        broker.BindConversationAsync(
            tenantId,
            userId,
            JsonSerializer.SerializeToElement(new
            {
                channelId = "msteams",
                conversation = new
                {
                    id = "trusted",
                    conversationType = "personal",
                },
            }),
            Guid.NewGuid().ToString(),
            text,
            analyze,
            null);

    private static string Property(object payload, string name) =>
        JsonSerializer.SerializeToElement(payload, JsonDefaults.Options)
            .GetProperty(name).GetString()!;

    private static byte[] ValidPng()
    {
        using var bitmap = new SKBitmap(2, 2);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
