using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ops;

/// <summary>
/// `ops trivy`: Trivy で全リポジトリを毎日調べ、結果をリポジトリごとの issue 1 つに書く。動いているイメージは
/// Trivy Operator の VulnerabilityReport を読んで gitops の issue に書く。何をするかは deploy/renovate/trivy.yaml の冒頭。
/// trivy は initContainer が /tools に置く。
/// </summary>
sealed partial class Trivy(TrivyDeps d)
{
    const string Title = "脆弱性と設定ミス (Trivy)";
    const string Mark = "<!-- trivy-dashboard -->";
    const string ImgTitle = "動いているイメージの脆弱性 (Trivy)", ImgMark = "<!-- trivy-images -->";
    static readonly string[] Sev = ["CRITICAL", "HIGH", "MEDIUM", "LOW", "UNKNOWN"];
    // issue の本文は 65536 字まで。表は 1 行 250 字までとみて 100 行、鍵は 11 字で 3000 件(超えた分は毎回「新しく」に数える)
    const int MaxRows = 100, MaxKeys = 3000;
    const string Fj = "https://fj.doany.io";
    readonly List<string> news = [];

    public static async Task<int> RunAsync()
    {
        // JS の fetch は時間で切らなかったが、詰まると Pod が activeDeadlineSeconds まで残るので 5 分で切る (タグ一覧は 30 秒)
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var key = Env.Optional("APP_PRIVATE_KEY");
        await new Trivy(new TrivyDeps
        {
            Http = http,
            Kube = () => Kube.InCluster(),
            GitHubToken = key is null ? null : new GitHubApp(http, GitHubApp.ClientId, key, TimeProvider.System).TokenAsync,
            ForgejoToken = Env.Optional("FORGEJO_TOKEN"),
            MatrixWebhook = Env.Optional("MATRIX_WEBHOOK"),
            TrivyPath = "/tools/trivy",
            Tmp = "/tmp",
            CacheDir = "/cache/trivy",
            Time = TimeProvider.System,
            Out = Console.Out,
            Err = Console.Error,
            Delay = Task.Delay,
        }).RunAllAsync();
        // Pod はいつも成功で終える (deploy/renovate/trivy.yaml の冒頭)
        return 0;
    }

    // GitHub App のトークンは 1 時間で切れるので、50 分で作り直す
    readonly Dictionary<string, (string Value, DateTimeOffset At)> tokens = [];
    async Task<string> GhToken(string owner)
    {
        if (tokens.TryGetValue(owner, out var t) && d.Time.GetUtcNow() - t.At < TimeSpan.FromMinutes(50)) return t.Value;
        var value = await d.GitHubToken!(owner);
        tokens[owner] = (value, d.Time.GetUtcNow());
        return value;
    }

    sealed record Platform(string Base, Func<Task<string>> Auth)
    {
        public bool IsForgejo => Base == $"{Fj}/api/v1";
    }

    // GitHub と Forgejo は issue の API の形が同じ(一覧・作成・PATCH の body と state)
    Platform PlatformOf(string owner) => owner == "doa"
        ? new($"{Fj}/api/v1", () => Task.FromResult($"token {d.ForgejoToken}"))
        : new("https://api.github.com", async () => $"Bearer {await GhToken(owner)}");

    async Task<HttpRequestMessage> Req(Platform p, HttpMethod method, string path, string? body = null)
    {
        var req = new HttpRequestMessage(method, p.Base + path);
        req.Headers.TryAddWithoutValidation("Authorization", await p.Auth());
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.UserAgent.ParseAdd("gitops-ops");
        if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return req;
    }

    async Task<string?> Api(Platform p, HttpMethod method, string path, string? body = null)
    {
        using var req = await Req(p, method, path, body);
        using var r = await d.Http.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {path}: {(int)r.StatusCode} {Js.Head(text, 200)}");
        return r.StatusCode == HttpStatusCode.NoContent ? null : text;
    }

