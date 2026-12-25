using Wiring.Registry.Models;

namespace Wiring.Registry.Services;

/// <summary>What the resolver needs to know about a provider installation.</summary>
public sealed record ProviderView(
    Guid InstallationId,
    string AppId,
    AppManifest Manifest,
    Dictionary<string, string> Baseline,
    Dictionary<string, string> Values);

/// <summary>
/// Pure resolution engine: given an app's manifest and the currently installed
/// providers, computes the resolved values. No database access — the service layer
/// feeds it provider views. This makes the wiring semantics (provider later,
/// placeholders, defaults, secrets, env-var naming) unit-testable.
/// </summary>
public static class ValueResolver
{
    /// <summary>
    /// Environment prefix for a requirement's slots:
    /// <c>{APPID}_{SLOT}</c> without service, <c>{APPID}_{SERVICE}_{SLOT}</c> with.
    /// e.g. cyberverse + livekit/url → <c>LIVEKIT_URL</c>.
    /// </summary>
    public static string EnvKey(string appId, Requirement req, string slotName)
    {
        var prefix = req.Service is { Length: > 0 }
            ? $"{req.App}_{req.Service}"
            : req.App;
        return $"{prefix}_{slotName}".ToUpperInvariant().Replace('-', '_');
    }

    public static Resolution Resolve(Installation consumer, IReadOnlyList<ProviderView> providers)
    {
        var resolution = new Resolution
        {
            InstallationId = consumer.Id.ToString(),
            AppId = consumer.AppId,
            Revision = consumer.Revision,
            ResolvedAt = DateTime.UtcNow,
        };

        foreach (var req in consumer.Manifest.Requires)
        {
            // A provider can register multiple instances of the same app id (multi-service
            // hosts). Pick the one whose offering/service matches, else the only one.
            var candidates = providers.Where(p => p.AppId == req.App).ToList();
            if (req.Service is { Length: > 0 })
            {
                var named = candidates
                    .Where(p => p.Manifest.Provides.Any(o => o.Name == req.Service))
                    .ToList();
                if (named.Count > 0) candidates = named;
            }

            var provider = candidates.Count == 1 ? candidates[0] : candidates.FirstOrDefault();

            var resolvedReq = new ResolvedRequirement
            {
                App = req.App,
                Service = req.Service,
                ProviderInstallationId = provider?.InstallationId.ToString(),
                ProviderInstalled = provider is not null,
                Complete = true,
            };

            foreach (var slot in req.Slots)
            {
                var resolved = ResolveSlot(req, slot, provider, consumer);
                resolvedReq.Slots.Add(resolved);
                if (resolved.Status is SlotStatus.Unresolved && slot.Required && !req.Optional)
                {
                    resolvedReq.Complete = false;
                }

                if (resolved.Value is not null)
                    resolution.Env[EnvKey(consumer.AppId, req, slot.Name)] = resolved.Value;
            }

            resolution.Requirements.Add(resolvedReq);
        }

        return resolution;
    }

    private static ResolvedSlot ResolveSlot(Requirement req, Slot slot, ProviderView? provider, Installation consumer)
    {
        // 1. Static value wins (consumer overrode it at registration).
        if (!string.IsNullOrEmpty(slot.Static))
            return new ResolvedSlot
            {
                Name = slot.Name,
                Value = slot.Static,
                Status = SlotStatus.Ok,
                IsDefault = false,
                Secret = slot.Secret,
            };

        // 2. Consumer baseline (values supplied at registration, e.g. substituted templates).
        var baselineKey = EnvKey(consumer.AppId, req, slot.Name);
        if (consumer.Baseline.TryGetValue(baselineKey, out var baseline) && baseline.Length > 0)
            return new ResolvedSlot
            {
                Name = slot.Name,
                Value = baseline,
                Status = SlotStatus.Ok,
                IsDefault = false,
                Secret = slot.Secret,
            };

        // 3. Provider value.
        if (provider is not null)
        {
            var source = slot.Source ?? slot.Name;
            var offering = req.Service is { Length: > 0 }
                ? provider.Manifest.Provides.FirstOrDefault(o => o.Name == req.Service) ?? provider.Manifest.Provides.FirstOrDefault()
                : provider.Manifest.Provides.FirstOrDefault();

            string? value = null;
            if (offering is not null)
            {
                // Values map first, then derived endpoint URL, then baseline values.
                if (offering.Values.TryGetValue(source, out var v) && v.Length > 0)
                    value = v;
                else if (offering.Endpoints.FirstOrDefault(e => e.Name == source) is { } ep &&
                         ep.Url is { Length: > 0 } url)
                    value = url;
                else if (provider.Baseline.TryGetValue(source, out var bv) && bv.Length > 0)
                    value = bv;
            }

            if (value is not null)
                return new ResolvedSlot
                {
                    Name = slot.Name,
                    Value = value,
                    Status = SlotStatus.Ok,
                    IsDefault = false,
                    Secret = slot.Secret,
                };
        }

        // 4. Default value (placeholder semantics: the app keeps running degraded).
        if (!string.IsNullOrEmpty(slot.Default))
            return new ResolvedSlot
            {
                Name = slot.Name,
                Value = slot.Default,
                Status = slot.Required && req.Optional && provider is null ? SlotStatus.ProviderMissing : SlotStatus.Ok,
                IsDefault = true,
                Secret = slot.Secret,
            };

        // 5. Nothing at all.
        return new ResolvedSlot
        {
            Name = slot.Name,
            Value = null,
            Status = provider is null ? SlotStatus.ProviderMissing : SlotStatus.Missing,
            IsDefault = true,
            Secret = slot.Secret,
        };
    }
}
