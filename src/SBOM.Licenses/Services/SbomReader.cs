using System.Text.Json;
using SBOM.Licenses.Models;

namespace SBOM.Licenses.Services;

internal static class SbomReader
{
    private const int MaxSbomBytes = 32 * 1024 * 1024;

    public static async Task<IReadOnlyList<SbomComponent>> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        using var buffer = await BoundedRead.CopyAsync(stream, MaxSbomBytes, cancellationToken);
        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            bytes = bytes[3..];
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 128 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A JSON SBOM must be an object.");

        var results = new List<SbomComponent>();
        var isCycloneDx = Text(root, "bomFormat") == "CycloneDX";
        var spdxVersion = Text(root, "spdxVersion");
        var isSpdx = spdxVersion?.StartsWith("SPDX-", StringComparison.Ordinal) == true &&
            Version.TryParse(spdxVersion["SPDX-".Length..], out var version) && version.Major == 2;
        if (isCycloneDx && spdxVersion is not null)
            throw new InvalidDataException("Ambiguous SBOM format.");
        if (isCycloneDx)
        {
            foreach (var component in Array(root, "components"))
                ReadCycloneDx(component, results, cancellationToken);
            // The product itself is not a dependency, but its nested components are.
            foreach (var component in Array(Property(Property(root, "metadata"), "component"), "components"))
                ReadCycloneDx(component, results, cancellationToken);
        }
        else if (isSpdx)
        {
            var packages = Array(root, "packages").ToArray();
            var described = Array(root, "documentDescribes").Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            var documentId = Text(root, "SPDXID");
            if (documentId is not null)
            {
                foreach (var relationship in Array(root, "relationships"))
                {
                    if (Text(relationship, "spdxElementId") == documentId &&
                        Text(relationship, "relationshipType") == "DESCRIBES" &&
                        Text(relationship, "relatedSpdxElement") is { } related)
                        described.Add(related);
                }
            }

            // DESCRIBES may identify a package that is itself the intended export. Only set
            // aside the single, explicit, non-PURL product subject when there are other rows.
            var subject = packages.Length > 1 && described.Count == 1 ? described.Single() : null;
            foreach (var package in packages)
                results.Add(ReadSpdx(package, subject));
        }
        else
            throw new InvalidDataException("Supported formats: CycloneDX JSON and SPDX 2.x JSON.");
        return results;
    }

    private static void ReadCycloneDx(JsonElement component, List<SbomComponent> results, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireObject(component);
        var licenses = Array(component, "licenses").ToArray();
        var refs = Array(component, "externalReferences").ToArray();
        string? FindRef(string type) => refs.Where(r => Is(Text(r, "type"), type)).Select(r => Text(r, "url")).FirstOrDefault();
        var namesArchive = Array(component, "properties").Any(p =>
            Text(p, "name") == "bsi:component:filename" &&
            Text(p, "value")?.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) == true);
        results.Add(new SbomComponent(Text(component, "name"), Text(component, "version"), Text(component, "purl"), Text(component, "bom-ref"),
            licenses.Select(l => Text(l, "expression") ?? Text(Property(l, "license"), "id") ?? Text(Property(l, "license"), "name"))
                .OfType<string>().ToArray(),
            FindRef("license") ?? licenses.Select(l => Text(Property(l, "license"), "url")).OfType<string>().FirstOrDefault(), FindRef("vcs"),
            ReadDigests(Array(component, "hashes"), "alg", "content"), namesArchive));
        foreach (var child in Array(component, "components"))
            ReadCycloneDx(child, results, token);
    }

    private static SbomComponent ReadSpdx(JsonElement package, string? subject)
    {
        RequireObject(package);
        var refs = Array(package, "externalRefs").ToArray();
        var purl = refs.Where(r => Is(Text(r, "referenceType"), "purl") && Is(Text(r, "referenceCategory"), "PACKAGE-MANAGER"))
            .Select(r => Text(r, "referenceLocator")).FirstOrDefault();
        var vcs = refs.Where(r => Is(Text(r, "referenceCategory"), "OTHER") && Is(Text(r, "referenceType"), "git"))
            .Select(r => Text(r, "referenceLocator")).FirstOrDefault() ?? Text(package, "downloadLocation");
        var licenses = new[] { Text(package, "licenseConcluded"), Text(package, "licenseDeclared") }
            .Where(s => !string.IsNullOrWhiteSpace(s) && !Is(s, "NOASSERTION") && !Is(s, "NONE"))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (licenses.Length == 0)
            licenses = Array(package, "licenseInfoFromFiles")
                .Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString())
                .OfType<string>().Where(s => !Is(s, "NOASSERTION") && !Is(s, "NONE")).Distinct().ToArray();
        var reference = Text(package, "SPDXID");
        var isSubject = subject is not null && subject == reference && purl is null;
        return new SbomComponent(Text(package, "name"), Text(package, "versionInfo"), purl, reference, licenses, null, vcs,
            ReadDigests(Array(package, "checksums"), "algorithm", "checksumValue"), IsDocumentSubject: isSubject);
    }

    private static ComponentDigest[] ReadDigests(IEnumerable<JsonElement> items, string algorithmName, string valueName) =>
        items.Select(item => new ComponentDigest(Text(item, algorithmName) ?? string.Empty, Text(item, valueName) ?? string.Empty)).ToArray();

    private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static void RequireObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("SBOM record must be an object.");
    }
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static IEnumerable<JsonElement> Array(JsonElement value, string name) => Property(value, name) switch
    {
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray(),
        { ValueKind: JsonValueKind.Undefined } => [],
        _ => throw new InvalidDataException($"SBOM property '{name}' must be an array.")
    };
}