    async Task<List<Repo>> Repos(string owner)
    {
        var p = PlatformOf(owner);
        var output = new List<Repo>();
        for (var page = 1; ; page++)
        {
            var list = owner == "doa"
                ? JsonSerializer.Deserialize((await Api(p, HttpMethod.Get, $"/orgs/doa/repos?limit=50&page={page}"))!, TrivyJson.Default.ListRepo)!
                : JsonSerializer.Deserialize((await Api(p, HttpMethod.Get, $"/installation/repositories?per_page=100&page={page}"))!, TrivyJson.Default.Installation)!.Repositories;
            output.AddRange(list.Where(r => !r.Archived && !r.Fork && !r.Empty));
            if (list.Count < (owner == "doa" ? 50 : 100)) return output;
        }
    }

    // リポジトリの .trivyignore.yaml。Trivy は clone した先のものを読まず、k8s のマニフェストはインラインの無視も効かないので、
    // ここで取って --ignorefile で渡す(書き方は gitops の .trivyignore.yaml)
    async Task<string?> IgnoreFile(string owner, string repo)
    {
        var p = PlatformOf(owner);
        var f = Path.Join(d.Tmp, "trivyignore.yaml");
        File.Delete(f);
        using var req = await Req(p, HttpMethod.Get, $"/repos/{repo}/contents/.trivyignore.yaml");
        using var r = await d.Http.SendAsync(req);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($".trivyignore.yaml: {(int)r.StatusCode}");
        byte[] bytes;
        try
        {
            var content = JsonSerializer.Deserialize(await r.Content.ReadAsStringAsync(), TrivyJson.Default.Contents)!.Content;
            // GitHub は 60 字ごとに改行を入れる。Node の Buffer.from(…, "base64") と同じく、base64 の字でないものは飛ばす
            bytes = Convert.FromBase64String(NotBase64().Replace(content, ""));
        }
        catch (Exception e) when (e is JsonException or FormatException or NullReferenceException)
        {
            // ディレクトリ (配列が返る) や 1MB を超えたもの (content が空) など
            throw new InvalidOperationException($".trivyignore.yaml: 想定外の応答 ({e.Message})");
        }
        await File.WriteAllBytesAsync(f, bytes);
        return f;
    }

    [GeneratedRegex("[^A-Za-z0-9+/=]")]
    private static partial Regex NotBase64();

    async Task<Report> Scan(string owner, string repo, string? ignore)
    {
        var output = Path.Join(d.Tmp, "result.json");
        File.Delete(output);
        // 認証は URL に入れる(clone の go-git が Basic 認証に使う。Trivy は ArtifactName から消す)
        var token = owner == "doa" ? d.ForgejoToken! : await GhToken(owner);
        var url = owner == "doa"
            ? $"https://renovate:{token}@fj.doany.io/{repo}.git"
            : $"https://x-access-token:{token}@github.com/{repo}.git";
        var psi = new ProcessStartInfo(d.TrivyPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in (string[])["repo", "--scanners", "vuln,misconfig", "--include-dev-deps", "--format", "json", "--output", output, "--quiet", "--timeout", "15m"]) psi.ArgumentList.Add(a);
        if (ignore is not null)
        {
            psi.ArgumentList.Add("--ignorefile");
            psi.ArgumentList.Add(ignore);
        }
        psi.ArgumentList.Add(url);
        psi.Environment.Clear();
        psi.Environment["HOME"] = d.Tmp;
        psi.Environment["TMPDIR"] = d.Tmp;
        psi.Environment["TRIVY_CACHE_DIR"] = d.CacheDir;
        string err;
        int code;
        try
        {
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            err = await proc.StandardError.ReadToEndAsync();
            await stdout;
            await proc.WaitForExitAsync();
            code = proc.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            err = e.Message;
            code = -1;
        }
        if (code != 0)
        {
            var why = err.Length > 0 ? err : $"Command failed: {d.TrivyPath}";
            throw new InvalidOperationException($"trivy: {Js.Tail(why.Replace(token, "***", StringComparison.Ordinal), 500)}");
        }
        return JsonSerializer.Deserialize(await File.ReadAllTextAsync(output), TrivyReportJson.Default.Report)!;
    }

    static string Cell(string? s) => (s ?? "").Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    static int SevIndex(string? s) => Array.IndexOf(Sev, s);
    static List<Finding> BySev(IEnumerable<Finding> l) => [.. l.OrderBy(f => SevIndex(f.Severity))];

