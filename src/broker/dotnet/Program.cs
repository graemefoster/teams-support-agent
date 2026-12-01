using System.Text.Json;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using TeamsSupport.Web;

var builder = WebApplication.CreateBuilder(args);
builder.AddSupportTelemetry();
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 4 * 1024 * 1024;
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

var clientId = Identifier("API_CLIENT_ID");
var tenantId = Identifier("TENANT_ID");
var agentClientId = OptionalIdentifier("AGENT_CLIENT_ID");
var resourceUri = ApiResource("API_RESOURCE_URI", clientId, agentClientId);
var additionalServicePrincipals = (Environment.GetEnvironmentVariable("ADDITIONAL_SERVICE_PRINCIPAL_IDS") ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(value => Guid.TryParse(value, out var parsed)
        ? parsed.ToString()
        : throw new InvalidOperationException("ADDITIONAL_SERVICE_PRINCIPAL_IDS must contain valid GUIDs."))
    .ToHashSet(StringComparer.OrdinalIgnoreCase);
var devServiceUsers = (Environment.GetEnvironmentVariable("DEV_SERVICE_USER_IDS") ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(value => Guid.TryParse(value, out var parsed)
        ? parsed.ToString()
        : throw new InvalidOperationException("DEV_SERVICE_USER_IDS must contain valid GUIDs."))
    .ToHashSet(StringComparer.OrdinalIgnoreCase);
var authConfiguration = new AuthConfiguration(
    tenantId,
    clientId,
    resourceUri,
    Identifier("AGENT_PRINCIPAL_ID"),
    agentClientId,
    additionalServicePrincipals.Count > 0 ? additionalServicePrincipals : null,
    devServiceUsers.Count > 0 ? devServiceUsers : null);
var mode = Environment.GetEnvironmentVariable("SUPPORT_LOCAL") ?? "0";
if (mode is not ("0" or "1"))
{
    throw new InvalidOperationException("SUPPORT_LOCAL must be 0 or 1.");
}
var local = mode == "1";
var localServiceToken = local ? Required("LOCAL_SERVICE_TOKEN") : null;
var authenticator = new Authenticator(
    authConfiguration,
    localServiceToken,
    Required("COMPANION_SESSION_SECRET"));

var tableName = Environment.GetEnvironmentVariable("TABLE_NAME") ?? "SupportSessions";
TableClient table;
if (local)
{
    table = new TableClient(builder.Configuration["Storage:DevelopmentConnectionString"], tableName);
    await table.CreateIfNotExistsAsync();
}
else
{
    table = new TableClient(
        new Uri(Required("STORAGE_ACCOUNT_URL")),
        tableName,
        new DefaultAzureCredential());
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new() { Name = "TeamsSupportBrokerMcp", Version = "1.0.0" };
})
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<ScreenCaptureMcpTools>();
builder.Services.AddOptions<ScreenshotOptions>()
    .BindConfiguration("Screenshots")
    .ValidateDataAnnotations()
    .Validate(options => options.Retention > TimeSpan.Zero &&
        options.Retention <= TimeSpan.FromMinutes(5),
        "Screenshot retention must be positive and no longer than five minutes.")
    .Validate(options => options.SweepInterval > TimeSpan.Zero &&
        options.SweepInterval <= TimeSpan.FromMinutes(1),
        "Screenshot sweep interval must be positive and no longer than one minute.")
    .Validate(options => local ||
        Uri.TryCreate(options.ServiceUri, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.UserInfo),
        "Screenshots:ServiceUri must be an HTTPS Blob service URI without credentials.")
    .ValidateOnStart();
builder.Services.AddSingleton(services =>
{
    var configuration = services.GetRequiredService<
        Microsoft.Extensions.Options.IOptions<ScreenshotOptions>>().Value;
    var blobs = local
        ? new BlobServiceClient(builder.Configuration["Storage:DevelopmentConnectionString"])
        : new BlobServiceClient(new Uri(configuration.ServiceUri), new DefaultAzureCredential());
    return blobs.GetBlobContainerClient(configuration.ContainerName);
});
builder.Services.AddSingleton<IScreenshotStore, BlobScreenshotStore>();
builder.Services.AddHostedService<ScreenshotCleanupService>();
builder.Services.AddSingleton<ISessionStore>(new AzureTableSessionStore(table, tenantId));
builder.Services.AddSingleton(services => new Broker(
    services.GetRequiredService<ISessionStore>(), tenantId,
    services.GetRequiredService<IScreenshotStore>(),
    logger: services.GetRequiredService<ILogger<Broker>>()));
builder.Services.AddSingleton(authenticator);

var app = builder.Build();
if (local)
{
    await app.Services.GetRequiredService<BlobContainerClient>().CreateIfNotExistsAsync();
}
await app.Services.GetRequiredService<Broker>().RecoverAsync();
var publicUrl = Environment.GetEnvironmentVariable("PUBLIC_URL");
var production = app.Environment.IsProduction();
Uri? developmentOrigin = null;
if (!production && Uri.TryCreate(publicUrl, UriKind.Absolute, out var configuredOrigin) &&
    configuredOrigin.Host is "localhost" or "127.0.0.1" or "::1")
{
    developmentOrigin = new Uri(configuredOrigin.GetLeftPart(UriPartial.Authority));
}

app.UseExceptionHandler(handler =>
{
    handler.Run(async context =>
    {
        var feature = context.Features.Get<
            Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
        await WriteErrorAsync(context,
            feature?.Error ?? new InvalidOperationException());
    });
});

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Cache-Control"] = "no-store";

    var origin = context.Request.Headers.Origin.ToString();
    var expected = Uri.TryCreate(publicUrl, UriKind.Absolute, out var configured)
        ? configured.GetLeftPart(UriPartial.Authority)
        : $"{context.Request.Scheme}://{context.Request.Host}";
    if (!string.IsNullOrEmpty(origin) &&
        origin != expected &&
        origin != developmentOrigin?.GetLeftPart(UriPartial.Authority))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "origin_not_allowed",
            message = "This origin is not allowed.",
        });
        return;
    }
    if (!string.IsNullOrEmpty(origin) &&
        origin == developmentOrigin?.GetLeftPart(UriPartial.Authority))
    {
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlAllowMethods = "GET,POST,OPTIONS";
        context.Response.Headers.AccessControlAllowHeaders =
            "Authorization,Content-Type,X-Capture-Generation";
        context.Response.Headers.Vary = "Origin";
    }
    if (HttpMethods.IsOptions(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }
    await next();
});

