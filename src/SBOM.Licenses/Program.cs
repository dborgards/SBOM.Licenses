using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using NuGetSettings = NuGet.Configuration.Settings;
using SettingsUtility = NuGet.Configuration.SettingsUtility;
using SBOM.Licenses.Configuration;
using SBOM.Licenses.Services;

namespace SBOM.Licenses;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            return await RunAsync(args, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Cancelled.");
            return 2;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("Usage: sbom-licenses [sbom-path] [output-directory] [--strict] [--offline] [--config FILE]");
            return 0;
        }
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
            return 0;
        }
        var positional = new List<string>();
        string? configPath = null;
        var strict = false;
        var offline = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--strict": strict = true; break;
                case "--offline": offline = true; break;
                case "--config" when i + 1 < args.Length && !args[i + 1].StartsWith('-'):
                    if (configPath is not null) throw new ArgumentException("Only one --config is supported.");
                    configPath = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-') || positional.Count >= 2)
                        throw new ArgumentException("Invalid arguments. See sbom-licenses --help.");
                    positional.Add(args[i]);
                    break;
            }
        }
        var config = new LicenseDownloaderConfig();
        if (configPath is not null)
            new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile(configPath, optional: false, reloadOnChange: false)
                .Build().GetSection(LicenseDownloaderConfig.SectionName).Bind(config);
        if (positional.Count > 0) config.SbomPath = positional[0];
        if (positional.Count > 1) config.OutputDirectory = positional[1];
        config.Strict |= strict;
        config.Offline |= offline;
        config.GitHubToken ??= Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (config.MaxParallelism is < 1 or > 8)
            throw new ArgumentException("MaxParallelism must be between 1 and 8.");
        if (config.NuGetServiceIndex is { } source &&
            (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || !ArtifactHttpClient.IsAllowed(uri, [uri.IdnHost]) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0))
            throw new ArgumentException("NuGetServiceIndex must be a plain HTTPS URL.");

        // The input document cannot select its own package source via a neighbouring NuGet.Config.
        // Use NUGET_PACKAGES or user-level defaults, independently of the input and working directories.
        var cache = SettingsUtility.GetGlobalPackagesFolder(NuGetSettings.LoadDefaultSettings(root: null));
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var http = new ArtifactHttpClient(client);
        var licenseDownloader = new LicenseDownloader(config, http, new PackageSource(config, http, cache, token),
            new SpdxTexts(config, http, token));
        return await new LicenseDownloadOrchestrator(config, licenseDownloader, new LicenseFileManager(config),
            new PackageExclusionService(config)).ExecuteAsync(token);
    }
}