    // 前の回と比べる鍵。本文の字数を食わないよう短いハッシュにする
    internal static string Key(string s) => Js.Head(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s))), 10);

    internal static (List<Finding> Vulns, List<Finding> Misconf) Findings(Report report)
    {
        List<Finding> vulns = [], misconf = [];
        foreach (var r in report.Results ?? [])
        {
            foreach (var v in r.Vulnerabilities ?? [])
                vulns.Add(v with { Target = r.Target, Key = Key($"{v.VulnerabilityID}:{v.PkgName}:{r.Target}") });
            foreach (var m in r.Misconfigurations ?? [])
                if (m.Status == "FAIL" && m.Severity is "CRITICAL" or "HIGH") misconf.Add(m with { Target = r.Target, Key = Key($"{m.ID}:{r.Target}") });
        }
        return (BySev(vulns), BySev(misconf));
    }

    // 表を MaxRows 行まで描く(1 つの本文の表で行数を分け合う)
    sealed class Tables
    {
        int rows;

        public string Draw<T>(string head, IReadOnlyList<T> list, Func<T, string> row)
        {
            var shown = list.Take(Math.Max(0, MaxRows - rows)).ToList();
            rows += shown.Count;
            var rest = list.Count - shown.Count;
            return string.Join("\n", [head, .. shown.Select(row), .. rest > 0 ? [$"\n…ほか {rest} 件"] : Array.Empty<string>()]);
        }
    }
    static string VulnHead(string where) => $"| 重さ | ID | パッケージ | 今の版 | 直る版 | {where} |\n| --- | --- | --- | --- | --- | --- |";
    static string VulnRow(Finding v) =>
        $"| {v.Severity} | [{Cell(v.VulnerabilityID)}]({v.PrimaryURL ?? ""}) | {Cell(v.PkgName)} | {Cell(v.InstalledVersion)} | {(Cell(v.FixedVersion) is { Length: > 0 } f ? f : "なし")} | {Cell(v.Target)} |";
    static string Footer(IEnumerable<Finding> list) => $"\n<!-- trivy-keys: {string.Join(" ", list.Select(f => f.Key).Take(MaxKeys))} -->";

    internal static string Render(List<Finding> vulns, List<Finding> misconf, string? commit)
    {
        var table = new Tables();
        return string.Join("\n",
            Mark,
            $"毎日 Trivy が調べて書き換える(danything/gitops の deploy/renovate/trivy.yaml)。直すと次の回で消え、0 件になると閉じる。調べた commit: {(commit is null ? "?" : Js.Head(commit, 7))}",
            $"\n## 脆弱性({vulns.Count})\n",
            table.Draw(VulnHead("ファイル"), vulns, VulnRow),
            $"\n## 設定ミス(HIGH 以上、{misconf.Count})\n",
            table.Draw("| 重さ | ID | 内容 | ファイル |\n| --- | --- | --- | --- |", misconf, m =>
                $"| {m.Severity} | [{Cell(m.ID)}]({m.PrimaryURL ?? ""}) | {Cell(m.Title)} | {Cell(m.Target)}{(m.CauseMetadata?.StartLine is > 0 and var l ? $":{l}" : "")} |"),
            Footer([.. vulns, .. misconf]));
    }

    async Task<Issue?> FindIssue(Platform p, string repo, string title, string mark)
    {
        for (var page = 1; page <= 10; page++)
        {
            // type=issues は Forgejo だけが知っている(GitHub は 422 を返す)。GitHub は PR も混ざるので下で除く
            var q = p.IsForgejo ? "limit=50&type=issues" : "per_page=100";
            var list = JsonSerializer.Deserialize((await Api(p, HttpMethod.Get, $"/repos/{repo}/issues?state=open&{q}&page={page}"))!, TrivyJson.Default.ListIssue)!;
            var hit = list.Find(i => i.PullRequest is null && i.Title == title && (i.Body?.Contains(mark, StringComparison.Ordinal) ?? false));
            if (hit is not null || list.Count == 0) return hit;
        }
        return null;
    }

    [GeneratedRegex("<!-- trivy-keys: (.*) -->")]
    private static partial Regex KeysPattern();

    // issue を書き換える(0 件なら閉じる)。前の本文の鍵に無いものを Matrix の知らせに積む
    async Task Publish(Platform p, string repo, string title, string mark, List<Finding> list, string body)
    {
        var issue = await FindIssue(p, repo, title, mark);
        var m = issue?.Body is { } b ? KeysPattern().Match(b) : null;
        var prev = m is { Success: true } ? m.Groups[1].Value.Split(' ').ToHashSet() : [];
        var added = list.Where(x => !prev.Contains(x.Key!)).ToList();
        if (list.Count == 0)
        {
            if (issue is not null) await Api(p, HttpMethod.Patch, $"/repos/{repo}/issues/{issue.Number}", JsonSerializer.Serialize(new IssueWrite(null, body, "closed"), TrivyJson.Default.IssueWrite));
            await d.Out.WriteLineAsync($"{repo} {title}: 0 件{(issue is not null ? "(issue を閉じた)" : "")}");
            return;
        }
        var saved = JsonSerializer.Deserialize((issue is not null
            ? await Api(p, HttpMethod.Patch, $"/repos/{repo}/issues/{issue.Number}", JsonSerializer.Serialize(new IssueWrite(null, body, null), TrivyJson.Default.IssueWrite))
            : await Api(p, HttpMethod.Post, $"/repos/{repo}/issues", JsonSerializer.Serialize(new IssueWrite(title, body, null), TrivyJson.Default.IssueWrite)))!, TrivyJson.Default.Issue)!;
        await d.Out.WriteLineAsync($"{repo} {title}: {list.Count} 件、新しく {added.Count} 件");
        if (added.Count > 0)
        {
            var worst = added.Select(x => x.Severity).OrderBy(SevIndex).First();
            news.Add($"{title} {repo}: 新しく {added.Count} 件(一番重いのは {worst}) {saved.HtmlUrl}");
        }
    }

    async Task One(string owner, Repo r)
    {
        var repo = r.FullName;
        var report = await Scan(owner, repo, await IgnoreFile(owner, repo));
        var (vulns, misconf) = Findings(report);
        List<Finding> list = [.. vulns, .. misconf];
        if (!r.HasIssues)
        {
            await d.Out.WriteLineAsync($"{repo}: {list.Count} 件(issue が無効なので書かない)");
            return;
        }
        await Publish(PlatformOf(owner), repo, Title, Mark, list, Render(vulns, misconf, report.Metadata?.Commit));
    }

    // タグ一覧(OCI の /v2/<repo>/tags/list)。認証は 401 の WWW-Authenticate に書かれた所から匿名のトークンを取る。1 つが詰まっても全体を止めないよう 30 秒で切る
    static readonly Dictionary<string, string> Registry = new() { ["index.docker.io"] = "registry-1.docker.io", ["mirror.gcr.io"] = "registry-1.docker.io" };

    [GeneratedRegex("""(\w+)="([^"]*)"\s*""")]
    private static partial Regex AuthParam();

    [GeneratedRegex("<([^>]+)>")]
    private static partial Regex LinkTarget();

    async Task<HttpResponseMessage> Get(string url, string? auth)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (auth is not null) req.Headers.TryAddWithoutValidation("Authorization", auth);
        req.Headers.UserAgent.ParseAdd("gitops-ops");
        var r = await d.Http.SendAsync(req, cts.Token);
        await r.Content.LoadIntoBufferAsync(cts.Token);
        return r;
    }

    async Task<List<string>> TagList(string server, string repo)
    {
        var host = Registry.GetValueOrDefault(server, server);
        string? url = $"https://{host}/v2/{repo}/tags/list?n=1000", auth = null;
        var tags = new List<string>();
        for (var i = 0; url is not null && i < 50; i++)
        {
            var r = await Get(url, auth);
            try
            {
                var www = r.StatusCode == HttpStatusCode.Unauthorized && r.Headers.TryGetValues("www-authenticate", out var w) ? string.Join(", ", w) : null;
                if (!string.IsNullOrEmpty(www))
                {
                    var p = AuthParam().Matches(www).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
                    var q = $"service={Uri.EscapeDataString(p.GetValueOrDefault("service", ""))}&scope={Uri.EscapeDataString(p.GetValueOrDefault("scope", $"repository:{repo}:pull"))}";
                    using var tr = await Get($"{p.GetValueOrDefault("realm")}?{q}", null);
                    var t = JsonSerializer.Deserialize(await tr.Content.ReadAsStringAsync(), TrivyJson.Default.RegistryToken)!;
                    auth = $"Bearer {t.Token ?? t.AccessToken}";
                    r.Dispose();
                    r = await Get(url, auth);
                }
                if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"{host}/{repo} のタグ: {(int)r.StatusCode}");
                tags.AddRange(JsonSerializer.Deserialize(await r.Content.ReadAsStringAsync(), TrivyJson.Default.TagsList)!.Tags ?? []);
                var link = r.Headers.TryGetValues("link", out var l) ? string.Join(", ", l) : null;
                var next = link is null ? null : LinkTarget().Match(link) is { Success: true } lm ? lm.Groups[1].Value : null;
                url = next is null ? null : new Uri(new Uri($"https://{host}"), next).AbsoluteUri;
            }
            finally
            {
                r.Dispose();
            }
        }
        return tags;
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Num();

    [GeneratedRegex("[0-9a-f]{12}")]
    private static partial Regex Sha();

    static double[]? Nums(string t) => Num().Matches(t) is { Count: > 0 } m ? [.. m.Select(x => double.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture))] : null;
    static string Shape(string t) => Num().Replace(t, "#");

    /// <summary>
    /// 版の形(数字以外の部分。v1.2.3-alpine なら v#.#.#-alpine)が同じで、メジャーが同じタグのうち一番新しいもの。
    /// 一番新しければ <see cref="Newer.Latest"/>。数字の無いタグ(自前のイメージのコミット SHA など)と、一覧に今のタグが無いときは比べられないので null
    /// </summary>
    internal static Newer? NewerTag(string tag, IReadOnlyList<string> tags)
    {
        var a = Nums(tag);
        if (a is null || Sha().IsMatch(tag) || !tags.Contains(tag)) return null;
        static double Cmp(double[] x, double[] y)
        {
            for (var i = 0; i < x.Length; i++)
            {
                var diff = i < y.Length ? x[i] - y[i] : double.NaN;
                if (diff != 0 && !double.IsNaN(diff)) return diff;
            }
            return 0;
        }
        var best = tags.Where(t => Shape(t) == Shape(tag) && Nums(t)![0] == a[0] && Cmp(Nums(t)!, a) > 0)
            .OrderByDescending(t => t, Comparer<string>.Create((x, y) => Math.Sign(Cmp(Nums(x)!, Nums(y)!))))
            .FirstOrDefault();
        return best is null ? Newer.Latest : new Newer(best);
    }

    sealed class Img
    {
        public required string Name { get; init; }
        public required string Repo { get; init; }
        public required JsonNode Rep { get; init; }
        public List<string> Users { get; } = [];
        public Newer? Newer { get; set; }
        public string? Tag => Js.Str(Rep["artifact"]?["tag"]);
    }

    async Task<JsonArray> K8s(Kube kube, string path, string what)
    {
        try
        {
            return await kube.ListAsync(path);
        }
        catch (KubeException e)
        {
            throw new InvalidOperationException($"{what}を読めなかった: {e.Status} {Js.Head(e.Body, 200)}");
        }
    }

    // 動いているイメージ: Trivy Operator の VulnerabilityReport(コンテナごと)を読み、イメージごとにまとめて gitops の issue に書く。
    // 数が多い(OS のパッケージの MEDIUM 以下が数千件)ので、表と知らせは HIGH 以上で直った版があるものだけ。全部の件数はイメージの表に出す
    async Task RunningImages()
    {
        var kube = d.Kube();
        // 版を上げた後の古い ReplicaSet(Pod 0)のレポートは、ReplicaSet が消えるまで残るので数えない
        var idle = (await K8s(kube, "/apis/apps/v1/replicasets", "ReplicaSet "))
            .Where(rs => !Js.Truthy(rs?["spec"]?["replicas"]))
            .Select(rs => $"{Js.Str(rs?["metadata"]?["namespace"])}/{Js.Str(rs?["metadata"]?["name"])}").ToHashSet();
        var images = new Dictionary<string, Img>();
        foreach (var o in await K8s(kube, "/apis/aquasecurity.github.io/v1alpha1/vulnerabilityreports", "VulnerabilityReport "))
        {
            var labels = o?["metadata"]?["labels"];
            var rep = o?["report"]!;
            var owner = $"{Js.Str(labels?["trivy-operator.resource.namespace"])}/{Js.Str(labels?["trivy-operator.resource.name"])}";
            if (Js.Str(labels?["trivy-operator.resource.kind"]) == "ReplicaSet" && idle.Contains(owner)) continue;
            var name = $"{Js.Str(rep["registry"]?["server"])}/{Js.Str(rep["artifact"]?["repository"])}";
            var digest = Js.Str(rep["artifact"]?["digest"]);
            var tag = Js.Str(rep["artifact"]?["tag"]);
            var id = $"{name}@{digest ?? tag ?? "undefined"}";
            if (!images.TryGetValue(id, out var img))
            {
                img = new Img { Name = $"{name}:{tag ?? (digest is null ? "undefined" : Js.Head(digest.Length > 7 ? digest[7..] : "", 12))}", Repo = name, Rep = rep };
                images[id] = img;
            }
            if (!img.Users.Contains(owner)) img.Users.Add(owner);
        }
        var all = images.Values.OrderBy(i => i.Name, IcuOrder.Instance).ToList();
        // 上流の新しい版。同じメジャーにもっと新しいタグがあれば版上げ漏れ(Renovate が追えていない所も含む)、
        // 一番新しければ上流待ちとして数えない。自前のイメージ(直すのはこちら)と、比べられないもの・取れなかったものは数える。
        // registry.k8s.io はときどき切れる(2026-12-18 に coredns の 12 件がこれで数えられた)ので 3 回まで試す
        foreach (var img in all)
        {
            var tag = img.Tag;
            img.Newer = null;
            if (string.IsNullOrEmpty(tag) || img.Repo.StartsWith("ghcr.io/danything/", StringComparison.Ordinal)) continue;
            for (var i = 1; i <= 3; i++)
            {
                try
                {
                    img.Newer = NewerTag(tag, await TagList(Js.Str(img.Rep["registry"]?["server"])!, Js.Str(img.Rep["artifact"]?["repository"])!));
                    break;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    await d.Err.WriteLineAsync($"{img.Name}: {(e is OperationCanceledException ? "The operation timed out." : e.Message)}{(i < 3 ? "(試し直す)" : "")}");
                    if (i < 3) await d.Delay(TimeSpan.FromSeconds(10 * i));
                }
            }
        }
        // 自前のイメージの上流待ち(ImageIgnore)。tags を書いたものはそのタグのときだけ外す
        bool Ignored(Img img, string? id) =>
            ImageIgnore.List.Any(e => e.Image == img.Repo && (e.Tags is null || e.Tags.Contains(img.Tag)) && e.Ids.Contains(id));
        var hidden = new HashSet<string>();
        var waiting = new List<(string Name, int Count)>();
        var vulns = BySev(all.SelectMany(img => (img.Rep["vulnerabilities"] as JsonArray ?? [])
            // 直った版が無いものは除く。Operator も ignoreUnfixed で載せないが、それより前のレポートは作り直されるまで残る
            .Where(v => Js.Str(v?["severity"]) is "CRITICAL" or "HIGH" && Js.Truthy(v?["fixedVersion"]))
            .Where(v =>
            {
                if (img.Newer == Newer.Latest)
                {
                    var at = waiting.FindIndex(w => w.Name == img.Name);
                    if (at < 0) waiting.Add((img.Name, 1));
                    else waiting[at] = (img.Name, waiting[at].Count + 1);
                    return false;
                }
                if (!Ignored(img, Js.Str(v?["vulnerabilityID"]))) return true;
                hidden.Add($"{img.Repo}:{Js.Str(v?["vulnerabilityID"])}");
                return false;
            })
            .Select(v => new Finding
            {
                Severity = Js.Str(v?["severity"]),
                VulnerabilityID = Js.Str(v?["vulnerabilityID"]),
                PrimaryURL = Js.Str(v?["primaryLink"]),
                PkgName = Js.Str(v?["resource"]),
                InstalledVersion = Js.Str(v?["installedVersion"]),
                FixedVersion = Js.Str(v?["fixedVersion"]),
                Target = img.Name,
                // イメージの版が上がっても残っているものは新しく数えない(鍵にタグを入れない)
                Key = Key($"{Js.Str(v?["vulnerabilityID"])}:{Js.Str(v?["resource"])}:{img.Repo}"),
            })));
        // 同じ鍵は最初の位置に最後のものを置く (JS の Map と同じ)
        var order = new List<string>();
        var byKey = new Dictionary<string, Finding>();
        foreach (var v in vulns)
        {
            if (!byKey.ContainsKey(v.Key!)) order.Add(v.Key!);
            byKey[v.Key!] = v;
        }
        var list = order.Select(k => byKey[k]).ToList();
        var table = new Tables();
        string Count(Img img, string k) => img.Rep["summary"]?[k] is { } n ? Js.Str(n)! : "undefined";
        var imgPart = table.Draw("| イメージ | 使っているところ | 新しい版 | CRITICAL | HIGH | MEDIUM | LOW |\n| --- | --- | --- | --- | --- | --- | --- |", all, img =>
            $"| {Cell(img.Name)} | {Cell(string.Join(", ", img.Users))} | {(img.Newer == Newer.Latest ? "最新" : img.Newer is { } n ? $"**{Cell(n.Tag)}**" : "-")} | {Count(img, "criticalCount")} | {Count(img, "highCount")} | {Count(img, "mediumCount")} | {Count(img, "lowCount")} |");
        var vulnPart = table.Draw(VulnHead("イメージ"), list, VulnRow);
        var body = string.Join("\n", [
            ImgMark,
            "毎日 Trivy が書き換える(deploy/renovate/trivy.yaml)。元は Trivy Operator の VulnerabilityReport(../trivy-operator/)。HIGH 以上が 0 件になると閉じる。",
            $"\n## イメージ({all.Count})\n",
            imgPart,
            $"\n## HIGH 以上の脆弱性({list.Count})\n",
            .. waiting.Count > 0 ? [$"最新の版で上流待ちのもの(数えない): {string.Join("、", waiting.Select(w => $"{w.Name} {w.Count} 件"))}\n"] : Array.Empty<string>(),
            .. hidden.Count > 0 ? [$"自前のイメージで上流待ちとして外したもの {hidden.Count} 件(ops/src/Ops/ImageIgnore.cs)\n"] : Array.Empty<string>(),
            vulnPart,
            Footer(list),
        ]);
        await Publish(PlatformOf("danything"), "danything/gitops", ImgTitle, ImgMark, list, body);
    }

    public async Task RunAllAsync()
    {
        foreach (var owner in (string[])["danything", "5ym", "doa"])
        {
            if (owner == "doa" ? d.ForgejoToken is null : d.GitHubToken is null)
            {
                await d.Err.WriteLineAsync($"{owner}: 秘密が無いので飛ばす");
                continue;
            }
            List<Repo> list;
            try
            {
                list = await Repos(owner);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                await d.Err.WriteLineAsync($"{owner}: リポジトリの一覧を取れなかった: {e.Message}");
                continue;
            }
            foreach (var r in list)
            {
                try
                {
                    await One(owner, r);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    await d.Err.WriteLineAsync($"{r.FullName}: 飛ばした(issue は触らない): {e.Message}");
                }
            }
        }

        if (d.GitHubToken is not null)
        {
            try
            {
                await RunningImages();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                await d.Err.WriteLineAsync($"動いているイメージ: 飛ばした(issue は触らない): {e.Message}");
            }
        }

        if (news.Count > 0 && d.MatrixWebhook is not null)
        {
            try
            {
                using var r = await Webhook.PostAsync(d.Http, d.MatrixWebhook, $"Trivy: 新しい脆弱性・設定ミス\n{string.Join("\n", news)}");
                if (!r.IsSuccessStatusCode) await d.Err.WriteLineAsync($"Matrix に送れなかった: {(int)r.StatusCode}");
            }
            catch (HttpRequestException e)
            {
                await d.Err.WriteLineAsync($"Matrix に送れなかった: {e.Message}");
            }
        }
    }
}

