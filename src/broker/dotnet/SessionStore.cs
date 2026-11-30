using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace TeamsSupport.Web;

public interface ISessionStore
{
    Task<StoredSession?> GetAsync(string id, CancellationToken cancellationToken = default);
    Task<StoredSession?> ByOwnerAsync(Owner owner, CancellationToken cancellationToken = default);
    Task CreateAsync(SupportSession session, CancellationToken cancellationToken = default);
    Task SaveAsync(StoredSession value, CancellationToken cancellationToken = default);
    Task DeleteAsync(StoredSession value, CancellationToken cancellationToken = default);
    IAsyncEnumerable<StoredSession> AllAsync(CancellationToken cancellationToken = default);
}

public static class SessionStore
{
    public const int MaxSessionBytes = 40 * 1024;

    public static void AssertSize(SupportSession session, int reserve = 0)
    {
        var json = JsonSerializer.Serialize(session, JsonDefaults.Options);
        if (Math.Max(Encoding.UTF8.GetByteCount(json), json.Length * 2) + reserve > MaxSessionBytes)
        {
            Compact(session);
            json = JsonSerializer.Serialize(session, JsonDefaults.Options);
        }
        if (Math.Max(Encoding.UTF8.GetByteCount(json), json.Length * 2) + reserve > MaxSessionBytes)
        {
            throw new ApiException(413, "session_full",
                "This session is full. End Session and start a new session in Teams.");
        }
    }

    private static void Compact(SupportSession session)
    {
        if (session.Events.Count > 40)
        {
            session.Events.RemoveRange(0, session.Events.Count - 40);
        }
        if (session.Commands.Count > 40)
        {
            session.Commands.RemoveRange(0, session.Commands.Count - 40);
        }
        var json = JsonSerializer.Serialize(session, JsonDefaults.Options);
        while (Math.Max(Encoding.UTF8.GetByteCount(json), json.Length * 2) > 36 * 1024 &&
               session.Events.Count > 10)
        {
            session.Events.RemoveAt(0);
            json = JsonSerializer.Serialize(session, JsonDefaults.Options);
        }
    }

    public static string OwnerKey(Owner owner)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.TenantId}:{owner.UserId}"));
        return $"owner-{Convert.ToHexStringLower(bytes)}";
    }
}

public sealed class MemorySessionStore : ISessionStore
{
    private readonly Dictionary<string, StoredSession> _sessions = [];
    private readonly Dictionary<string, string> _owners = [];

    public Task<StoredSession?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        _sessions.TryGetValue(id, out var value);
        return Task.FromResult(value is null ? null : Clone(value));
    }

    public Task<StoredSession?> ByOwnerAsync(Owner owner, CancellationToken cancellationToken = default) =>
        GetAsync(_owners.GetValueOrDefault(SessionStore.OwnerKey(owner)) ?? "", cancellationToken);

    public Task CreateAsync(SupportSession session, CancellationToken cancellationToken = default)
    {
        SessionStore.AssertSize(session);
        var key = SessionStore.OwnerKey(new Owner(session.TenantId, session.UserId));
        if (_owners.ContainsKey(key) || _sessions.ContainsKey(session.Id))
        {
            throw ApiException.Conflict("Session already exists.");
        }

        _owners[key] = session.Id;
        _sessions[session.Id] = new StoredSession(Clone(session), "1");
        return Task.CompletedTask;
    }

    public Task SaveAsync(StoredSession value, CancellationToken cancellationToken = default)
    {
        SessionStore.AssertSize(value.Session);
        if (!_sessions.TryGetValue(value.Session.Id, out var current) || current.ETag != value.ETag)
        {
            throw ApiException.Conflict("Session changed. Retry the request.");
        }

        _sessions[value.Session.Id] = new StoredSession(Clone(value.Session),
            (int.Parse(value.ETag, System.Globalization.CultureInfo.InvariantCulture) + 1).ToString());
        return Task.CompletedTask;
    }

    public Task DeleteAsync(StoredSession value, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(value.Session.Id, out var current) || current.ETag != value.ETag)
        {
            throw ApiException.Conflict("Session changed. Retry the request.");
        }

        _sessions.Remove(value.Session.Id);
        _owners.Remove(SessionStore.OwnerKey(new Owner(value.Session.TenantId, value.Session.UserId)));
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredSession> AllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var value in _sessions.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return Clone(value);
            await Task.Yield();
        }
    }

    private static StoredSession Clone(StoredSession value) => new(Clone(value.Session), value.ETag);
    private static SupportSession Clone(SupportSession value) =>
        JsonSerializer.Deserialize<SupportSession>(
            JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
}

