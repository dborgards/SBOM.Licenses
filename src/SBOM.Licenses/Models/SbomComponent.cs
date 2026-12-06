namespace SBOM.Licenses.Models;

public sealed record SbomComponent(
    string? Name, string? Version, string? PackageUrl, string? Reference,
    IReadOnlyList<string> Licenses, string? LicenseUrl, string? RepositoryUrl);
