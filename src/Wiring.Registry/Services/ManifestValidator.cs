using Wiring.Registry.Models;

namespace Wiring.Registry.Services;

/// <summary>Result of manifest validation.</summary>
public sealed record ManifestValidation(bool Valid, IReadOnlyList<string> Errors);

/// <summary>
/// Validates wiring manifests before they are stored. Keeps the store consistent so
/// resolution can never trip over a malformed manifest.
/// </summary>
public static class ManifestValidator
{
    private static readonly HashSet<string> AllowedSlotTypes =
        new(StringComparer.OrdinalIgnoreCase) { "string", "number", "bool", "url" };

    private static readonly HashSet<string> AllowedAuthTypes =
        new(StringComparer.OrdinalIgnoreCase) { "none", "apikey", "bearer", "basic", "oidc" };

    public static ManifestValidation Validate(AppManifest manifest)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(manifest.Id) || !IsId(manifest.Id))
            errors.Add("id: required, lowercase letters/digits/-/_ (e.g. \"cyberverse\")");

        // A pure provider (requires == []) is valid: provider-only apps register with
        // an empty requires list. Requirements are only mandatory for consumers, which
        // cannot be distinguished at validation time — so allow empty here.

        var seenReqs = new HashSet<string>();
        var reqIndex = 0;
        foreach (var req in manifest.Requires ?? [])
        {
            var prefix = $"requires[{reqIndex}]";
            reqIndex++;

            if (string.IsNullOrWhiteSpace(req.App))
                errors.Add($"{prefix}.app: required");
            else if (!IsId(req.App))
                errors.Add($"{prefix}.app: \"{req.App}\" is not a valid id");

            if (req.Service is not null && string.IsNullOrWhiteSpace(req.Service))
                errors.Add($"{prefix}.service: must be non-empty when set");

            var key = $"{req.App}/{req.Service ?? ""}";
            if (!seenReqs.Add(key))
                errors.Add($"{prefix}: duplicate requirement {key}");

            var seenSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var slotIndex = 0;
            foreach (var slot in req.Slots)
            {
                var sprefix = $"{prefix}.slots[{slotIndex}]";
                slotIndex++;

                if (string.IsNullOrWhiteSpace(slot.Name))
                    errors.Add($"{sprefix}.name: required");
                else if (!seenSlots.Add(slot.Name))
                    errors.Add($"{sprefix}: duplicate slot name \"{slot.Name}\"");

                if (!AllowedSlotTypes.Contains(slot.Type))
                    errors.Add($"{sprefix}.type: \"{slot.Type}\" not in [string, number, bool, url]");

                // A required slot must carry a fallback (default/static) OR live in an
                // optional requirement — otherwise the consumer can never resolve it.
                var fallback = !string.IsNullOrWhiteSpace(slot.Default) || !string.IsNullOrWhiteSpace(slot.Static);
                if (slot.Required && !fallback && req.Optional)
                    errors.Add($"{sprefix}: required slots in an optional requirement need a default or static value");
            }
        }

        var seenOfferings = new HashSet<string>();
        var offIndex = 0;
        foreach (var offering in manifest.Provides ?? [])
        {
            var oprefix = $"provides[{offIndex}]";
            offIndex++;

            if (string.IsNullOrWhiteSpace(offering.Name))
                errors.Add($"{oprefix}.name: required");
            else if (!seenOfferings.Add(offering.Name))
                errors.Add($"{oprefix}: duplicate offering name \"{offering.Name}\"");

            var seenEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var epIndex = 0;
            foreach (var ep in offering.Endpoints)
            {
                var eprefix = $"{oprefix}.endpoints[{epIndex}]";
                epIndex++;

                if (string.IsNullOrWhiteSpace(ep.Name))
                    errors.Add($"{eprefix}.name: required");
                else if (!seenEndpoints.Add(ep.Name))
                    errors.Add($"{eprefix}: duplicate endpoint name \"{ep.Name}\"");

                if (ep.Host is { Length: > 0 } && ep.Port is null or <= 0 or > 65535)
                    errors.Add($"{eprefix}: host set but port missing/invalid");

                if (ep.Url is { Length: > 0 } && !Uri.TryCreate(ep.Url, UriKind.Absolute, out _))
                    errors.Add($"{eprefix}.url: not a valid absolute URL");

                if (!AllowedAuthTypes.Contains(ep.Auth))
                    errors.Add($"{eprefix}.auth: \"{ep.Auth}\" not in [none, apikey, bearer, basic, oidc]");
            }
        }

        return new ManifestValidation(errors.Count == 0, errors);
    }

    private static bool IsId(string value) =>
        value.Length is > 0 and <= 128 &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');
}
