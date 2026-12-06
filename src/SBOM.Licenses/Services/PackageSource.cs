using System.Text.Json;
using SBOM.Licenses.Configuration;

namespace SBOM.Licenses.Services;

internal sealed class PackageSource
{
    internal const int MaxPackageBytes = 128 * 1024 * 1024;
    private readonly LicenseDownloaderConfig _config;
    private readonly ArtifactHttpClient _http;
    private readonly string _globalPackages;
    private readonly Lazy<Task<Uri>> _remoteBase;
    private readonly string[] _hosts;
    private readonly CancellationToken _token;

    public PackageSource(LicenseDownloaderConfig config, ArtifactHttpClient http, string globalPackages, CancellationToken token)
    {
        _config = config;
        _http = http;
        _globalPackages = globalPackages;
        _token = token;
        _hosts = config.NuGetServiceIndex is null
            ? ["api.nuget.org"]
            : config.AllowedHosts.Append(new Uri(config.NuGetServiceIndex).IdnHost).ToArray();
        _remoteBase = new Lazy<Task<Uri>>(ResolveRemoteBaseAsync);
    }

    public async Task<(MemoryStream Content, string Source)?> OpenAsync(PackageIdentity package, CancellationToken token)
    {
        if (_config.PackageDirectory is { } directory)
        {
            var local = Path.Combine(directory, package.FileName);
            if (File.Exists(local))
                return (await OpenBoundedAsync(local, token), "package-directory");
        }
        var cached = Path.Combine(_globalPackages, package.Id, package.Version, package.FileName);
        if (File.Exists(cached))
            return (await OpenBoundedAsync(cached, token), "nuget-global-packages");
        if (_config.Offline || (_config.Strict && !_config.AllowRemotePackagesInStrictMode))
            return null;

        var baseAddress = await _remoteBase.Value;
        var url = new Uri(baseAddress, $"{Uri.EscapeDataString(package.Id)}/{Uri.EscapeDataString(package.Version)}/{Uri.EscapeDataString(package.FileName)}");
        var downloaded = await _http.GetAsync(url, _hosts, MaxPackageBytes, token);
        return downloaded is null ? null : (downloaded, $"nuget-feed:{url.IdnHost}");
    }

    private async Task<Uri> ResolveRemoteBaseAsync()
    {
        if (_config.NuGetServiceIndex is null)
            return new Uri("https://api.nuget.org/v3-flatcontainer/");
        using var bytes = await _http.GetAsync(new Uri(_config.NuGetServiceIndex), _hosts, 1024 * 1024, _token)
            ?? throw new InvalidDataException("The configured NuGet service index was not found.");
        using var json = await JsonDocument.ParseAsync(bytes, cancellationToken: _token);
        if (json.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind == JsonValueKind.Object &&
                    resource.TryGetProperty("@type", out var type) && type.ValueKind == JsonValueKind.String &&
                    type.GetString() == "PackageBaseAddress/3.0.0" &&
                    resource.TryGetProperty("@id", out var value) && value.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith('/') &&
                    uri.Query.Length == 0 && uri.Fragment.Length == 0 && ArtifactHttpClient.IsAllowed(uri, _hosts))
                    return uri;
            }
        }
        throw new InvalidDataException("The NuGet service index has no allowed PackageBaseAddress/3.0.0 resource.");
    }

    internal static async Task<MemoryStream> OpenBoundedAsync(string path, CancellationToken token, int limit = MaxPackageBytes)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > limit)
            throw new InvalidDataException("File exceeds the size limit.");
        return await BoundedRead.CopyAsync(file, limit, token);
    }
}
