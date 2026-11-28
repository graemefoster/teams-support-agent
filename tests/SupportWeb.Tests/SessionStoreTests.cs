using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class SessionStoreTests
{
    [Theory]
    [InlineData("payload", "sessionId")]
    [InlineData("Payload", "SessionId")]
    public async Task OwnerLookupReadsSessionsFromEitherBrokerSchema(
        string payloadProperty, string ownerProperty)
    {
        using var handler = new StoredTableHandler(payloadProperty, ownerProperty);
        using var httpClient = new HttpClient(handler);
        var store = CreateStore(handler, httpClient);

        var stored = await store.ByOwnerAsync(handler.Owner);

        Assert.NotNull(stored);
        Assert.Equal(handler.SessionId, stored.Session.Id);
        Assert.Equal("existing Teams conversation",
            stored.Session.ConversationReference.GetProperty("conversation")
                .GetProperty("id").GetString());
        Assert.Equal("/share", Assert.Single(stored.Session.Commands).Text);
    }

    [Theory]
    [InlineData("payload", "sessionId")]
    [InlineData("Payload", "SessionId")]
    public async Task RecoveryPreservesExistingSessionsAndWritesCompatiblePayload(
        string payloadProperty, string ownerProperty)
    {
        using var handler = new StoredTableHandler(payloadProperty, ownerProperty);
        using var httpClient = new HttpClient(handler);
        var broker = new Broker(CreateStore(handler, httpClient), handler.Owner.TenantId,
            new MemoryScreenshotStore());

        await broker.RecoverAsync();

        Assert.NotNull(handler.UpdatedEntity);
        Assert.False(handler.UpdatedEntity.Value.TryGetProperty("Payload", out _));
        var recovered = JsonSerializer.Deserialize<SupportSession>(
            handler.UpdatedEntity.Value.GetProperty("payload").GetString()!,
            JsonDefaults.Options)!;
        Assert.Equal(handler.SessionId, recovered.Id);
        Assert.Equal(4, recovered.Generation);
        Assert.False(recovered.Sharing);
        Assert.Equal("failed", Assert.Single(recovered.Commands).Status);
    }

    private static AzureTableSessionStore CreateStore(
        StoredTableHandler handler, HttpClient httpClient)
    {
        var options = new TableClientOptions
        {
            Transport = new HttpClientTransport(httpClient),
        };
        options.Retry.MaxRetries = 0;
        var table = new TableClient(
            new Uri("https://fixture.table.core.windows.net"),
            "SupportSessions",
            new TableSharedKeyCredential("fixture",
                Convert.ToBase64String(new byte[32])),
            options);
        return new AzureTableSessionStore(table, handler.Owner.TenantId);
    }

    private sealed class StoredTableHandler : HttpMessageHandler
    {
        public Owner Owner { get; } = new(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222");
        public string SessionId { get; } = "33333333-3333-3333-3333-333333333333";
        public JsonElement? UpdatedEntity { get; private set; }
        private readonly Dictionary<string, object> _ownerRow;
        private readonly Dictionary<string, object> _sessionRow;

        public StoredTableHandler(string payloadProperty, string ownerProperty)
        {
            _ownerRow = new()
            {
                ["PartitionKey"] = Owner.TenantId,
                ["RowKey"] = SessionStore.OwnerKey(Owner),
                [ownerProperty] = SessionId,
            };
            _sessionRow = new()
            {
                ["PartitionKey"] = Owner.TenantId,
                ["RowKey"] = SessionId,
                ["odata.etag"] = "W/\"fixture-etag\"",
                [payloadProperty] = $$"""
                    {
                      "id": "{{SessionId}}",
                      "tenantId": "{{Owner.TenantId}}",
                      "userId": "{{Owner.UserId}}",
                      "status": "active",
                      "sharing": true,
                      "paired": true,
                      "generation": 3,
                      "events": [],
                      "commands": [{
                        "id": "existing-command", "requestId": "existing-activity",
                        "text": "/share", "analyze": false, "origin": "teams",
                        "generation": 3, "status": "queued", "delivery": "pending"
                      }],
                      "conversationReference": {
                        "channelId": "msteams",
                        "conversation": {
                          "id": "existing Teams conversation",
                          "conversationType": "personal"
                        }
                      }
                    }
                    """,
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                using var document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                UpdatedEntity = document.RootElement.Clone();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
            object result = !uri.Contains("PartitionKey=", StringComparison.Ordinal)
                ? new { value = new[] { _ownerRow, _sessionRow } }
                : uri.Contains(SessionStore.OwnerKey(Owner), StringComparison.Ordinal)
                    ? _ownerRow : _sessionRow;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(result), Encoding.UTF8, "application/json"),
            };
        }
    }
}
