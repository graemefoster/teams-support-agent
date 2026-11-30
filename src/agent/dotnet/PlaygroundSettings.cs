namespace TeamsSupport.Agent;

public sealed record PlaygroundSettings(int Port, Uri ServiceUrl)
{
    public static PlaygroundSettings? Load(
        IConfiguration configuration, bool local)
    {
        var section = configuration.GetSection("Playground");
        if (!section.GetValue<bool>("Enabled"))
        {
            return null;
        }
        if (!local)
        {
            throw new InvalidOperationException(
                "Playground requires SUPPORT_LOCAL=1.");
        }
        var port = section.GetValue<int>("Port");
        if (port is < 1024 or > 65535 or 3000 or 8088 ||
            !Uri.TryCreate(section["ServiceUrl"], UriKind.Absolute, out var service) ||
            service.Scheme != Uri.UriSchemeHttp ||
            service.Host != "127.0.0.1" ||
            service.IsDefaultPort ||
            service.Port == port ||
            service.AbsolutePath != "/_connector" ||
            !string.IsNullOrEmpty(service.UserInfo) ||
            !string.IsNullOrEmpty(service.Query) ||
            !string.IsNullOrEmpty(service.Fragment))
        {
            throw new InvalidOperationException(
                "Playground requires a separate local port and a loopback HTTP connector URL.");
        }
        return new PlaygroundSettings(port, service);
    }
}
