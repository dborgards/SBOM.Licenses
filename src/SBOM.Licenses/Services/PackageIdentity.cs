using System.Text.RegularExpressions;
using NuGet.Versioning;
using SBOM.Licenses.Models;

namespace SBOM.Licenses.Services;

internal sealed partial record PackageIdentity(string Id, string Version, bool Inferred)
{
    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdPattern();

    public static bool TryCreate(SbomComponent component, out PackageIdentity? package, out string? reason)
    {
        package = null;
        reason = null;
        var id = component.Name;
        var version = component.Version;
        var purl = component.PackageUrl;
        if (purl is not null)
        {
            if (!purl.StartsWith("pkg:nuget/", StringComparison.Ordinal))
            {
                reason = "Package URL is not NuGet.";
                return false;
            }
            var value = purl["pkg:nuget/".Length..];
            var at = value.IndexOf('@');
            if (at < 1 || value.IndexOfAny(['?', '#', '/']) >= 0)
            {
                reason = "A plain, versioned NuGet PURL is required; qualifiers and subpaths are not supported.";
                return false;
            }
            id = Uri.UnescapeDataString(value[..at]);
            version = Uri.UnescapeDataString(value[(at + 1)..]);
        }
        if (id is null || !PackageIdPattern().IsMatch(id) || version is null || version.Length > 128 ||
            !NuGetVersion.TryParse(version, out var parsed))
        {
            reason = "Invalid or missing NuGet name or version.";
            return false;
        }
        var normalized = Normalize(parsed);
        if (purl is not null && component.Version is not null &&
            (!NuGetVersion.TryParse(component.Version, out var declared) || Normalize(declared) != normalized))
        {
            reason = "SBOM version and PURL version disagree.";
            return false;
        }
        package = new PackageIdentity(id.ToLowerInvariant(), normalized, purl is null);
        return true;
    }

    public static string Normalize(NuGetVersion version) => version.ToNormalizedString().ToLowerInvariant();
    public string FileName => $"{Id}.{Version}.nupkg";
    public string Key => $"pkg:nuget/{Id}@{Version}";
}
