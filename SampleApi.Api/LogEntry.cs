using System.Text.Json;
using System.Text.Json.Serialization;

namespace SampleApi.Api;

public sealed class LogEntry
{
    [JsonPropertyName("@t")]
    public DateTimeOffset? Timestamp { get; set; }

    [JsonPropertyName("@m")]
    public string? Message { get; set; }

    [JsonPropertyName("@mt")]
    public string? MessageTemplate { get; set; }

    [JsonPropertyName("@i")]
    public string? EventId { get; set; }

    [JsonPropertyName("@x")]
    public string? Exception { get; set; }

    [JsonPropertyName("@l")]
    public string? Level { get; set; }

    [JsonPropertyName("@tr")]
    public string? TraceId { get; set; }

    [JsonPropertyName("SourceContext")]
    public string? SourceContext { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement> Properties { get; set; } = new();
}
