import { api } from './api.js';
import { busy, button, el, field, timeOf } from './ui.js';

const KINDS = { Reminder: '提醒', Missed: '漏送通知', Daily: '早報', Weekly: '週報', Evening: '晚間回顧' };
const STATUSES = { Sent: 'ntfy 已接受', Pending: '等待送出', Unknown: '結果未知', Stopped: '未送出' };
const FAILURES = {
  Rejected: '驗證或授權遭拒', RateLimited: '請求過於頻繁', Connection: '連線失敗', Timeout: '逾時', Upstream: '伺服器回應錯誤', Unclear: '原因不明',
};
const OUTCOMES = { Sent: 'ntfy 已接受', NotSent: '確定未送出', Unknown: '結果未知' };
const SUMMARIES = ['Daily', 'Weekly', 'Evening'];
const SUMMARY_WINDOW = 4 * 60 * 60 * 1000; // 摘要的補送期限，與服務的 SummarySchedule.Window 相同，只用來說明原因

// 兩個時間的間隔，取最大的兩個單位以內，只供了解中斷多久。
function between(from, to) {
  const seconds = Math.round((new Date(to) - new Date(from)) / 1000);
  if (seconds < 60) return `${seconds} 秒`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes} 分鐘`;
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? `${hours} 小時 ${minutes % 60} 分鐘` : `${Math.floor(hours / 24)} 天 ${hours % 24} 小時`;
}

// 全部紀錄的現況，不受下方的查詢條件影響。
function current(stats) {
  const fact = (name, value, props) => el('div', {}, el('dt', {}, name), el('dd', props, value));
  const last = utc => utc ? timeOf(utc) : '沒有紀錄';
  return el('section', { class: 'panel pad' }, el('h2', {}, '目前狀況'),
    el('p', {}, '讀取於 ', timeOf(stats.asOfUtc), '。按「查詢」可更新。'),
    el('dl', { class: 'facts' },
      fact('待送提醒', `${stats.pendingReminders} 筆`),
      fact('連續失敗', stats.failing ? `${stats.failing} 筆已有 3 次以上未確認成功，仍待重試` : '沒有', { class: stats.failing > 0 && 'error' }),
      fact('最近一次 ntfy 接受', last(stats.lastAcceptedAtUtc)),
      fact('最近一次確定未送出', last(stats.lastFailedAtUtc)),
      fact('最近一次結果未知', last(stats.lastUnknownAtUtc)),
      fact('最早的歷程', last(stats.trackedSinceUtc))));
}

// 觀測到的中斷。沒有通知要送的期間無從得知，因此不稱為停機時間。
const outages = stats => el('section', { class: 'panel pad' }, el('h2', {}, '觀測到的中斷'),
  el('p', {}, '從首次未成功到下一次被接受，最近 10 次。'),
  stats.outages.length === 0 ? el('p', { class: 'hint' }, '沒有紀錄') : el('ol', { class: 'entries' }, stats.outages.map(item => el('li', { class: 'entry' },
    timeOf(item.firstAtUtc),
    el('span', {}, item.recoveredAtUtc ? `${between(item.firstAtUtc, item.recoveredAtUtc)}後恢復` : el('span', { class: 'error' }, '尚未觀測到恢復'),
      el('small', {}, [item.notSent && `確定未送出 ${item.notSent} 次`, item.unknown && `結果未知 ${item.unknown} 次`].filter(Boolean).join('，')),
      !item.recoveredAtUtc && el('small', {}, '最後一次未成功 ', timeOf(item.lastAtUtc)),
      !item.startKnown && el('small', {}, '更早的嘗試沒有歷程，實際起點可能更早'))))));

// 查詢範圍內各類型與狀態的筆數。
function totals(stats) {
  const count = (kind, status) => stats.counts.find(c => c.kind === kind && c.status === status)?.count ?? 0;
  const kinds = [...new Set(stats.counts.map(c => c.kind))];
  return el('table', {}, el('caption', {}, '各類型的筆數，重試不重複計算'),
    el('thead', {}, el('tr', {}, el('th', { scope: 'col' }, '類型'), Object.values(STATUSES).map(name => el('th', { scope: 'col' }, name)))),
    el('tbody', {}, kinds.map(kind => el('tr', {}, el('th', { scope: 'row' }, KINDS[kind] ?? kind),
      Object.keys(STATUSES).map(status => el('td', {}, String(count(kind, status))))))));
}

// 一筆投遞的每次嘗試，以及這筆本身是否恢復。列表載入後可能又有新的嘗試，因此有歷程時以歷程的次序為準。
function history(item, attempts) {
  const missing = attempts.length ? attempts[0].number - 1 : item.attempts;
  const failed = attempts.find(a => a.settledAtUtc && a.outcome !== 'Sent');
  const accepted = attempts.find(a => a.outcome === 'Sent');
  return [
    missing > 0 && el('p', {}, `較早的 ${missing} 次嘗試沒有歷程，無法得知何時開始失敗。`),
    item.attempts === 0 && attempts.length === 0 && el('p', {}, '還沒有嘗試過。'),
    el('ol', { class: 'attempts' }, attempts.map(a => el('li', {}, `第 ${a.number} 次　`, timeOf(a.startedAtUtc),
      // 送出前先記為結果未知，還沒有結果時不可當成結果顯示
      `　${a.settledAtUtc ? `${OUTCOMES[a.outcome]}${a.failure ? `：${FAILURES[a.failure]}` : ''}` : '尚未結算，可能正在送出，也可能已經中斷'}`))),
    failed && el('p', {}, accepted ? `${missing > 0 ? '有紀錄的' : ''}首次失敗 ${between(failed.settledAtUtc, accepted.settledAtUtc)}後，由 ntfy 接受。` : '這筆尚未觀測到恢復。'),
  ].filter(Boolean);
}

// 之後是否還會嘗試。沒有下次時間就不會再試，即使狀態仍是等待送出或結果未知，也不可說成暫停。
function nextOf(item, stats) {
  if (item.nextAttemptAtUtc) return stats.isolated || !stats.enabled ? ['已暫停重試'] : ['下次嘗試 ', timeOf(item.nextAttemptAtUtc)];
  if (item.status === 'Sent') return null;
  const expired = SUMMARIES.includes(item.kind) && ['Pending', 'Unknown'].includes(item.status) && !item.skipReason
    && new Date(stats.asOfUtc) - new Date(item.scheduledAtUtc) >= SUMMARY_WINDOW;
  return [expired ? '已過補送時間，不再嘗試' : '不再嘗試'];
}

// 一筆投遞。展開時才讀取歷程，失敗後重新展開可再試。
function row(item, stats) {
  const body = el('div', { class: 'body' });
  const facts = [
    [`嘗試 ${item.attempts} 次，重試 ${item.retries} 次${item.unsettled ? `，其中 ${item.unsettled} 次尚未結算` : ''}`],
    item.lastAttemptAtUtc && ['最後嘗試 ', timeOf(item.lastAttemptAtUtc)],
    nextOf(item, stats),
    item.lastFailure && [`最近失敗：${FAILURES[item.lastFailure]}`],
    item.skipReason === 'Empty' && [item.attempts ? '內容已空，停止重試' : '空報已略過'],
    !item.historyComplete && ['歷程不全'],
  ].filter(Boolean);
  return el('li', {}, el('details', {
    ontoggle: async event => {
      if (!event.target.open) return;
      body.replaceChildren(el('p', {}, '讀取中…'));
      try {
        const { items } = await api('GET', `/deliveries/${item.id}/attempts`);
        body.replaceChildren(...history(item, items));
      } catch (problem) {
        if (!problem.code) throw problem;
        body.replaceChildren(el('p', { class: 'error', role: 'alert' }, problem.message));
      }
    },
  }, el('summary', {}, el('b', {}, KINDS[item.kind] ?? item.kind), el('small', {}, `#${item.id}　排定 `, timeOf(item.scheduledAtUtc)),
    el('span', { class: 'state' }, STATUSES[item.status], item.failing && el('span', { class: 'error' }, '　連續失敗')),
    el('small', { class: 'facts-line' }, facts.map(fact => el('span', {}, fact)))), body));
}

