using System.Net;
using System.Text;

namespace Ops.Tests;

/// <summary>要求を記録し、<see cref="Respond"/> で答える HttpMessageHandler。</summary>
sealed class FakeHttp : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = [];

    public Func<HttpRequestMessage, string?, HttpResponseMessage> Respond { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!.ToString(), body));
        return Respond(request, body);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

static class Golden
{
    public static string Dir(string cmd) => Path.Join(AppContext.BaseDirectory, "Golden", cmd);

    public static IEnumerable<object[]> Cases(string cmd) =>
        Directory.GetDirectories(Dir(cmd)).Select(d => new object[] { Path.GetFileName(d) }).OrderBy(x => (string)x[0], StringComparer.Ordinal);

    public static Kube Kube(FakeHttp http) => new(new HttpClient(http) { BaseAddress = new Uri(Ops.Kube.Api) }, () => "token");
}
