using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ops.Tests;

[TestClass]
public sealed class TrivyTests
{
    public TestContext TestContext { get; set; } = null!;

    public static IEnumerable<object[]> Cases => Golden.Cases("trivy");

    /// <summary>
    /// 移す前の scan.mjs を Bun で動かしたとき (Golden/trivy/&lt;case&gt;) と、GitHub・Forgejo・Matrix へ書いたものとログが同じになる。
    /// 答えは routes.json (JS のときと同じもの)、trivy は ../golden-gen/fake-trivy.sh。
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Cases))]
    [OSCondition(OperatingSystems.Linux)]
    public async Task SameAsJs(string name)
    {
        var dir = Path.Join(Golden.Dir("trivy"), name);
        var routes = JsonNode.Parse(File.ReadAllText($"{dir}/routes.json"))!.AsArray();
        var used = new Dictionary<int, int>();
        var writes = new JsonArray();
        var http = new FakeHttp
        {
            Respond = (req, body) =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                var auth = req.Headers.Authorization?.ToString();
                var i = routes.Select((r, i) => (r, i)).First(x =>
                    (string?)x.r!["method"] == req.Method.Method && (string?)x.r["url"] == url && (x.r["auth"] is null || (string?)x.r["auth"] == auth)).i;
                if (req.Method != HttpMethod.Get) writes.Add(new JsonObject { ["method"] = req.Method.Method, ["url"] = url, ["body"] = body is null ? null : JsonNode.Parse(body) });
                var n = used.GetValueOrDefault(i);
                used[i] = n + 1;
                var rs = routes[i]!["responses"]!.AsArray();
                var r = rs[Math.Min(n, rs.Count - 1)]!;
                var text = r["file"] is { } f ? File.ReadAllText($"{dir}/{f}") : r["json"] is { } j ? j.ToJsonString() : (string?)r["text"] ?? "";
                var res = new HttpResponseMessage((HttpStatusCode)(int)r["status"]!) { Content = new StringContent(text, Encoding.UTF8) };
                foreach (var (k, v) in r["headers"]?.AsObject() ?? []) res.Headers.TryAddWithoutValidation(k, (string?)v);
                return res;
            },
        };
        var tmp = Directory.CreateTempSubdirectory("ops-trivy-").FullName;
        try
        {
            var trivy = Path.Join(tmp, "trivy");
            File.Copy(Path.Join(Golden.Dir(""), "fake-trivy.sh"), trivy);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(trivy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var log = new LogLines();
            await new Trivy(new TrivyDeps
            {
                Http = new HttpClient(http),
                Kube = () => Golden.Kube(http),
                GitHubToken = owner => Task.FromResult($"ghs_{owner}"),
                ForgejoToken = "fjtok",
                MatrixWebhook = "https://m.doany.io/webhook/trivy",
                TrivyPath = trivy,
                Tmp = tmp,
                CacheDir = Path.Join(dir, "trivy"),
                Time = new FixedTime(DateTimeOffset.Parse(File.ReadAllText($"{dir}/now.txt"), System.Globalization.CultureInfo.InvariantCulture)),
                Out = log.Writer("out"),
                Err = log.Writer("err"),
                Delay = _ => Task.CompletedTask,
            }).RunAllAsync();
            Assert.AreEqual(File.ReadAllText($"{dir}/expected-log.txt"), log.ToString());
            // 外したものの一覧の置き場だけは移した先を指す (JS は image-ignore.mjs)
            var want = JsonNode.Parse(File.ReadAllText($"{dir}/expected-requests.json")
                .Replace("deploy/renovate/trivy.yaml の image-ignore.mjs", "ops/src/Ops/ImageIgnore.cs", StringComparison.Ordinal))!;
            Assert.IsTrue(JsonNode.DeepEquals(want, writes), writes.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("1.27.3", "1.27.3,1.27.4,1.28.0,2.0.0,1.27.3-alpine", "1.28.0")]
    [DataRow("7.4.1", "7.4.1,7.4.0,8.0.0", "")]
    [DataRow("v1.2.3-alpine", "v1.2.3-alpine,v1.2.4-alpine,v1.2.10,v1.3.0-alpine", "v1.3.0-alpine")]
    [DataRow("sha-0123456789ab", "sha-0123456789ab", null)]
    [DataRow("latest", "latest", null)]
    [DataRow("1.0", "1.1", null)]
    public void NewerTag(string tag, string tags, string? want)
    {
        var got = Trivy.NewerTag(tag, tags.Split(','));
        if (want is null) Assert.IsNull(got);
        else Assert.AreEqual(want, got!.Tag);
    }

    [TestMethod]
    public void KeyIsShortSha256() => Assert.AreEqual("00a09e7de2", Trivy.Key("CVE-2026-10:System.Text.Json:packages.lock.json"));
}

/// <summary>out と err を 1 列に、JS の console.log/error の差し替えと同じ形 ("out: …") で溜める。</summary>
sealed class LogLines
{
    readonly List<string> lines = [];

    public TextWriter Writer(string prefix) => new LineWriter(lines, prefix);

    public override string ToString() => string.Join("\n", lines) + "\n";

    sealed class LineWriter(List<string> lines, string prefix) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value) => lines.Add($"{prefix}: {value}");

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }
}