public sealed class AzureTableSessionStore(TableClient client, string tenantId) : ISessionStore
{
    public async Task<StoredSession?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetEntityAsync<TableEntity>(tenantId, id,
                cancellationToken: cancellationToken);
            return Decode(response.Value);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            return null;
        }
    }

    public async Task<StoredSession?> ByOwnerAsync(Owner owner, CancellationToken cancellationToken = default)
    {
        if (owner.TenantId != tenantId)
        {
            return null;
        }

        try
        {
            var response = await client.GetEntityAsync<TableEntity>(
                tenantId, SessionStore.OwnerKey(owner), cancellationToken: cancellationToken);
            var sessionId = response.Value.GetString("sessionId") ??
                response.Value.GetString("SessionId") ??
                throw new InvalidDataException("Stored owner entry is missing its session ID.");
            return await GetAsync(sessionId, cancellationToken);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            return null;
        }
    }

    public async Task CreateAsync(SupportSession session, CancellationToken cancellationToken = default)
    {
        var transaction = new[]
        {
            new TableTransactionAction(TableTransactionActionType.Add, Entity(session)),
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity(
                tenantId, SessionStore.OwnerKey(new Owner(session.TenantId, session.UserId)))
            {
                ["sessionId"] = session.Id,
            }),
        };
        await client.SubmitTransactionAsync(transaction, cancellationToken);
    }

    public async Task SaveAsync(StoredSession value, CancellationToken cancellationToken = default)
    {
        try
        {
            await client.UpdateEntityAsync(Entity(value.Session), new ETag(value.ETag),
                TableUpdateMode.Replace, cancellationToken);
        }
        catch (RequestFailedException error) when (error.Status is 409 or 412)
        {
            throw ApiException.Conflict("Session changed. Retry the request.");
        }
    }

    public async Task DeleteAsync(StoredSession value, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(value.Session.Id, cancellationToken);
        if (current is null || current.ETag != value.ETag)
        {
            throw ApiException.Conflict("Session changed. Retry the request.");
        }

        await client.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Delete,
                new TableEntity(tenantId, value.Session.Id)),
            new TableTransactionAction(TableTransactionActionType.Delete,
                new TableEntity(tenantId,
                    SessionStore.OwnerKey(new Owner(value.Session.TenantId, value.Session.UserId)))),
        ], cancellationToken);
    }

    public async IAsyncEnumerable<StoredSession> AllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var entity in client.QueryAsync<TableEntity>(
                           $"PartitionKey eq '{tenantId.Replace("'", "''", StringComparison.Ordinal)}'",
                           cancellationToken: cancellationToken))
        {
            if (entity.ContainsKey("payload") || entity.ContainsKey("Payload"))
            {
                yield return Decode(entity);
            }
        }
    }

    private TableEntity Entity(SupportSession session)
    {
        SessionStore.AssertSize(session);
        return new TableEntity(tenantId, session.Id)
        {
            ["payload"] = JsonSerializer.Serialize(session, JsonDefaults.Options),
        };
    }

    private static StoredSession Decode(TableEntity entity)
    {
        var payload = entity.GetString("payload") ?? entity.GetString("Payload") ??
            throw new InvalidDataException("Stored session is missing its payload.");
        var session = JsonSerializer.Deserialize<SupportSession>(
            payload, JsonDefaults.Options) ??
            throw new InvalidDataException("Stored session payload is null.");
        return new StoredSession(session, entity.ETag.ToString());
    }
}
