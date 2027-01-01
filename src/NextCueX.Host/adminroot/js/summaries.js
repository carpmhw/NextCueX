import { api, write } from './api.js';
import { MESSAGE } from './notifications.js';
import { ask, busy, button, close, el, field, flag, reload, timeOf } from './ui.js';

const KINDS = { Daily: '早報', Weekly: '週報', Evening: '晚間回顧' };
const ABOUT = { Daily: '當天的待辦摘要。', Weekly: '下一個週一至週日的待辦摘要。', Evening: '當天完成、逾期，以及到期但還沒完成的事項。' };
const DAYS = { Monday: '週一', Tuesday: '週二', Wednesday: '週三', Thursday: '週四', Friday: '週五', Saturday: '週六', Sunday: '週日' };
const PAUSED = {
  isolated: '通知隔離中：由部署設定開啟，不會排定摘要，也不可修改或傳送。確認資料後，在主機移除 NextCueX__NotificationIsolation 並重建容器。',
  disabled: '通知已停用，不會排定摘要。設定會保留，請到「通知設定」啟用。',
};

const weekday = new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', weekday: 'short' });
const dayOf = iso => iso.slice(5).replace('-', '/');

// 建立摘要排程頁。refresh 重新讀取並重繪。
export async function renderSummaries(page, refresh) {
  const [view, channel, next] = await Promise.all([api('GET', '/summaries'), api('GET', '/notifications'), upcoming()]);
  const plans = Object.keys(KINDS).map(kind => plan(kind, view[kind.toLowerCase()]));
  const initial = JSON.stringify(plans.map(p => p.read()));
  const changed = () => JSON.stringify(plans.map(p => p.read())) !== initial;
  const error = el('p', { class: 'error', role: 'alert' });
  const save = el('button', { type: 'submit', class: 'primary' }, '儲存排程');

  const submit = async () => {
    const missing = plans.filter(p => !p.check())[0];
    if (missing) return missing.focus();
    const body = { expectedVersion: view.version };
    for (const p of plans) body[p.kind.toLowerCase()] = p.read();
    try {
      await write('PATCH', '/summaries', body);
      await reload(refresh, '已儲存，下一輪檢查即生效。請核對下一次的時間。');
    } catch (problem) {
      if (problem.code !== 'VERSION_CONFLICT') throw problem;
      await reload(refresh, '摘要排程已被其他操作修改，沒有儲存。已載入最新內容，請重新修改。');
    }
  };
  const form = el('form', {
    onsubmit: event => {
      event.preventDefault();
      busy(save, submit, error);
    },
  }, el('fieldset', { disabled: view.isolated }, el('legend', {}, '排程'),
    el('p', { class: 'hint' }, '時間為台北時間，不區分國定假日。錯過時段時，四小時內恢復仍會傳送，超過就略過。因此啟用或改時間後，若時段剛過不到四小時，會立即傳送。'),
    view.version === 0 && el('p', { class: 'hint' }, '尚未在這裡儲存過，目前沿用部署設定。儲存後改由這裡管理，NextCueX__Summary__Daily 與 NextCueX__Summary__Weekly 不再作用，請一併移除。'),
    plans.map(p => p.node), error, save));

  const paused = view.isolated ? PAUSED.isolated : !channel.enabled && PAUSED.disabled;
  if (paused) page.append(el('p', { class: 'hint' }, paused));
  page.append(el('div', { class: 'layout' }, el('section', { class: 'panel pad' }, form),
    el('div', {}, next, trial(view, channel, changed, refresh))));
}

// 一種報別的欄位。read 取得目前的輸入，check 標示沒有選星期的錯誤，focus 移到該處。
function plan(kind, value) {
  const name = kind.toLowerCase();
  const weekly = kind === 'Weekly';
  const time = (key, current) => el('input', { type: 'time', name: `${name}-${key}`, value: current, required: true, autocomplete: 'off' });
  const check = (key, checked) => el('input', { type: 'checkbox', name: `${name}-${key}`, checked, autocomplete: 'off' });
  const enabled = check('enabled', value.enabled);
  const skipEmpty = check('skip', value.skipEmpty);
  const at = time('time', value.time);
  const weekend = !weekly && time('weekend', value.weekendTime);
  const day = weekly && el('select', { name: `${name}-day`, autocomplete: 'off' },
    Object.entries(DAYS).map(([id, text]) => el('option', { value: id, selected: value.days.includes(id) }, text)));
  const boxes = weekly ? [] : Object.keys(DAYS).map(id => check(id, value.days.includes(id)));
  const first = boxes[0];
  if (first) first.id = `field-${first.name}`;
  const days = () => weekly ? [day.value] : Object.keys(DAYS).filter((_, index) => boxes[index].checked);
  return {
    kind,
    node: el('fieldset', { class: 'plan' }, el('legend', {}, KINDS[kind]), el('p', { class: 'hint' }, ABOUT[kind]),
      el('label', { class: 'check' }, enabled, `啟用${KINDS[kind]}`),
      weekly ? el('div', { class: 'times' }, field('每週', day), field('時間', at)) : [
        el('fieldset', {}, el('legend', {}, '星期'),
          el('div', { class: 'days' }, Object.values(DAYS).map((text, index) => el('label', { class: 'check' }, boxes[index], text))),
          el('p', { class: 'error', id: `${first.id}-error` })),
        el('div', { class: 'times' }, field('週一至週五的時間', at), field('週六、週日的時間', weekend))],
      el('label', { class: 'check' }, skipEmpty, '沒有事項時不傳送')),
    read: () => ({ enabled: enabled.checked, days: days(), time: at.value, ...weekend && { weekendTime: weekend.value }, skipEmpty: skipEmpty.checked }),
    check() {
      const valid = !enabled.checked || days().length > 0;
      if (first) flag(first, valid ? '' : '請至少選擇一天。');
      return valid;
    },
    focus: () => first.focus(),
  };
}

