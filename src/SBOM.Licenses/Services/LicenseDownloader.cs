using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NuGet.Packaging.Licenses;
using NuGet.Versioning;
using SBOM.Licenses.Configuration;
using SBOM.Licenses.Models;

namespace SBOM.Licenses.Services;

internal sealed record EvidenceFile(string Source, byte[] Content);
internal sealed record LicenseResolution(string Status, string? Source = null, string? PackageSha256 = null,
    string? Expression = null, IReadOnlyList<EvidenceFile>? Files = null, string? Reason = null, string? ArchiveDigestStatus = null);

internal sealed class LicenseDownloader(LicenseDownloaderConfig config, ArtifactHttpClient http, PackageSource packages, SpdxTexts spdx)
{
    internal const int MaxTextBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> LicenseNames = new(
        ["LICENSE", "LICENSE.txt", "LICENSE.md", "LICENCE", "LICENCE.txt", "LICENCE.md", "COPYING", "COPYING.txt", "LICENSE-MIT", "LICENSE-APACHE"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> NoticeNames = new(
        ["NOTICE", "NOTICE.txt", "NOTICE.md", "THIRD-PARTY-NOTICES", "THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.md",
            "ThirdPartyNotices.txt", "ThirdPartyNotices.md"], StringComparer.OrdinalIgnoreCase);

    public async Task<LicenseResolution> ResolveAsync(SbomComponent component, PackageIdentity? package, string? identityError, CancellationToken token)
    {
        if (package is not null && !(config.Strict && package.Inferred))
        {
            var opened = await packages.OpenAsync(package, token);
            if (opened is { } artifact)
            {
                using var stream = artifact.Content;
                var hash = Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length))).ToLowerInvariant();
                var digest = CheckArchiveDigests(component, stream, hash);
                if (digest.Error is not null)
                    return new("unresolved", artifact.Source, hash, Reason: digest.Error, ArchiveDigestStatus: digest.Status);
                try
                {
                    return (await ExtractAsync(stream, package, artifact.Source, hash, token)) with { ArchiveDigestStatus = digest.Status };
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
                    XmlException or NuGetLicenseExpressionParsingException or DecoderFallbackException)
                {
                    return new("unresolved", artifact.Source, hash, Reason: ex.Message, ArchiveDigestStatus: digest.Status);
                }
            }
        }
        if (!config.Strict && !config.Offline)
        {
            var hint = await ReadHintAsync(component, token);
            if (hint is not null)
                return hint;
        }
        return new("unresolved", Reason: identityError ?? (package?.Inferred == true && config.Strict
            ? "Strict mode requires an explicit NuGet PURL."
            : "No exact package available from the enabled sources."));
    }

    private (string Status, string? Error) CheckArchiveDigests(SbomComponent component, MemoryStream stream, string sha256)
    {
        if (component.Digests is not { Count: > 0 } declared)
            return ("not-provided", null);
        // A generic component hash can describe a DLL rather than the NuGet archive.
        if (!component.IdentifiesNuGetArchive && !config.AssumeComponentHashesAreNuGetArchiveDigests)
            return ("scope-not-verified", null);

        string? sha512 = null;
        var checkedCount = 0;
        foreach (var digest in declared)
        {
            var name = digest.Algorithm.ToUpperInvariant();
            var observed = name switch
            {
                "SHA-256" or "SHA256" => sha256,
                "SHA-512" or "SHA512" => sha512 ??= Convert.ToHexString(
                    SHA512.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length))),
                _ => null
            };
            if (observed is null)
                continue;
            if (!observed.Equals(digest.Value, StringComparison.OrdinalIgnoreCase))
                return ("mismatch", $"NuGet archive digest does not match the SBOM ({name}).");
            checkedCount++;
        }
        if (checkedCount == 0)
            return ("unsupported", config.Strict ? "The SBOM declares an archive digest, but none is supported (SHA-256 or SHA-512 required)." : null);
        return ("matched", null);
    }

    private async Task<LicenseResolution> ExtractAsync(MemoryStream stream, PackageIdentity package, string source, string hash, CancellationToken token)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var manifest = archive.Entries.Where(e => IsRoot(e) && e.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (manifest.Length != 1)
            throw new InvalidDataException("Expected exactly one root .nuspec.");
        using var nuspec = await ReadEntryAsync(manifest[0], token);
        using var reader = XmlReader.Create(nuspec, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxTextBytes
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name.LocalName != "package")
            throw new InvalidDataException("Invalid .nuspec root.");
        var meta = SingleElement(root, "metadata") ?? throw new InvalidDataException("Missing package metadata.");
        if (!package.Id.Equals(SingleElement(meta, "id")?.Value.Trim(), StringComparison.OrdinalIgnoreCase) ||
            !NuGetVersion.TryParse(SingleElement(meta, "version")?.Value.Trim(), out var actual) ||
            PackageIdentity.Normalize(actual) != package.Version)
            throw new InvalidDataException("Package ID or version does not match the SBOM.");

        var files = new List<EvidenceFile>();
        var status = package.Inferred ? "advisory" : "resolved";
        var license = SingleElement(meta, "license");
        string? expression = null;
        if (license?.Attribute("type")?.Value == "file")
        {
            var path = license.Value.Trim().Replace('\\', '/');
            var entries = archive.Entries.Where(e => e.FullName == path && e.Name.Length != 0).ToArray();
            if (entries.Length != 1)
                throw new InvalidDataException("The declared package license file is missing or ambiguous.");
            files.Add(await EntryFile(entries[0], token));
        }
        else if (license?.Attribute("type")?.Value == "expression")
        {
            expression = license.Value.Trim();
            // The SPDX templates do not replace package-specific copyright. Keep any packaged license and notices too.
            files.AddRange(await PackagedFiles(archive, LicenseNames, token));
            try
            {
                files.AddRange(await spdx.ResolveAsync(expression));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or NuGetLicenseExpressionParsingException or DecoderFallbackException)
            {
                return new("unresolved", source, hash, expression, Reason: ex.Message);
            }
        }
        else if (license is null)
        {
            status = "advisory";
            files.AddRange(await PackagedFiles(archive, LicenseNames, token));
            if (files.Count == 0)
                return new("unresolved", source, hash, Reason: "Package has no declared license or recognized root license file.");
        }
        else
            throw new InvalidDataException("Unsupported .nuspec license type.");

        foreach (var notice in await PackagedFiles(archive, NoticeNames, token))
        {
            if (!files.Any(f => f.Source == notice.Source))
                files.Add(notice);
        }
        return new(status, source, hash, expression, files, status == "advisory"
            ? "The package identity or its license was inferred rather than explicitly declared."
            : null);
    }

    private async Task<LicenseResolution?> ReadHintAsync(SbomComponent component, CancellationToken token)
    {
        if (Uri.TryCreate(component.LicenseUrl, UriKind.Absolute, out var direct) &&
            ArtifactHttpClient.IsAllowed(direct, config.AllowedHosts))
        {
            using var bytes = await http.GetAsync(direct, config.AllowedHosts, MaxTextBytes, token);
            if (bytes is not null)
                return new("advisory", $"license-url:{direct.IdnHost}", Files: [TextFile($"license-url:{direct.IdnHost}:{LicenseFileManager.Hash(Encoding.UTF8.GetBytes(direct.AbsoluteUri))}", bytes.ToArray())],
                    Reason: "URL was not verified against the package version.");
        }
        // GitHub evidence is opt-in and never promoted to version-specific evidence.
        if (config.AllowRepositoryHints && Uri.TryCreate(component.RepositoryUrl, UriKind.Absolute, out var repository) &&
            ArtifactHttpClient.IsAllowed(repository, ["github.com"]))
        {
            var parts = repository.AbsolutePath.Trim('/').Split('/');
            if (parts.Length == 2 && parts[1] != ".git" && parts.All(p => p.Length is > 0 and <= 100 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                && p is not "." and not ".."))
            {
                var repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
                if (repo is "" or "." or "..")
                    return null;
                var url = new Uri($"https://api.github.com/repos/{parts[0]}/{repo}/license");
                using var response = await http.GetAsync(url, ["api.github.com"], MaxTextBytes, token, config.GitHubToken);
                if (response is not null)
                {
                    using var json = await JsonDocument.ParseAsync(response, cancellationToken: token);
                    if (json.RootElement.TryGetProperty("content", out var value) && value.ValueKind == JsonValueKind.String &&
                        json.RootElement.TryGetProperty("encoding", out var encoding) && encoding.ValueKind == JsonValueKind.String && encoding.GetString() == "base64")
                        return new("advisory", url.AbsoluteUri, Files: [TextFile(url.AbsoluteUri, Convert.FromBase64String(value.GetString()!))],
                            Reason: "GitHub default-branch license is not bound to the package version.");
                }
            }
        }
        return null;
    }

    private static XElement? SingleElement(XElement parent, string name)
    {
        var elements = parent.Elements(parent.Name.Namespace + name).Take(2).ToArray();
        if (elements.Length > 1)
            throw new InvalidDataException($"Ambiguous .nuspec field: {name}.");
        return elements.FirstOrDefault();
    }

    private static bool IsRoot(ZipArchiveEntry entry) => entry.FullName == entry.Name;

    private static async Task<IReadOnlyList<EvidenceFile>> PackagedFiles(ZipArchive archive, HashSet<string> names, CancellationToken token)
    {
        var selected = archive.Entries.Where(e => IsRoot(e) && names.Contains(e.Name)).OrderBy(e => e.FullName, StringComparer.Ordinal).ToArray();
        if (selected.Length > 16 || selected.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
            throw new InvalidDataException("Package contains too many or ambiguous license or notice entries.");
        var result = new List<EvidenceFile>();
        foreach (var entry in selected)
            result.Add(await EntryFile(entry, token));
        return result;
    }

    private static async Task<EvidenceFile> EntryFile(ZipArchiveEntry entry, CancellationToken token)
    {
        using var buffer = await ReadEntryAsync(entry, token);
        return TextFile("nupkg:" + entry.FullName, buffer.ToArray());
    }

    private static async Task<MemoryStream> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken token)
    {
        if (entry.Length > MaxTextBytes)
            throw new InvalidDataException("Package metadata or license text exceeds the size limit.");
        await using var content = entry.Open();
        return await BoundedRead.CopyAsync(content, MaxTextBytes, token);
    }

    internal static EvidenceFile TextFile(string source, byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxTextBytes)
            throw new InvalidDataException("License text is empty or too large.");
        var text = bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })
            ? new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2)
            : bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })
                ? new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2)
                : new UTF8Encoding(false, true).GetString(bytes);
        var trimmed = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (trimmed.Length == 0 || text.Any(c => char.IsControl(c) && c is not '\t' and not '\r' and not '\n' and not '\f') ||
            trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected non-empty license text, not an HTML or binary response.");
        return new EvidenceFile(source, bytes);
    }
}