app.Use(async (context, next) =>
{
    var service = context.Request.Path.StartsWithSegments("/internal");
    var api = context.Request.Path.StartsWithSegments("/api");
    var isPublic = context.Request.Path == "/api/config";
    if ((!api && !service) || isPublic)
    {
        await next();
        return;
    }

    try
    {
        Owner owner;
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!service && string.IsNullOrEmpty(authorization))
        {
            context.Request.Cookies.TryGetValue(
                Authenticator.CompanionCookieName, out var companion);
            owner = authenticator.AuthenticateCompanion(companion);
        }
        else
        {
            owner = await authenticator.AuthenticateAsync(
                authorization, service, context.RequestAborted);
        }
        context.Items[nameof(Owner)] = owner;
        await next();
    }
    catch (Exception error)
    {
        await WriteErrorAsync(context, error);
    }
});

app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/api/config", () => Results.Json(new
{
    tenantId,
    clientId,
    scope = $"{resourceUri}/access_as_user",
}));

app.MapPost("/api/handoff/redeem", async (
    HttpContext context,
    PairingRequest input,
    Broker service,
    Authenticator auth,
    CancellationToken cancellationToken) =>
{
    var redeemed = await service.RedeemAsync(
        Text(input.PairingCode, "pairingCode", 128),
        local ? null : OwnerOf(context),
        cancellationToken);
    context.Response.Cookies.Append(
        Authenticator.CompanionCookieName,
        auth.IssueCompanion(redeemed.Owner),
        new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/api",
            MaxAge = TimeSpan.FromHours(2),
        });
    return Results.Json(redeemed.Session);
});

