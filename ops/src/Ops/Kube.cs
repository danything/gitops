using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Ops;

/// <summary>
/// Kubernetes の API を ServiceAccount のトークンで直接叩く (KubernetesClient を使わない理由は ops/README.md)。
/// 中身は形の決まらない k8s のオブジェクトなので JsonNode で扱う。
/// </summary>
sealed class Kube(HttpClient http, Func<string> token)
{
    public const string Api = "https://kubernetes.default.svc";
    const string Sa = "/var/run/secrets/kubernetes.io/serviceaccount";

    /// <summary>Pod の中から。API サーバの証明書は ServiceAccount の CA だけで確かめる。トークンは回るので毎回読む。</summary>
    public static Kube InCluster()
    {
        var ca = X509CertificateLoader.LoadCertificate(PemCert(File.ReadAllText($"{Sa}/ca.crt")));
        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    var c = cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(ca);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build(c) && c.MatchesHostname("kubernetes.default.svc");
                },
            },
        };
        return new Kube(new HttpClient(handler) { BaseAddress = new Uri(Api) }, () => File.ReadAllText($"{Sa}/token").Trim());
    }

    static byte[] PemCert(string pem)
    {
        var f = System.Security.Cryptography.PemEncoding.Find(pem);
        return Convert.FromBase64String(pem[f.Base64Data]);
    }

    /// <summary>失敗 (404 も) は <see cref="KubeException"/>。</summary>
    public async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new KubeException((int)res.StatusCode, text);
        return JsonNode.Parse(text) ?? throw new InvalidOperationException();
    }

    /// <summary>一覧の items (無ければ空)。</summary>
    public async Task<JsonArray> ListAsync(string path, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, path, null, ct))["items"] as JsonArray ?? [];
}

/// <summary>API が 2xx 以外を返した。本文は呼んだ側が切って理由に使う。</summary>
sealed class KubeException(int status, string body) : Exception($"{status} {body}")
{
    public int Status { get; } = status;
    public string Body { get; } = body;
}
