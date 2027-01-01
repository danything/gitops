using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SQLitePCL;

namespace Ops;

/// <summary>
/// `ops restore-check`: ReplicationSource ごとに最新を取り出して開いてみる。結果を 1 通にまとめて投げる。
/// 何を見るかは deploy/backup/restore-check.yaml の冒頭。restic は initContainer が /tools に置く。
/// </summary>
sealed partial class RestoreCheck(Kube kube, string work, string restic, IReadOnlyDictionary<string, string?> env, TimeSpan timeout)
{
    const string CheckOnlyAnnotation = "backup.doany.io/restore-check";
    string T => Path.Join(work, "r");
    // 取り出さずに check だけするもの(`<namespace>/<pvc>`)。ReplicationSource の注釈で決める
    readonly HashSet<string> checkOnly = [];

    public static async Task<int> RunAsync()
    {
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value);
        var text = await new RestoreCheck(Kube.InCluster(), "/work", "/tools/restic", env, TimeSpan.FromMinutes(90)).BuildAsync();
        Console.WriteLine(text);
        using var http = new HttpClient();
        using var r = await Webhook.PostAsync(http, Webhook.InCluster(Env.Required("WEBHOOK")), text);
        if (r.IsSuccessStatusCode) return 0;
        // FAILED でも 0(理由は Notify.RunAsync)。非ゼロは投稿そのものに失敗したときだけ
        await Console.Error.WriteLineAsync($"投稿に失敗: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return 1;
    }

    static readonly TimeSpan SnapshotsTimeout = TimeSpan.FromMinutes(5);

    sealed record Result(string Out, string Err);

    // 失敗したら標準エラーの末尾ごと投げる(呼んだ側がそのまま理由に使う)。
    // 1 回 90 分で打ち切る。restic は R2 のエラーを黙って retry するので、待つと投稿まで届かない。
    // 一番大きい forgejo-repos(4.4 GiB)は、1 MB/s ほどの回線だと 1 時間ほどかかる。
    // すぐ終わる snapshots は 5 分。R2 が丸ごと落ちて全部がここで詰まっても、Job の締め切りの前に投稿まで届く
    Result Run(string[] cmd, IReadOnlyDictionary<string, string?> runEnv, string what)
    {
        var psi = new ProcessStartInfo(cmd[0]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in cmd[1..]) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in runEnv) psi.Environment[k] = v;
        // nosemgrep: csharp_injection_rule-CommandInjection -- 動かすのはコードに書いた restic だけ。シェルを通さず引数は ArgumentList で渡す
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        var limit = what == "restic snapshots" && timeout > SnapshotsTimeout ? SnapshotsTimeout : timeout;
        var done = p.WaitForExit(limit);
        if (!done) p.Kill(entireProcessTree: true);
        p.WaitForExit();
        // restic は失敗するとリポジトリの場所(アカウント ID 入り)を出す。通知に載せない
        var endpoint = env.GetValueOrDefault("ENDPOINT");
        var err = stderr.Result;
        if (!string.IsNullOrEmpty(endpoint)) err = err.Replace(endpoint, "<endpoint>", StringComparison.Ordinal);
        if (!done || p.ExitCode != 0)
        {
            // --json のときは restic のエラーも JSON の 1 行(exit_error の message)で出る
            var tail = err.Trim().Split('\n').TakeLast(2).Select(l =>
            {
                try
                {
                    return JsonNode.Parse(l)?["message"] is { } m ? Js.Str(m) ?? l : l;
                }
                catch (JsonException)
                {
                    return l;
                }
            });
            var why = Js.Head(Spaces().Replace(string.Join(" / ", tail), " "), 200);
            throw new InvalidOperationException($"{what}: {(done ? p.ExitCode : $"{limit.TotalMinutes:0} 分で打ち切り")} {why}");
        }
        return new Result(stdout.Result, err);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    Result Restic(string repo, params string[] a)
    {
        var e = new Dictionary<string, string?>(env) { ["RESTIC_REPOSITORY"] = $"s3:{env.GetValueOrDefault("ENDPOINT")}/{env.GetValueOrDefault("BUCKET")}/{repo}" };
        return Run([restic, "--no-lock", .. a], e, $"restic {a[0]}");
    }

    // 頭の n バイト。.db でも SQLite でないもの(AdGuard Home の bbolt など)を除くため
    static byte[] Head(string file, int n = 16)
    {
        using var f = File.OpenRead(file);
        var b = new byte[n];
        return b[..f.ReadAtLeast(b, n, throwOnEndOfStream: false)];
    }

    static bool IsSqlite(string file) => Head(file).AsSpan().SequenceEqual("SQLite format 3\0"u8);

