namespace SBOM.Licenses.Configuration;

public sealed class LicenseDownloaderConfig
{
    public const string SectionName = "LicenseDownloader";
    public string OutputDirectory { get; set; } = "./licenses";
    public string SbomPath { get; set; } = "./sbom.json";
    public bool CreateOutputDirectoryIfNotExists { get; set; } = true;
    public bool OverwriteExistingFiles { get; set; }
    public List<string> ExcludedPackagePatterns { get; set; } = [];
    public string? GitHubToken { get; set; }
    public bool Strict { get; set; }
    public bool AssumeComponentHashesAreNuGetArchiveDigests { get; set; }
    public bool Offline { get; set; }
    public bool AllowRemotePackagesInStrictMode { get; set; }
    public string? PackageDirectory { get; set; }
    public string? SpdxTextDirectory { get; set; }
    public string? NuGetServiceIndex { get; set; }
    public List<string> AllowedHosts { get; set; } = [];
    public bool AllowRepositoryHints { get; set; }
    public int MaxParallelism { get; set; } = 4;
}
