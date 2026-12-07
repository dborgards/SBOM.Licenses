using System.Text;
using System.Xml;
using System.Text.Json;
using SBOM.Licenses.Configuration;

namespace SBOM.Licenses.Services;

internal sealed class LicenseDownloadOrchestrator(
    LicenseDownloaderConfig config, LicenseDownloader downloader, LicenseFileManager files, PackageExclusionService exclusion)
{
    public async Task<int> ExecuteAsync(CancellationToken token)
    {
        files.Prepare();
        // Invalidate a previous successful report before scanning; cancellation must not leave a stale green manifest.
        await files.SaveManifestAsync(new LicenseManifest(1, config.Strict, false, [], "Run not completed."), token);
        IReadOnlyList<Models.SbomComponent> components;
        try
        {
            components = await SbomReader.ReadAsync(config.SbomPath, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            await files.SaveManifestAsync(new LicenseManifest(1, config.Strict, false, [], ex.Message), token);
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        var entries = new ManifestEntry[components.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, components.Count), new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = config.MaxParallelism
        }, async (index, cancellation) =>
        {
            var component = components[index];
            if (component.IsDocumentSubject)
            {
                entries[index] = new(component, null, "subject", Reason: "Explicitly described SPDX product, not a dependency row.");
                return;
            }
            PackageIdentity.TryCreate(component, out var package, out var reason);
            var identity = package?.Key ?? component.PackageUrl;
            if (exclusion.IsExcluded(package?.Id ?? component.Name ?? string.Empty))
            {
                entries[index] = new(component, identity, "excluded", Reason: "Explicit package exclusion.");
                return;
            }

            var written = new List<ManifestFile>();
            LicenseResolution? result = null;
            try
            {
                result = await downloader.ResolveAsync(component, package, reason, cancellation);
                foreach (var evidence in result.Files ?? [])
                    written.Add(await files.SaveAsync(component, package, evidence, cancellation));
                entries[index] = new(component, identity, result.Status, result.Source, result.PackageSha256,
                    result.Expression, written, result.Reason, result.ArchiveDigestStatus);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                HttpRequestException or JsonException or FormatException or DecoderFallbackException or XmlException)
            {
                entries[index] = new(component, identity, "unresolved", result?.Source, result?.PackageSha256,
                    result?.Expression, written, ex.Message, result?.ArchiveDigestStatus);
            }
        });

        var subjects = entries.Count(e => e.Status == "subject");
        var excluded = entries.Count(e => e.Status == "excluded");
        var eligible = entries.Length - subjects - excluded;
        var resolved = entries.Count(e => e.Status == "resolved");
        var advisory = entries.Count(e => e.Status == "advisory");
        var unresolved = entries.Count(e => e.Status == "unresolved");
        var error = config.Strict && eligible == 0 ? "No eligible components were resolved." : files.StrictOutputError(entries);
        if (error is null && entries.Where(entry => entry.PackageSha256 is not null)
            .GroupBy(entry => entry.Identity).Any(group => group.Select(entry => entry.PackageSha256)
                .Distinct(StringComparer.Ordinal).Skip(1).Any()))
            error = "More than one package archive was used for the same identity.";
        var complete = error is null && eligible > 0 && resolved == eligible;
        await files.SaveManifestAsync(new LicenseManifest(1, config.Strict, complete, entries, error), token);

        Console.WriteLine($"Components: {entries.Length}; subjects: {subjects}; excluded: {excluded}; resolved: {resolved}; advisory: {advisory}; unresolved: {unresolved}.");
        Console.WriteLine($"Manifest: {Path.Combine(files.OutputDirectory, LicenseFileManager.ManifestName)}");
        if (error is not null)
            Console.Error.WriteLine(error);
        return (error is not null || (config.Strict ? !complete : unresolved > 0)) ? 1 : 0;
    }
}
