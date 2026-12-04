using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Siphon.Core;

/// <summary>统一的 JSON 选项：camelCase + 枚举小写字符串，便于 CLI / 网关直接消费。</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(indented: false);
    public static readonly JsonSerializerOptions Indented = Create(indented: true);

    private static JsonSerializerOptions Create(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indented,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string ToJson<T>(T value, bool indented = false)
        => JsonSerializer.Serialize(value, indented ? Indented : Options);

    public static T? FromJson<T>(string text)
        => JsonSerializer.Deserialize<T>(text, Options);
}