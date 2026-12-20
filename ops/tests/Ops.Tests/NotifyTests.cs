using System.Globalization;
using System.Net;

namespace Ops.Tests;

[TestClass]
public sealed class NotifyTests
{
    public TestContext TestContext { get; set; } = null!;

    public static IEnumerable<object[]> Cases => Golden.Cases("notify");

    /// <summary>移す前の notify.js を Bun で動かした本文 (Golden/notify/&lt;case&gt;/expected.txt) と同じになる。</summary>
    [TestMethod]
    [DynamicData(nameof(Cases))]
    public async Task SameAsJs(string name)
    {
        var dir = Path.Join(Golden.Dir("notify"), name);
        var http = new FakeHttp
        {
            Respond = (req, _) =>
            {
                var n = req.RequestUri!.AbsolutePath.Split('/')[^1];
                var status = File.Exists($"{dir}/{n}.status") ? (HttpStatusCode)int.Parse(File.ReadAllText($"{dir}/{n}.status"), CultureInfo.InvariantCulture) : HttpStatusCode.OK;
                return FakeHttp.Json(File.ReadAllText($"{dir}/{n}.json"), status);
            },
        };
        var now = DateTimeOffset.Parse(File.ReadAllText($"{dir}/now.txt"), CultureInfo.InvariantCulture);
        var text = await new Notify(Golden.Kube(http), new FixedTime(now)).BuildAsync(TestContext.CancellationToken);
        Assert.AreEqual(File.ReadAllText($"{dir}/expected.txt"), text);
    }

    [TestMethod]
    [DataRow("https://m.doany.io/webhook/abc", "http://hookshot.matrix.svc:9000/webhook/abc")]
    [DataRow("https://m.doany.io/other", "https://m.doany.io/other")]
    [DataRow("https://example.com/webhook/abc", "https://example.com/webhook/abc")]
    public void WebhookGoesInCluster(string url, string want) => Assert.AreEqual(want, Webhook.InCluster(url));

    [TestMethod]
    public async Task WebhookBodyIsText()
    {
        var http = new FakeHttp { Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) };
        using var client = new HttpClient(http);
        using var _ = await Webhook.PostAsync(client, "http://x/webhook/y", "[backup] OK ✅\n\"q\"", TestContext.CancellationToken);
        Assert.AreEqual("[backup] OK ✅\n\"q\"", System.Text.Json.JsonDocument.Parse(http.Requests[0].Body!).RootElement.GetProperty("text").GetString());
    }
}
