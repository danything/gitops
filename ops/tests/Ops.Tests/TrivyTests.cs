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
    /// JS を消した後に、tarball・秘密の値・Opengrep・公開リポジトリの伏せ方を routes.json と expected* に手で足した。
    /// trivy と opengrep は ../golden-gen/fake-trivy-fs.sh・fake-opengrep.sh で、tarball の _fake/ の結果を返す。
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
                if (r["tar"] is { } tar) return new HttpResponseMessage((HttpStatusCode)(int)r["status"]!) { Content = new ByteArrayContent(TarGz(dir, tar)) };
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
            var opengrep = Path.Join(tmp, "opengrep");
            File.Copy(Path.Join(Golden.Dir(""), "fake-trivy-fs.sh"), trivy);
            File.Copy(Path.Join(Golden.Dir(""), "fake-opengrep.sh"), opengrep);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(trivy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                File.SetUnixFileMode(opengrep, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var log = new LogLines();
            await new Trivy(new TrivyDeps
            {
                Http = new HttpClient(http),
                Kube = () => Golden.Kube(http),
                GitHubToken = owner => Task.FromResult($"ghs_{owner}"),
                ForgejoToken = "fjtok",
                MatrixWebhook = "https://m.doany.io/webhook/trivy",
                TrivyPath = trivy,
                OpengrepPath = opengrep,
                RulesDir = Path.Join(dir, "rules"),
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
            var got = writes.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.IsTrue(JsonNode.DeepEquals(want, writes), got);
            // 秘密の値とコードの行 (golden では SECRETVALUE を含む) はどこにも書かない。展開した先と結果のファイルは消す
            Assert.DoesNotContain("SECRETVALUE", got);
            Assert.DoesNotContain("SECRETVALUE", log.ToString());
            Assert.IsFalse(File.Exists(Path.Join(tmp, "escape")));
            Assert.AreSequenceEqual(new[] { "opengrep", "trivy" }, Directory.GetFileSystemEntries(tmp).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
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

    /// <summary>
    /// routes.json の "tar" の答え。git archive と同じく、commit があれば pax の global header の comment に入れ、ファイルは top/ の下に置く。
    /// evil なら tarball の外に出る名前・シンボリックリンク・ハードリンクも入れる (展開しないことを fake-trivy-fs.sh が確かめる)
    /// </summary>
    static byte[] TarGz(string dir, JsonNode tar)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new System.Formats.Tar.TarWriter(gz, System.Formats.Tar.TarEntryFormat.Pax))
        {
            var top = (string)tar["top"]!;
            if (tar["commit"] is { } c) w.WriteEntry(new System.Formats.Tar.PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = (string)c! }));
            w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.Directory, $"{top}/"));
            foreach (var (name, file) in tar["files"]!.AsObject())
                w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, $"{top}/{name}") { DataStream = new MemoryStream(File.ReadAllBytes($"{dir}/{(string)file!}")) });
            if ((bool?)tar["evil"] == true)
            {
                w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, $"{top}/../escape") { DataStream = new MemoryStream("x"u8.ToArray()) });
                w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, $"{top}/evil-link") { LinkName = "/etc/passwd" });
                w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.HardLink, $"{top}/evil-hard") { LinkName = "/etc/passwd" });
            }
        }
        return ms.ToArray();
    }

    [TestMethod]
    public async Task ExtractStripsTopAndStopsAtMax()
    {
        var tmp = Directory.CreateTempSubdirectory("ops-extract-").FullName;
        try
        {
            var golden = Path.Join(Golden.Dir("trivy"), "all");
            var tar = JsonNode.Parse("""{"top":"r-abc","commit":"0123456789abcdef0123456789abcdef01234567","evil":true,"files":{"a/b.txt":"now.txt"}}""")!;
            var dest = Path.Join(tmp, "src");
            var commit = await Trivy.Extract(new MemoryStream(TarGz(golden, tar)), dest, 1 << 20, TestContext.CancellationToken);
            Assert.AreEqual("0123456789abcdef0123456789abcdef01234567", commit);
            Assert.AreEqual(File.ReadAllText(Path.Join(golden, "now.txt")), File.ReadAllText(Path.Join(dest, "a", "b.txt")));
            Assert.AreSequenceEqual(new[] { "a" }, Directory.GetFileSystemEntries(dest).Select(Path.GetFileName).ToArray());
            Assert.IsFalse(File.Exists(Path.Join(tmp, "escape")));

            // commit が無い (pax の global header が無い) ものと、大きさの上限
            var noCommit = JsonNode.Parse("""{"top":"r","files":{"x":"now.txt"}}""")!;
            Assert.IsNull(await Trivy.Extract(new MemoryStream(TarGz(golden, noCommit)), Path.Join(tmp, "b"), 1 << 20, TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Trivy.Extract(new MemoryStream(TarGz(golden, noCommit)), Path.Join(tmp, "c"), 3, TestContext.CancellationToken));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    static readonly Report SecretReport = new([new ReportResult(".env", null, null, [new SecretHit("github-pat", "GitHub", "CRITICAL", "GitHub Personal Access Token", 3)])]);

    static readonly OgReport CodeReport = new([
        new OgResult("rule-a", "src/x.c", new OgPosition(9), new OgExtra("first line\nsecond", "ERROR", null)),
        new OgResult("rule-b", "src/y.c", new OgPosition(2), new OgExtra("m", "ERROR", new OgMetadata("Short one"))),
        new OgResult("rule-w", "src/z.c", new OgPosition(1), new OgExtra("m", "WARNING", null)),
        new OgResult("rule-i", "src/z.c", new OgPosition(2), new OgExtra("m", "INFO", null)),
    ]);

    [TestMethod]
    public void CodeKeepsErrorAndWarning()
    {
        var code = Trivy.Code(CodeReport, new Dictionary<string, string> { ["rule-b"] = "https://example.test/b.yml" });
        Assert.HasCount(3, code);
        Assert.AreEqual("WARNING", code[2].Severity);
        Assert.AreEqual("first line", code[0].Title);
        Assert.AreEqual(9, code[0].Line);
        Assert.IsNull(code[0].PrimaryURL);
        Assert.AreEqual("Short one", code[1].Title);
        Assert.AreEqual("https://example.test/b.yml", code[1].PrimaryURL);
    }

    [TestMethod]
    public void PrivateShowsWherePublicShowsCounts()
    {
        var code = Trivy.Keyed(Trivy.Code(CodeReport, new Dictionary<string, string>()), Trivy.Key);
        var secrets = Trivy.Keyed(Trivy.Secrets(SecretReport), Trivy.Key);
        var priv = Trivy.Render([], [], code, secrets, null, hide: false);
        Assert.Contains("## コードの脆弱性(Opengrep、3)", priv);
        Assert.Contains("| ERROR | rule-a | first line | src/x.c:9 |", priv);
        Assert.Contains("| WARNING | rule-w | m | src/z.c:1 |", priv);
        Assert.Contains("| CRITICAL | github-pat | GitHub Personal Access Token | .env:3 |", priv);
        var pub = Trivy.Render([], [], code, secrets, null, hide: true);
        Assert.Contains("## 秘密の値(1)", pub);
        Assert.DoesNotContain("src/x.c", pub);
        Assert.DoesNotContain(".env", pub);
        Assert.DoesNotContain("rule-a", pub);
        Assert.Contains("Matrix のルーム server に知らせる", pub);
    }

    [TestMethod]
    public void KeysCountSameRuleAndFile()
    {
        var two = new[] { new Finding { Kind = FindingKind.Code, ID = "r", Target = "f", Line = 9 }, new Finding { Kind = FindingKind.Code, ID = "r", Target = "f", Line = 3 } };
        var plain = Trivy.Keyed(two, Trivy.Key);
        Assert.AreEqual(Trivy.Key("Code:r:f:1"), plain[0].Key);
        Assert.AreEqual(3, plain[0].Line);
        Assert.AreEqual(Trivy.Key("Code:r:f:2"), plain[1].Key);
        // 公開リポジトリの鍵は場所から計算できない
        var hmac = Trivy.Keyed(two, s => Trivy.Hmac("webhook"u8.ToArray(), s));
        Assert.AreNotEqual(plain[0].Key, hmac[0].Key);
        Assert.AreEqual(10, hmac[0].Key!.Length);
    }

    [TestMethod]
    public void MessageIsOneLinePerRepo()
    {
        Finding F(string sev, string id, string target = "src/secret-place.c") => new() { Severity = sev, ID = id, Kind = FindingKind.Code, Target = target, Line = 7 };
        var news = new List<News>
        {
            new("danything/pub", "danything/pub", "https://github.com/danything/pub/issues/1",
                [.. Enumerable.Repeat(F("ERROR", "actions-script-injection"), 30), F("WARNING", "rule-w"), F("WARNING", "rule-x"), F("ERROR", "rule-y"), F("ERROR", "<b>")]),
            new("danything/gitops", "danything/gitops の動いているイメージ", "https://github.com/danything/gitops/issues/2",
                [new Finding { Severity = "CRITICAL", VulnerabilityID = "CVE-1", Target = "img:1" }]),
            new("danything/gitops", "danything/gitops", "https://github.com/danything/gitops/issues/3", [new Finding { Severity = "HIGH", ID = "KSV-1" }]),
        };
        var (text, html) = Trivy.Message(news);
        Assert.StartsWith("Trivy・Opengrep: 新しい脆弱性・設定ミス・秘密の値: 2 リポジトリ・36 件(一番重いのは CRITICAL)\n", text);
        Assert.Contains("- danything/pub: 新しく 34 件(ERROR 32・WARNING 2) https://github.com/danything/pub/issues/1\n  actions-script-injection ×30、<b>、rule-w、ほか 2 種類", text);
        Assert.Contains("<li><a href=\"https://github.com/danything/gitops/issues/2\">danything/gitops の動いているイメージ</a>: 新しく 1 件(CRITICAL 1)<br>CVE-1</li>", html);
        Assert.Contains("&lt;b&gt;", html);
        Assert.DoesNotContain("<b>", html);
        Assert.AreEqual(3, html.Split("<li>").Length - 1);
        // 場所 (ファイル:行) は載せない
        Assert.DoesNotContain("secret-place", text + html);
    }

    [TestMethod]
    public void MessageStopsAtMaxRepos()
    {
        var news = Enumerable.Range(0, 45).Select(i => new News($"o/r{i}", $"o/r{i}", $"https://x/{i}", [new Finding { Severity = "LOW", ID = "a" }])).ToList();
        // 最後に積んだ重いものも上限で切られず先頭に来る。issue の URL が無ければリンクにしない
        news.Add(new News("o/heavy", "o/heavy", null, [new Finding { Severity = "CRITICAL", ID = "c" }]));
        var (text, html) = Trivy.Message(news);
        Assert.AreEqual(40, html.Split("<li>").Length - 1);
        Assert.EndsWith("…ほか 6 行 (それぞれの issue を見る)", text);
        Assert.Contains("46 リポジトリ・46 件(一番重いのは CRITICAL)\n- o/heavy: 新しく 1 件(CRITICAL 1)\n  c\n- o/r0:", text);
        Assert.Contains("<ul>\n<li>o/heavy: ", html);
    }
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
