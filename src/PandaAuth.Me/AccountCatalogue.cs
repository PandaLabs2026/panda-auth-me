using System.Net.Http.Headers;

namespace PandaAuth.Me;

internal sealed record AccountCatalogue(Uri Endpoint, string Credential)
{
    private const string ClientName = "panda-account-catalogue";

    internal static void Configure(WebApplicationBuilder builder, bool publicAccounts)
    {
        var url = builder.Configuration["AccountCenter:CatalogueUrl"];
        if (!publicAccounts || string.IsNullOrEmpty(url)) return;
        var token = builder.Configuration["AccountCenter:CatalogueToken"];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
            !(endpoint.Scheme == "https" || (endpoint.Scheme == "http" && endpoint.IsLoopback)) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            token is null || token.Length < 32 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidOperationException("The account catalogue requires a secure endpoint and dedicated credential.");

        builder.Services.AddSingleton(new AccountCatalogue(new Uri(endpoint, "/v1/my-apps"), token));
        builder.Services.AddHttpClient(ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 32 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    internal static void Map(WebApplication app, Uri issuer)
    {
        app.MapGet("/me/api/my-apps", async (HttpContext context, MeSessionValidator validator, IHttpClientFactory clients) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (app.Services.GetService<AccountCatalogue>() is not { } catalogue) return Results.NotFound();
            if (context.User.Identity?.IsAuthenticated != true) return Results.Unauthorized();
            if (await validator.ValidateAsync(context, issuer, context.RequestAborted) is { } failure) return failure;

            using var request = new HttpRequestMessage(HttpMethod.Get, catalogue.Endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", catalogue.Credential);
            try
            {
                using var client = clients.CreateClient(ClientName);
                using var response = await client.SendAsync(request, context.RequestAborted);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
                    return Results.StatusCode(503);
                return Results.Bytes(await response.Content.ReadAsByteArrayAsync(context.RequestAborted), "application/json");
            }
            catch (HttpRequestException) { return Results.StatusCode(503); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            { return Results.StatusCode(503); }
        });
    }
}
