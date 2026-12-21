using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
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
/// `ops trivy`: 全リポジトリを毎日 Trivy と Opengrep で調べ、結果をリポジトリごとの issue 1 つに書く。動いているイメージは
/// Trivy Operator の VulnerabilityReport を読んで gitops の issue に書く。何をするかは deploy/renovate/trivy.yaml の冒頭。
/// trivy は initContainer が /tools に置き、opengrep とルールはイメージの /opt にある (ops/Dockerfile)。
/// </summary>
sealed partial class Trivy(TrivyDeps d)
{
    // 前の名前の issue も探し、書き換えるときに名前を直す
    const string Title = "脆弱性と設定ミス (Trivy・Opengrep)", OldTitle = "脆弱性と設定ミス (Trivy)";
    const string Mark = "<!-- trivy-dashboard -->";
    const string ImgTitle = "動いているイメージの脆弱性 (Trivy)", ImgMark = "<!-- trivy-images -->";
    // ERROR・WARNING は Opengrep の重さ (ERROR は HIGH の次、WARNING は MEDIUM の次に並べる)
    static readonly string[] Sev = ["CRITICAL", "HIGH", "ERROR", "MEDIUM", "WARNING", "LOW", "UNKNOWN"];
    // issue の本文は 65536 字まで。表は 1 行 250 字までとみて 100 行、鍵は 11 字で 3000 件(超えた分は毎回「新しく」に数える)
    const int MaxRows = 100, MaxKeys = 3000;
    // tarball を展開した大きさの上限 (emptyDir はノードのディスク)
    const long MaxSource = 4L << 30;
    const string Fj = "https://fj.doany.io";
    const string SastRules = "https://gitlab.com/gitlab-org/security-products/sast-rules/-/blob";
    const string OwnRules = "https://github.com/danything/gitops/blob/main/ops/rules";
    readonly List<News> news = [];
    // 公開リポジトリのコードの脆弱性・秘密の値の鍵は issue に載るので、場所から逆算できないよう Matrix の webhook (秘密) を鍵にした HMAC にする。
    // webhook が変わると全部を新しいものとしてもう一度送る (送り先が変わったので)。webhook が無ければ毎回違う鍵 (送る先が無い)
    readonly byte[] hmacKey = d.MatrixWebhook is { } w ? Encoding.UTF8.GetBytes(w) : RandomNumberGenerator.GetBytes(32);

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
            OpengrepPath = "/opt/opengrep/opengrep",
            RulesDir = "/opt/rules",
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

    /// <summary>
    /// 既定の枝の tarball を 1 回だけ取って dir に展開し (Trivy と Opengrep が同じものを読む)、commit を返す。
    /// GitHub は codeload への転送で、HttpClient は転送先に Authorization を付けない (転送先の URL に一時の鍵が入る。ログに出さない)
    /// </summary>
    async Task<string?> Fetch(string owner, Repo r, string dir)
    {
        var p = PlatformOf(owner);
        var path = p.IsForgejo
            ? $"/repos/{r.FullName}/archive/{string.Join("/", (r.DefaultBranch ?? throw new InvalidOperationException("default_branch が無い")).Split("/").Select(Uri.EscapeDataString))}.tar.gz"
            : $"/repos/{r.FullName}/tarball";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var req = await Req(p, HttpMethod.Get, path);
        req.Headers.Accept.Clear();
        req.Headers.Accept.ParseAdd("*/*");
        using var res = await d.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"tarball: {(int)res.StatusCode}");
        await using var s = await res.Content.ReadAsStreamAsync(cts.Token);
        return await Extract(s, dir, MaxSource, cts.Token);
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitId();

