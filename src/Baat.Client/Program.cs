using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Baat.Client;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var apiBase = builder.Configuration["ApiBaseUrl"] ?? builder.HostEnvironment.BaseAddress;

builder.Services.AddTransient<ApiCredentialsHandler>();

builder.Services.AddHttpClient(string.Empty, client =>
{
	client.BaseAddress = new Uri(apiBase);
}).AddHttpMessageHandler<ApiCredentialsHandler>();

builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddScoped<CookieSession>();
builder.Services.AddScoped<AuthenticationStateProvider>(services => services.GetRequiredService<CookieSession>());

await builder.Build().RunAsync();

sealed class ApiCredentialsHandler : DelegatingHandler
{
	protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);

		if (!request.Headers.Contains("X-Requested-With"))
		{
			request.Headers.Add("X-Requested-With", "Baat");
		}

		return base.SendAsync(request, cancellationToken);
	}
}
