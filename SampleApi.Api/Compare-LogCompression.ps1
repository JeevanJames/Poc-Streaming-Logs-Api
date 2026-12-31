<#
.SYNOPSIS
Compares compressed and uncompressed responses from both logs endpoints.
.EXAMPLE
.\Compare-LogCompression.ps1
.EXAMPLE
.\Compare-LogCompression.ps1 -Endpoint 'http://localhost:5269/api/logs'
.EXAMPLE
.\Compare-LogCompression.ps1 -StartTimestamp '2026-12-31T07:00:00Z' -EndTimestamp '2026-12-31T07:05:00Z'
.NOTES
Start the API first. HTTPS requires a trusted server certificate. Payload sizes are
response body bytes after HTTP transfer framing, before any decompression. Timings
measure from request dispatch to response headers and to complete body receipt.
#>
[CmdletBinding()]
param(
	[uri] $Endpoint = 'https://localhost:7213/api/logs',
	[Nullable[DateTimeOffset]] $StartTimestamp,
	[Nullable[DateTimeOffset]] $EndTimestamp
)

$ErrorActionPreference = 'Stop'
if (-not $Endpoint.IsAbsoluteUri -or $Endpoint.Scheme -notin @('http', 'https') -or $Endpoint.Query -or $Endpoint.Fragment) {
	throw 'Endpoint must be an absolute HTTP or HTTPS URL without a query string or fragment.'
}

$now = [DateTimeOffset]::UtcNow
if ($null -eq $StartTimestamp) { $StartTimestamp = $now.AddMinutes(-5) }
if ($null -eq $EndTimestamp) { $EndTimestamp = $now }
if ($StartTimestamp -gt $EndTimestamp) { throw 'StartTimestamp must be at or before EndTimestamp.' }
$query = 'startTimestamp={0}&endTimestamp={1}' -f [uri]::EscapeDataString($StartTimestamp.ToString('O')), [uri]::EscapeDataString($EndTimestamp.ToString('O'))

Add-Type -AssemblyName System.Net.Http
$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.AutomaticDecompression = [System.Net.DecompressionMethods]::None
$handler.AllowAutoRedirect = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromMinutes(10)

function Get-HeaderValue {
	param($Response, [string] $Name)
	if ($Response.Headers.Contains($Name)) {
		return ($Response.Headers.GetValues($Name) -join ', ')
	}
	if ($Response.Content.Headers.Contains($Name)) {
		return ($Response.Content.Headers.GetValues($Name) -join ', ')
	}
	return '(not present)'
}

function Measure-LogResponse {
	param([uri] $Route, [bool] $Compressed)

	$url = '{0}?{1}' -f $Route.AbsoluteUri, $query
	$request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $url)
	$response = $null
	$stream = $null
	try {
		$request.Headers.AcceptEncoding.ParseAdd($(if ($Compressed) { 'gzip' } else { 'identity' }))
		$timer = [System.Diagnostics.Stopwatch]::StartNew()
		$response = $client.SendAsync($request, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
		$headersElapsedMs = $timer.Elapsed.TotalMilliseconds
		if (-not $response.IsSuccessStatusCode) {
			throw "Request to $url returned HTTP $([int]$response.StatusCode) $($response.ReasonPhrase)."
		}

		$stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
		$buffer = [byte[]]::new(65536)
		[long] $bytes = 0
		while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
			$bytes += $read
		}
		$timer.Stop()

		[pscustomobject]@{
			Endpoint = $Route.AbsoluteUri
			Mode = if ($Compressed) { 'gzip' } else { 'identity' }
			Status = [int] $response.StatusCode
			HeadersElapsedMs = [Math]::Round($headersElapsedMs, 2)
			TotalElapsedMs = [Math]::Round($timer.Elapsed.TotalMilliseconds, 2)
			PayloadBytes = $bytes
			ContentEncoding = Get-HeaderValue $response 'Content-Encoding'
			ContentType = Get-HeaderValue $response 'Content-Type'
			ContentLength = Get-HeaderValue $response 'Content-Length'
			TransferEncoding = Get-HeaderValue $response 'Transfer-Encoding'
			Vary = Get-HeaderValue $response 'Vary'
			CacheControl = Get-HeaderValue $response 'Cache-Control'
		}
	}
	finally {
		if ($null -ne $stream) { $stream.Dispose() }
		if ($null -ne $response) { $response.Dispose() }
		$request.Dispose()
	}
}

try {
	$routes = @($Endpoint, [uri]($Endpoint.AbsoluteUri.TrimEnd('/') + '/flush-per-chunk'))
	foreach ($route in $routes) {
		$enabled = Measure-LogResponse -Route $route -Compressed $true
		$disabled = Measure-LogResponse -Route $route -Compressed $false

		@($enabled, $disabled) | Format-List | Out-Host
		if ($enabled.ContentEncoding -ne 'gzip') {
			Write-Warning "The server did not return gzip for $route. Check the URL and supported encodings."
		}
		if ($disabled.ContentEncoding -ne '(not present)') {
			Write-Warning "The response from $route requested with identity encoding still has a Content-Encoding header."
		}
		if ($disabled.PayloadBytes -gt 0) {
			$saved = $disabled.PayloadBytes - $enabled.PayloadBytes
			$percent = 100.0 * $saved / $disabled.PayloadBytes
			Write-Host ('Payload difference for {0}: {1:N0} bytes ({2:N2}% of the uncompressed payload).' -f $route, $saved, $percent)
		}
		else {
			Write-Host "The uncompressed payload from $route was empty; percentage difference is unavailable."
		}
	}
}
finally {
	$client.Dispose()
}
