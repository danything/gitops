// UptimeFlare の worker の入口 (上流の worker/src/index.ts を包む)。ワークフローが上流の木の worker/src/doany/index.ts に置いて
// こちらをビルドする (README.md)。上流の scheduled (cron の 1 回) が終わってから、その回に callbacks (uptime.config.ts) が
// 集めたものを 1 通にまとめて知らせる。上流には回の終わりの hook が無く、callbacks は監視先ごとに順に await されるので、
// callbacks の中ではまとめられない。handler の中で await して送り切る (handler が終わると保留の Promise は捨てられる)
import Worker, { type Env, RemoteChecker } from '../index'
import { getFromStore, setToStore } from '../store'
import { type Seen, maintenances, workerConfig } from '../../../uptime.config'

export { RemoteChecker }

// 落ちてから知らせるまで (1 分ごとの確認で 3 回続けて落ちていたら。一瞬の揺れで鳴らさない)
const GRACE = 3 * 60
// 家が丸ごと落ちたあと、戻ったものを溜めて待つ長さ。全部戻ればその回に送る (Pod が順に戻るたびに鳴らさない)
const HOLD = 10 * 60
// Matrix の部屋 alerts (hookshot。deploy/matrix/hookshot.yaml)。家が生きているときの記録。目印はワークフローが埋める
const MATRIX_HOOK = 'https://m.doany.io/webhook/__MATRIX_HOOK__'
// 状態は上流と同じ D1 の表に別の鍵で置く。家が落ちたと知らせてから戻ったと知らせるまでだけ使う
const STATE_KEY = 'doany-notify'
type State = { home?: { at: number; back: Seen[] } }

// メールは Cloudflare Email Service の send_email の binding (deploy_override.tf)。送り元の cf.doany.io と
// 確認済みの宛先 info@ は pulumi/dns.ts
type SendEmail = {
  send(m: { from: { email: string; name: string }; to: string; subject: string; text: string }): Promise<unknown>
}
type MailEnv = Env & { SEND_EMAIL: SendEmail }

export default {
  async scheduled(event: ScheduledEvent, env: MailEnv, ctx: ExecutionContext): Promise<void> {
    const seen: Seen[] = []
    try {
      // callbacks には上流が受けた env がそのまま渡るので、集める先を足して渡す
      await Worker.scheduled(event, Object.create(env, { seen: { value: seen } }), ctx)
    } finally {
      // 知らせの失敗で上流の例外を隠さない
      if (seen.length) await notify(env, seen).catch((e) => console.log('知らせられなかった', e))
    }
  },
}

const jst = (t: number) =>
  new Date(t * 1000).toLocaleString('ja-JP', { timeZone: 'Asia/Tokyo', dateStyle: 'short', timeStyle: 'short' })
const name = (s: Seen) => workerConfig.monitors.find((m) => m.id === s.id)?.name ?? s.id
const minutes = (s: Seen) => Math.round((s.now - s.start) / 60)
const downLine = (s: Seen) => `- ${name(s)}: ${s.reason || '理由不明'} (${jst(s.start)} から)`
const backLine = (s: Seen) => `- ${name(s)}: ${minutes(s)} 分落ちていた`
// 件名。1 件なら名前、2 件からは件数
const title = (verb: string, l: Seen[]) => `${verb}: ${l.length === 1 ? name(l[0]) : `${l.length} 件`}`

