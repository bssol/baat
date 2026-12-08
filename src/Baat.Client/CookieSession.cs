using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace Baat.Client;

public sealed class CookieSession(HttpClient http) : AuthenticationStateProvider
{
    private Task<AuthenticationState>? session;

    public override Task<AuthenticationState> GetAuthenticationStateAsync() => session ??= ReadAsync();

    public Task<AuthenticationState> RefreshAsync()
    {
        session = ReadAsync();
        NotifyAuthenticationStateChanged(session);
        return session;
    }

    private async Task<AuthenticationState> ReadAsync()
    {
        try
        {
            using var response = await http.GetAsync("api/me");
            if (response.IsSuccessStatusCode)
            {
                var id = await response.Content.ReadFromJsonAsync<Guid?>();
                if (id is Guid userId && userId != Guid.Empty)
                    return new(new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "BaatCookie")));
            }
        }
        catch (HttpRequestException) { }
        catch (System.Text.Json.JsonException) { }

        return new(new ClaimsPrincipal(new ClaimsIdentity()));
    }
}
