using System.Buffers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Net.Http.Headers;

namespace SampleApi.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LogsController(IWebHostEnvironment environment, IResponseCompressionProvider compressionProvider, ILogger<LogsController> logger) : ControllerBase
{
    [HttpGet]
    [Produces("text/plain")]
    public Task Get([FromQuery] bool disableCompression = false, CancellationToken cancellationToken = default) =>
        StreamLogs(disableCompression, flushPerChunk: false, cancellationToken);

    [HttpGet("flush-per-chunk")]
    [Produces("text/plain")]
    public Task GetFlushPerChunk([FromQuery] bool disableCompression = false, CancellationToken cancellationToken = default) =>
        StreamLogs(disableCompression, flushPerChunk: true, cancellationToken);

    private async Task StreamLogs(bool disableCompression, bool flushPerChunk, CancellationToken cancellationToken)
    {
        try
        {
            string path = Path.Combine(environment.ContentRootPath, "sample-logs.ndjson");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            Response.ContentType = "text/plain; charset=utf-8";
            Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptEncoding);

            logger.LogInformation("Request Accept-Encoding: {AcceptEncoding}", Request.Headers.AcceptEncoding.ToString());
            ICompressionProvider? provider = !disableCompression && compressionProvider.CheckRequestAcceptsCompression(HttpContext)
                ? compressionProvider.GetCompressionProvider(HttpContext)
                : null;
            logger.LogInformation("Selected compression provider: {CompressionProvider}", provider?.GetType().Name ?? "none");

            if (provider is not null)
            {
                Response.Headers.ContentEncoding = provider.EncodingName;
                Response.Headers.ContentLength = null;
            }

            await using Stream? compressedStream = provider?.CreateStream(Response.Body);
            Stream output = compressedStream ?? Response.Body;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                // Read at least three bytes when available to detect a UTF-8 BOM across short reads.
                int bytesRead = await input.ReadAtLeastAsync(buffer.AsMemory(), 3, throwOnEndOfStream: false, cancellationToken);
                // Omit the UTF-8 BOM (EF BB BF) from the response, but preserve non-BOM bytes.
                int start = bytesRead >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                bool hasData = false;
                byte lastByte = 0;

                while (bytesRead > 0)
                {
                    if (start < bytesRead)
                    {
                        hasData = true;
                        lastByte = buffer[bytesRead - 1];
                        await output.WriteAsync(buffer.AsMemory(start, bytesRead - start), cancellationToken);
                        //await Task.Delay(300);
                        if (flushPerChunk)
                        {
                            await output.FlushAsync(cancellationToken);
                        }
                    }

                    bytesRead = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
                    start = 0;
                }

                if (hasData && lastByte != (byte)'\n')
                {
                    buffer[0] = (byte)'\n';
                    await output.WriteAsync(buffer.AsMemory(0, 1), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Log response streaming was canceled.");
            HttpContext.Abort();
        }
    }
}
