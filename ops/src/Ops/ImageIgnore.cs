namespace Ops;

/// <summary>
/// `ops trivy` の動いているイメージの issue から外すもの。上流待ちで外す。第三者のイメージは、一番新しい版かどうかを
/// Trivy.NewerTag が見て自動で外すので、ここには比べられないもの(自前のイメージと、タグにコミットの入ったもの)だけを書く。
/// Image はタグ抜き(issue の表のイメージ名)。Tags を書くとそのタグのときだけ外す
/// </summary>
static class ImageIgnore
{
    const string Glibc = "CVE-2026-136270";

    public sealed record Entry(string Image, string[] Ids, string Why, string[]? Tags = null);

    public static readonly Entry[] List =
    [
        new("ghcr.io/danything/blog", ["CVE-2026-116591"],
            "中の Caddy v2.11.9 の klauspost/compress 1.20.1。上流の master で直った(caddyserver/caddy#8368)。次のリリースで Renovate が digest を上げる"),
        new("quay.io/cilium/cilium-envoy", [Glibc],
            "glibc(Ubuntu 24.04)。版は cilium v1.20.5 が決める(cilium は最新)",
            ["v1.39.6-1794557904-dee711ff0e84b106edd0abcdd71961af1b870359"]),
    ];
}
