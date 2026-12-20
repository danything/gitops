namespace Ops.Tests;

[TestClass]
public sealed class StaticLeasesTests
{
    public static IEnumerable<object[]> Cases => Golden.Cases("static-leases");

    /// <summary>
    /// 移す前の static-leases.sh を busybox で動かしたとき (Golden/static-leases/&lt;case&gt;、../golden-gen/gen-static-leases.sh) と、
    /// 書いた leases.json (動的なリースはバイトのまま) と標準エラーが同じになる。
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void SameAsShell(string name)
    {
        var dir = Path.Join(Golden.Dir("static-leases"), name);
        var tmp = Directory.CreateTempSubdirectory("ops-static-leases-").FullName;
        try
        {
            var src = Path.Join(tmp, "leases");
            var db = Path.Join(tmp, "work", "data", "leases.json");
            if (File.Exists($"{dir}/leases")) File.Copy($"{dir}/leases", src);
            if (File.Exists($"{dir}/leases.json"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(db)!);
                File.Copy($"{dir}/leases.json", db);
            }
            var err = new StringWriter { NewLine = "\n" };
            Assert.AreEqual(0, new StaticLeases(db, src, err).Write());
            Assert.AreEqual(File.ReadAllText($"{dir}/expected-stderr.txt").Replace("/static-leases/leases", src, StringComparison.Ordinal), err.ToString());
            if (File.Exists($"{dir}/expected-leases.json"))
            {
                Assert.AreSequenceEqual(File.ReadAllBytes($"{dir}/expected-leases.json"), File.ReadAllBytes(db));
                // 書いたときは AdGuard の permcheck が求める 0600 (前の sh は umask のまま 0644 だった)。書かない場合は前のまま
                if (!OperatingSystem.IsWindows() && err.ToString().Contains("を書いた", StringComparison.Ordinal)) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(db));
            }
            else Assert.IsFalse(File.Exists(db));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