app.MapGet("/api/session", async (
    HttpContext context, Broker service, CancellationToken cancellationToken) =>
{
    using var _ = Telemetry.SuppressTracing();
    return Results.Json(await service.SessionAsync(OwnerOf(context), cancellationToken));
});

app.MapPost("/api/handoff", async (
    HttpContext context, Broker service, CancellationToken cancellationToken) =>
    Results.Json(await service.HandoffAsync(OwnerOf(context), cancellationToken)));

app.MapPost("/api/pair", async (
    HttpContext context,
    PairingRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
    Results.Json(await service.PairAsync(
        OwnerOf(context),
        Text(input.PairingCode, "pairingCode", 128),
        cancellationToken)));

app.MapPost("/api/sharing", async (
    HttpContext context,
    SharingRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
    Results.Json(await service.SharingAsync(
        OwnerOf(context), input.Sharing, cancellationToken)));

app.MapPost("/api/frames/{captureId}", async (
    HttpContext context,
    string captureId,
    Broker service,
    CancellationToken cancellationToken) =>
{
    var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (feature is not null && !feature.IsReadOnly)
    {
        feature.MaxRequestBodySize = 4 * 1024 * 1024;
    }
    var generationValue = context.Request.Headers["X-Capture-Generation"].ToString();
    if (!int.TryParse(generationValue, out var generation) || generation < 0)
    {
        throw ApiException.Invalid(
            "X-Capture-Generation must be a nonnegative integer.");
    }
    if (context.Request.ContentType?.Split(';')[0] is not ("image/jpeg" or "image/png"))
    {
        throw ApiException.Invalid("A binary JPEG or PNG body is required.");
    }
    await using var memory = new MemoryStream();
    await context.Request.Body.CopyToAsync(memory, cancellationToken);
    await service.UploadAsync(
        OwnerOf(context),
        Uuid(captureId),
        generation,
        memory.ToArray(),
        context.Request.ContentType.Split(';')[0],
        cancellationToken);
    return Results.NoContent();
}).DisableAntiforgery();

app.MapPost("/api/pageframes/{captureId}", async (
    HttpContext context,
    string captureId,
    PageFrameRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    if (input.Image is null || input.Image.Length > 4 * 1024 * 1024 ||
        input.Overview is { Length: > 4 * 1024 * 1024 } ||
        input.PageText is null || input.PageText.Length > 20000)
    {
        throw ApiException.Invalid("A bounded screenshot and page text are required.");
    }
    byte[] bytes;
    byte[]? overview;
    try
    {
        bytes = Convert.FromBase64String(input.Image);
        overview = input.Overview is null ? null : Convert.FromBase64String(input.Overview);
    }
    catch (FormatException)
    {
        throw ApiException.Invalid("The screenshot must be valid base64.");
    }
    await service.UploadAsync(
        OwnerOf(context), Uuid(captureId), input.Generation,
        bytes, input.ContentType ?? "", cancellationToken, input.PageText, overview);
    return Results.NoContent();
});

// Browser-side steps (extension requests, captures) are invisible to the server otherwise.
app.MapPost("/api/diagnostics", (
    HttpContext context, DiagnosticRequest input, ILogger<Program> logger) =>
{
    var owner = OwnerOf(context);
    logger.LogInformation(
        "companion_event session={Session} event={Event} detail={Detail}",
        owner.SessionId,
        Clip(input.Event, 64),
        Clip(input.Detail, 1000));
    return Results.NoContent();
});

app.MapPost("/api/end", async (
    HttpContext context, Broker service, CancellationToken cancellationToken) =>
{
    await service.EndAsync(OwnerOf(context), cancellationToken);
    context.Response.Cookies.Delete(
        Authenticator.CompanionCookieName,
        new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/api",
        });
    return Results.NoContent();
});

app.MapPost("/internal/bind", async (
    BindRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    if (input.ConversationReference.ValueKind != JsonValueKind.Object ||
        input.ConversationReference.GetRawText().Length > 4000)
    {
        throw ApiException.Invalid(
            "A bounded conversationReference object is required.");
    }
    return Results.Json(await service.BindConversationAsync(
        Uuid(input.TenantId),
        Uuid(input.UserId),
        input.ConversationReference,
        Text(input.ActivityId, "activityId", 256),
        Text(input.Text, "text", 4000),
        input.Analyze,
        input.ExpectedSessionId is null ? null : Uuid(input.ExpectedSessionId),
        cancellationToken));
});

app.MapGet("/internal/sessions/{id}", async (
    string id, Broker service, CancellationToken cancellationToken) =>
    Results.Json(await service.InternalSessionAsync(Uuid(id), cancellationToken)));

app.MapGet("/internal/sessions/{id}/commands/{commandId}", async (
    string id,
    string commandId,
    Broker service,
    CancellationToken cancellationToken) =>
    Results.Json(await service.GetCommandAsync(
        Uuid(id), Uuid(commandId), cancellationToken)));

app.MapPost("/internal/sessions/{id}/commands/{commandId}/claim", async (
    string id,
    string commandId,
    Broker service,
    CancellationToken cancellationToken) =>
    Results.Json(await service.ClaimAsync(
        Uuid(id), Uuid(commandId), cancellationToken)));

app.MapPost("/internal/sessions/{id}/commands/{commandId}/complete", async (
    string id,
    string commandId,
    CompleteRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    await service.CompleteAsync(
        Uuid(id), Uuid(commandId), Text(input.Text, "text", 4000),
        ResponseId(input.SpecialistResponseId), cancellationToken);
    return Results.NoContent();
});

app.MapPost("/internal/sessions/{id}/commands/{commandId}/fail", async (
    string id,
    string commandId,
    FailureRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    await service.FailAsync(
        Uuid(id), Uuid(commandId), Text(input.Message, "message", 512),
        cancellationToken);
    return Results.NoContent();
});

app.MapPost("/internal/sessions/{id}/commands/{commandId}/delivery", async (
    string id,
    string commandId,
    DeliveryRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    if (input.Status is not ("sent" or "failed" or "uncertain"))
    {
        throw ApiException.Invalid("A valid delivery status is required.");
    }
    await service.DeliveryAsync(
        Uuid(id), Uuid(commandId), input.Status, cancellationToken);
    return Results.NoContent();
});

app.MapPost("/internal/sessions/{id}/capture", async (
    HttpContext context,
    string id,
    CaptureRequest input,
    Broker service,
    CancellationToken cancellationToken) =>
{
    var frame = await service.CaptureAsync(
        Uuid(id), Uuid(input.CommandId), cancellationToken);
    context.Response.Headers["X-Capture-Id"] = frame.CaptureId;
    return frame.PageText is null
        ? Results.Bytes(frame.Bytes, frame.Type)
        : Results.Json(new
        {
            image = Convert.ToBase64String(frame.Bytes),
            contentType = frame.Type,
            pageText = frame.PageText,
            overview = frame.Overview is null ? null : Convert.ToBase64String(frame.Overview),
        });
});

app.MapPost("/internal/sessions/{id}/commands/{commandId}/captures/{captureId}/ack", async (
    string id, string commandId, string captureId,
    Broker service, CancellationToken cancellationToken) =>
{
    await service.AcknowledgeCaptureAsync(
        Uuid(id), Uuid(commandId), Uuid(captureId), cancellationToken);
    return Results.NoContent();
});

app.MapMcp("/internal/mcp");

app.MapFallback("/api/{**path}", () =>
    Results.Json(new { error = "not_found", message = "Route not found." },
        statusCode: StatusCodes.Status404NotFound));
app.MapFallback("/internal/{**path}", () =>
    Results.Json(new { error = "not_found", message = "Route not found." },
        statusCode: StatusCodes.Status404NotFound));

var reactDist = Environment.GetEnvironmentVariable("WEB_DIST");
if (string.IsNullOrWhiteSpace(reactDist))
{
    reactDist = Directory.Exists(app.Environment.WebRootPath)
        ? app.Environment.WebRootPath
        : Path.GetFullPath(Path.Combine(
            app.Environment.ContentRootPath, "..", "..", "web", "dist"));
}
else
{
    reactDist = Path.GetFullPath(reactDist);
}
if (Directory.Exists(reactDist))
{
    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = new PhysicalFileProvider(reactDist),
    });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(reactDist),
    });
    app.MapFallbackToFile("{**path:nonfile}", "index.html", new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(reactDist),
    });
}

