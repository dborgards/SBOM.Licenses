using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SBOM.Licenses.Configuration;
using SBOM.Licenses.Models;

namespace SBOM.Licenses.Services;

internal sealed record ManifestFile(string File, string Sha256, string Source);
internal sealed record ManifestEntry(SbomComponent Component, string? Identity, string Status, string? Source = null,
    string? PackageSha256 = null, string? LicenseExpression = null, IReadOnlyList<ManifestFile>? Files = null, string? Reason = null, string? ArchiveDigestStatus = null);
internal sealed record LicenseManifest(int SchemaVersion, bool Strict, bool Complete, IReadOnlyList<ManifestEntry> Components,
    string? Reason = null);

internal sealed class LicenseFileManager(LicenseDownloaderConfig config)
{
    internal const string ManifestName = "licenses.manifest.json";
    private readonly string _output = Path.GetFullPath(config.OutputDirectory);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string OutputDirectory => _output;

    public void Prepare()
    {
        if (config.CreateOutputDirectoryIfNotExists)
            Directory.CreateDirectory(_output);
        RejectLink(_output);
        if (!Directory.Exists(_output))
            throw new DirectoryNotFoundException("The license output directory does not exist.");
    }

    public async Task<ManifestFile> SaveAsync(SbomComponent component, PackageIdentity? package, EvidenceFile evidence, CancellationToken token)
    {
        var prefix = new string((package is null ? component.Name ?? "unknown" : $"{package.Id}-{package.Version}")
            .Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        var identity = package?.Key ?? component.PackageUrl ?? JsonSerializer.Serialize(new { component.Name, component.Version, component.Reference });
        var file = $"{prefix}-{Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { identity, evidence.Source })))[..32]}.txt";
        var destination = Path.Combine(_output, file);
        var digest = Hash(evidence.Content);
        // Existing bytes are not evidence unless reverified against the bytes from this run.
        await WriteAsync(destination, evidence.Content, config.OverwriteExistingFiles && !config.Strict, token);
        return new ManifestFile(file, digest, evidence.Source);
    }

    public string? StrictOutputError(IReadOnlyList<ManifestEntry> entries)
    {
        if (!config.Strict)
            return null;
        var expected = entries.SelectMany(e => e.Files ?? []).Select(f => f.File)
            .Append(ManifestName).ToHashSet(StringComparer.Ordinal);
        return Directory.EnumerateFileSystemEntries(_output).Any(path => !expected.Contains(Path.GetFileName(path)))
            ? "Output contains files not listed for this run. Use a clean output directory."
            : null;
    }

    public Task SaveManifestAsync(LicenseManifest manifest, CancellationToken token) =>
        WriteAsync(Path.Combine(_output, ManifestName), JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions), true, token);

    private static async Task WriteAsync(string path, byte[] contents, bool overwrite, CancellationToken token)
    {
        RejectLink(path);
        if (!overwrite && File.Exists(path))
        {
            await EnsureContentAsync(path, contents, token);
            return;
        }
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".sbom-licenses-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await stream.WriteAsync(contents, token);
            RejectLink(path);
            try
            {
                File.Move(temp, path, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(path))
            {
                await EnsureContentAsync(path, contents, token);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static async Task EnsureContentAsync(string path, byte[] contents, CancellationToken token)
    {
        RejectLink(path);
        using var existing = await PackageSource.OpenBoundedAsync(path, token, LicenseDownloader.MaxTextBytes);
        if (!existing.GetBuffer().AsSpan(0, (int)existing.Length).SequenceEqual(contents))
            throw new InvalidDataException("Existing license file differs from the resolved content. Use a clean output directory.");
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Symbolic links are not allowed at license output paths.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
}
