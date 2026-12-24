// UptimeFlare (lyc8503/UptimeFlare) の設定。上流の木の uptime.config.ts をこれで置き換えてデプロイする (README.md)。
// 公開のリポジトリなので秘密は書かない。__STATUS_PASSWORD__ などの目印をワークフローが Actions の secret で置き換える。
// 型は上流の木に置いたときに通る (このリポジトリの中では解決しない)。

// Don't edit this line
import { MaintenanceConfig, PageConfig, WorkerConfig } from './types/config'

const pageConfig: PageConfig = {
  title: 'doany.io status',
  links: [{ link: 'https://doany.io/', label: 'doany.io' }],
}

// HTTP の監視。Workers の fetch はリダイレクトを追うので、SSO (oauth2-proxy) の後ろは 302 を見られない。
// oauth2-proxy の前に立つもの (a・ah・hl) は oauth2-proxy の /ping を見る (バックエンドまでは見ない)
const http = (id: string, name: string, target: string, responseKeyword?: string) => ({
  id,
  name,
  method: 'GET',
  target,
  ...(responseKeyword ? { responseKeyword } : {}),
})

// 通知 (メールと Matrix) は worker.ts が cron の 1 回の分をまとめて送る。callbacks は監視先ごとに呼ばれるので、
// その回の分を集めるだけ (集める先は worker.ts が env に足す)
export type Seen = { id: string; up: boolean; start: number; now: number; reason: string }
const see = (env: unknown, s: Seen) => {
  ;(env as { seen?: Seen[] }).seen?.push(s)
}

const workerConfig: WorkerConfig = {
  passwordProtection: 'status:__STATUS_PASSWORD__',
  monitors: [
    // 公開のサイト
    http('site', 'doany.io', 'https://doany.io/healthz', 'ok'),
    http('blog', 'doany.io/blog/', 'https://doany.io/blog/'),
    http('mta-sts', 'MTA-STS', 'https://mta-sts.doany.io/.well-known/mta-sts.txt', 'STSv1'),
    // 入口と SSO
    http('a', 'auth (a)', 'https://a.doany.io/ping', 'OK'),
    http('ah', 'AdGuard Home (ah)', 'https://ah.doany.io/ping', 'OK'),
    http('hl', 'Hubble (hl)', 'https://hl.doany.io/ping', 'OK'),
    http('ps', 'Prometheus (ps)', 'https://ps.doany.io/ping', 'OK'),
    http('am', 'Alertmanager (am)', 'https://am.doany.io/ping', 'OK'),
    http('nb', 'NetBird (nb)', 'https://nb.doany.io/'),
    // gitops のアプリ
    http('ac', 'Argo CD (ac)', 'https://ac.doany.io/healthz', 'ok'),
    http('ec', 'ennichi (ec)', 'https://ec.doany.io/healthz', 'ok'),
    http('fj', 'Forgejo (fj)', 'https://fj.doany.io/api/healthz', 'pass'),
    http('m', 'Matrix (m)', 'https://m.doany.io/_matrix/client/versions', 'versions'),
    http('e', 'Element (e)', 'https://e.doany.io/'),
    http('lk', 'LiveKit (lk)', 'https://lk.doany.io/'),
    http('h', 'Headlamp (h)', 'https://h.doany.io/'),
    http('md', 'mado (md)', 'https://md.doany.io/'),
    http('rt', 'Rybbit (rt)', 'https://rt.doany.io/api/health', 'OK'),
    http('ry', 'Rallly (ry)', 'https://ry.doany.io/'),
    http('t', 'Twenty (t)', 'https://t.doany.io/healthz', '"ok"'),
    // ほかのリポジトリのアプリ (deploy/ の HTTPRoute)
    http('as', 'ashi (as)', 'https://as.doany.io/health', 'ok'),
    http('y', 'yuzuriha (y)', 'https://y.doany.io/healthz', 'ok'),
    http('dh', 'denpa-hub (dh)', 'https://dh.doany.io/healthz', 'ok'),
    http('l', 'lgtm (l)', 'https://l.doany.io/api/health', 'ok'),
    http('dp', 'denpa (dp)', 'https://dp.doany.io/api/health', '"ok":true'),
    http('s', 'sonae (s)', 'https://s.doany.io/health', 'ok'),
    http('tk', 'todoroku (tk)', 'https://tk.doany.io/api/health', '"ok":true'),
    http('ts', 'tamasagashi (ts)', 'https://ts.doany.io/api/health', 'ok'),
  ],
  callbacks: {
    // 落ちているあいだ毎分呼ばれる (その回に落ちているものが全部わかる)
    onIncident: (env, monitor, start, now, reason) => see(env, { id: monitor.id, up: false, start, now, reason }),
    onStatusChange: (env, monitor, up, start, now, reason) => {
      if (up) see(env, { id: monitor.id, up, start, now, reason })
    },
  },
}

const maintenances: MaintenanceConfig[] = []

// Don't edit this line
export { maintenances, pageConfig, workerConfig }