// 1 回の cron の分を知らせる。seen はその回に落ちていた全部 (onIncident) と戻ったもの (onStatusChange)
async function notify(env: MailEnv, seen: Seen[]) {
  const now = seen[0].now
  // 上流の webhook と同じく、メンテナンス中の監視先は知らせない
  const quiet = (s: Seen) =>
    maintenances.some(
      (m) =>
        m.monitors?.includes(s.id) &&
        now * 1000 >= new Date(m.start).getTime() &&
        (!m.end || now * 1000 <= new Date(m.end).getTime())
    )
  const down = seen.filter((s) => !s.up)
  // ちょうど GRACE に達したもの (上流の webhook の判定と同じく ±30 秒のずれを許す) と、落ちたと知らせたあと戻ったもの
  const fresh = down.filter((s) => now - s.start >= GRACE - 30 && now - s.start < GRACE + 30 && !quiet(s))
  const back = seen.filter((s) => s.up && now - s.start >= GRACE + 60 - 30 && !quiet(s))

  // 読めなければ家の状態を忘れて続ける (「落ちた: 家」が 2 度出ても、知らせが止まるよりよい)
  const state: State = await getFromStore(env, STATE_KEY)
    .then((v) => JSON.parse(v ?? '{}'))
    .catch((e) => (console.log('まとめの状態を読めなかった', e), {}))
  const before = JSON.stringify(state)
  const out: { subject: string; text: string }[] = []

  if (state.home) {
    // 家が落ちたと知らせ済み。戻ったものは (3 分に達する前に戻ったものも) 溜め、全部戻るか HOLD が過ぎたら 1 通。
    // 家が落ちた知らせより後に始まったものは別の出来事なので、ふつうに知らせる
    const home = state.home
    const later = fresh.filter((s) => s.start > home.at)
    if (later.length) out.push({ subject: title('落ちた', later), text: later.map(downLine).join('\n') })
    home.back.push(...seen.filter((s) => s.up && !quiet(s)))
    if (home.back.length && (!down.length || now - home.back[0].now >= HOLD)) {
      const still = down.filter((s) => !quiet(s))
      out.push({
        subject: `戻った: 家 (${home.back.length}/${workerConfig.monitors.length} 件)`,
        text: [
          `家の監視先が戻った (落ちた知らせ: ${jst(home.at)})。`,
          ...home.back.map(backLine),
          ...(still.length ? ['', `まだ落ちている (${still.length} 件。戻ったら別に知らせる):`, ...still.map(downLine)] : []),
        ].join('\n'),
      })
      delete state.home
    } else if (!down.length) delete state.home // 戻ったものが全部メンテナンス中だった
  } else if (fresh.length && down.length === workerConfig.monitors.length) {
    // 監視先は全部家にある (README.md)。全部落ちていたら家 (サーバーか回線) が落ちたと見て 1 通
    const reasons = new Map<string, number>()
    for (const s of down) reasons.set(s.reason || '理由不明', (reasons.get(s.reason || '理由不明') ?? 0) + 1)
    out.push({
      subject: `落ちた: 家 (監視先 ${down.length} 件すべて)`,
      text: [
        `監視先が全部落ちている。家のサーバーか回線が落ちたと見られる。`,
        `最初に落ちた時刻: ${jst(Math.min(...down.map((s) => s.start)))}`,
        '',
        ...[...reasons].map(([r, n]) => `- ${r} (${n} 件)`),
      ].join('\n'),
    })
    state.home = { at: now, back: [] }
  } else {
    if (fresh.length) out.push({ subject: title('落ちた', fresh), text: fresh.map(downLine).join('\n') })
    if (back.length) out.push({ subject: title('戻った', back), text: back.map(backLine).join('\n') })
  }

  // 送りの失敗で状態の保存を止めない (止めると家の知らせが残り続ける)
  for (const m of out) {
    await env.SEND_EMAIL.send({
      from: { email: 'uptime@cf.doany.io', name: 'doany.io 監視' },
      to: 'info@doany.io',
      ...m,
    }).catch((e) => console.log('メールを送れなかった', e))
    await fetch(MATRIX_HOOK, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ text: `${m.subject}\n${m.text}` }),
      signal: AbortSignal.timeout(5000),
    })
      .then((r) => r.ok || console.log('Matrix に送れなかった', r.status))
      .catch((e) => console.log('Matrix に送れなかった', e))
  }
  if (JSON.stringify(state) !== before) await setToStore(env, STATE_KEY, JSON.stringify(state))
}
