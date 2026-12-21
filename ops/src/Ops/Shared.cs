using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ops;

/// <summary>移す前の JS と同じ結果にするための小物。</summary>
static partial class Js
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>JS の Number(s)。空は 0、読めなければ NaN。</summary>
    public static double Number(string? s)
    {
        if (s is null) return double.NaN;
        s = s.Trim();
        if (s.Length == 0) return 0;
        return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, Inv, out var d) ? d : double.NaN;
    }

    /// <summary>
    /// JS の x.toFixed(n)。ちょうど半分は 0 から遠い方へ (.NET の "F" は偶数へ寄せるので 192.5 が 192 になる)。
    /// 2 進の値そのものの 10 進の桁で切るので、1.005 (実は 1.00499…) は 1.00 のまま。
    /// </summary>
    public static string Fixed(double x, int n)
    {
        if (!double.IsFinite(x)) return x.ToString(Inv);
        var neg = x < 0;
        var exact = Math.Abs(x).ToString("F" + (n + 40), Inv);
        var cut = exact.Length - 40;
        var up = exact[cut] >= '5';
        var digits = exact[..cut].Replace(".", "", StringComparison.Ordinal).ToCharArray();
        for (var i = digits.Length - 1; up && i >= 0; i--)
        {
            up = digits[i] == '9';
            digits[i] = up ? '0' : (char)(digits[i] + 1);
        }
        var s = (up ? "1" : "") + new string(digits);
        if (n > 0) s = s[..^n] + "." + s[^n..];
        return (neg && s.Any(c => c is >= '1' and <= '9') ? "-" : "") + s;
    }

    /// <summary>JS の s.slice(0, n)。</summary>
    public static string Head(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>JS の s.slice(-n)。</summary>
    public static string Tail(string s, int n) => s.Length <= n ? s : s[^n..];

    /// <summary>JS の Date.parse (RFC 3339)。読めなければ null。</summary>
    public static DateTimeOffset? Date(string? s) =>
        DateTimeOffset.TryParse(s, Inv, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>JSON の値を JS の文字列にする (k8s のオブジェクトの文字列の欄)。</summary>
    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString();

    /// <summary>JS の真偽 (false・0・""・null 以外)。</summary>
    public static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0 && !double.IsNaN(d),
        _ => true,
    };

    /// <summary>リポジトリの場所 (アカウント ID 入り) を通知に載せない。</summary>
    public static string Scrub(string s) => UrlPattern().Replace(s, "<url>");

    [GeneratedRegex(@"(s3:)?https?://\S+")]
    private static partial Regex UrlPattern();
}

/// <summary>Matrix (hookshot) の webhook へ 1 通。</summary>
static partial class Webhook
{
    /// <summary>
    /// m.doany.io のままだとノードの上流の DNS を引き、外の名前解決が落ちると失敗を知らせる通知まで止まる
    /// (2026-12-18・19 に EAI_AGAIN で止まった)。クラスタの中の hookshot へ直接送る。
    /// </summary>
    public static string InCluster(string url) => MatrixHost().Replace(url, "http://hookshot.matrix.svc:9000");

    [GeneratedRegex(@"^https://m\.doany\.io(?=/webhook/)")]
    private static partial Regex MatrixHost();

    /// <summary>text は Markdown として HTML に直される (改行 1 つは段落の中で繋がる)。html を渡すとそれを formatted_body にし、text は素の本文になる。</summary>
    public static Task<HttpResponseMessage> PostAsync(HttpClient http, string url, string text, CancellationToken ct = default, string? html = null) =>
        http.PostAsync(url, new StringContent(JsonSerializer.Serialize(new WebhookMessage(text, html), OpsJson.Default.WebhookMessage), Encoding.UTF8, "application/json"), ct);
}

record WebhookMessage(string Text, string? Html = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WebhookMessage))]
[JsonSerializable(typeof(List<ResticSnapshot>))]
partial class OpsJson : JsonSerializerContext;
