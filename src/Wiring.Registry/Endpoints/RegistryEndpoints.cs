using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wiring.Registry.Data;
using Wiring.Registry.Models;
using Wiring.Registry.Services;

namespace Wiring.Registry.Endpoints;

/// <summary>Body of POST /api/v1/register.</summary>
public sealed record RegisterRequest(
    AppManifest Manifest,
    Dictionary<string, string>? Baseline = null,
    string? Instance = null,
    string? WebhookUrl = null);

/// <summary>Body of POST /api/v1/apps/{appId}/ack.</summary>
public sealed record AckRequest(long Revision);

/// <summary>
/// REST surface of the registry. App-facing endpoints (resolve/poll/heartbeat/ack)
/// authenticate with the installation's bearer token; admin endpoints (register/
/// unregister/list) with the shared admin key (header <c>X-Wiring-Admin</c>).
/// </summary>
public static class RegistryEndpoints
{
    public static void MapRegistryEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        // ------------------------------------------------------------ app-facing

        api.MapGet("/resolve", async (HttpContext http, [FromServices] RegistryService registry,
                [FromServices] IConfiguration config, CancellationToken ct) =>
            {
                var auth = await AuthenticateAsync(http, registry, ct);
                if (auth.Error is not null) return auth.Error;
                return Results.Ok(auth.Resolution);
            })
            .WithName("Resolve");

        api.MapPost("/heartbeat", async (HttpContext http, [FromServices] RegistryService registry,
                [FromServices] IConfiguration config, CancellationToken ct) =>
            {
                var auth = await AuthenticateAsync(http, registry, ct);
                if (auth.Error is not null) return auth.Error;
                var (ok, revision, status) = await registry.HeartbeatAsync(auth.Token!, ct);
                return ok
                    ? Results.Ok(new { status = status.ToString().ToLowerInvariant(), revision })
                    : Results.Unauthorized();
            })
            .WithName("Heartbeat");

        api.MapGet("/events", async (HttpContext http, [FromServices] RegistryService registry,
                [FromServices] IConfiguration config, CancellationToken ct) =>
            {
                var auth = await AuthenticateAsync(http, registry, ct);
                if (auth.Error is not null) return auth.Error;
                var result = await registry.PollAsync(auth.Token!, ct);
                return Results.Ok(new
                {
                    revision = result.Revision,
                    events = result.Events.Select(e => new
                    {
                        id = e.Id,
                        @event = e.EventType,
                        provider_app = e.ProviderApp,
                        provider_installation_id = e.ProviderInstallationId,
                        revision = e.Revision,
                        created_utc = e.CreatedUtc,
                    }),
                    resolutions = result.Resolutions,
                });
            })
            .WithName("PollEvents");

        api.MapPost("/ack", async (HttpContext http, [FromServices] RegistryService registry,
                [FromServices] IConfiguration config, [FromBody] AckRequest request, CancellationToken ct) =>
            {
                var auth = await AuthenticateAsync(http, registry, ct);
                if (auth.Error is not null) return auth.Error;
                var ok = await registry.AckAsync(auth.Token!, request.Revision, ct);
                return ok ? Results.NoContent() : Results.Unauthorized();
            })
            .WithName("Ack");

        // ------------------------------------------------------------ admin

        api.MapPost("/register", async ([FromServices] RegistryService registry,
                [FromHeader(Name = "X-Wiring-Admin")] string? adminKey,
                [FromServices] IConfiguration config,
                RegisterRequest request, CancellationToken ct) =>
            {
                if (!IsAdmin(config, adminKey)) return Results.Unauthorized();
                try
                {
                    var result = await registry.RegisterAsync(request.Manifest, request.Baseline,
                        request.Instance, request.WebhookUrl, ct);
                    // Fan out to subscribers of this app (if it provides anything).
                    await registry.FanOutAsync(result.Installation.Id, result.Installation.AppId, ct);
                    return Results.Ok(new
                    {
                        installation_id = result.Installation.Id,
                        app_id = result.Installation.AppId,
                        revision = result.Resolution.Revision,
                        // Token is returned exactly once, on first registration.
                        api_token = result.ApiToken,
                        resolution = result.Resolution,
                    });
                }
                catch (ManifestInvalidException ex)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["manifest"] = [.. ex.Errors],
                    });
                }
            })
            .WithName("Register");

        api.MapDelete("/apps/{appId}", async ([FromServices] RegistryService registry,
                [FromHeader(Name = "X-Wiring-Admin")] string? adminKey,
                [FromServices] IConfiguration config, string appId,
                [FromQuery] string? instance, CancellationToken ct) =>
            {
                if (!IsAdmin(config, adminKey)) return Results.Unauthorized();
                await registry.UnregisterAsync(appId, instance, ct);
                return Results.NoContent();
            })
            .WithName("Unregister");

        api.MapGet("/apps", async ([FromServices] RegistryDbContext db,
                [FromHeader(Name = "X-Wiring-Admin")] string? adminKey,
                [FromServices] IConfiguration config, CancellationToken ct) =>
            {
                if (!IsAdmin(config, adminKey)) return Results.Unauthorized();
                var items = await db.Installations.AsNoTracking().OrderBy(i => i.AppId).ToListAsync(ct);
                return Results.Ok(items.Select(i => new
                {
                    installation_id = i.Id,
                    app_id = i.AppId,
                    instance = i.Instance,
                    status = i.Status.ToString().ToLowerInvariant(),
                    last_heartbeat_utc = i.LastHeartbeatUtc,
                    revision = i.Revision,
                    acked_revision = i.AckedRevision,
                    registered_utc = i.RegisteredUtc,
                    requires = i.Manifest.Requires.Select(r => new { app = r.App, service = r.Service, optional = r.Optional }),
                    provides = i.Manifest.Provides.Select(p => p.Name),
                }));
            })
            .WithName("ListApps");

        api.MapGet("/apps/{appId}/manifest", async ([FromServices] RegistryDbContext db,
                string appId, CancellationToken ct) =>
            {
                var installations = await db.Installations.AsNoTracking()
                    .Where(i => i.AppId == appId).ToListAsync(ct);
                if (installations.Count == 0) return Results.NotFound();
                // Manifests are not secret; the first instance's manifest is representative.
                return Results.Ok(installations[0].Manifest);
            })
            .WithName("GetManifest");

        api.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .WithName("Health");
    }

    private static bool IsAdmin(IConfiguration config, string? key)
    {
        var configured = config["Wiring:AdminKey"];
        return !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(configured) && key == configured;
    }

    private static async Task<(Resolution? Resolution, string? Token, IResult? Error)> AuthenticateAsync(
        HttpContext http, RegistryService registry, CancellationToken ct)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return (null, null, Results.Unauthorized());

        var token = header["Bearer ".Length..].Trim();
        if (token.Length == 0) return (null, null, Results.Unauthorized());

        var resolution = await registry.ResolveByTokenAsync(token, ct);
        return resolution is null
            ? (null, null, Results.Unauthorized())
            : (resolution, token, null);
    }
}
