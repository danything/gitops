// UptimeFlare (lyc8503/UptimeFlare) の設定。上流の木の uptime.config.ts をこれで置き換えてデプロイする (README.md)。
// 公開のリポジトリなので秘密は書かない。__MATRIX_HOOK__ などの目印をワークフローが Actions の secret で置き換える。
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

// 落ちてから知らせるまでの分 (Matrix とメールで同じ)
const GRACE_MINUTES = 3

// メールは Cloudflare Email Service の send_email の binding で送る (binding は deploy_override.tf)。
// 送り元の cf.doany.io と確認済みの宛先 info@ は pulumi/dns.ts
type SendEmail = {
  send(m: { from: { email: string; name: string }; to: string; subject: string; text: string }): Promise<unknown>
}
const jst = (t: number) =>
  new Date(t * 1000).toLocaleString('ja-JP', { timeZone: 'Asia/Tokyo', dateStyle: 'short', timeStyle: 'short' })
const sendMail = async (
  env: unknown,
  monitor: { id: string; name: string },
  isUp: boolean,
  timeIncidentStart: number,
  timeNow: number,
  reason: string
) => {
  // 上流の webhook と同じく、メンテナンス中の監視先は知らせない
  const now = new Date(timeNow * 1000)
  if (
    maintenances.some(
      (m) =>
        m.monitors?.includes(monitor.id) && now >= new Date(m.start) && (!m.end || now <= new Date(m.end))
    )
  )
    return
  const minutes = Math.round((timeNow - timeIncidentStart) / 60)
  await (env as { SEND_EMAIL: SendEmail }).SEND_EMAIL.send({
    from: { email: 'uptime@cf.doany.io', name: 'doany.io 監視' },
    to: 'info@doany.io',
    subject: `${isUp ? '戻った' : '落ちた'}: ${monitor.name}`,
    text: [
      `${monitor.name} が${isUp ? `戻った (${minutes} 分落ちていた)` : '落ちている'}。`,
      `落ちた時刻: ${jst(timeIncidentStart)}`,
      isUp ? `戻った時刻: ${jst(timeNow)}` : `理由: ${reason || '不明'}`,
    ].join('\n'),
  })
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
  notification: {
    webhook: [
      // Matrix の部屋 alerts (hookshot。deploy/matrix/hookshot.yaml)。家が生きているときの記録
      {
        url: 'https://m.doany.io/webhook/__MATRIX_HOOK__',
        payloadType: 'json',
        payload: { text: '$MSG' },
      },
    ],
    timeZone: 'Asia/Tokyo',
    // 1 分ごとの確認で、落ちてから 3 回続けて落ちていたら知らせる (一瞬の揺れで鳴らさない)
    gracePeriod: GRACE_MINUTES,
    skipErrorChangeNotification: true,
  },
  // メール。家が落ちても届く。上流の通知は webhook だけなので callbacks で送る。callbacks は gracePeriod を
  // 見ないので、上流が webhook に使う判定 (worker/src/index.ts) を写す
  callbacks: {
    // 落ちているあいだ毎分呼ばれる。GRACE_MINUTES ちょうどの 1 回だけ送る
    onIncident: async (env, monitor, timeIncidentStart, timeNow, reason) => {
      const down = timeNow - timeIncidentStart
      if (down >= GRACE_MINUTES * 60 - 30 && down < GRACE_MINUTES * 60 + 30)
        await sendMail(env, monitor, false, timeIncidentStart, timeNow, reason)
    },
    // 戻ったときは、落ちたメールを送ったもの (GRACE_MINUTES より長く落ちていたもの) だけ
    onStatusChange: async (env, monitor, isUp, timeIncidentStart, timeNow, reason) => {
      if (isUp && timeNow - timeIncidentStart >= (GRACE_MINUTES + 1) * 60 - 30)
        await sendMail(env, monitor, true, timeIncidentStart, timeNow, reason)
    },
  },
}

const maintenances: MaintenanceConfig[] = []

// Don't edit this line
export { maintenances, pageConfig, workerConfig }
