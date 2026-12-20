using Ops;

// 運用の道具。gitops のマニフェストから サブコマンドで呼ぶ (ops/README.md)
return args.FirstOrDefault() switch
{
    "notify" => await Notify.RunAsync(),
    "restore-check" => await RestoreCheck.RunAsync(),
    "trivy" => await Trivy.RunAsync(),
    "hook" => await Hook.RunAsync(),
    "static-leases" => StaticLeases.Run(),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("使い方: ops <notify|restore-check|trivy|hook|static-leases>");
    return 2;
}

namespace Ops
{
    static class Env
    {
        public static string Required(string name) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"環境変数 {name} が無い");

        public static string? Optional(string name) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    }
}
