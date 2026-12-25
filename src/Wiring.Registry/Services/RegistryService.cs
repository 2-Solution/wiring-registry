using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wiring.Registry.Data;
using Wiring.Registry.Models;

namespace Wiring.Registry.Services;

public sealed record RegisterResult(Installation Installation, Resolution Resolution, string? ApiToken);

public sealed record PollResult(long Revision, IReadOnlyList<PendingEvent> Events, IReadOnlyList<Resolution> Resolutions);

/// <summary>
/// Core registry operations: registration, resolution, subscriptions, heartbeats,
/// event queue and webhook delivery.
/// </summary>
public sealed class RegistryService(
    IDbContextFactory<RegistryDbContext> dbFactory,
    IOptions<RegistryOptions> options,
    IHttpClientFactory httpClientFactory,
    TimeProvider? timeProvider = null)
{
    private readonly RegistryOptions _options = options.Value;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ------------------------------------------------------------- registration

    /// <summary>
    /// Registers (or re-registers) an app installation. Validates the manifest, issues
    /// a token on first registration, refreshes the baseline, re-resolves values and
    /// re-subscribes to the required providers.
    /// </summary>
    public async Task<RegisterResult> RegisterAsync(AppManifest manifest, Dictionary<string, string>? baseline,
        string? instance, string? webhookUrl, CancellationToken ct = default)
    {
        var validation = ManifestValidator.Validate(manifest);
        if (!validation.Valid)
            throw new ManifestInvalidException(validation.Errors);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Installations
            .FirstOrDefaultAsync(i => i.AppId == manifest.Id && i.Instance == instance, ct);

        string? newToken = null;
        Installation installation;
        if (existing is null)
        {
            newToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            installation = new Installation
            {
                Id = Guid.NewGuid(),
                AppId = manifest.Id,
                Instance = instance,
                Manifest = manifest,
                Baseline = baseline ?? [],
                ApiToken = newToken,
                WebhookUrl = webhookUrl,
                RegisteredUtc = UtcNow,
            };
            db.Installations.Add(installation);
        }
        else
        {
            installation = existing;
            installation.Manifest = manifest;
            installation.WebhookUrl = webhookUrl ?? installation.WebhookUrl;
            // Re-registration replaces the baseline: an empty baseline clears overrides.
            installation.Baseline = baseline is null ? installation.Baseline : new Dictionary<string, string>(baseline);
            installation.Revision++;
            EnqueueEvent(db, installation.Id, EventTypes.ManifestUpdated, providerInstallationId: null, providerApp: null,
                installation.Revision);
        }

        await db.SaveChangesAsync(ct);

        // Re-subscribe to all required providers (idempotent).
        foreach (var req in manifest.Requires)
        {
            var already = await db.Subscriptions.AnyAsync(
                s => s.SubscriberId == installation.Id && s.ProviderApp == req.App && s.Service == req.Service, ct);
            if (!already)
                db.Subscriptions.Add(new Subscription
                {
                    Id = Guid.NewGuid(),
                    SubscriberId = installation.Id,
                    ProviderApp = req.App,
                    Service = req.Service,
                });
        }
        await db.SaveChangesAsync(ct);

        var resolution = await ResolveAsync(installation.Id, ct);
        return new RegisterResult(installation, resolution, newToken);
    }

    /// <summary>Removes an installation and queues <c>provider.uninstalled</c> for its subscribers.</summary>
    public async Task UnregisterAsync(string appId, string? instance, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var installation = await db.Installations
            .FirstOrDefaultAsync(i => i.AppId == appId && i.Instance == instance, ct);
        if (installation is null) return;

        var subscribers = await db.Subscriptions
            .Where(s => s.ProviderApp == appId && (s.Service == null || s.Service == ""))
            .Select(s => s.SubscriberId)
            .ToListAsync(ct);
        foreach (var subId in subscribers)
            EnqueueEvent(db, subId, EventTypes.ProviderUninstalled, installation.Id, appId, installation.Revision);

        db.Installations.Remove(installation);
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------- resolution

    /// <summary>Resolves the current values for one installation.</summary>
    public async Task<Resolution> ResolveAsync(Guid installationId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var consumer = await db.Installations.AsNoTracking().FirstAsync(i => i.Id == installationId, ct);
        var providers = await LoadProvidersAsync(db, consumer.Manifest.Requires, ct);
        return ValueResolver.Resolve(consumer, providers);
    }

    /// <summary>Resolves the current values for one installation identified by its API token.</summary>
    public async Task<Resolution?> ResolveByTokenAsync(string token, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var installation = await db.Installations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.ApiToken == token, ct);
        return installation is null ? null : await ResolveAsync(installation.Id, ct);
    }

    /// <summary>Resolves all installations; used by the change fan-out.</summary>
    public async Task<List<Resolution>> ResolveAllAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var consumers = await db.Installations.AsNoTracking().ToListAsync(ct);
        var result = new List<Resolution>(consumers.Count);
        foreach (var consumer in consumers)
        {
            var providers = await LoadProvidersAsync(db, consumer.Manifest.Requires, ct);
            result.Add(ValueResolver.Resolve(consumer, providers));
        }
        return result;
    }

    private static async Task<List<ProviderView>> LoadProvidersAsync(RegistryDbContext db,
        IReadOnlyList<Requirement> requirements, CancellationToken ct)
    {
        var appIds = requirements.Select(r => r.App).Distinct().ToList();
        var installs = await db.Installations.AsNoTracking()
            .Where(i => appIds.Contains(i.AppId))
            .ToListAsync(ct);
        return installs.Select(i => new ProviderView(
            i.Id, i.AppId, i.Manifest, i.Baseline,
            ProviderValues(i.Manifest, i.Baseline))).ToList();
    }

    /// <summary>
    /// Flattens a provider's published values: offering <c>values</c> + <c>env</c> maps and
    /// endpoint URLs keyed by endpoint name. Baseline stays separate (registration input).
    /// </summary>
    internal static Dictionary<string, string> ProviderValues(AppManifest manifest, Dictionary<string, string> baseline)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var offering in manifest.Provides)
        {
            foreach (var (k, v) in offering.Values) values[k] = v;
            foreach (var (k, v) in offering.Env) values[k] = v;
            foreach (var ep in offering.Endpoints)
                if (ep.Url is { Length: > 0 }) values[ep.Name] = ep.Url;
        }
        return values;
    }

    // ------------------------------------------------------------- change fan-out

    /// <summary>
    /// Queues <c>provider.updated</c> for every installation subscribed to the provider,
    /// but only when its resolved environment would actually change (diff between the
    /// provider's published values and the consumer's defaults). Call AFTER the provider's
    /// values are committed (e.g. right after the provider's RegisterAsync).
    /// </summary>
    public async Task FanOutAsync(Guid providerInstallationId, string providerAppId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var provider = await db.Installations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == providerInstallationId, ct);
        if (provider is null) return;

        var subscriberIds = await db.Subscriptions
            .Where(s => s.ProviderApp == providerAppId)
            .Select(s => s.SubscriberId)
            .Distinct()
            .ToListAsync(ct);

        var providerView = new ProviderView(
            provider.Id, provider.AppId, provider.Manifest, provider.Baseline,
            ProviderValues(provider.Manifest, provider.Baseline));

        foreach (var subId in subscriberIds)
        {
            var consumer = await db.Installations.FirstOrDefaultAsync(i => i.Id == subId, ct);
            if (consumer is null) continue;

            var appIds = consumer.Manifest.Requires.Select(r => r.App).Distinct().ToList();
            var others = (await db.Installations.AsNoTracking()
                    .Where(i => appIds.Contains(i.AppId) && i.Id != provider.Id)
                    .ToListAsync(ct))
                .Select(i => new ProviderView(i.Id, i.AppId, i.Manifest, i.Baseline,
                    ProviderValues(i.Manifest, i.Baseline)))
                .ToList();

            var withProvider = ValueResolver.Resolve(consumer, [.. others, providerView]);
            var withoutProvider = ValueResolver.Resolve(consumer, others);
            if (!SameResolution(withProvider, withoutProvider))
            {
                consumer.Revision++;
                EnqueueEvent(db, subId, EventTypes.ProviderUpdated, providerInstallationId, providerAppId, consumer.Revision);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private static bool SameResolution(Resolution a, Resolution b)
    {
        if (a.Env.Count != b.Env.Count) return false;
        foreach (var (k, v) in a.Env)
            if (!b.Env.TryGetValue(k, out var other) || other != v) return false;
        return true;
    }

    private void EnqueueEvent(RegistryDbContext db, Guid installationId, string eventType,
        Guid? providerInstallationId, string? providerApp, long revision)
    {
        db.Events.Add(new PendingEvent
        {
            Id = Guid.NewGuid(),
            InstallationId = installationId,
            ProviderInstallationId = providerInstallationId,
            EventType = eventType,
            ProviderApp = providerApp,
            Revision = revision,
            CreatedUtc = UtcNow,
        });
    }

    // ------------------------------------------------------------- heartbeat / ack / poll

    /// <summary>Marks the installation connected and acknowledges the current revision.</summary>
    public async Task<(bool ok, long? revision, ConnectionStatus status)> HeartbeatAsync(string token, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var installation = await db.Installations.FirstOrDefaultAsync(i => i.ApiToken == token, ct);
        if (installation is null) return (false, null, ConnectionStatus.Pending);

        installation.LastHeartbeatUtc = UtcNow;
        installation.Status = ConnectionStatus.Connected;
        installation.AckedRevision = installation.Revision;
        await db.SaveChangesAsync(ct);
        return (true, installation.Revision, installation.Status);
    }

    /// <summary>
    /// Long-poll/short-poll endpoint: returns undelivered events plus the fresh resolution.
    /// Marks the events delivered and the revision acked.
    /// </summary>
    public async Task<PollResult> PollAsync(string token, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var installation = await db.Installations.FirstOrDefaultAsync(i => i.ApiToken == token, ct);
        if (installation is null) throw new UnauthorizedAccessException("invalid token");

        var events = await db.Events
            .Where(e => e.InstallationId == installation.Id && !e.Delivered)
            .OrderBy(e => e.CreatedUtc)
            .Take(100)
            .ToListAsync(ct);
        var now = UtcNow;
        foreach (var ev in events)
        {
            ev.Delivered = true;
            ev.DeliveredUtc = now;
        }
        installation.AckedRevision = installation.Revision;
        await db.SaveChangesAsync(ct);

        var resolution = await ResolveAsync(installation.Id, ct);
        return new PollResult(installation.Revision, events, [resolution]);
    }

    /// <summary>Explicitly acknowledges a revision (app applied the new values).</summary>
    public async Task<bool> AckAsync(string token, long revision, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var installation = await db.Installations.FirstOrDefaultAsync(i => i.ApiToken == token, ct);
        if (installation is null) return false;
        if (revision <= installation.Revision) installation.AckedRevision = Math.Max(installation.AckedRevision, revision);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------- webhook delivery

    /// <summary>
    /// Background loop: pushes undelivered events to webhook URLs and recomputes stale
    /// statuses. Single instance; safe with the SQLite file store.
    /// </summary>
    public async Task RunWebhookLoopAsync(Action<Exception>? onError = null, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await DeliverPendingWebhooksAsync(ct);
                await RefreshStatusesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                onError?.Invoke(ex);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DeliverPendingWebhooksAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!_options.WebhooksEnabled) return;

        var pending = await db.Events
            .Include(e => e.Installation)
            .Where(e => !e.Delivered && e.Installation!.WebhookUrl != null && e.DeliveryAttempts < 5)
            .OrderBy(e => e.CreatedUtc)
            .Take(20)
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var client = httpClientFactory.CreateClient("registry-webhook");
        var now = UtcNow;
        foreach (var ev in pending)
        {
            ev.DeliveryAttempts++;
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    @event = ev.EventType,
                    provider_app = ev.ProviderApp,
                    revision = ev.Revision,
                    created_utc = ev.CreatedUtc,
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false });

                using var request = new HttpRequestMessage(HttpMethod.Post, ev.Installation!.WebhookUrl)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ev.Installation.ApiToken);
                var response = await client.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    ev.Delivered = true;
                    ev.DeliveredUtc = now;
                }
            }
            catch (Exception)
            {
                // keep for retry; attempts capped at 5
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task RefreshStatusesAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cutoff = UtcNow.Subtract(_options.HeartbeatTimeout);
        var stale = await db.Installations
            .Where(i => i.Status == ConnectionStatus.Connected && (i.LastHeartbeatUtc == null || i.LastHeartbeatUtc < cutoff))
            .ToListAsync(ct);
        foreach (var i in stale) i.Status = ConnectionStatus.Stale;
        if (stale.Count > 0) await db.SaveChangesAsync(ct);
    }
}

/// <summary>Thrown when a manifest fails validation; carries the error list.</summary>
public sealed class ManifestInvalidException(IReadOnlyList<string> errors)
    : Exception("manifest invalid: " + string.Join("; ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