// 各報別的下一次時間。讀取失敗時只在這個區塊說明，仍可修改設定。
async function upcoming() {
  const section = (...nodes) => el('section', { class: 'panel pad' }, el('h2', {}, '下一次'), ...nodes);
  let next;
  try {
    next = await api('GET', '/summaries/next');
  } catch (problem) {
    if (!problem.code || problem.code === 'UNAUTHORIZED') throw problem;
    return section(el('p', { class: 'error' }, '無法讀取下一次的時間，不代表沒有排程。請重新整理後再試。'));
  }
  const when = item => {
    if (!item.enabled) return ['未開啟'];
    if (!item.nextAtUtc) return ['已暫停'];
    return [timeOf(item.nextAtUtc), `（${weekday.format(new Date(item.nextAtUtc))}）`, item.due && '已到時段，即將排定',
      item.periodHandled && el('small', {}, '這一期已經處理過，改由下一期開始')];
  };
  return section(el('dl', { class: 'upcoming' }, next.items.map(item => el('div', {}, el('dt', {}, KINDS[item.kind]), el('dd', {}, when(item))))),
    el('p', { class: 'hint' }, '讀取於 ', timeOf(next.asOfUtc), '。只說明排程，當時沒有事項時可能略過。已排定而等待重試的通知，請看「投遞診斷」。'));
}

// 預覽與試送。兩者都以已儲存的內容為準，畫面有未儲存的變更時先要求儲存。
function trial(view, channel, changed, refresh) {
  const result = el('p', { role: 'status', class: 'result' });
  const error = el('p', { class: 'error', role: 'alert' });
  const clear = () => { result.textContent = error.textContent = ''; };
  const kind = el('select', { name: 'kind', autocomplete: 'off', onchange: clear }, Object.entries(KINDS).map(([value, text]) => el('option', { value }, text)));
  const ready = blocked => {
    clear();
    error.textContent = changed() ? '有尚未儲存的變更，請先儲存。' : blocked || '';
    return error.textContent === '';
  };
  const preview = button('預覽', () => {
    const selected = kind.value;
    if (ready()) busy(preview, async () => {
      const { date, from, to, groups, total, skipEmpty } = await api('GET', `/summaries/${selected}/preview`);
      if (kind.value !== selected) return; // 期間已改選其他報別
      const basis = `以台北今天（${dayOf(date)}）模擬${KINDS[selected]}，期間${from === to ? ` ${dayOf(from)}` : `為下週 ${dayOf(from)}–${dayOf(to)}`}`;
      // 這裡只模擬內容。實際是否送出還要看報別、通知與隔離，因此空報只說明條件
      result.textContent = total ? `${basis}，共 ${total} 筆：${groups.map(g => `${g.label} ${g.count} 筆`).join('、')}。空報偏好為${skipEmpty ? '略過' : '仍傳送提示'}。`
        : `${basis}，沒有任何事項。${skipEmpty ? '依設定略過空報，不會送出。' : '若報別與通知都已啟用且沒有隔離，空報會送出一則提示。'}`;
    }, error);
  });
  // 目的地已被改過時不傳送，載入最新內容由使用者重新決定。
  const run = async () => {
    try {
      const { outcome } = await write('POST', '/summaries/test-message', { expectedVersion: channel.version, kind: kind.value });
      close();
      result.textContent = MESSAGE[outcome];
    } catch (problem) {
      if (problem.code !== 'VERSION_CONFLICT') throw problem;
      close();
      await reload(refresh, '通知設定已被其他操作修改，沒有傳送。已載入最新內容，請確認後再試。');
    }
  };
  const send = button('傳送模擬摘要', () => {
    if (ready(!channel.enabled && '通知已停用，請先到「通知設定」啟用。'))
      ask('傳送模擬摘要', `會實際發布一則標明測試的${KINDS[kind.value]}到 ${channel.url} 的 Topic「${channel.topic}」，訂閱的裝置都會收到。內容是固定的假資料，不含你的待辦，也不影響正式排程。`, run);
  }, { disabled: view.isolated });
  return el('section', { class: 'panel pad gap' }, el('h2', {}, '預覽與試送'),
    el('p', {}, '預覽以台北今天與目前的待辦計算筆數，不會傳送，也不代表先前期別補送的內容。'), field('報別', kind),
    el('div', { class: 'actions' }, preview, send), result, error);
}
