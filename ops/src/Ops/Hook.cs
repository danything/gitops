using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ops;

/// <summary>
/// `ops hook`: webhook を受けて、そのリポジトリだけを回す Renovate の Job を作る (何をするかは deploy/renovate/hook.yaml の冒頭)。
/// DRY_RUN=1 で Kubernetes に触らずにログだけ出す (手元で試すとき)。
/// </summary>
sealed partial class Hook(HookOptions o, Kube? kube, TextWriter output, TimeProvider time)
{
    const string Ns = "renovate";
    const string Label = "renovate.doany.io/hook";

    // owner は run.sh の case と揃える。bot は Renovate のアカウント(これが起こしたイベントは拾わない)
    sealed record Platform(string[] Owners, string Bot, string? Secret, Func<IHeaderDictionary, string?> Event, Func<IHeaderDictionary, string?> Sig);

    static string? H(IHeaderDictionary h, string name) => h.TryGetValue(name, out var v) ? v.ToString() : null;

    readonly Dictionary<string, Platform> platforms = new()
    {
        ["github"] = new(["danything", "5ym"], "doa-renovate[bot]", o.GitHubSecret,
            h => H(h, "x-github-event"),
            h => H(h, "x-hub-signature-256") is { } s ? SigPrefix().Replace(s, "") : null),
        ["forgejo"] = new(["doa"], "renovate", o.ForgejoSecret,
            h => H(h, "x-forgejo-event") ?? H(h, "x-gitea-event"),
            h => H(h, "x-forgejo-signature") ?? H(h, "x-gitea-signature")),
    };

    [GeneratedRegex("^sha256=")]
    private static partial Regex SigPrefix();

