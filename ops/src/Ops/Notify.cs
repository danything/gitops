using System.Text.Json.Nodes;

namespace Ops;

/// <summary>
/// `ops notify`: バックアップの状態を日次で通知の部屋に 1 行流す (deploy/backup/notify.yaml)。
///
/// **見るのは Kubernetes の状態。** restic の中身は数えない(リポジトリが PVC ごとに分かれていて、
/// 全部を開くと鍵の束と時間が要る)。中身が戻せるかは月 1 回の restore-check が見る。
///
/// 見張りは重ねてある(どれか 1 つでは穴が残る):
///   - ReplicationSource の lastSyncTime が 26 時間以内か。VolSync は成功したときしかこれを進めない
///     (毎日でないものは注釈 backup.doany.io/max-age-hours の時間で見る。録画は週 1 回)
///   - latestMoverStatus.result が Successful か。最後の回だけ失敗して、前の成功が 26 時間以内に残っている日を拾う
///   - lastSyncTime が無い(一度も取れていない)。足したのに Secret や注釈が足りないと、ここで止まる
///   - spec.trigger.manual が残っていないか。残ると schedule が効かず、手で取った回を最後に止まる
///     (Argo CD は ServerSideApply で、自分が書いていない manual を消さない。recovery/backup-all.sh の前の形の後に 1 日止まった)
///   - etcd-snapshot の CronJob の最後の成功が 26 時間以内か(PVC ではないので ReplicationSource が無い)
///   - backup の namespace の CronJob が最後まで走ったか(restore-check は OOMKilled や期限切れでは投稿まで届かない)
/// 残る穴: ReplicationSource を書き忘れた PVC は見えない(PVC を足すときは deploy/backup/README.md の「足す」を見る)。
/// </summary>
sealed class Notify(Kube kube, TimeProvider time)
{
    const int WindowH = 26;
    const string MaxAge = "backup.doany.io/max-age-hours";

    /// <summary>投稿する本文。</summary>
    public async Task<string> BuildAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        double Hours(string? t) => Js.Date(t) is { } d ? (now - d).TotalHours : double.NaN;
        async Task<JsonArray> List(string path)
        {
            try
            {
                return await kube.ListAsync(path, ct);
            }
            catch (KubeException e)
            {
                throw new InvalidOperationException($"{path}: {e.Status} {Js.Head(e.Body, 200)}");
            }
        }