/// <summary>新しい版。<see cref="Latest"/> は今のタグが一番新しい。</summary>
sealed record Newer(string Tag)
{
    public static readonly Newer Latest = new("");
}

sealed class TrivyDeps
{
    public required HttpClient Http { get; init; }
    public required Func<Kube> Kube { get; init; }
    public required Func<string, Task<string>>? GitHubToken { get; init; }
    public required string? ForgejoToken { get; init; }
    public required string? MatrixWebhook { get; init; }
    public required string TrivyPath { get; init; }
    public required string Tmp { get; init; }
    public required string CacheDir { get; init; }
    public required TimeProvider Time { get; init; }
    public required TextWriter Out { get; init; }
    public required TextWriter Err { get; init; }
    public required Func<TimeSpan, Task> Delay { get; init; }
}

/// <summary>
/// Bun (ICU) の localeCompare と同じ並び (イメージの名前に出る字だけ)。記号 → 数字 → 英字 (大小は後で、小文字が先)。
/// </summary>
sealed class IcuOrder : IComparer<string>
{
    public static readonly IcuOrder Instance = new();
    // ICU の root の照合の記号の順
    const string Punct = "_-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$";

    static int Primary(char c) => c switch
    {
        _ when Punct.IndexOf(c, StringComparison.Ordinal) is >= 0 and var i => i,
        >= '0' and <= '9' => 100 + (c - '0'),
        >= 'a' and <= 'z' => 200 + (c - 'a'),
        >= 'A' and <= 'Z' => 200 + (c - 'A'),
        _ => 1000 + c,
    };

