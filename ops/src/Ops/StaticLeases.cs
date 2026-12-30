using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ops;

/// <summary>
/// `ops static-leases`: DHCP の固定の割り当て(予約)を、起動のたびに AdGuard のリースの DB(leases.json)へ書く
/// (deploy/adguardhome/deployment.yaml の AdGuard の initContainer)。
///
/// 割り当ての正本は Secret の `leases`(1 行に「MAC IP 名前」)。AdGuard は固定の割り当てを leases.json に持つ:
///   - leases.json は {"version":1,"leases":[{"expires":…,"ip":…,"hostname":…,"mac":…,"static":…},…]}
///     (internal/dhcpd/db.go の json.Marshal。dataVersion 1)
///   - 前の固定の割り当てを全部外して Secret のものを入れ直す(Secret から消した行は消える)。動的なリースは残す(バイトはそのまま)が、
///     固定にした MAC の動的なリースは外す(同じ MAC が 2 つあると読み込みで弾かれる)
///   - 形が違ったら(AdGuard の版上げで変わったら)何もしない。前に書いた固定の割り当ては leases.json に残っている
/// </summary>
sealed partial class StaticLeases(string db, string src, TextWriter err)
{
    public static int Run() =>
        new StaticLeases("/opt/adguardhome/work/data/leases.json", "/static-leases/leases", Console.Error).Write();

    [GeneratedRegex("^[0-9a-f]{2}(:[0-9a-f]{2}){5}$")]
    private static partial Regex Mac();

    // 固定の範囲 .2〜.99 だけ(.4 はノードで Talos に静的なので除く。読めない IP が 1 つでもあると AdGuard が leases.json ごと読めなくなる)
    [GeneratedRegex(@"^10\.0\.0\.([23]|[5-9]|[1-9][0-9])$")]
    private static partial Regex Ip();

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex Name();

    [GeneratedRegex("[ \t]+")]
    private static partial Regex Blanks();

    /// <summary>前の DB の動的なリース (元のバイトのまま)。形が違えば null。</summary>
    static List<(string Raw, string? Mac)>? Dynamic(string old)
    {
        if (old.Trim().Length == 0) return [];
        try
        {
            using var doc = JsonDocument.Parse(old);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                || !root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || v.GetRawText() != "1"
                || !root.TryGetProperty("leases", out var leases)) return null;
            if (leases.ValueKind == JsonValueKind.Null) return [];
            if (leases.ValueKind != JsonValueKind.Array || leases.EnumerateArray().Any(l => l.ValueKind != JsonValueKind.Object)) return null;
            return [.. leases.EnumerateArray()
                .Where(l => !(l.TryGetProperty("static", out var s) && s.ValueKind == JsonValueKind.True))
                .Select(l => (l.GetRawText(), l.TryGetProperty("mac", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null))];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public int Write()
    {
        if (!File.Exists(src) || new FileInfo(src).Length == 0)
        {
            err.WriteLine($"static-leases: {src} が無いので何もしない");
            return 0;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        var old = File.Exists(db) ? File.ReadAllText(db) : "";
        var dyn = Dynamic(old);
        if (dyn is null)
        {
            err.WriteLine("static-leases: leases.json の形が想定と違うので書かない(AdGuard の版で変わったか)");
            return 0;
        }
        var statics = new List<(string Ip, string Name, string Mac)>();
        // CR は落とす(Windows で sops edit すると CRLF になり、名前の末尾に付いて全部の行が飛ぶ)
        foreach (var line in File.ReadAllText(src).Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var f = Blanks().Split(line.Trim(' ', '\t'));
            var mac = f[0];
            if (mac.Length == 0 || mac.StartsWith('#')) continue;
            var ip = f.Length > 1 ? f[1] : "";
            var name = f.Length > 2 ? f[2] : "";
            mac = new string([.. mac.Select(c => c switch { >= 'A' and <= 'F' => char.ToLowerInvariant(c), '-' => ':', _ => c })]);
            if (!Mac().IsMatch(mac))
            {
                err.WriteLine($"static-leases: MAC の形が違う行を飛ばす({ip})");
                continue;
            }
            if (!Ip().IsMatch(ip))
            {
                err.WriteLine($"static-leases: IP は 10.0.0.2〜99 だけ(.4 はノードなので除く。{ip})");
                continue;
            }
            if (!Name().IsMatch(name))
            {
                err.WriteLine($"static-leases: 名前は英小文字・数字・- だけ({ip})");
                continue;
            }
            statics.Add((ip, name, mac));
        }

        var macs = statics.Select(s => s.Mac).ToHashSet();
        using var ms = new MemoryStream();
        ms.Write("{\"version\":1,\"leases\":["u8);
        var first = true;
        void Sep()
        {
            if (!first) ms.WriteByte((byte)',');
            first = false;
        }
        foreach (var (raw, mac) in dyn.Where(d => d.Mac is null || !macs.Contains(d.Mac)))
        {
            Sep();
            ms.Write(Encoding.UTF8.GetBytes(raw));
        }
        foreach (var s in statics)
        {
            Sep();
            using var w = new Utf8JsonWriter(ms);
            w.WriteStartObject();
            w.WriteString("expires", "");
            w.WriteString("ip", s.Ip);
            w.WriteString("hostname", s.Name);
            w.WriteString("mac", s.Mac);
            w.WriteBoolean("static", true);
            w.WriteEndObject();
        }
        ms.Write("]}"u8);
        // AdGuard は leases.json を 0600 で持つ (違うと起動のたびに permcheck が警告する)。作るときにだけ効くので、前の tmp は消してから作る
        var tmp = $"{db}.tmp";
        File.Delete(tmp);
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(tmp, opts)) fs.Write(ms.ToArray());
        File.Move(tmp, db, overwrite: true);
        err.WriteLine($"static-leases: 固定の割り当てを書いた({statics.Count} 件)");
        return 0;
    }
}
