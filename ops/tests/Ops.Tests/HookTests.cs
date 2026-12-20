using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Ops.Tests;

[TestClass]
public sealed class HookTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// 移す前の hook.mjs を DRY_RUN で立てて送ったとき (Golden/hook/all、../golden-gen/gen-hook.mjs) と、答えとログが同じになる。
    /// まとめて Job を作るところのログはタイマーの順なので、並びは問わない。
    /// </summary>
    [TestMethod]
    public async Task SameAsJs()
    {
        var dir = Path.Join(Golden.Dir("hook"), "all");
        var log = new StringWriter();
        var hook = new Hook(new HookOptions
        {
            GitHubSecret = "ghsecret",
            ForgejoSecret = "fjsecret",
            DryRun = true,
            Debounce = TimeSpan.FromMilliseconds(300),
            Poll = TimeSpan.FromHours(1),
        }, null, TextWriter.Synchronized(log), TimeProvider.System);
        await using var app = await hook.StartAsync("http://127.0.0.1:0", TestContext.CancellationToken);
        var url = app.Services.GetService(typeof(IServer)) is IServer s ? s.Features.Get<IServerAddressesFeature>()!.Addresses.First() : throw new InvalidOperationException();
        using var http = new HttpClient { BaseAddress = new Uri(url) };
        var got = new JsonArray();
        var before = 0;
        foreach (var r in JsonNode.Parse(File.ReadAllText($"{dir}/requests.json"))!.AsArray())
        {
            using var req = new HttpRequestMessage(new HttpMethod((string)r!["method"]!), (string)r["path"]!);
            if (req.Method != HttpMethod.Get) req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes((string)r["body"]!));
            foreach (var (k, v) in r["headers"]!.AsObject())
            {
                if (k == "content-type") req.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse((string)v!);
                else req.Headers.TryAddWithoutValidation(k, (string?)v);
            }
            using var res = await http.SendAsync(req, TestContext.CancellationToken);
            got.Add(new JsonObject { ["status"] = (int)res.StatusCode, ["body"] = await res.Content.ReadAsStringAsync(TestContext.CancellationToken) });
            before = Lines(log).Count;
        }
        await Task.Delay(1000, TestContext.CancellationToken);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText($"{dir}/expected.json")), got), got.ToJsonString());
        var lines = Lines(log);
        var text = string.Join("\n", [.. lines.Take(before), "--- まとめた後 (並びは問わない) ---", .. lines.Skip(before).Order(StringComparer.Ordinal)]) + "\n";
        Assert.AreEqual(File.ReadAllText($"{dir}/expected-log.txt"), text);
    }

    static List<string> Lines(StringWriter w) =>
        [.. w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l[(l.IndexOf(' ', StringComparison.Ordinal) + 1)..]).Where(l => !l.StartsWith("待ち受け", StringComparison.Ordinal))];

    [TestMethod]
    public void VerifyNeedsSecretAndSignature()
    {
        var body = "{}"u8.ToArray();
        var sig = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("k"u8, body));
        Assert.IsTrue(Hook.Verify("k", body, sig));
        Assert.IsTrue(Hook.Verify("k", body, sig.ToUpperInvariant()));
        Assert.IsFalse(Hook.Verify("k", body, sig[..^2]));
        Assert.IsFalse(Hook.Verify("other", body, sig));
        Assert.IsFalse(Hook.Verify(null, body, sig));
        Assert.IsFalse(Hook.Verify("k", body, null));
    }
}