await app.RunAsync();

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException(
            $"Missing required configuration: {name}");

static string Identifier(string name)
{
    var value = Required(name);
    return Guid.TryParse(value, out _)
        ? value
        : throw new InvalidOperationException(
            $"Invalid identifier configuration: {name}");
}

static string? OptionalIdentifier(string name) =>
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))
        ? null
        : Identifier(name);

static string ApiResource(string name, string clientId, string? agentClientId)
{
    var value = Required(name);
    return AuthConfiguration.SupportsResourceUri(value, clientId, agentClientId)
        ? value
        : throw new InvalidOperationException(
            $"Invalid API resource configuration: {name}");
}

static Owner OwnerOf(HttpContext context) =>
    context.Items[nameof(Owner)] as Owner ??
    throw new ApiException(401, "unauthorized",
        "A valid access token with the required permissions is required.");

static string Text(string? value, string name, int maximum)
{
    value = value?.Trim();
    return !string.IsNullOrEmpty(value) && value.Length <= maximum
        ? value
        : throw ApiException.Invalid(
            $"{name} must contain 1-{maximum} characters.");
}

static string Clip(string? value, int maximum) =>
    string.IsNullOrEmpty(value) ? "" :
    (value.Length > maximum ? value[..maximum] : value).ReplaceLineEndings(" ");