    /// <summary>
    /// git archive の tar.gz を dir に展開する。先頭のディレクトリ (owner-repo-sha/・repo/) は落とし、ふつうのファイルとディレクトリだけを作る
    /// (シンボリックリンクとハードリンクは外を指せるので作らない)。dir の外に出る名前は飛ばし、展開した大きさが max を超えたら止める。
    /// commit は pax の global header の comment (git archive が書く)。
    /// </summary>
    internal static async Task<string?> Extract(Stream gz, string dir, long max, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var root = Path.GetFullPath(dir).TrimEnd('/') + "/";
        string? commit = null;
        long total = 0;
        await using var z = new GZipStream(gz, CompressionMode.Decompress);
        await using var tar = new TarReader(z);
        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } e)
        {
            if (e is PaxGlobalExtendedAttributesTarEntry g)
            {
                if (g.GlobalExtendedAttributes.TryGetValue("comment", out var c) && CommitId().IsMatch(c)) commit = c;
                continue;
            }
            var slash = e.Name.IndexOf('/', StringComparison.Ordinal);
            var rel = slash < 0 ? "" : e.Name[(slash + 1)..];
            if (rel.Length == 0) continue;
            var dest = Path.GetFullPath(Path.Join(root, rel));
            if (!dest.StartsWith(root, StringComparison.Ordinal)) continue;
            switch (e.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(dest);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    total += e.Length;
                    if (total > max) throw new InvalidOperationException($"展開すると {max >> 20} MiB を超える");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await using (var f = File.Create(dest))
                    {
                        if (e.DataStream is { } data) await data.CopyToAsync(f, ct);
                    }
                    break;
                default:
                    break;
            }
        }
        return commit;
    }

    // 子のプロセスを動かす。env は HOME・TMPDIR と渡したものだけ (トークンを渡さない)。timeout を過ぎたら子ごと止める
    async Task Run(string name, string exe, IEnumerable<string> args, string cwd, TimeSpan timeout, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = cwd };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        psi.Environment["HOME"] = d.Tmp;
        psi.Environment["TMPDIR"] = d.Tmp;
        foreach (var (k, v) in env ?? []) psi.Environment[k] = v;
        string err;
        int code;
        try
        {
            // nosemgrep: csharp_injection_rule-CommandInjection -- 動かすのはイメージの中の trivy・opengrep だけ。シェルを通さず引数は ArgumentList で渡す
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync();
                throw new InvalidOperationException($"{name}: {timeout.TotalMinutes} 分で終わらなかった");
            }
            err = await stderr;
            await stdout;
            code = proc.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            err = e.Message;
            code = -1;
        }
        if (code != 0) throw new InvalidOperationException($"{name}: {Js.Tail(err.Length > 0 ? err : $"Command failed: {exe}", 500)}");
    }

    // 脆弱性・設定ミス・秘密の値。.trivyignore.yaml は Trivy が調べる先から読まない (k8s のマニフェストはインラインの無視も効かない) ので、
    // 展開したものを --ignorefile で渡す (書き方は gitops の .trivyignore.yaml)。結果のファイルには秘密の値が入るので読んだら消す
    async Task<Report> TrivyScan(string src)
    {
        var output = Path.Join(d.Tmp, "trivy.json");
        File.Delete(output);
        List<string> args = ["fs", "--scanners", "vuln,misconfig,secret", "--include-dev-deps", "--format", "json", "--output", output, "--quiet", "--timeout", "15m"];
        var ignore = Path.Join(src, ".trivyignore.yaml");
        if (File.Exists(ignore)) args.AddRange(["--ignorefile", ignore]);
        args.Add(src);
        try
        {
            await Run("trivy", d.TrivyPath, args, d.Tmp, TimeSpan.FromMinutes(20), new() { ["TRIVY_CACHE_DIR"] = d.CacheDir, ["GOMEMLIMIT"] = "2GiB" });
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(output), TrivyReportJson.Default.Report)!;
        }
        finally
        {
            File.Delete(output);
        }
    }

    // コードの脆弱性。ルールは RulesDir (GitLab の sast-rules と gitops の ops/rules) の ERROR と WARNING。
    // 並列は 1 つ、1 つのルールとファイルで 1.5 GiB まで (Pod の上限 4Gi に収める。超えるとコンテナごと止められ Pod が失敗になる。CPU の request は 250m なので並列にしても速くならない)
    // テストのコード (TestPaths) は見ない。出荷しないうえ、乱数や作った値の正規表現を使うので誤検知ばかりになる
    async Task<List<Finding>> OpengrepScan(string src)
    {
        var output = Path.Join(d.Tmp, "opengrep.json");
        File.Delete(output);
        try
        {
            await Run("opengrep", d.OpengrepPath, ["scan", "--config", d.RulesDir, "--severity", "ERROR", "--severity", "WARNING", "--no-rewrite-rule-ids", "--json", "--output", output, "--quiet",
                "--jobs", "1", "--max-memory", "1536", "--timeout", "30", .. TestPaths.SelectMany(p => new[] { "--exclude", p }), "."], src, TimeSpan.FromMinutes(30));
            return Code(JsonSerializer.Deserialize(await File.ReadAllTextAsync(output), OpengrepJson.Default.OgReport)!, RuleLinks());
        }
        finally
        {
            File.Delete(output);
        }
    }

    // Opengrep の --exclude (ファイルかフォルダの名前に当てる glob)
    static readonly string[] TestPaths = ["*.Tests", "*.test.*", "*.spec.*", "test", "tests", "__tests__", "e2e"];

    [GeneratedRegex("""^\s*-\s*id:\s*"?([^"\s]+)"?\s*$""", RegexOptions.Multiline)]
    private static partial Regex RuleId();

    Dictionary<string, string>? links;

    // ルールの ID → ルールのファイルの URL。sast-rules は COMMIT のファイルの commit で、gitops のものは main で指す
    Dictionary<string, string> RuleLinks()
    {
        if (links is not null) return links;
        links = [];
        if (!Directory.Exists(d.RulesDir)) return links;
        var commitFile = Path.Join(d.RulesDir, "sast-rules", "COMMIT");
        var commit = File.Exists(commitFile) ? File.ReadAllText(commitFile).Trim() : null;
        foreach (var f in Directory.EnumerateFiles(d.RulesDir, "*.yml", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(d.RulesDir, f).Replace('\\', '/');
            var url = rel.StartsWith("sast-rules/", StringComparison.Ordinal)
                ? commit is null ? null : $"{SastRules}/{commit}/{rel["sast-rules/".Length..]}"
                : rel.StartsWith("gitops/", StringComparison.Ordinal) ? $"{OwnRules}/{rel["gitops/".Length..]}" : null;
            if (url is null) continue;
            foreach (Match m in RuleId().Matches(File.ReadAllText(f))) links.TryAdd(m.Groups[1].Value, url);
        }
        return links;
    }

    static string Cell(string? s) => (s ?? "").Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    static int SevIndex(string? s) => Array.IndexOf(Sev, s);
    static List<Finding> BySev(IEnumerable<Finding> l) => [.. l.OrderBy(f => SevIndex(f.Severity))];

    // 前の回と比べる鍵。本文の字数を食わないよう短いハッシュにする
    internal static string Key(string s) => Js.Head(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s))), 10);

    internal static string Hmac(byte[] key, string s) => Js.Head(Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(s))), 10);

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

    /// <summary>秘密の値。値 (Match・Code) は読まず、ルール・名前・重さ・場所だけ。鍵は <see cref="Keyed"/> で付ける。</summary>
    internal static List<Finding> Secrets(Report report) =>
        [.. (report.Results ?? []).SelectMany(r => (r.Secrets ?? []).Select(s => new Finding
        {
            Kind = FindingKind.Secret,
            Severity = s.Severity,
            ID = s.RuleID,
            Title = s.Title,
            Target = r.Target,
            Line = s.StartLine,
        }))];

    /// <summary>Opengrep の結果。ERROR と WARNING (INFO は捨てる)。内容はルールの shortDescription (無ければ message の 1 行目)。鍵は <see cref="Keyed"/> で付ける。</summary>
    internal static List<Finding> Code(OgReport report, IReadOnlyDictionary<string, string> links) =>
        [.. (report.Results ?? []).Where(r => r.Extra?.Severity is "ERROR" or "WARNING").Select(r => new Finding
        {
            Kind = FindingKind.Code,
            Severity = r.Extra!.Severity,
            ID = r.CheckId,
            Title = Js.Head(r.Extra?.Metadata?.ShortDescription ?? (r.Extra?.Message ?? "").Split('\n')[0], 100),
            PrimaryURL = r.CheckId is { } id ? links.GetValueOrDefault(id) : null,
            Target = r.Path,
            Line = r.Start?.Line,
        })];

    /// <summary>
    /// 場所で並べ、鍵を付ける。行は書き足すと動くので鍵に入れず、同じルールとファイルの何番目かを入れる。
    /// 公開リポジトリは鍵 (issue に載る) から場所を逆算できないよう HMAC にする。
    /// </summary>
    internal static List<Finding> Keyed(IEnumerable<Finding> list, Func<string, string> key)
    {
        var seen = new Dictionary<string, int>();
        return [.. BySev(list.OrderBy(f => f.Target, StringComparer.Ordinal).ThenBy(f => f.Line ?? 0)).Select(f =>
        {
            var at = $"{f.Kind}:{f.ID}:{f.Target}";
            var n = seen[at] = seen.GetValueOrDefault(at) + 1;
            return f with { Key = key($"{at}:{n}") };
        })];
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
    static string Where(Finding f) => $"{Cell(f.Target)}{(f.Line is > 0 and var l ? $":{l}" : "")}";
    static string Rule(Finding f) => f.PrimaryURL is { Length: > 0 } u ? $"[{Cell(f.ID)}]({u})" : Cell(f.ID);
    const string Hidden = "公開リポジトリなので場所は書かない。新しく見つかったものは Matrix のルーム server に知らせる。";

    /// <summary>
    /// issue の本文 (鍵の行は <see cref="Publish"/> が足す)。公開リポジトリ (hide) はコードの脆弱性と秘密の値の件数だけを書く
    /// (CodeQL のアラートや秘密の検出を見られるのはメンテナだけだったのと同じにする)。
    /// </summary>
    internal static string Render(List<Finding> vulns, List<Finding> misconf, List<Finding> code, List<Finding> secrets, string? commit, bool hide)
    {
        var table = new Tables();
        return string.Join("\n",
            Mark,
            $"毎日 Trivy と Opengrep が調べて書き換える(danything/gitops の deploy/renovate/trivy.yaml)。直すと次の回で消え、0 件になると閉じる。調べた commit: {(commit is null ? "?" : Js.Head(commit, 7))}",
            $"\n## 脆弱性({vulns.Count})\n",
            table.Draw(VulnHead("ファイル"), vulns, VulnRow),
            $"\n## 設定ミス(HIGH 以上、{misconf.Count})\n",
            table.Draw("| 重さ | ID | 内容 | ファイル |\n| --- | --- | --- | --- |", misconf, m =>
                $"| {m.Severity} | [{Cell(m.ID)}]({m.PrimaryURL ?? ""}) | {Cell(m.Title)} | {Cell(m.Target)}{(m.CauseMetadata?.StartLine is > 0 and var l ? $":{l}" : "")} |"),
            $"\n## コードの脆弱性(Opengrep、{code.Count})\n",
            hide ? (code.Count > 0 ? Hidden : "") : table.Draw("| 重さ | ルール | 内容 | ファイル |\n| --- | --- | --- | --- |", code, c => $"| {c.Severity} | {Rule(c)} | {Cell(c.Title)} | {Where(c)} |"),
            $"\n## 秘密の値({secrets.Count})\n",
            hide ? (secrets.Count > 0 ? Hidden : "") : table.Draw("| 重さ | ルール | 内容 | ファイル |\n| --- | --- | --- | --- |", secrets, s => $"| {s.Severity} | {Cell(s.ID)} | {Cell(s.Title)} | {Where(s)} |"));
    }

    async Task<Issue?> FindIssue(Platform p, string repo, string title, string? oldTitle, string mark)
    {
        for (var page = 1; page <= 10; page++)
        {
            // type=issues は Forgejo だけが知っている(GitHub は 422 を返す)。GitHub は PR も混ざるので下で除く
            var q = p.IsForgejo ? "limit=50&type=issues" : "per_page=100";
            var list = JsonSerializer.Deserialize((await Api(p, HttpMethod.Get, $"/repos/{repo}/issues?state=open&{q}&page={page}"))!, TrivyJson.Default.ListIssue)!;
            var hit = list.Find(i => i.PullRequest is null && (i.Title == title || (oldTitle is not null && i.Title == oldTitle)) && (i.Body?.Contains(mark, StringComparison.Ordinal) ?? false));
            if (hit is not null || list.Count == 0) return hit;
        }
        return null;
    }

    [GeneratedRegex("<!-- trivy-keys: (.*) -->")]
    private static partial Regex KeysPattern();

    /// <summary>
    /// issue を書き換え (0 件なら閉じる)、鍵の行を足す。前の本文の鍵に無いものを Matrix の知らせに積む。
    /// 知らせはリポジトリごとの件数・重さ・規則だけで、場所 (ファイル:行) は載せない (詳しくは issue。公開リポジトリは issue と同じく場所を書かない)。
    /// </summary>
    async Task Publish(Platform p, string repo, string title, string? oldTitle, string mark, List<Finding> list, string body, bool hide = false)
    {
        var issue = await FindIssue(p, repo, title, oldTitle, mark);
        var m = issue?.Body is { } b ? KeysPattern().Match(b) : null;
        var prev = m is { Success: true } ? m.Groups[1].Value.Split(' ').ToHashSet() : [];
        var added = list.Where(x => !prev.Contains(x.Key!)).ToList();
        // 公開リポジトリのコードの脆弱性・秘密の値の鍵は、並び (重さ・ファイルの順) から場所が分からないよう鍵の順に並べる
        IEnumerable<Finding> keep = list;
        if (hide) keep = [.. keep.Where(x => x.Kind is null), .. keep.Where(x => x.Kind is not null).OrderBy(x => x.Key, StringComparer.Ordinal)];
        body += "\n" + Footer(keep);
        // 前の名前の issue は名前も直す
        var rename = issue is not null && issue.Title != title ? title : null;
        if (list.Count == 0)
        {
            if (issue is not null) await Api(p, HttpMethod.Patch, $"/repos/{repo}/issues/{issue.Number}", JsonSerializer.Serialize(new IssueWrite(rename, body, "closed"), TrivyJson.Default.IssueWrite));
            await d.Out.WriteLineAsync($"{repo} {title}: 0 件{(issue is not null ? "(issue を閉じた)" : "")}");
            return;
        }
        var saved = JsonSerializer.Deserialize((issue is not null
            ? await Api(p, HttpMethod.Patch, $"/repos/{repo}/issues/{issue.Number}", JsonSerializer.Serialize(new IssueWrite(rename, body, null), TrivyJson.Default.IssueWrite))
            : await Api(p, HttpMethod.Post, $"/repos/{repo}/issues", JsonSerializer.Serialize(new IssueWrite(title, body, null), TrivyJson.Default.IssueWrite)))!, TrivyJson.Default.Issue)!;
        await d.Out.WriteLineAsync($"{repo} {title}: {list.Count} 件、新しく {added.Count} 件");
        if (added.Count > 0) news.Add(new News(repo, title == ImgTitle ? $"{repo} の動いているイメージ" : repo, saved.HtmlUrl, added));
    }

    async Task One(string owner, Repo r)
    {
        var repo = r.FullName;
        var src = Path.Join(d.Tmp, "src");
        Remove(src);
        try
        {
            var commit = await Fetch(owner, r, src);
            var report = await TrivyScan(src);
            var code = await OpengrepScan(src);
            var (vulns, misconf) = Findings(report);
            // 公開リポジトリ (private が false) は issue を誰でも読める
            var hide = !r.Private;
            Func<string, string> key = hide ? s => Hmac(hmacKey, s) : Key;
            var codeList = Keyed(code, key);
            var secrets = Keyed(Secrets(report), key);
            List<Finding> list = [.. vulns, .. misconf, .. codeList, .. secrets];
            if (!r.HasIssues)
            {
                await d.Out.WriteLineAsync($"{repo}: {list.Count} 件(issue が無効なので書かない)");
                return;
            }
            await Publish(PlatformOf(owner), repo, Title, OldTitle, Mark, list, Render(vulns, misconf, codeList, secrets, commit, hide), hide);
        }
        finally
        {
            Remove(src);
        }
    }

    static void Remove(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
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
        ]);
        await Publish(PlatformOf("danything"), "danything/gitops", ImgTitle, null, ImgMark, list, body);
    }

    // Job の activeDeadlineSeconds (3 時間) より前に終える。1 リポジトリは長くて 1 時間 (取得 10 分・trivy 20 分・opengrep 30 分) なので、
    // 1.5 時間を過ぎたら残りのリポジトリは飛ばす (issue は触らない。次の回に調べる。後に動いているイメージと Matrix が続く)
    static readonly TimeSpan Budget = TimeSpan.FromMinutes(90);

    public async Task RunAllAsync()
    {
        var start = d.Time.GetUtcNow();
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
                if (d.Time.GetUtcNow() - start > Budget)
                {
                    await d.Err.WriteLineAsync($"{r.FullName}: 時間が足りないので飛ばした(issue は触らない)");
                    continue;
                }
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
            var (text, html) = Message(news);
            try
            {
                // backup・restore-check と同じく、クラスタの中の hookshot へ直接送る (外の名前解決が落ちても届く)。
                // 書き換えるのは送るときだけ (MatrixWebhook は公開リポジトリの発見の鍵にも使うので変えない)
                using var r = await Webhook.PostAsync(d.Http, Webhook.InCluster(d.MatrixWebhook), text, html: html);
                if (r.IsSuccessStatusCode) await d.Out.WriteLineAsync($"Matrix に送った:\n{text}");
                else await d.Err.WriteLineAsync($"Matrix に送れなかった: {(int)r.StatusCode}\n{text}");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // 鍵は issue に書いた後なので、もう送り直さない。クラスタの中のログに残す
                await d.Err.WriteLineAsync($"Matrix に送れなかった: {e.Message}\n{text}");
            }
        }
    }

    // 1 通 (イベントは 64 KiB まで) に収まるよう、リポジトリは 40 行・規則は 1 行に 3 つまで (残りは数だけ。詳しくは issue)
    const int MaxNews = 40, MaxRules = 3;

    /// <summary>
    /// 1 回の検査で 1 通。冒頭に合計、リポジトリごとに 1 行 (件数・重さごとの内訳・issue・多い規則)。
    /// text は素の本文 (hookshot は html があれば Markdown に直さない)、html は改行と箇条書きのある本文。
    /// </summary>
    internal static (string Text, string Html) Message(IReadOnlyList<News> news)
    {
        // HtmlEncode は × なども &#215; にするので、要る 4 つだけ直す
        static string H(string? s) => (s ?? "").Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
        static string Count(IEnumerable<Finding> l) => string.Join("・", l.GroupBy(x => x.Severity).OrderBy(g => SevIndex(g.Key)).Select(g => $"{g.Key} {g.Count()}"));
        static string Rules(List<Finding> l)
        {
            var g = l.GroupBy(x => x.VulnerabilityID ?? x.ID ?? "?").OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
            var shown = g.Take(MaxRules).Select(x => x.Count() > 1 ? $"{Js.Head(x.Key, 60)} ×{x.Count()}" : Js.Head(x.Key, 60));
            return string.Join("、", [.. shown, .. g.Count > MaxRules ? [$"ほか {g.Count - MaxRules} 種類"] : Array.Empty<string>()]);
        }
        var all = news.SelectMany(n => n.Added).ToList();
        var worst = all.Select(x => x.Severity).OrderBy(SevIndex).First();
        var head = $"Trivy・Opengrep: 新しい脆弱性・設定ミス・秘密の値: {news.Select(n => n.Repo).Distinct().Count()} リポジトリ・{all.Count} 件(一番重いのは {worst})";
        // 上限で切られても重いものが残るよう、一番重い重さ・件数の多い順に並べる
        var shown = news.OrderBy(n => n.Added.Min(x => SevIndex(x.Severity))).ThenByDescending(n => n.Added.Count).Take(MaxNews).ToList();
        var rest = news.Count - shown.Count;
        var text = new StringBuilder(head);
        var html = new StringBuilder($"<p><strong>{H(head)}</strong></p>\n<ul>\n");
        foreach (var n in shown)
        {
            var line = $"新しく {n.Added.Count} 件({Count(n.Added)})";
            var rules = Rules(n.Added);
            text.Append($"\n- {n.Name}: {line}{(n.Url is null ? "" : $" {n.Url}")}\n  {rules}");
            html.Append($"<li>{(n.Url is null ? H(n.Name) : $"<a href=\"{H(n.Url)}\">{H(n.Name)}</a>")}: {H(line)}<br>{H(rules)}</li>\n");
        }
        html.Append("</ul>");
        if (rest > 0)
        {
            text.Append($"\n…ほか {rest} 行 (それぞれの issue を見る)");
            html.Append($"\n<p>…ほか {rest} 行 (それぞれの issue を見る)</p>");
        }
        return (text.ToString(), html.ToString());
    }
}

