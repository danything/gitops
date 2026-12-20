using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Ops.Tests;

[TestClass]
public sealed class HookJobTests
{
    public TestContext TestContext { get; set; } = null!;

    const string CronJob = """
        {"spec":{"jobTemplate":{"spec":{"completionMode":"Indexed","completions":3,"parallelism":3,"backoffLimitPerIndex":0,"backoffLimit":3,
          "activeDeadlineSeconds":3000,
          "template":{"metadata":{"labels":{"app":"renovate"}},"spec":{"containers":[
            {"name":"other"},
            {"name":"renovate","image":"r","env":[{"name":"A","value":"1"}]}]}}}}}}
        """;

    /// <summary>CronJob renovate の雛形から 1 本の Job を作り、終わったら貯まったものを次の 1 本にする (hook.mjs の createJob と順番待ち)。</summary>
    [TestMethod]
    public async Task CreatesJobFromCronJobAndRunsNextAfterFinish()
    {
        var created = new List<JsonNode>();
        var finished = false;
        var http = new FakeHttp
        {
            Respond = (req, body) =>
            {
                var path = req.RequestUri!.PathAndQuery;
                if (path.StartsWith("/apis/batch/v1/namespaces/renovate/jobs?labelSelector=renovate.doany.io%2Fhook%3Dtrue", StringComparison.Ordinal))
                    return FakeHttp.Json("""{"items":[{"metadata":{"name":"old-1","labels":{"renovate.doany.io/owner":"5ym"}},"status":{"conditions":[{"type":"Complete","status":"False"}]}}]}""");
                if (path == "/apis/batch/v1/namespaces/renovate/cronjobs/renovate") return FakeHttp.Json(CronJob);
                if (req.Method == HttpMethod.Post && path == "/apis/batch/v1/namespaces/renovate/jobs")
                {
                    lock (created) created.Add(JsonNode.Parse(body!)!);
                    return FakeHttp.Json("{\"metadata\":{\"name\":\"job-" + created.Count + "\"}}");
                }
                if (path.StartsWith("/apis/batch/v1/namespaces/renovate/jobs/", StringComparison.Ordinal))
                    return finished ? new HttpResponseMessage(HttpStatusCode.NotFound) : FakeHttp.Json("""{"status":{}}""");
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            },
        };
        var log = new StringWriter();
        var hook = new Hook(new HookOptions { DryRun = false, Debounce = TimeSpan.FromMilliseconds(50), Poll = TimeSpan.FromMilliseconds(100) },
            Golden.Kube(http), TextWriter.Synchronized(log), TimeProvider.System);
        await using var app = await hook.StartAsync("http://127.0.0.1:0", TestContext.CancellationToken);
        Assert.Contains("走っている Job: old-1", log.ToString());

        hook.Enqueue("danything", "danything/a");
        hook.Enqueue("danything", "danything/b");
        hook.Enqueue("danything", "danything/a");
        await WaitFor(() => created.Count == 1);
        // 走っている間に来たものは貯める
        hook.Enqueue("danything", "danything/c");
        await Task.Delay(300, TestContext.CancellationToken);
        Assert.HasCount(1, created);
        finished = true;
        await WaitFor(() => created.Count == 2);

        var job = created[0];
        Assert.AreEqual("renovate-hook-danything-", (string?)job["metadata"]!["generateName"]);
        Assert.AreEqual("danything/a,danything/b", (string?)job["metadata"]!["annotations"]!["renovate.doany.io/repositories"]);
        var spec = job["spec"]!.AsObject();
        Assert.IsFalse(spec.ContainsKey("completionMode") || spec.ContainsKey("completions") || spec.ContainsKey("parallelism") || spec.ContainsKey("backoffLimitPerIndex"));
        Assert.AreEqual(0, (int)spec["backoffLimit"]!);
        Assert.AreEqual(3600, (int)spec["ttlSecondsAfterFinished"]!);
        Assert.AreEqual(3000, (int)spec["activeDeadlineSeconds"]!);
        Assert.AreEqual("""{"app":"renovate","renovate.doany.io/hook":"true","renovate.doany.io/owner":"danything"}""", spec["template"]!["metadata"]!["labels"]!.ToJsonString());
        Assert.AreEqual("""[{"name":"A","value":"1"},{"name":"HOOK_OWNER","value":"danything"},{"name":"HOOK_REPOSITORIES","value":"danything/a,danything/b"}]""",
            spec["template"]!["spec"]!["containers"]![1]!["env"]!.ToJsonString());
        Assert.AreEqual("danything/c", (string?)created[1]["metadata"]!["annotations"]!["renovate.doany.io/repositories"]);
        Assert.Contains("Job job-1 が終わった", log.ToString());
        Assert.Contains("Job old-1 が終わった", log.ToString());
    }

    async Task WaitFor(Func<bool> ok)
    {
        for (var i = 0; i < 100 && !ok(); i++) await Task.Delay(50, TestContext.CancellationToken);
        Assert.IsTrue(ok());
    }
}