        var lines = new List<string>();
        var total = 0;
        var paused = new List<string>();
        try
        {
            var sources = await List("/apis/volsync.backube/v1alpha1/replicationsources");
            total = sources.Count;
            List<string> never = [], failed = [], manual = [];
            List<(string Key, double H)> stale = [];
            foreach (var o in sources)
            {
                var key = $"{Js.Str(o?["metadata"]?["namespace"])}/{Js.Str(o?["metadata"]?["name"])}";
                // 止めてあるもの(spec.paused)は鳴らさずに数だけ言う。寝かせている間ずっと鳴るため
                if (Js.Truthy(o?["spec"]?["paused"]))
                {
                    paused.Add(key);
                    continue;
                }
                var m = o?["spec"]?["trigger"]?["manual"];
                if (Js.Truthy(m)) manual.Add($"{key} ({Js.Str(m)})");
                var s = o?["status"];
                var last = s?["lastSyncTime"];
                if (!Js.Truthy(last)) never.Add(key);
                else
                {
                    var max = Js.Number(Js.Str(o?["metadata"]?["annotations"]?[MaxAge]));
                    if (Hours(Js.Str(last)) > (max is 0 or double.NaN ? WindowH : max)) stale.Add((key, Hours(Js.Str(last))));
                }
                var mover = s?["latestMoverStatus"];
                if (Js.Truthy(mover) && Js.Str(mover?["result"]) != "Successful")
                {
                    var logs = (Js.Str(mover?["logs"]) ?? "").Trim().Split('\n')[^1];
                    var why = Js.Head(Js.Scrub(logs), 120);
                    failed.Add($"{key}: {Js.Str(mover?["result"]) ?? "?"}{(why.Length > 0 ? $" {why}" : "")}");
                }
            }
            if (sources.Count == 0) lines.Add("**ReplicationSource が 1 つも無い**");
            if (manual.Count > 0)
            {
                lines.Add($"**{manual.Count} 件に trigger.manual が残っていて、schedule が効かない**(kubectl patch で /spec/trigger/manual を消す)");
                lines.AddRange(manual.Take(10).Select(k => $"- {k}"));
                if (manual.Count > 10) lines.Add($"- ほか {manual.Count - 10} 件");
            }
            if (never.Count > 0)
            {
                lines.Add("**一度も取れていない ReplicationSource**");
                lines.AddRange(never.Select(k => $"- {k}"));
            }
            if (stale.Count > 0)
            {
                lines.Add($"**{stale.Count} 件が {WindowH} 時間 (注釈があればその時間) 以上取れていない**");
                lines.AddRange(stale.OrderByDescending(x => x.H).Take(15).Select(x => $"- {x.Key} ({Js.Fixed(x.H, 0)} 時間前)"));
                if (stale.Count > 15) lines.Add($"- ほか {stale.Count - 15} 件");
            }
            if (failed.Count > 0)
            {
                lines.Add("**最後の回が失敗した ReplicationSource**");
                lines.AddRange(failed.Take(10).Select(f => $"- {f}"));
            }

            var cronjobs = await List("/apis/batch/v1/namespaces/backup/cronjobs");
            var etcd = cronjobs.FirstOrDefault(c => Js.Str(c?["metadata"]?["name"]) == "etcd-snapshot");
            var etcdLast = Js.Str(etcd?["status"]?["lastSuccessfulTime"]);
            var etcdOk = !string.IsNullOrEmpty(etcdLast) && Hours(etcdLast) <= WindowH;
            if (etcd is null) lines.Add("**CronJob etcd-snapshot が無い**");
            else if (!etcdOk)
                lines.Add($"**etcd-snapshot が {WindowH} 時間以上成功していない** (最後の成功: {(string.IsNullOrEmpty(etcdLast) ? "無し" : $"{Js.Fixed(Hours(etcdLast), 0)} 時間前")})");
            // 最後に予定された回より最後に成功した回が古ければ拾う。走っている最中(自分も)は見ない。
            // etcd-snapshot は上で言ったらここでは重ねない
            var unfinished = cronjobs
                .Where(c => !(Js.Str(c?["metadata"]?["name"]) == "etcd-snapshot" && !etcdOk))
                .Where(c =>
                {
                    var s = c?["status"];
                    var sched = Js.Str(s?["lastScheduleTime"]);
                    var ok = Js.Str(s?["lastSuccessfulTime"]);
                    return !string.IsNullOrEmpty(sched) && (s?["active"] as JsonArray ?? []).Count == 0
                        && !(!string.IsNullOrEmpty(ok) && Js.Date(ok) >= Js.Date(sched));
                })
                .Select(c => $"{Js.Str(c?["metadata"]?["name"])} ({Js.Str(c?["status"]?["lastScheduleTime"])} の回)")
                .ToList();
            if (unfinished.Count > 0)
            {
                lines.Add("**最後の回が成功していない CronJob**");
                lines.AddRange(unfinished.Select(u => $"- {u}"));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lines.Add($"**途中で止まった**: {Js.Scrub(e.Message)}");
        }

        var pausedNote = paused.Count > 0 ? $"。止めてある: {string.Join(", ", paused)}" : "";
        return lines.Count > 0
            ? $"[backup] FAILED ❌\n{string.Join("\n", lines)}"
            : $"[backup] OK ✅ ({total - paused.Count} 本と etcd すべて {WindowH} 時間 (注釈があればその時間) 以内{pausedNote})";
    }

    /// <summary>
    /// FAILED でも 0。「投稿できた」がこの Job の成功。非ゼロにすると backoffLimit ぶん同じ警告を投稿し、
    /// CronJob が Degraded になって ArgoCD が deploy/ の同期を retry に入れて止まる。
    /// </summary>
    public static async Task<int> RunAsync()
    {
        var text = await new Notify(Kube.InCluster(), TimeProvider.System).BuildAsync();
        Console.WriteLine(text);
        using var http = new HttpClient();
        using var r = await Webhook.PostAsync(http, Webhook.InCluster(Env.Required("WEBHOOK")), text);
        if (r.IsSuccessStatusCode) return 0;
        await Console.Error.WriteLineAsync($"Matrix への投稿に失敗: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return 1;
    }
}
