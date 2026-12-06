using System.Net;
using System.Net.Http.Headers;

namespace SBOM.Licenses.Services;

internal sealed class ArtifactHttpClient(HttpClient client)
{
    public static bool IsAllowed(Uri uri, IEnumerable<string> allowedHosts) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 &&
        uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 &&
        allowedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    public async Task<MemoryStream?> GetAsync(Uri uri, IEnumerable<string> hosts, int limit, CancellationToken token,
        string? githubToken = null)
    {
        if (!IsAllowed(uri, hosts))
            throw new InvalidDataException("Remote host is not allowed.");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("SBOM.Licenses");
        if (githubToken is not null && uri.IdnHost.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", githubToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            // Redirects are deliberately not followed, even if they look like successful source changes.
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new InvalidDataException("Remote redirects are not accepted.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit)
                throw new InvalidDataException("Remote response exceeds the size limit.");
            if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                throw new InvalidDataException("Remote response is HTML rather than the requested artifact.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await BoundedRead.CopyAsync(stream, limit, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Download timed out.");
        }
    }
}