// 投遞診斷頁。只讀取，不提供重送。統計與明細使用相同的條件。
export async function renderDeliveries(page) {
  const date = name => el('input', { type: 'date', name, autocomplete: 'off' });
  const choice = (name, options) => el('select', { name, autocomplete: 'off' }, el('option', { value: '' }, '全部'),
    Object.entries(options).map(([value, text]) => el('option', { value }, text)));
  const inputs = { from: date('from'), to: date('to'), kind: choice('kind', KINDS), status: choice('status', STATUSES), failure: choice('failure', FAILURES) };
  const error = el('p', { class: 'error', role: 'alert' });
  const count = el('p', { role: 'status' });
  const banner = el('p', { class: 'hint' });
  const summary = el('div', { class: 'layout' });
  const results = el('div');
  const submit = el('button', { type: 'submit', class: 'primary' }, '查詢');
  let applied = new URLSearchParams(); // 換頁時沿用上次查詢的條件，不含尚未送出的修改
  let turn = 0;

  // 讀取一頁並回傳是否已換上。失敗時清除舊內容，避免誤認為新條件的結果。
  // 期間已有較新的查詢時放棄這次的結果與錯誤，不干擾目前的畫面。
  async function load(query, number) {
    const mine = ++turn;
    let stats, list;
    try {
      [stats, list] = await Promise.all([api('GET', `/deliveries/stats?${query}`), api('GET', `/deliveries?${new URLSearchParams([...query, ['page', number]])}`)]);
    } catch (problem) {
      if (mine !== turn) return false;
      summary.replaceChildren();
      results.replaceChildren();
      count.textContent = '';
      throw problem;
    }
    if (mine !== turn) return false;
    applied = query;
    inputs.from.value = stats.from ?? '';
    inputs.to.value = stats.to ?? '';
    const paused = stats.isolated || !stats.enabled;
    banner.textContent = stats.isolated ? '通知隔離中，不會送出任何通知。既有紀錄仍可查看，等待重試的通知已暫停。'
      : paused ? '通知已停用，不會送出任何通知。既有紀錄仍可查看，等待重試的通知已暫停。' : '';
    banner.hidden = !paused;
    summary.replaceChildren(current(stats), outages(stats));
    const pages = Math.max(1, Math.ceil(list.total / list.pageSize));
    count.textContent = list.total ? `共 ${list.total} 筆，第 ${list.page} 頁，共 ${pages} 頁` : '沒有符合條件的投遞紀錄。';
    const turnTo = (text, target) => {
      const control = button(text, () => busy(control, async () => {
        if (!await load(applied, target)) return;
        count.scrollIntoView({ block: 'center' });
        count.focus({ preventScroll: true });
      }, error), { disabled: target < 1 || target > pages });
      return control;
    };
    results.replaceChildren(...list.total ? [totals(stats), el('ol', { class: 'deliveries' }, list.items.map(item => row(item, stats))),
      pages > 1 && el('div', { class: 'actions' }, turnTo('上一頁', number - 1), turnTo('下一頁', number + 1))].filter(Boolean) : []);
    return true;
  }

  count.tabIndex = -1;
  await load(applied, 1);
  page.append(banner, summary, el('section', { class: 'panel pad gap' }, el('h2', {}, '投遞紀錄'),
    el('p', {}, '「ntfy 已接受」不代表手機已收到，「結果未知」則可能已經送達。'),
    el('form', {
      class: 'filters',
      onsubmit: event => {
        event.preventDefault();
        const query = new URLSearchParams(Object.values(inputs).filter(input => input.value).map(input => [input.name, input.value]));
        if (!inputs.from.value && !inputs.to.value) query.set('all', 'true');
        busy(submit, () => load(query, 1), error);
      },
    }, field('排定日期從', inputs.from), field('到', inputs.to), field('類型', inputs.kind), field('狀態', inputs.status), field('最近失敗', inputs.failure), submit),
    el('p', { class: 'hint' }, '兩個日期都留空時查詢全部期間。'), error, count, results));
}
