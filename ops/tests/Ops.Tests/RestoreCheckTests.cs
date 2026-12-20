using System.Globalization;
using System.Net;

namespace Ops.Tests;

[TestClass]
public sealed class RestoreCheckTests
{
    public TestContext TestContext { get; set; } = null!;

    public static IEnumerable<object[]> Cases => Golden.Cases("restore-check");

    /// <summary>
    /// 移す前の restore-check.js を Bun で動かした本文 (Golden/restore-check/&lt;case&gt;/expected.txt) と同じになる。
    /// restic は ../golden-gen/fake-restic.sh (JS のときと同じもの) が repos/ から答える。
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Cases))]
    [OSCondition(OperatingSystems.Linux)]
    public async Task SameAsJs(string name)
    {
        var dir = Path.Join(Golden.Dir("restore-check"), name);
        var http = new FakeHttp
        {
            Respond = (_, _) => FakeHttp.Json(File.ReadAllText($"{dir}/replicationsources.json"),
                File.Exists($"{dir}/replicationsources.status") ? (HttpStatusCode)int.Parse(File.ReadAllText($"{dir}/replicationsources.status"), CultureInfo.InvariantCulture) : HttpStatusCode.OK),
        };
        var work = Directory.CreateTempSubdirectory("ops-restore-check-").FullName;
        try
        {
            var restic = Path.Join(work, "restic");
            File.Copy(Path.Join(Golden.Dir(""), "fake-restic.sh"), restic);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(restic, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var env = new Dictionary<string, string?>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
                ["ENDPOINT"] = "https://0123abcd.r2.cloudflarestorage.com",
                ["BUCKET"] = "bucket",
                ["FAKE_RESTIC_DIR"] = Path.Join(dir, "repos"),
            };
            var text = await new RestoreCheck(Golden.Kube(http), Path.Join(work, "w"), restic, env, TimeSpan.FromMinutes(1)).BuildAsync(TestContext.CancellationToken);
            Assert.AreEqual(File.ReadAllText($"{dir}/expected.txt"), text);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(0L, "0.0 KiB")]
    [DataRow(1048575L, "1024.0 KiB")]
    [DataRow(1048576L, "1.0 MiB")]
    [DataRow(21474836480L, "20.00 GiB")]
    public void Size(long b, string want) => Assert.AreEqual(want, RestoreCheck.Size(b));
}
