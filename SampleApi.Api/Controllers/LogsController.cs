using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace SampleApi.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LogsController(IWebHostEnvironment environment, IResponseCompressionProvider compressionProvider, IOptions<LogStreamingOptions> options, ILogger<LogsController> logger) : ControllerBase
{
    [HttpGet]
    [HttpGet("flush-per-chunk")]
    [Produces("text/plain")]
    public Task<IActionResult> Get([FromQuery] DateTimeOffset? startTimestamp = null, [FromQuery] DateTimeOffset? endTimestamp = null, [FromQuery] string? l = null, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset start = startTimestamp ?? now.AddMinutes(-5);
        DateTimeOffset end = endTimestamp ?? now;
        if (start > end)
            return Task.FromResult<IActionResult>(BadRequest("startTimestamp must be at or before endTimestamp."));

        if (l is null && Request.Query.ContainsKey("l"))
            return Task.FromResult<IActionResult>(BadRequest("l must contain only E, W, I, D or V."));

        HashSet<string>? levels = null;
        if (l is not null)
        {
            string codes = l.Trim();
            if (codes.Length == 0)
                return Task.FromResult<IActionResult>(BadRequest("l must contain only E, W, I, D or V."));

            levels = [with(capacity: 5, StringComparer.OrdinalIgnoreCase)];
            foreach (char code in codes)
            {
                string? level = code switch
                {
                    'E' or 'e' => "Error",
                    'W' or 'w' => "Warning",
                    'I' or 'i' => "Information",
                    'D' or 'd' => "Debug",
                    'V' or 'v' => "Verbose",
                    _ => null
                };
                if (level is null)
                    return Task.FromResult<IActionResult>(BadRequest("l must contain only E, W, I, D or V."));
                levels.Add(level);
            }
        }

        return StreamLogs(start, end, levels, cancellationToken);
    }

    private async Task<IActionResult> StreamLogs(DateTimeOffset startTimestamp, DateTimeOffset endTimestamp, HashSet<string>? levels, CancellationToken cancellationToken)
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

            Response.ContentType = "text/plain; charset=utf-8";
            Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptEncoding);

            ICompressionProvider? provider = compressionProvider.CheckRequestAcceptsCompression(HttpContext)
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
            await using var writer = new StreamWriter(output, new UTF8Encoding(false, true), bufferSize: 16384, leaveOpen: true);
            var batch = new StringBuilder();
            int linesInBatch = 0;

            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("Processing log file: {LogFile}", Path.GetFileName(path));
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(input, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                long lineNumber = 0;

                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    lineNumber++;
                    LogEntry? entry;
                    try
                    {
                        entry = JsonSerializer.Deserialize<LogEntry>(line);
                    }
                    catch (JsonException exception)
                    {
                        logger.LogWarning(exception, "Skipping invalid JSON or incompatible log entry in {LogFile} at line {LineNumber}.", Path.GetFileName(path), lineNumber);
                        continue;
                    }

                    if (entry is null)
                    {
                        logger.LogWarning("Skipping non-object log entry in {LogFile} at line {LineNumber}.", Path.GetFileName(path), lineNumber);
                        continue;
                    }

                    if (entry.Timestamp is not { } eventTime)
                    {
                        logger.LogWarning("Skipping log entry with missing or null @t in {LogFile} at line {LineNumber}.", Path.GetFileName(path), lineNumber);
                        continue;
                    }

                    if (eventTime < startTimestamp || eventTime > endTimestamp)
                        continue;

                    if (levels is not null && !levels.Contains(entry.Level ?? "Information"))
                        continue;

                    batch.Append(line).Append('\n');
                    if (++linesInBatch == options.Value.BatchSize)
                    {
                        await writer.WriteAsync(batch, cancellationToken);
                        await writer.FlushAsync(cancellationToken);
                        batch = new StringBuilder();
                        linesInBatch = 0;
                    }
                }
            }

            if (linesInBatch > 0)
                await writer.WriteAsync(batch, cancellationToken);

            await writer.FlushAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Log response streaming was canceled.");
            HttpContext.Abort();
        }

        return new EmptyResult();
    }
}
