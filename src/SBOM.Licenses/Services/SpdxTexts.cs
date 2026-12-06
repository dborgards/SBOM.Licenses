using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using NuGet.Packaging.Licenses;
using SBOM.Licenses.Configuration;

namespace SBOM.Licenses.Services;

internal sealed partial class SpdxTexts(LicenseDownloaderConfig config, ArtifactHttpClient http, CancellationToken token)
{
    internal const string Revision = "31ba1a50e5397e00a304dbadc76531740e89ee48"; // SPDX license-list-data v3.29.0
    private readonly ConcurrentDictionary<(string, bool), Lazy<Task<EvidenceFile?>>> _loaded = new();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    public async Task<IReadOnlyList<EvidenceFile>> ResolveAsync(string expression)
    {
        if (expression.Length > 1024)
            throw new InvalidDataException("SPDX expression exceeds the size limit.");
        var ids = new HashSet<(string Id, bool Exception)>();
        NuGetLicenseExpression.Parse(expression).OnEachLeafNode(
            license =>
            {
                if (!license.IsStandardLicense)
                    throw new InvalidDataException("Custom SPDX identifiers require package-specific text.");
                ids.Add((license.Identifier, false));
            },
            exception => ids.Add((exception.Identifier, true)));
        if (ids.Count is 0 or > 16)
            throw new InvalidDataException("The SPDX expression has an unsupported number of identifiers.");
        var files = new List<EvidenceFile>();
        foreach (var id in ids.OrderBy(x => x.Id, StringComparer.Ordinal).ThenBy(x => x.Exception))
        {
            if (!IdentifierPattern().IsMatch(id.Id))
                throw new InvalidDataException("Invalid SPDX identifier.");
            var file = await _loaded.GetOrAdd(id, key =>
                new Lazy<Task<EvidenceFile?>>(() => LoadAsync(key.Item1))).Value;
            if (file is null)
                throw new InvalidDataException($"SPDX text '{id.Id}' is unavailable.");
            files.Add(file);
        }
        // Keep the original expression in the manifest. Including both OR alternatives does not select one.
        return files;
    }

    private async Task<EvidenceFile?> LoadAsync(string id)
    {
        var relative = $"text/{id}.txt";
        if (config.SpdxTextDirectory is { } directory)
        {
            var path = Path.Combine(directory, relative);
            if (File.Exists(path))
            {
                using var local = await PackageSource.OpenBoundedAsync(path, token, LicenseDownloader.MaxTextBytes);
                return LicenseDownloader.TextFile("spdx-local:" + relative, local.ToArray());
            }
        }
        if (config.Offline)
            return null;
        var source = new Uri($"https://raw.githubusercontent.com/spdx/license-list-data/{Revision}/{relative}");
        using var remote = await http.GetAsync(source, ["raw.githubusercontent.com"], LicenseDownloader.MaxTextBytes, token);
        return remote is null ? null : LicenseDownloader.TextFile(source.AbsoluteUri, remote.ToArray());
    }
}