    static void Sqlite(string file)
    {
        Batteries_V2.Init();
        var rc = raw.sqlite3_open_v2(file, out var db, raw.SQLITE_OPEN_READONLY, null);
        try
        {
            if (rc != raw.SQLITE_OK) throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
            if (raw.sqlite3_prepare_v2(db, "PRAGMA integrity_check", out var stmt) != raw.SQLITE_OK)
                throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
            var ic = new List<string>();
            using (stmt)
            {
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW) ic.Add(raw.sqlite3_column_text(stmt, 0).utf8_to_string());
                if (rc != raw.SQLITE_DONE) throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
            }
            if (string.Join(",", ic) != "ok") throw new InvalidOperationException($"integrity_check: {string.Join("; ", ic.Take(3))}");
        }
        finally
        {
            db.Dispose();
        }
    }

    sealed class Walked
    {
        public int Files;
        public long Bytes;
        public List<string> Sqlite { get; } = [];
        public List<string> Pg { get; } = [];
    }

    // ファイルを数え、SQLite と Postgres のデータの場所を拾う。シンボリックリンクはたどらない
    static Walked Walk(string dir, Walked? acc = null)
    {
        acc ??= new Walked();
        var names = new DirectoryInfo(dir).GetFileSystemInfos();
        if (names.Any(d => d.Name == "PG_VERSION" && d is FileInfo && d.LinkTarget is null) && Path.Exists($"{dir}/global")) acc.Pg.Add(dir);
        foreach (var d in names)
        {
            if (d.LinkTarget is not null) continue;
            var p = $"{dir}/{d.Name}";
            if (d is DirectoryInfo) Walk(p, acc);
            else if (d is FileInfo f)
            {
                acc.Files++;
                acc.Bytes += f.Length;
                if (DbName().IsMatch(d.Name)) acc.Sqlite.Add(p);
            }
        }
        return acc;
    }

    [GeneratedRegex(@"\.(db|sqlite3?)$")]
    private static partial Regex DbName();

    internal static string Size(long b) => b < 1L << 20 ? $"{Js.Fixed(b / 1024.0, 1)} KiB"
        : b < 1L << 30 ? $"{Js.Fixed(b / (double)(1L << 20), 1)} MiB"
        : $"{Js.Fixed(b / (double)(1L << 30), 2)} GiB";

    // **Postgres のデータ。** 立ち上げずに、制御ファイルが揃っているかだけ見る
    string Postgres(string dir)
    {
        var v = File.ReadAllText($"{dir}/PG_VERSION", Encoding.UTF8).Trim();
        if (!Digits().IsMatch(v)) throw new InvalidOperationException($"{dir[T.Length..]}/PG_VERSION が変: {Js.Head(v, 20)}");
        // pg_control は 8 KiB 固定(PG_CONTROL_FILE_SIZE)
        var n = new FileInfo($"{dir}/global/pg_control").Length;
        if (n != 8192) throw new InvalidOperationException($"{dir[T.Length..]}/global/pg_control が {n} バイト");
        return $"postgres {v}";
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    ResticSnapshot LatestOf(string repo)
    {
        var list = JsonSerializer.Deserialize(Restic(repo, "snapshots", "--json", "latest").Out, OpsJson.Default.ListResticSnapshot);
        return list is [var s, ..] ? s : throw new InvalidOperationException("スナップショットが無い");
    }

    // 読み書きできない形で戻ったもの(0500 のディレクトリなどは消せない)を直す。chmod -R u+rwX を自分で(ディレクトリは中を読む前に)
    static void Own(string p)
    {
        FileSystemInfo st = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p);
        if (st.LinkTarget is not null) return;
        var dir = st is DirectoryInfo;
        if (!OperatingSystem.IsWindows()) st.UnixFileMode |= dir ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (dir) foreach (var n in Directory.EnumerateFileSystemEntries(p)) Own(n);
    }

    static void Rm(string p)
    {
        if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
        else if (File.Exists(p)) File.Delete(p);
    }

    Walked Restore(string repo, ResticSnapshot s)
    {
        Rm(T);
        Restic(repo, "restore", s.ShortId, "--target", T);
        Own(T);
        return Walk(T);
    }

    string CheckPvc(string ns, string pvc)
    {
        var repo = $"volsync/{ns}/{pvc}";
        var s = LatestOf(repo);
        var day = Js.Head(s.Time, 10);
        if (checkOnly.Contains($"{ns}/{pvc}"))
        {
            Restic(repo, "check", "--read-data-subset=1%");
            return $"{day}: check 1% ok(取り出さない)";
        }
        try
        {
            var got = Restore(repo, s);
            if (got.Files == 0) throw new InvalidOperationException("取り出したファイルが 0");
            var output = new List<string> { $"{got.Files} ファイル {Size(got.Bytes)}" };
            var dbs = got.Sqlite.Where(IsSqlite).ToList();
            foreach (var f in dbs)
            {
                try
                {
                    Sqlite(f);
                }
                catch (InvalidOperationException e)
                {
                    throw new InvalidOperationException($"{f[T.Length..]}: {e.Message}");
                }
            }
            if (dbs.Count > 0) output.Add($"SQLite {dbs.Count} 本 ok");
            // 名前に postgres が付く PVC はデータがあるはず。無ければ取り違えか空
            if (pvc.Contains("postgres", StringComparison.Ordinal) && got.Pg.Count == 0) throw new InvalidOperationException("PG_VERSION が見つからない");
            output.AddRange(got.Pg.Select(Postgres));
            return $"{day}: {string.Join(", ", output)}";
        }
        finally
        {
            Rm(T);
        }
    }

    // etcd-snapshot.yaml のリポジトリ。中身は bbolt なので頭(16 バイト目からの magic 0xED0CDAED)を見る
    string CheckEtcd()
    {
        var s = LatestOf("etcd");
        try
        {
            Restore("etcd", s);
            var f = Directory.EnumerateFileSystemEntries(T, "*", SearchOption.AllDirectories).FirstOrDefault(p => p.EndsWith("etcd.snapshot", StringComparison.Ordinal))
                ?? throw new InvalidOperationException("etcd.snapshot が無い");
            var n = new FileInfo(f).Length;
            var h = Head(f, 20);
            if (h.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(16)) != 0xed0cdaed) throw new InvalidOperationException("bbolt の頭ではない");
            return $"{Js.Head(s.Time, 10)}: etcd.snapshot {Size(n)}";
        }
        finally
        {
            Rm(T);
        }
    }

    public async Task<string> BuildAsync(CancellationToken ct = default)
    {
        var lines = new List<string>();
        var bad = 0;
        void One(string key, Func<string> fn)
        {
            try
            {
                lines.Add($"- ✅ {key} ({fn()})");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                bad++;
                lines.Add($"- ❌ {key}: {e.Message}");
            }
            Console.WriteLine(lines[^1]);
            // 索引のキャッシュはリポジトリごとに溜まるので、1 つ見るたびに消す
            Rm(Path.Join(work, ".cache"));
        }
        try
        {
            Directory.CreateDirectory(work);
            JsonArray items;
            try
            {
                items = await kube.ListAsync("/apis/volsync.backube/v1alpha1/replicationsources", ct);
            }
            catch (KubeException e)
            {
                throw new InvalidOperationException($"replicationsources: {e.Status} {Js.Head(e.Body, 200)}");
            }
            // リポジトリの場所は 各アプリの secrets.sops.yaml の volsync-<pvc> と同じ組み方(PVC の名前で切る)
            var sources = items.Where(o => Js.Truthy(o?["spec"]?["sourcePVC"]) && Js.Truthy(o?["spec"]?["restic"])).ToList();
            string KeyOf(JsonNode? o) => $"{Js.Str(o?["metadata"]?["namespace"])}/{Js.Str(o?["spec"]?["sourcePVC"])}";
            foreach (var o in sources)
            {
                var v = o?["metadata"]?["annotations"]?[CheckOnlyAnnotation];
                if (v is not null && Js.Str(v) == "check-only") checkOnly.Add(KeyOf(o));
                // 綴りを間違えると黙って丸ごと取り出しにいくので、知らない値は失敗に数える(取り出しはふつうにする)
                else if (v is not null)
                {
                    bad++;
                    lines.Add($"- ❌ {KeyOf(o)}: {CheckOnlyAnnotation} の値 \"{Js.Str(v)}\" を知らない(使えるのは check-only だけ)");
                }
            }
            var pvcs = sources.Select(KeyOf).Distinct().Order(StringComparer.Ordinal).ToList();
            if (pvcs.Count == 0)
            {
                bad++;
                lines.Add("- ❌ ReplicationSource が 1 つも無い");
            }
            foreach (var key in pvcs)
            {
                var (ns, pvc) = (key.Split('/')[0], key.Split('/')[1]);
                One(key, () => CheckPvc(ns, pvc));
            }
            One("etcd", CheckEtcd);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            bad++;
            lines.Add($"- ❌ 途中で止まった: {e.Message}");
        }
        return $"[backup] 復元チェック {(bad > 0 ? $"FAILED ❌ ({bad} 件)" : $"OK ✅ ({lines.Count} 件すべて戻せる)")}\n{string.Join("\n", lines)}";
    }
}

sealed record ResticSnapshot(
    [property: System.Text.Json.Serialization.JsonPropertyName("short_id")] string ShortId,
    string Time);