/// <summary>Matrix に知らせる 1 か所 (リポジトリの issue) の新しいもの。</summary>
sealed record News(string Repo, string Name, string? Url, List<Finding> Added);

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
    public required string OpengrepPath { get; init; }
    public required string RulesDir { get; init; }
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
    [property: JsonPropertyName("has_issues")] bool HasIssues,
    // GitHub・Forgejo のどちらも private と default_branch を返す
    bool Private = false,
    [property: JsonPropertyName("default_branch")] string? DefaultBranch = null);

sealed record Installation(List<Repo> Repositories);
sealed record Issue(
    long Number,
    string? Title,
    string? Body,
    [property: JsonPropertyName("pull_request")] JsonElement? PullRequest,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);
sealed record IssueWrite(string? Title, string Body, string? State);
sealed record RegistryToken(string? Token, [property: JsonPropertyName("access_token")] string? AccessToken);
sealed record TagsList(List<string>? Tags);

sealed record Report(List<ReportResult>? Results);
sealed record ReportResult(string? Target, List<Finding>? Vulnerabilities, List<Finding>? Misconfigurations, List<SecretHit>? Secrets);
sealed record CauseMetadata(int? StartLine);

/// <summary>Trivy の秘密の値の 1 件。値 (Match・Code) は型に持たないので読まない。</summary>
sealed record SecretHit(string? RuleID, string? Category, string? Severity, string? Title, int? StartLine);

enum FindingKind { Code, Secret }

/// <summary>Trivy の脆弱性・設定ミスの 1 件 (と、表と比べる鍵に要る分)。コードの脆弱性と秘密の値もこの形にする (Kind が付く)。</summary>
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
    [JsonIgnore] public int? Line { get; init; }
    [JsonIgnore] public FindingKind? Kind { get; init; }
}

/// <summary>Opengrep の JSON (使う分だけ。extra.lines などのコードは読まない)。</summary>
sealed record OgReport(List<OgResult>? Results);
sealed record OgResult([property: JsonPropertyName("check_id")] string? CheckId, string? Path, OgPosition? Start, OgExtra? Extra);
sealed record OgPosition(int? Line);
sealed record OgExtra(string? Message, string? Severity, OgMetadata? Metadata);
sealed record OgMetadata(string? ShortDescription);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<Repo>))]
[JsonSerializable(typeof(Installation))]
[JsonSerializable(typeof(List<Issue>))]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueWrite))]
[JsonSerializable(typeof(RegistryToken))]
[JsonSerializable(typeof(TagsList))]
partial class TrivyJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(Report))]
partial class TrivyReportJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OgReport))]
partial class OpengrepJson : JsonSerializerContext;
