using System.IO.Compression;
using System.Net;
using System.Text.Json;
using SBOM.Licenses.Configuration;
using SBOM.Licenses.Models;
using SBOM.Licenses.Services;
using Xunit;

namespace SBOM.Licenses.Tests;

public sealed class LicenseExportTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sbom-licenses-tests-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SpdxCommentDoesNotSelectCycloneDx()
    {
        var path = await Input("""
            {"spdxVersion":"SPDX-2.3","packages":[{"name":"Sample","comment":"CycloneDX","versionInfo":"1.0.0"}]}
            """);
        var package = Assert.Single(await SbomReader.ReadAsync(path, Token));
        Assert.Equal("Sample", package.Name);
    }

    [Fact]
    public async Task NestedCycloneDxAndMetadataChildrenAreVisited()
    {
        var path = await Input("""
            {"bomFormat":"CycloneDX","metadata":{"component":{"name":"Product","components":[{"name":"Metadata child"}]}},
             "components":[{"name":"Parent","components":[{"name":"Child"}]}]}
            """);
        Assert.Equal(new[] { "Parent", "Child", "Metadata child" }, (await SbomReader.ReadAsync(path, Token)).Select(x => x.Name));
    }

    [Fact]
    public async Task NonSbomWithMarkerInNestedObjectIsRejected()
    {
        var path = await Input("""{"other":{"bomFormat":"CycloneDX"}}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => SbomReader.ReadAsync(path, Token));
    }

    [Fact]
    public async Task ExplicitPackageFileAndNoticesBeatUrlAndRepository()
    {
        Package("""<license type="file">legal/terms.txt</license>""",
            ("legal/terms.txt", "package-specific terms"), ("NOTICE", "notice"), ("LICENSE", "not the declared file"));
        var result = await Resolve(Config(), _ => throw new InvalidOperationException("No network was expected."));
        Assert.Equal("resolved", result.Status);
        Assert.Equal("package-directory", result.Source);
        Assert.NotEmpty(result.PackageSha256!);
        Assert.Equal(new[] { "nupkg:legal/terms.txt", "nupkg:NOTICE" }, result.Files!.Select(x => x.Source));
    }

    [Fact]
    public async Task ExpressionKeepsAlternativesAndException()
    {
        Package("""<license type="expression">MIT OR (GPL-2.0-only WITH Classpath-exception-2.0)</license>""");
        var config = Config();
        config.SpdxTextDirectory = PathInRoot("spdx");
        var textDirectory = Directory.CreateDirectory(Path.Combine(config.SpdxTextDirectory, "text"));
        foreach (var id in new[] { "MIT", "GPL-2.0-only", "Classpath-exception-2.0" })
            await File.WriteAllTextAsync(Path.Combine(textDirectory.FullName, id + ".txt"), id + " template", Token);
        var result = await Resolve(config, _ => throw new InvalidOperationException("No network was expected."));
        Assert.Equal("resolved", result.Status);
        Assert.Equal("MIT OR (GPL-2.0-only WITH Classpath-exception-2.0)", result.Expression);
        Assert.Equal(3, result.Files!.Count);
    }

    [Fact]
    public async Task MissingDeclaredFileDoesNotUseAGenericLicense()
    {
        Package("""<license type="file">legal/terms.txt</license>""", ("LICENSE", "wrong"));
        var result = await Resolve(Config(), _ => throw new InvalidOperationException("No network was expected."));
        Assert.Equal("unresolved", result.Status);
        Assert.Contains("declared package license file", result.Reason);
    }

    [Fact]
    public async Task MatchingFileNameDoesNotOverrideMismatchedNuspecIdentity()
    {
        Package("""<license type="file">LICENSE</license>""", ("LICENSE", "wrong"));
        var path = PathInRoot("sample.1.0.0.nupkg");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            z.GetEntry("sample.nuspec")!.Delete();
            Entry(z, "sample.nuspec", "<package><metadata><id>Sample</id><version>2.0.0</version></metadata></package>");
        }
        var result = await Resolve(Config(), _ => throw new InvalidOperationException("No network was expected."));
        Assert.Equal("unresolved", result.Status);
        Assert.Contains("does not match", result.Reason);
    }

    [Fact]
    public async Task NonNuGetPurlNeverQueriesNuGet()
    {
        var config = Config();
        config.Offline = false;
        config.Strict = false;
        var component = Component with { PackageUrl = "pkg:pypi/sample@1.0.0", LicenseUrl = null };
        var result = await Resolve(config, _ => throw new InvalidOperationException("No network was expected."), component);
        Assert.Equal("unresolved", result.Status);
        Assert.Contains("not NuGet", result.Reason);
    }

    [Fact]
    public void NormalizesNuGetVersionAndRejectsPackageQualifiers()
    {
        Assert.True(PackageIdentity.TryCreate(Component with { Version = "1.0.0-RC.1", PackageUrl = "pkg:nuget/Sample@1.0.0.0-RC.1+build" }, out var result, out _));
        Assert.Equal("sample.1.0.0-rc.1.nupkg", result!.FileName);
        Assert.False(PackageIdentity.TryCreate(Component with { PackageUrl = "pkg:nuget/Sample@1.0.0?repository_url=example.org" }, out _, out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UrlRequiresAllowlistAndNeverAcceptsHtmlOrRedirect(bool approved, bool redirect)
    {
        var config = Config();
        config.Strict = false;
        config.Offline = false;
        if (approved) config.AllowedHosts.Add("example.org");
        var calls = 0;
        var component = Component with { PackageUrl = "pkg:pypi/sample@1.0.0" };
        async Task<LicenseResolution> Invoke() => await Resolve(config, _ =>
        {
            calls++;
            return redirect ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://elsewhere.example/") } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>sign in</html>", null, "text/html") };
        }, component);
        if (approved) await Assert.ThrowsAsync<InvalidDataException>(Invoke);
        else Assert.Equal("unresolved", (await Invoke()).Status);
        Assert.Equal(approved ? 1 : 0, calls);
    }

    [Fact]
    public async Task StaleOutputCannotBeCountedAsCurrent()
    {
        var files = new LicenseFileManager(Config());
        files.Prepare();
        var original = new EvidenceFile("nupkg:LICENSE", "old"u8.ToArray());
        var saved = await files.SaveAsync(Component, null, original, Token);
        Assert.Equal(saved, await files.SaveAsync(Component, null, original, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => files.SaveAsync(Component, null, original with { Content = "new"u8.ToArray() }, Token));
    }

    [Fact]
    public async Task StrictEmptyAndUnrecognizedInputsStayNonGreenInManifest()
    {
        var config = Config();
        config.SbomPath = await Input("""{"bomFormat":"CycloneDX","components":[]}""");
        using var httpClient = new HttpClient(new FakeHttp(_ => throw new InvalidOperationException("No network expected.")));
        var http = new ArtifactHttpClient(httpClient);
        var files = new LicenseFileManager(config);
        var resolver = new LicenseDownloader(config, http, new PackageSource(config, http, PathInRoot("cache"), Token), new SpdxTexts(config, http, Token));
        var orchestration = new LicenseDownloadOrchestrator(config, resolver, files, new PackageExclusionService(config));
        Assert.Equal(1, await orchestration.ExecuteAsync(Token));
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(config.OutputDirectory, LicenseFileManager.ManifestName), Token));
        Assert.False(report.RootElement.GetProperty("complete").GetBoolean());
        config.SbomPath = await Input("""{"other":"CycloneDX"}""");
        Assert.Equal(2, await orchestration.ExecuteAsync(Token));
    }

    private static SbomComponent Component => new("Sample", "1.0.0", "pkg:nuget/Sample@1.0.0", "sample",
        ["MIT"], "https://example.org/license", "https://github.com/example/sample");

    private LicenseDownloaderConfig Config() => new()
    {
        Strict = true,
        Offline = true,
        OutputDirectory = PathInRoot("licenses"),
        PackageDirectory = _root.FullName
    };

    private async Task<LicenseResolution> Resolve(LicenseDownloaderConfig config, Func<HttpRequestMessage, HttpResponseMessage> handler, SbomComponent? input = null)
    {
        using var client = new HttpClient(new FakeHttp(handler));
        var http = new ArtifactHttpClient(client);
        var component = input ?? Component;
        PackageIdentity.TryCreate(component, out var identity, out var reason);
        return await new LicenseDownloader(config, http, new PackageSource(config, http, PathInRoot("empty-cache"), Token),
            new SpdxTexts(config, http, Token)).ResolveAsync(component, identity, reason, Token);
    }

    private async Task<string> Input(string json)
    {
        var path = PathInRoot(Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, json, Token);
        return path;
    }

    private void Package(string license, params (string Name, string Content)[] files)
    {
        using var package = ZipFile.Open(PathInRoot("sample.1.0.0.nupkg"), ZipArchiveMode.Create);
        Entry(package, "sample.nuspec", $"<package><metadata><id>Sample</id><version>1.0.0</version>{license}</metadata></package>");
        foreach (var (name, content) in files) Entry(package, name, content);
    }

    private static void Entry(ZipArchive package, string name, string content)
    {
        using var writer = new StreamWriter(package.CreateEntry(name).Open());
        writer.Write(content);
    }

    private string PathInRoot(string name) => Path.Combine(_root.FullName, name);
    public void Dispose() => _root.Delete(true);

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