    void Log(params object?[] a) =>
        output.WriteLine(string.Join(" ", [time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), .. a.Select(x => x?.ToString() ?? "null")]));

    /// <summary>Node の Buffer.from(sig, "hex") と同じく、16 進でない字のところで切る。</summary>
    static byte[] Hex(string s)
    {
        var bytes = new List<byte>();
        for (var i = 0; i + 1 < s.Length; i += 2)
        {
            if (!Uri.IsHexDigit(s[i]) || !Uri.IsHexDigit(s[i + 1])) break;
            bytes.Add(Convert.ToByte(s.Substring(i, 2), 16));
        }
        return [.. bytes];
    }

    internal static bool Verify(string? secret, byte[] body, string? sig)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(sig)) return false;
        var want = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        var got = Hex(sig);
        return got.Length == want.Length && CryptographicOperations.FixedTimeEquals(got, want);
    }

    // 回す理由(拾わないなら null)。GitHub と Forgejo(Gitea の形)で同じ形の本文
    internal static string? Reason(string? ev, JsonNode p, string bot)
    {
        if (Js.Str(p["sender"]?["login"]) == bot) return null;
        var repo = p["repository"];
        if (!Js.Truthy(repo?["full_name"])) return null;
        switch (ev)
        {
            case "push":
                return Js.Str(p["ref"]) == $"refs/heads/{Js.Str(repo?["default_branch"]) ?? "undefined"}" ? "push" : null;
            case "pull_request":
                var pr = p["pull_request"];
                if (Js.Str(p["action"]) == "closed" && Js.Truthy(pr?["merged"])) return "merged";
                if (Js.Str(p["action"]) == "edited" && Js.Truthy(p["changes"]?["body"])
                    && pr?["head"]?["ref"] is JsonValue r && r.TryGetValue<string>(out var head) && head.StartsWith("renovate/", StringComparison.Ordinal)) return "pr-checkbox";
                return null;
            case "issues":
                return Js.Str(p["action"]) == "edited" && Js.Truthy(p["changes"]?["body"])
                    && DashboardTitle().IsMatch(Js.Str(p["issue"]?["title"]) ?? "") ? "dashboard" : null;
            default:
                return null;
        }
    }

    [GeneratedRegex("Dependency Dashboard", RegexOptions.IgnoreCase)]
    private static partial Regex DashboardTitle();

    // --- Kubernetes ---
    async Task<string> CreateJob(string owner, List<string> repos)
    {
        if (o.DryRun)
        {
            Log("DRY_RUN: Job を作るところ", owner, string.Join(",", repos));
            return $"dry-{owner}";
        }
        var cj = await kube!.GetOrNullAsync($"/apis/batch/v1/namespaces/{Ns}/cronjobs/renovate") ?? throw new InvalidOperationException("CronJob renovate が無い");
        var spec = cj["spec"]!["jobTemplate"]!["spec"]!.DeepClone().AsObject();
        // 1 本だけの Job にする(CronJob は owner ごとの Indexed Job)
        foreach (var k in (string[])["completionMode", "completions", "parallelism", "backoffLimitPerIndex"]) spec.Remove(k);
        spec["backoffLimit"] = 0;
        spec["ttlSecondsAfterFinished"] = 3600;
        JsonObject Labels() => new() { [Label] = "true", ["renovate.doany.io/owner"] = owner };
        var template = spec["template"]!.AsObject();
        if (template["metadata"] is not JsonObject meta) template["metadata"] = meta = [];
        if (meta["labels"] is not JsonObject labels) meta["labels"] = labels = [];
        foreach (var (k, v) in Labels()) labels[k] = v!.DeepClone();
        var c = template["spec"]!["containers"]!.AsArray().First(x => Js.Str(x?["name"]) == "renovate")!.AsObject();
        if (c["env"] is not JsonArray env) c["env"] = env = [];
        env.Add((JsonNode)new JsonObject { ["name"] = "HOOK_OWNER", ["value"] = owner });
        env.Add((JsonNode)new JsonObject { ["name"] = "HOOK_REPOSITORIES", ["value"] = string.Join(",", repos) });
        var job = await kube.SendAsync(HttpMethod.Post, $"/apis/batch/v1/namespaces/{Ns}/jobs", new JsonObject
        {
            ["apiVersion"] = "batch/v1",
            ["kind"] = "Job",
            ["metadata"] = new JsonObject
            {
                ["generateName"] = $"renovate-hook-{owner.ToLowerInvariant()}-",
                ["labels"] = Labels(),
                ["annotations"] = new JsonObject { ["renovate.doany.io/repositories"] = string.Join(",", repos) },
            },
            ["spec"] = spec,
        });
        return Js.Str(job["metadata"]?["name"])!;
    }

    static bool Finished(JsonNode? job) =>
        job is null || (job["status"]?["conditions"] as JsonArray ?? []).Any(c => Js.Str(c?["type"]) is "Complete" or "Failed" && Js.Str(c?["status"]) == "True");

    // --- 順番待ち。JS は 1 本の糸で動くので、状態を触るところは gate の中で ---
    readonly Lock gate = new();
    readonly Dictionary<string, List<string>> pending = []; // owner -> owner/repo (来た順、重なりなし)
    readonly Dictionary<string, string> running = []; // owner -> Job の名前 ("" は作っている最中)
    readonly HashSet<string> timers = []; // まとめ待ちの owner

    async Task Kick(string owner)
    {
        List<string> list;
        lock (gate)
        {
            timers.Remove(owner);
            if (running.ContainsKey(owner) || !pending.TryGetValue(owner, out var repos) || repos.Count == 0) return;
            pending.Remove(owner);
            list = repos;
            // await の間に次のタイマーが来ても 2 本目を作らないよう、先に印を付ける
            running[owner] = "";
        }
        try
        {
            var name = await CreateJob(owner, list);
            lock (gate) running[owner] = name;
            Log("Job", name, "を作った:", string.Join(",", list));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // 定期の回が拾うので、貯め直さない
            lock (gate) running.Remove(owner);
            Log("Job を作れなかった:", owner, string.Join(",", list), $"Error: {e.Message}");
        }
    }

    internal void Enqueue(string owner, string repo)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(owner, out var l)) pending[owner] = l = [];
            if (!l.Contains(repo)) l.Add(repo);
            if (!timers.Add(owner)) return;
        }
        _ = Task.Delay(o.Debounce, time).ContinueWith(_ => Kick(owner), TaskScheduler.Default).Unwrap();
    }

    // 走っている Job が終わったら、その間に貯まったものを回す
    async Task PollOnce()
    {
        List<KeyValuePair<string, string>> now;
        lock (gate) now = [.. running];
        foreach (var (owner, name) in now)
        {
            if (name.Length == 0) continue;
            try
            {
                var done = o.DryRun || Finished(await kube!.GetOrNullAsync($"/apis/batch/v1/namespaces/{Ns}/jobs/{name}"));
                if (!done) continue;
                bool again;
                lock (gate)
                {
                    running.Remove(owner);
                    again = pending.GetValueOrDefault(owner)?.Count > 0 && !timers.Contains(owner);
                }
                Log("Job", name, "が終わった");
                if (again) _ = Kick(owner);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log("Job", name, "を読めなかった:", $"Error: {e.Message}");
            }
        }
    }

    /// <summary>入れ替わる前に作った Job がまだ走っていれば、それを待つ。</summary>
    async Task Adopt()
    {
        var jobs = await kube!.ListAsync($"/apis/batch/v1/namespaces/{Ns}/jobs?labelSelector={Uri.EscapeDataString($"{Label}=true")}");
        foreach (var j in jobs)
        {
            var owner = Js.Str(j?["metadata"]?["labels"]?["renovate.doany.io/owner"]);
            if (!string.IsNullOrEmpty(owner) && !Finished(j)) lock (gate) running[owner] = Js.Str(j?["metadata"]?["name"])!;
        }
        if (running.Count > 0) Log("走っている Job:", string.Join(",", running.Values));
    }

    async Task<IResult> Handle(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.Path == "/healthz") return Results.Text("ok");
        var platform = req.Path.Value is { Length: > 0 } path ? path[1..] : "";
        var p = platforms.GetValueOrDefault(platform);
        if (p is null || req.Method != "POST") return Results.Text("not found", statusCode: 404);
        // 署名の無いものは本文を読まずに断る
        var sig = p.Sig(req.Headers);
        if (string.IsNullOrEmpty(p.Secret) || string.IsNullOrEmpty(sig)) return Results.Text("bad signature", statusCode: 401);
        byte[] body;
        try
        {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ctx.RequestAborted);
            body = ms.ToArray();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.Text("Payload Too Large", statusCode: 413);
        }
        if (!Verify(p.Secret, body, sig))
        {
            Log(platform, "署名が合わない");
            return Results.Text("bad signature", statusCode: 401);
        }
        var ev = p.Event(req.Headers);
        JsonNode? payload;
        try
        {
            payload = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return Results.Text("bad json", statusCode: 400);
        }
        if (payload is not JsonObject) payload = new JsonObject();
        var repo = Js.Str(payload["repository"]?["full_name"]) ?? "";
        var first = repo.Split('/')[0];
        var owner = p.Owners.FirstOrDefault(x => string.Equals(x, first, StringComparison.OrdinalIgnoreCase));
        var why = owner is null ? null : Reason(ev, payload, p.Bot);
        Log(platform, ev, Js.Str(payload["action"]) ?? "", repo, Js.Str(payload["sender"]?["login"]) ?? "", why is null ? "→ 拾わない" : $"→ {why}");
        if (why is null) return Results.Text("ignored", statusCode: 202);
        Enqueue(owner!, repo);
        return Results.Text("queued", statusCode: 202);
    }

    /// <summary>待ち受けを組む (urls は既定で http://+:8080)。</summary>
    public async Task<WebApplication> StartAsync(string urls, CancellationToken ct = default)
    {
        if (!o.DryRun) await Adopt();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        // GitHub の本文の上限は 25MB だが、拾うイベント(push は 20 コミットまで、PR・issue の本文)は数百 KB に収まる。
        // 直接公開なので、署名を確かめる前に読む量を絞る(大きいものを並べて送られると limits に届く)
        b.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 4 * 1024 * 1024);
        b.WebHost.UseUrls(urls);
        var app = b.Build();
        app.Run(async ctx => await (await Handle(ctx)).ExecuteAsync(ctx));
        await app.StartAsync(ct);
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(o.Poll, time);
            while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping)) await PollOnce();
        }, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        Log("待ち受け:", app.Urls.FirstOrDefault()?.Split(':')[^1] ?? "8080", o.DryRun ? "(DRY_RUN)" : "");
        return app;
    }

    public static async Task<int> RunAsync()
    {
        var o = new HookOptions
        {
            GitHubSecret = Env.Optional("GITHUB_WEBHOOK_SECRET"),
            ForgejoSecret = Env.Optional("FORGEJO_WEBHOOK_SECRET"),
            DryRun = Environment.GetEnvironmentVariable("DRY_RUN") == "1",
            Debounce = Ms("DEBOUNCE_MS", 5000, min: 0),
            Poll = Ms("POLL_MS", 10000, min: 1),
        };
        static TimeSpan Ms(string name, double fallback, double min)
        {
            // 小さすぎるものは最小に (負の値で Task.Delay が投げて owner が詰まらないように)。数でないものは既定に (POLL_MS=abc で API を叩き続けない)
            var v = Environment.GetEnvironmentVariable(name) is { } s ? Js.Number(s) : fallback;
            return TimeSpan.FromMilliseconds(double.IsFinite(v) ? Math.Clamp(v, min, int.MaxValue) : fallback);
        }
        var hook = new Hook(o, o.DryRun ? null : Kube.InCluster(), Console.Out, TimeProvider.System);
        var app = await hook.StartAsync($"http://+:{Env.Optional("PORT") ?? "8080"}");
        await app.WaitForShutdownAsync();
        return 0;
    }
}

sealed class HookOptions
{
    public string? GitHubSecret { get; init; }
    public string? ForgejoSecret { get; init; }
    public bool DryRun { get; init; }
    public TimeSpan Debounce { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(10);
}
