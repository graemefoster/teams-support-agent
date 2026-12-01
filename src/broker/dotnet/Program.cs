using TeamsSupport.Web;

var builder = WebApplication.CreateBuilder(args);
builder.AddSupportTelemetry();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = BrokerHosting.MaxRequestBytes);
builder.Services.AddBrokerApi(builder.Configuration);
builder.Services.AddBrokerStorage(builder.Configuration);

var app = builder.Build();
await app.InitializeBrokerStateAsync();
app.UseBrokerApi();
app.UseCompanionSpa();
app.MapBrokerApi();
await app.RunAsync();

/// <summary>Entry point, visible to integration tests.</summary>
public partial class Program;