    public int Compare(string? x, string? y)
    {
        x ??= "";
        y ??= "";
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var d = Primary(x[i]) - Primary(y[i]);
            if (d != 0) return d;
        }
        if (x.Length != y.Length) return x.Length - y.Length;
        for (var i = 0; i < x.Length; i++)
        {
            // 大小だけ違うなら小文字が先
            if (x[i] != y[i]) return char.IsLower(x[i]) ? -1 : 1;
        }
        return 0;
    }
}

sealed record Repo(
    [property: JsonPropertyName("full_name")] string FullName,
    bool Archived,
    bool Fork,
    bool Empty,
    [property: JsonPropertyName("has_issues")] bool HasIssues);

sealed record Installation(List<Repo> Repositories);
sealed record Contents(string Content);
sealed record Issue(
    long Number,
    string? Title,
    string? Body,
    [property: JsonPropertyName("pull_request")] JsonElement? PullRequest,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);
sealed record IssueWrite(string? Title, string Body, string? State);
sealed record RegistryToken(string? Token, [property: JsonPropertyName("access_token")] string? AccessToken);
sealed record TagsList(List<string>? Tags);

sealed record Report(List<ReportResult>? Results, ReportMetadata? Metadata);
sealed record ReportMetadata(string? Commit);
sealed record ReportResult(string? Target, List<Finding>? Vulnerabilities, List<Finding>? Misconfigurations);
sealed record CauseMetadata(int? StartLine);

/// <summary>Trivy の脆弱性・設定ミスの 1 件 (と、表と比べる鍵に要る分)。</summary>
sealed record Finding
{
    public string? Severity { get; init; }
    public string? VulnerabilityID { get; init; }
    public string? PkgName { get; init; }
    public string? InstalledVersion { get; init; }
    public string? FixedVersion { get; init; }
    public string? PrimaryURL { get; init; }
    public string? ID { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    public CauseMetadata? CauseMetadata { get; init; }
    [JsonIgnore] public string? Target { get; init; }
    [JsonIgnore] public string? Key { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<Repo>))]
[JsonSerializable(typeof(Installation))]
[JsonSerializable(typeof(Contents))]
[JsonSerializable(typeof(List<Issue>))]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueWrite))]
[JsonSerializable(typeof(RegistryToken))]
[JsonSerializable(typeof(TagsList))]
partial class TrivyJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(Report))]
partial class TrivyReportJson : JsonSerializerContext;
