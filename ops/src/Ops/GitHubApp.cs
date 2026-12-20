using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ops;

/// <summary>
/// GitHub App doa-renovate のインストールトークン (deploy/renovate/renovate.yaml の github-app-token.mjs と同じ手順)。
/// App の JWT (RS256、iss は client ID) で owner のインストールを探し、トークンと交換する。トークンは 1 時間で切れる。
/// </summary>
sealed class GitHubApp(HttpClient http, string clientId, string privateKeyPem, TimeProvider time)
{
    public const string ClientId = "Iv23liZjExRcK6lxJueN";

    internal string Jwt()
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        static string B64(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        // iat を 60 秒戻すのは GitHub の推奨(時計のずれ)。exp は 10 分が上限
        var head = B64(JsonSerializer.SerializeToUtf8Bytes(new JwtHeader("RS256", "JWT"), OpsJson.Default.JwtHeader));
        var claims = B64(JsonSerializer.SerializeToUtf8Bytes(new JwtClaims(now - 60, now + 540, clientId), OpsJson.Default.JwtClaims));
        var body = $"{head}.{claims}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        return $"{body}.{B64(rsa.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    async Task<T> Api<T>(HttpMethod method, string path, string jwt, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        using var req = new HttpRequestMessage(method, $"https://api.github.com{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.ParseAdd("gitops-ops");
        using var r = await http.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {path}: {(int)r.StatusCode} {text}");
        return JsonSerializer.Deserialize(text, type)!;
    }

    public async Task<string> TokenAsync(string owner)
    {
        var jwt = Jwt();
        var installs = await Api(HttpMethod.Get, "/app/installations?per_page=100", jwt, OpsJson.Default.ListAppInstallation);
        var inst = installs.Find(i => string.Equals(i.Account.Login, owner, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{owner} に App が入っていない(あるのは {string.Join(", ", installs.Select(i => i.Account.Login))})");
        return (await Api(HttpMethod.Post, $"/app/installations/{inst.Id}/access_tokens", jwt, OpsJson.Default.AccessToken)).Token;
    }
}

record JwtHeader(string Alg, string Typ);
record JwtClaims(long Iat, long Exp, string Iss);
record AppInstallation(long Id, AppAccount Account);
record AppAccount(string Login);
record AccessToken(string Token);

[JsonSerializable(typeof(JwtHeader))]
[JsonSerializable(typeof(JwtClaims))]
[JsonSerializable(typeof(List<AppInstallation>))]
[JsonSerializable(typeof(AccessToken))]
partial class OpsJson;
