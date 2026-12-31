using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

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
    public Task<IActionResult> Get([FromQuery] bool disableCompression = false, [FromQuery] string? oldestTimestamp = null, CancellationToken cancellationToken = default) =>
        ExecuteStream(disableCompression, flushPerChunk: false, oldestTimestamp, cancellationToken);

    [HttpGet("flush-per-chunk")]
    [Produces("text/plain")]
    public Task<IActionResult> GetFlushPerChunk([FromQuery] bool disableCompression = false, [FromQuery] string? oldestTimestamp = null, CancellationToken cancellationToken = default) =>
        ExecuteStream(disableCompression, flushPerChunk: true, oldestTimestamp, cancellationToken);

    private async Task<IActionResult> ExecuteStream(bool disableCompression, bool flushPerChunk, string? oldestTimestamp, CancellationToken cancellationToken)
    {
        DateTimeOffset? cutoff = null;
        if (Request.Query.ContainsKey("oldestTimestamp"))
        {
            if (!DateTimeOffset.TryParseExact(oldestTimestamp, "ddMMyyyyHHmm", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
                || parsed.ToString("ddMMyyyyHHmm", CultureInfo.InvariantCulture) != oldestTimestamp)
            {
                return BadRequest(new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = "Invalid oldestTimestamp", Detail = "Use ddMMyyyyHHmm in UTC with a 24-hour clock." });
            }
            cutoff = parsed;
        }

        return await StreamLogs(disableCompression, flushPerChunk, cutoff, cancellationToken);
    }

    private async Task<IActionResult> StreamLogs(bool disableCompression, bool flushPerChunk, DateTimeOffset? cutoff, CancellationToken cancellationToken)
    {
        try
        {
            string[] paths = Directory.EnumerateFiles(environment.ContentRootPath, "log???.ndjson")
                .Where(path =>
                {
                    string name = Path.GetFileName(path);
                    return name.Length == 13 && name.StartsWith("log", StringComparison.Ordinal)
                        && name.AsSpan(3, 3).IndexOfAnyExceptInRange('0', '9') < 0
                        && name.EndsWith(".ndjson", StringComparison.Ordinal);
                })
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray();
            if (paths.Length == 0)
            {
                logger.LogInformation("No log files matching logNNN.ndjson were found.");
                return NotFound();
            }

            if (cutoff is { } threshold)
            {
                var selectedPaths = new List<string>();
                var skippedFiles = new List<string>();
                foreach (string path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                        string? firstLine = await reader.ReadLineAsync(cancellationToken) ?? throw new InvalidDataException("The file is empty.");
                        using JsonDocument document = JsonDocument.Parse(firstLine);
                        if (document.RootElement.ValueKind != JsonValueKind.Object
                            || !document.RootElement.TryGetProperty("@t", out JsonElement timestamp)
                            || timestamp.ValueKind != JsonValueKind.String
                            || !timestamp.TryGetDateTimeOffset(out DateTimeOffset eventTime))
                        {
                            throw new InvalidDataException("The first log entry has an invalid or missing @t timestamp.");
                        }

                        selectedPaths.Add(path);
                        if (eventTime < threshold) break;
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
                    {
                        string fileName = Path.GetFileName(path);
                        logger.LogWarning(exception, "Skipping log file {LogFile}: could not read a valid timestamp from its first entry.", fileName);
                        skippedFiles.Add(fileName);
                    }
                }

                paths = [.. selectedPaths];
                if (skippedFiles.Count > 0)
                    Response.Headers["X-Skipped-Log-Files"] = string.Join(", ", skippedFiles);
            }

            Response.ContentType = "text/plain; charset=utf-8";
            Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptEncoding);

            ICompressionProvider? provider = !disableCompression && compressionProvider.CheckRequestAcceptsCompression(HttpContext)
                ? compressionProvider.GetCompressionProvider(HttpContext)
                : null;
            logger.LogInformation("Request Accept-Encoding: {AcceptEncoding}; selected compression provider: {CompressionProvider}",
                Request.Headers.AcceptEncoding.ToString(), provider?.GetType().Name ?? "none");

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
                foreach (string path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    logger.LogInformation("Processing log file: {LogFile}", Path.GetFileName(path));
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

                    // Read at least three bytes when available to detect a UTF-8 BOM across short reads.
                    int bytesRead = await input.ReadAtLeastAsync(buffer.AsMemory(), 3, throwOnEndOfStream: false, cancellationToken);
                    // Omit each file's UTF-8 BOM (EF BB BF) from the response, but preserve non-BOM bytes.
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
                                await output.FlushAsync(cancellationToken);
                        }

                        bytesRead = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
                        start = 0;
                    }

                    if (hasData && lastByte != (byte)'\n')
                    {
                        buffer[0] = (byte)'\n';
                        await output.WriteAsync(buffer.AsMemory(0, 1), cancellationToken);
                    }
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

        return new EmptyResult();
    }
}
