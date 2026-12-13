using System.IO.Compression;

namespace TraceDuck.Server.Ingest;

/// <summary>
/// 读取接入请求体：支持 gzip，并对压缩/解压后大小设上限。设计文档 §6.5。
/// </summary>
public static class RequestBodyReader
{
    /// <summary>
    /// 读取并（必要时）解压请求体。
    /// </summary>
    /// <param name="request">HTTP 请求。</param>
    /// <param name="maxBytes">允许的最大字节数（压缩体按压缩后计，gzip 按解压后计）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>原始字节。</returns>
    /// <exception cref="RequestBodyTooLargeException">超过上限。</exception>
    public static async Task<byte[]> ReadAsync(
        HttpRequest request,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var encoding = request.Headers.ContentEncoding.ToString();

        if (string.IsNullOrWhiteSpace(encoding))
        {
            return await ReadCappedAsync(request.Body, maxBytes, cancellationToken).ConfigureAwait(false);
        }

        var gzip = encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase);
        var identity = encoding.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase);

        if (!gzip && !identity)
        {
            throw new RequestBodyUnsupportedEncodingException($"不支持的 Content-Encoding：{encoding}");
        }

        return await ReadCappedAsync(request.Body, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadCappedAsync(Stream source, long maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long total = 0;

        while (true)
        {
            var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            total += read;

            if (total > maxBytes)
            {
                throw new RequestBodyTooLargeException(maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// 把 gzip 流解压到字节数组，超过上限立即中止。设计文档 §11.3（解压防护）。
    /// </summary>
    public static byte[] Decompress(byte[] compressed, long maxBytes, string encoding)
    {
        ArgumentNullException.ThrowIfNull(compressed);

        if (string.IsNullOrWhiteSpace(encoding))
        {
            return compressed;
        }

        if (encoding.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            return compressed;
        }

        if (!encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            throw new RequestBodyUnsupportedEncodingException($"不支持的 Content-Encoding：{encoding}");
        }

        using var input = new MemoryStream(compressed, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();

        var chunk = new byte[64 * 1024];
        long total = 0;

        while (true)
        {
            var read = gzip.Read(chunk, 0, chunk.Length);

            if (read == 0)
            {
                break;
            }

            total += read;

            if (total > maxBytes)
            {
                throw new RequestBodyTooLargeException(maxBytes);
            }

            output.Write(chunk, 0, read);
        }

        return output.ToArray();
    }
}

/// <summary>请求体超过上限。</summary>
public sealed class RequestBodyTooLargeException : Exception
{
    public RequestBodyTooLargeException(long maxBytes)
        : base($"请求体超过上限 {maxBytes} 字节。")
    {
        MaxBytes = maxBytes;
    }

    public long MaxBytes { get; }
}

/// <summary>Content-Encoding 不受支持。</summary>
public sealed class RequestBodyUnsupportedEncodingException : Exception
{
    public RequestBodyUnsupportedEncodingException(string message)
        : base(message)
    {
    }
}
