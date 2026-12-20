using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ops.Tests;

[TestClass]
public sealed class GitHubAppTests
{
    /// <summary>JWT は RS256 で、iat は 60 秒前・exp は 9 分後・iss は client ID (github-app-token.mjs と同じ)。</summary>
    [TestMethod]
    public void JwtIsSignedRs256()
    {
        using var rsa = RSA.Create(2048);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var jwt = new GitHubApp(new HttpClient(), "Iv-test", rsa.ExportPkcs8PrivateKeyPem(), new FixedTime(now)).Jwt();
        var parts = jwt.Split('.');
        static byte[] B64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4));
        Assert.AreEqual("""{"alg":"RS256","typ":"JWT"}""", Encoding.UTF8.GetString(B64(parts[0])));
        using var claims = JsonDocument.Parse(B64(parts[1]));
        Assert.AreEqual(1_800_000_000 - 60, claims.RootElement.GetProperty("iat").GetInt64());
        Assert.AreEqual(1_800_000_000 + 540, claims.RootElement.GetProperty("exp").GetInt64());
        Assert.AreEqual("Iv-test", claims.RootElement.GetProperty("iss").GetString());
        Assert.IsTrue(rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), B64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
