namespace Ops;

/// <summary>
/// `ops trivy` の動いているイメージの issue から外すもの。上流待ちで外す。第三者のイメージは、一番新しい版かどうかを
/// Trivy.NewerTag が見て自動で外すので、ここには比べられないもの(自前のイメージと、タグにコミットの入ったもの)だけを書く。
/// Image はタグ抜き(issue の表のイメージ名)。Tags を書くとそのタグのときだけ外す
/// </summary>
static class ImageIgnore
{
    public sealed record Entry(string Image, string[] Ids, string Why, string[]? Tags = null);

    public static readonly Entry[] List =
    [
        // Ubuntu の shadow(login・passwd)は 1:4.13+dfsg1-4ubuntu3.4 で直っている。envoy のイメージは cilium の版が決めるので、
        // cilium の次の版で envoy のタグが替わると外れる(cilium v1.20.6 は最新)
        new("quay.io/cilium/cilium-envoy", ["CVE-2026-150246"],
            "shadow(Ubuntu 24.04)。版は cilium v1.20.6 が決める(cilium は最新)",
            ["v1.39.6-1797429936-be3ad306cce229ce1db92133f22896ce20ebaae8"]),
    ];
}
