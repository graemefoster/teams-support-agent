using System.Net.Http.Headers;

namespace TeamsSupport.Agent;

public sealed class DelegatedGraphClient(HttpClient http)
{
    public async Task<GraphProfile> GetProfileAsync(
        string accessToken, string expectedUserId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedUserId);
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=id,displayName");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var profile = await response.Content.ReadFromJsonAsync<GraphProfile>(cancellationToken);
        if (profile is null || string.IsNullOrWhiteSpace(profile.DisplayName) ||
            !string.Equals(profile.Id, expectedUserId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Graph profile does not match the signed-in Teams user.");
        }
        return profile;
    }
}

public sealed record GraphProfile(string Id, string DisplayName);