static string? ResponseId(string? value) =>
    value is null ||
    (value.Length is > 0 and <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        ? value
        : throw ApiException.Invalid("specialistResponseId is not a valid response id.");

static string Uuid(string? value) =>
    Guid.TryParse(value, out _)
        ? value!
        : throw ApiException.Invalid("A valid UUID is required.");

static async Task WriteErrorAsync(HttpContext context, Exception error)
{
    if (context.Response.HasStarted)
    {
        return;
    }
    context.Response.Clear();
    if (error is ApiException apiError)
    {
        context.RequestServices.GetRequiredService<ILogger<Program>>().Log(
            apiError.StatusCode == 401 ? LogLevel.Information : LogLevel.Warning,
            "request_rejected method={Method} path={Path} status={Status} code={Code} message={Message}",
            context.Request.Method, context.Request.Path, apiError.StatusCode, apiError.Code, apiError.Message);
        context.Response.StatusCode = apiError.StatusCode;
        await context.Response.WriteAsJsonAsync(new
        {
            error = apiError.Code,
            message = apiError.Message,
        });
        return;
    }
    if (error is BadHttpRequestException requestError)
    {
        context.Response.StatusCode = requestError.StatusCode;
        await context.Response.WriteAsJsonAsync(new
        {
            error = requestError.StatusCode == 413
                ? "payload_too_large"
                : "invalid_request",
            message = requestError.StatusCode == 413
                ? "Request exceeds the size limit."
                : "Invalid request body.",
        });
        return;
    }
    context.RequestServices.GetRequiredService<ILogger<Program>>().LogError(
        error,
        "request_failed method={Method} path={Path} trace_id={TraceId}",
        context.Request.Method, context.Request.Path, context.TraceIdentifier);
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new
    {
        error = "server_error",
        message = "The request could not be completed. Please try again.",
    });
}

public sealed record PairingRequest(string? PairingCode);
public sealed record SharingRequest(bool Sharing);
public sealed record DiagnosticRequest(string? Event, string? Detail);
public sealed record CompleteRequest(string? Text, string? SpecialistResponseId = null);
public sealed record FailureRequest(string? Message);
public sealed record DeliveryRequest(string? Status);
public sealed record CaptureRequest(string? CommandId);
public sealed record PageFrameRequest(
    int Generation, string? Image, string? ContentType, string? PageText, string? Overview);
public sealed record BindRequest(
    string? TenantId,
    string? UserId,
    JsonElement ConversationReference,
    string? ActivityId,
    string? Text,
    bool Analyze = false,
    string? ExpectedSessionId = null);

public partial class Program;
