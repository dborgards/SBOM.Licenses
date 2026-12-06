namespace SBOM.Licenses.Services;

internal static class BoundedRead
{
    public static async Task<MemoryStream> CopyAsync(Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        var result = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            while (true)
            {
                var size = await source.ReadAsync(buffer, cancellationToken);
                if (size == 0)
                    break;
                if (result.Length + size > maximumBytes)
                    throw new InvalidDataException("Input exceeds the configured size limit.");
                result.Write(buffer, 0, size);
            }
            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
