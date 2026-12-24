'use strict';

const $ = selector => document.querySelector(selector);
const STATUS = { Inbox: '收件匣', Todo: '待辦', InProgress: '進行中', Waiting: '等待中', Someday: '以後再說', Done: '已完成', Cancelled: '已取消' };
const PRIORITY = { Low: '低', Normal: '一般', High: '重要' };
const FIELDS = { title: '標題', dueDate: '期限', dueTime: '時刻', reviewDate: '回顧日', status: '狀態', project: '專案', priority: '優先級', notes: '備註' };
const CLIENTS = { chatgpt: 'ChatGPT', 'claude-code': 'Claude Code', system: '匯入工具' };
const PAGE_SIZE = 50;

let view = currentView();
let pages = 1;
let query = '';
let withClosed = false;
let data = null;

// 建立元素。內容一律以文字節點放入，待辦文字不會被當成 HTML。
function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (value === true) node.setAttribute(key, '');
    else if (value !== false && value != null) node.setAttribute(key, value);
  }
  node.append(...children.flat().filter(child => child != null && child !== false));
  return node;
}

// 由網址取得分頁，無法辨識時顯示今天。
function currentView() {
  const name = location.hash.slice(1);
  return document.querySelector(`nav [data-view="${CSS.escape(name)}"]`) ? name : 'today';
}

/* ---------- 連線 ---------- */

/** 可直接顯示給使用者的錯誤。code 為服務的錯誤代碼，連不到服務時為 OFFLINE。 */
class Problem extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

// 呼叫 API。token 失效時回到登入畫面。儲存期間畫面會鎖住，因此必須有逾時。
async function api(path, options = {}) {
  let response;
  try {
    response = await fetch(path, { ...options, signal: AbortSignal.timeout(15000), headers: { Authorization: `Bearer ${localStorage.getItem('token')}`, 'Content-Type': 'application/json' } });
  } catch {
    throw new Problem('OFFLINE', '連不到服務。確認手機連著家裡的 Wi-Fi，再試一次。');
  }
  if (response.status === 401) {
    showLogin();
    throw new Problem('UNAUTHORIZED', 'token 不正確，或已經停用。');
  }
  let body;
  try {
    body = await response.json();
  } catch {
    // 錯誤頁不是 JSON，或連線在傳送途中中斷。即使狀態為成功也視為失敗，重送才會沿用原識別碼。
    throw new Problem('UNEXPECTED', response.ok ? '沒收到完整的回應，請再試一次。' : `服務回應異常（${response.status}），請稍後再試。`);
  }
  if (!response.ok) throw new Problem(body.code, body.message);
  return body;
}

const unconfirmed = new Map();

// 送出寫入。沒收到成功回應時，相同內容重送會沿用原識別碼，服務才能認出是同一次操作而不重複寫入。
// 修改的內容含版本，不會誤認。新增沒有版本，須以 attempt 區分不同次的表單，否則日後新增相同內容會只拿到舊結果。
async function write(method, path, body, attempt = '') {
  const key = `${attempt} ${method} ${path} ${JSON.stringify(body)}`;
  // 區網以 http 連線，瀏覽器不提供 crypto.randomUUID。
  const requestId = unconfirmed.get(key) ?? [...crypto.getRandomValues(new Uint8Array(16))].map(byte => byte.toString(16).padStart(2, '0')).join('');
  unconfirmed.set(key, requestId);
  const result = await api(path, { method, body: JSON.stringify({ requestId, ...body }) });
  unconfirmed.delete(key);
  return result;
}

// 以讀到的版本變更狀態，資料已被改過時由服務拒絕。
const setStatus = (task, status) => write('POST', `/api/tasks/${task.id}/status`, { expectedVersion: task.version, status });

// 取得前幾頁並合併，重新整理時才能維持已展開的筆數。
async function fetchList(params) {
  const results = await Promise.all(Array.from({ length: pages }, (_, index) =>
    api(`/api/tasks?${new URLSearchParams([...params, ['pageSize', PAGE_SIZE], ['page', index + 1]])}`)));
  return { items: results.flatMap(result => result.items), total: results[0].total };
}

let latestLoad = 0;

// 重新讀取畫面需要的資料。連續觸發時只採用最後一次，避免較慢的舊回應蓋掉新內容。
async function load() {
  const current = ++latestLoad;
  const open = Object.keys(STATUS).filter(status => withClosed || !isClosed({ status })).map(status => ['status', status]);
  try {
    const [summary, inbox, changes, found] = await Promise.all([
      api('/api/summary'),
      fetchList([['status', 'Inbox']]),
      api('/api/changes'),
      view === 'search' ? fetchList([...open, ['q', query.trim()]]) : null,
    ]);
    if (current !== latestLoad) return;
    data = {
      today: summary.serverToday,
      groups: Object.fromEntries(summary.groups.map(group => [group.group, group.items])),
      inbox, found, me: changes.client,
      changes: new Map(changes.items.map(change => [change.taskId, change])),
    };
    $('#login').hidden = true;
    $('#app').hidden = false;
    render();
  } catch (error) {
    if (current !== latestLoad || error.code === 'UNAUTHORIZED') return;
    toast(error.message, '重試', load);
    if (!data) clearTimeout(toast.timer); // 還沒有內容可看時，重試要一直留著
  }
}

/* ---------- 文字 ---------- */

// 已結束的事項不列入未完成，也只能先重開為待辦。
const isClosed = task => task.status === 'Done' || task.status === 'Cancelled';
// 將設定中的客戶端名稱換成使用者認得的說法。
const clientName = client => client === data.me ? '這支手機' : CLIENTS[client] ?? client;
// 以 UTC 解讀純日期，避免手機時區讓星期差一天。
const weekday = date => '日一二三四五六'[new Date(date).getUTCDay()];

// 日期附上星期，非今年才寫年份。
function fullDate(date) {
  const [year, month, day] = date.split('-').map(Number);
  return `${year === Number(data.today.slice(0, 4)) ? '' : `${year}/`}${month}/${day}（${weekday(date)}）`;
}

// 清單上的日期，近期改用較容易判讀的說法。
function nearDate(date) {
  const gap = (new Date(date) - new Date(data.today)) / 864e5;
  return { '-1': '昨天', 0: '今天', 1: '明天', 2: '後天' }[gap] ?? fullDate(date);
}

// 將 UTC 時刻寫成台北時間。
const localTime = utc => new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(new Date(utc));

// 別人在一天內的異動。自己剛改的不必提醒。
function recentChange(task) {
  const change = data.changes.get(task.id);
  if (!change || change.client === data.me) return null;
  const minutes = Math.max(0, Math.floor((Date.now() - new Date(change.occurredAtUtc)) / 6e4));
  const ago = minutes < 1 ? '剛剛' : minutes < 60 ? `${minutes} 分鐘前` : `${Math.floor(minutes / 60)} 小時前`;
  return `${clientName(change.client)} ${ago}${{ Created: '新增', StatusChanged: '改了狀態' }[change.type] ?? '修改'}`;
}

// 一筆歷程中有意義的變更。說話日與時區等衍生欄位不列出。
function describe(event) {
  if (event.type === 'Created') return '新增';
  const { dueDate, dueAtUtc, ...others } = event.changes;
  const due = side => dueDate?.[side] ? fullDate(dueDate[side]) : dueAtUtc?.[side] ? localTime(dueAtUtc[side]) : '無';
  const show = { status: value => STATUS[value], priority: value => PRIORITY[value], reviewDate: fullDate };
  const labels = { ...FIELDS, dateHint: '時間原話', remindHint: '提醒原話' };
  const parts = Object.entries(others).filter(([name]) => labels[name]).map(([name, change]) => {
    if (name === 'notes') return '備註';
    const text = value => value ? (show[name]?.(value) ?? value) : '無';
    return `${labels[name]} ${text(change.from)} → ${text(change.to)}`;
  });
  if (dueDate || dueAtUtc) parts.unshift(`期限 ${due('from')} → ${due('to')}`);
  return parts.length ? `修改 ${parts.join('、')}` : '修改';
}

/* ---------- 清單 ---------- */

const box = $('#toast');

// 顯示短訊息，可附一個動作。重複呼叫時以最新的為準。
function toast(text, action, run) {
  clearTimeout(toast.timer);
  box.replaceChildren(el('span', {}, text));
  if (action) box.append(el('button', { type: 'button', onclick: () => { box.hidePopover(); run(); } }, action));
  // 編輯畫面開啟時，畫面以外的按鈕都無法點擊，因此移入其中。
  const sheet = $('#sheet');
  (sheet.open ? sheet : document.body).append(box);
  box.showPopover();
  toast.timer = setTimeout(() => box.hidePopover(), action ? 7000 : 4000);
}

// 一筆待辦的列。圓圈直接完成，其餘範圍開啟編輯。
function row(task) {
  const date = task.dueDate ?? task.dueAt?.slice(0, 10);
  const due = date && [nearDate(date), task.dueAt?.slice(11, 16), task.timeZone !== 'Asia/Taipei' && `（${task.timeZone}）`, task.isOverdue && '到期'].filter(Boolean).join(' ');
  return el('li', { class: `item${isClosed(task) ? ' closed' : ''}`, 'data-id': task.id },
    el('button', { type: 'button', class: 'done', 'aria-label': `${isClosed(task) ? '重新開啟' : '完成'}「${task.title}」`, onclick: event => toggle(task, event) }),
    el('button', { type: 'button', class: 'open', onclick: () => edit(task.id) },
      el('b', {}, task.title),
      el('span', { class: 'facts' },
        task.priority === 'High' && el('span', { class: 'late' }, '重要'),
        due && el('span', { class: task.isOverdue ? 'late' : null }, due),
        task.dateHint && el('span', {}, `你說「${task.dateHint}」`),
        task.project && el('span', {}, task.project),
        recentChange(task) && el('span', { class: 'ai' }, recentChange(task)))));
}

let settling = false;

// 切換完成狀態。以清單上的版本送出，內容過時就不會寫入。
// 完成後清單會上移，手指可能落在另一筆，因此清單更新後片刻內不接受點擊。鍵盤依焦點操作，不受影響。
async function toggle(task, event) {
  if (settling && event.detail > 0) return;
  try {
    const closing = !isClosed(task);
    const result = await setStatus(task, closing ? 'Done' : 'Todo');
    await load();
    settling = true;
    const title = task.title.length > 20 ? `${task.title.slice(0, 20)}…` : task.title;
    if (closing) toast(`已完成「${title}」${reminderNote(result)}`, '復原', () => undo(task.status, result));
    else toast(`已重新開啟「${title}」，回到待辦`);
  } catch (error) {
    if (error.code === 'VERSION_CONFLICT') await load();
    toast(error.code === 'VERSION_CONFLICT' ? '這筆剛被改過，清單已更新。確認後再按一次。' : error.message);
  } finally {
    clearTimeout(toggle.timer);
    toggle.timer = setTimeout(() => { settling = false; }, 400);
  }
}

// 結束的事項只能先回到待辦，再改回原本的狀態。停用的提醒不會跟著恢復，必須說明以免使用者空等。
async function undo(status, completed) {
  try {
    const reopened = await setStatus(completed.task, 'Todo');
    if (status !== 'Todo') await setStatus(reopened.task, status);
    toast(completed.cancelledReminders ? '已復原，但提醒不會恢復，需要時請重新設定。' : '已復原');
  } catch (error) {
    toast(error.message);
  }
  await load();
}

// 結束待辦會一併停用提醒，須告知使用者。
const reminderNote = result => result.cancelledReminders ? `，${result.cancelledReminders.length} 個提醒已停用` : '';
// 整個分頁只有一組時不重複標題，只留頂端的線。
const rows = tasks => el('ul', { class: 'plain' }, tasks.map(row));
// 沒有內容時說明這裡會出現什麼。
const empty = (title, text) => el('div', { class: 'empty' }, el('b', {}, title), text);
// 一組待辦。分批顯示時，標題仍寫總件數。
const section = (title, tasks, total = tasks.length) => el('section', {},
  el('h2', {}, title, el('span', {}, `${total} 件`)), el('ul', {}, tasks.map(row)));

// 尚有未顯示的項目時提供下一批。
const more = list => list.total > list.items.length && el('button', { type: 'button', class: 'more', onclick: () => { pages++; load(); } },
  `再顯示 ${Math.min(PAGE_SIZE, list.total - list.items.length)} 件`);

const VIEWS = {
  // 逾期另有分頁，這裡只列今天要處理的，沒有內容的組別不顯示。
  today() {
    const shown = [['dueInPeriod', '今天到期'], ['inProgress', '進行中'], ['waiting', '等待中']].filter(([group]) => data.groups[group].length);
    return shown.length ? shown.map(([group, title]) => section(title, data.groups[group])) : [empty('今天沒有安排', '想到什麼就按新增，或直接跟 ChatGPT 說。')];
  },
  overdue: () => [data.groups.overdue.length ? rows(data.groups.overdue) : empty('沒有逾期的事', '過了期限還沒完成的事會出現在這裡。')],
  review: () => [data.groups.review.length ? rows(data.groups.review) : empty('沒有待回顧的事', '設定了回顧日的事，到那天會出現在這裡。')],
  inbox: () => [data.inbox.total ? rows(data.inbox.items) : empty('收件匣是空的', '還沒整理的想法會先放在這裡。'), more(data.inbox)],
  // 沒輸入關鍵字時列出全部，讓沒有日期的事也找得到。
  search() {
    if (!data.found) return [];
    if (!data.found.total) return [empty('找不到符合的事', '換個關鍵字，或勾選包含已完成。')];
    return [section(query.trim() ? `符合「${query.trim()}」` : withClosed ? '全部' : '所有未完成', data.found.items, data.found.total), more(data.found)];
  },
};

// 今天的頁首是日曆紙，其他分頁說明可以做什麼。
function head() {
  if (view === 'today') {
    const day = Number(data.today.slice(8));
    const due = data.groups.dueInPeriod.length;
    return [el('div', { class: `leaf${weekday(data.today) === '日' ? ' sunday' : ''}` },
      el('span', { class: 'day', 'aria-hidden': 'true' }, String(day)),
      el('div', {},
        el('h1', { 'aria-label': `${fullDate(data.today)}` }, `${Number(data.today.slice(5, 7))} 月 星期${weekday(data.today)}`),
        el('p', {}, due ? `今天到期 ${due} 件` : '今天沒有到期的事')))];
  }
  const [title, text] = {
    overdue: ['逾期', '改個日期，或取消不做了。'],
    review: ['待回顧', '現在要做、再等等，還是算了？'],
    inbox: ['收件匣', '想清楚要做的，就把狀態改成待辦。'],
    search: ['搜尋'],
  }[view];
  return [el('div', { class: 'title' }, el('h1', {}, title), text && el('p', {}, text)), view === 'search' && searchBox()].filter(Boolean);
}

let typing;

// 改變搜尋條件後重新查詢，回到第一批。
function search(delay) {
  clearTimeout(typing);
  typing = setTimeout(() => { pages = 1; load(); }, delay);
}

// 停止輸入片刻才查詢。注音組字期間不查，避免清單隨著未選定的字跳動。
const searchBox = () => el('search', {},
  el('input', { type: 'search', 'aria-label': '搜尋標題、備註、專案', placeholder: '標題、備註、專案', enterkeyhint: 'search', autocomplete: 'off', value: query,
    oninput: event => { query = event.target.value; if (!event.isComposing) search(250); },
    oncompositionend: event => { query = event.target.value; search(250); } }),
  el('label', { class: 'check' }, el('input', { type: 'checkbox', checked: withClosed, onchange: event => { withClosed = event.target.checked; search(0); } }), '包含已完成'));

// 依目前資料重畫。搜尋的頁首只建立一次，否則輸入途中會失去焦點。
function render() {
  if (view !== 'search' || !$('#top search')) $('#top').replaceChildren(...head());
  const focused = document.activeElement.closest('#list [data-id]');
  const part = document.activeElement.className;
  $('#list').replaceChildren(...VIEWS[view]().filter(Boolean));
  if (focused) $(`#list [data-id="${focused.dataset.id}"] .${part}`)?.focus({ preventScroll: true });

  const count = { today: data.groups.dueInPeriod.length, overdue: data.groups.overdue.length, review: data.groups.review.length, inbox: data.inbox.total };
  for (const button of document.querySelectorAll('nav button')) {
    if (button.dataset.view === view) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
    if (button.dataset.view in count) button.querySelector('small').textContent = count[button.dataset.view] || '';
  }
}

// 切換分頁。先以現有資料顯示，再於背景更新。
function go(next) {
  view = next;
  pages = 1;
  render();
  scrollTo(0, 0);
  load();
}

/* ---------- 編輯 ---------- */

// 將服務的內容轉成表單欄位。精確時間維持該筆待辦自己的時區。
const toForm = task => ({
  title: task.title, dueDate: task.dueDate ?? task.dueAt?.slice(0, 10) ?? '', dueTime: task.dueAt?.slice(11, 16) ?? '', reviewDate: task.reviewDate ?? '',
  status: task.status, project: task.project ?? '', priority: task.priority, notes: task.notes ?? '',
});

// 求出指定時區在該日期的時差。日光節約切換當下可能差一小時，台北沒有這個情況。
function offset(zone, date) {
  const name = new Intl.DateTimeFormat('en-US', { timeZone: zone, timeZoneName: 'longOffset' }).formatToParts(new Date(`${date}T12:00Z`)).find(part => part.type === 'timeZoneName').value;
  return name.slice(3) || '+00:00';
}

// 同時取得內容與歷程，供編輯與衝突畫面使用。
const readTask = async id => {
  const [{ task }, { events }] = await Promise.all([api(`/api/tasks/${id}`), api(`/api/tasks/${id}/events`)]);
  return { task, events };
};

let opened = 0;

// 開啟既有待辦。一律重新讀取，編輯的起點才是最新內容。等待期間若已開啟其他畫面就作罷，避免蓋掉輸入。
async function edit(id) {
  const current = ++opened;
  try {
    const { task, events } = await readTask(id);
    if (current === opened) openSheet(task, events);
  } catch (error) {
    if (current === opened) toast(error.message);
  }
}

// 顯示新增或編輯畫面，task 為 null 代表新增。draft 為衝突後要套用到最新內容的修改。
function openSheet(task, events = [], draft = {}) {
  const sheet = $('#sheet');
  const attempt = ++opened;
  const values = task ? toForm(task) : { title: '', dueDate: '', dueTime: '', reviewDate: '', status: 'Inbox', project: '', priority: 'Normal', notes: '' };
  // 新增時不能直接結束，已結束的事項只能先重開為待辦。
  const statuses = !task ? Object.keys(STATUS).filter(status => !isClosed({ status })) : isClosed(task) ? [task.status, 'Todo'] : Object.keys(STATUS);
  const projects = new Set([...Object.values(data.groups).flat(), ...data.inbox.items].map(item => item.project).filter(Boolean));

  const field = (name, input, hint) => {
    input.id = name;
    if (hint) input.setAttribute('aria-describedby', `${name}-hint`);
    return el('div', {}, el('label', { for: name }, FIELDS[name]), input, hint && el('p', { class: 'hint', id: `${name}-hint` }, hint));
  };
  const title = el('input', { required: true, maxlength: 200, pattern: '.*\\S.*', autocomplete: 'off', enterkeyhint: 'done', autofocus: !task,
    oninvalid: () => title.setCustomValidity('請填寫標題。'), oninput: () => title.setCustomValidity('') });
  const message = el('p', { class: 'error', role: 'alert', hidden: true });
  const discard = el('button', { type: 'button', class: 'second', hidden: true, onclick: () => sheet.close() }, '放棄修改');
  const submit = el('button', { type: 'submit', class: 'primary' }, task ? '儲存' : '新增');
  const fields = el('div', { class: 'fields' },
    field('title', title),
    task?.dateHint && el('div', { class: 'said' }, el('q', {}, task.dateHint), el('p', { class: 'hint' }, `你在 ${fullDate(task.dateHintRecordedOn)}說的時間。設定期限後，這句話會移除。`)),
    el('div', { class: 'pair' }, field('dueDate', el('input', { type: 'date', max: '9999-12-31' })), field('dueTime', el('input', { type: 'time' }), '不確定幾點就留空')),
    field('reviewDate', el('input', { type: 'date', max: '9999-12-31' }), '到這天再提出來看，不算逾期'),
    el('div', { class: 'pair' },
      field('status', el('select', {}, statuses.map(status => el('option', { value: status }, STATUS[status])))),
      field('project', el('input', { list: 'projects', autocomplete: 'off' }))),
    el('datalist', { id: 'projects' }, [...projects].map(name => el('option', { value: name }))),
    el('fieldset', {}, el('legend', {}, FIELDS.priority), el('div', { class: 'choices' }, Object.entries(PRIORITY).map(([key, name]) =>
      el('label', { class: 'choice' }, el('input', { type: 'radio', name: 'priority', value: key }), name)))),
    field('notes', el('textarea')),
    task && el('div', { class: 'history' }, el('h2', {}, '變更紀錄'), el('ul', {}, events.toReversed().map(event =>
      el('li', {}, `${clientName(event.client)} `, el('span', {}, `${localTime(event.occurredAtUtc)} `), describe(event))))));
  const footer = el('div', { class: 'save' }, message, el('div', {}, discard, submit));
  const form = el('form', { onsubmit: save, oninput: forget },
    el('div', { class: 'sheet-head' }, el('h1', { id: 'sheet-title', tabindex: -1 }, task ? `編輯 #${task.id}` : '新增待辦'), el('button', { type: 'button', onclick: close }, '關閉')),
    fields, footer);
  sheet.replaceChildren(form);

  const fill = content => Object.entries(content).forEach(([name, value]) => { form.elements[name].value = value; });
  const read = () => Object.fromEntries(Object.keys(FIELDS).map(name => [name, form.elements[name].value.trim()]));
  const show = text => { message.textContent = text; message.hidden = false; };
  fill(values);
  // 以控制項讀回的內容為準，換行等格式差異才不會被當成修改。
  const saved = read();
  fill(Object.fromEntries(Object.entries(draft).filter(([name, value]) => name !== 'status' || statuses.includes(value))));

  // 只取改過的欄位。
  const changes = () => Object.fromEntries(Object.entries(read()).filter(([name, value]) => value !== saved[name]));

  let saving = false;
  let finished = false;
  let warned = false;
  let conflict = null;

  // 有未儲存的修改時先提示並留在畫面，沒有再輸入就再關一次才會放棄。儲存途中一律不關，結果才不會落到下一筆。
  // 回傳是否已攔下。
  function guard() {
    if (saving) return true;
    if (warned || !(conflict || Object.keys(changes()).length)) return false;
    warned = true;
    if (conflict) {
      conflict.textContent = '修改還沒儲存，再按一次關閉就會放棄。';
      conflict.classList.add('error');
    } else {
      discard.hidden = false;
      show('修改還沒儲存。');
    }
    return true;
  }
  // 又有新的輸入，先前的提示不再算數。
  function forget() {
    if (!warned) return;
    warned = false;
    discard.hidden = true;
    message.hidden = true;
  }
  // 與返回鍵相同的關閉條件。
  function close() {
    if (!guard()) sheet.close();
  }
  // 瀏覽器不允許連續攔下返回鍵，攔不住時就在關閉後重新開啟，除非這段期間已經儲存完成。
  sheet.oncancel = event => {
    if (!guard()) return;
    if (event.cancelable) event.preventDefault();
    else sheet.addEventListener('close', () => { if (!finished) sheet.showModal(); }, { once: true });
  };

  // 將期限轉成 API 欄位。沒有時刻就只存日期，不自行補上。
  const due = now => now.dueTime ? { dueAt: `${now.dueDate}T${now.dueTime}:00${offset(task?.timeZone ?? 'Asia/Taipei', now.dueDate)}` } : { dueDate: now.dueDate };

  // 選填欄位留空就不送出。
  async function create(now) {
    const { title, status, priority, reviewDate, project, notes } = now;
    const filled = Object.fromEntries(Object.entries({ reviewDate, project, notes }).filter(([, value]) => value));
    const result = await write('POST', '/api/tasks', { title, status, priority, ...filled, ...(now.dueDate ? due(now) : {}) }, attempt);
    return `已新增${result.possibleDuplicates.length ? `，可能和 #${result.possibleDuplicates.join('、#')} 重複` : ''}${pastNote(result)}`;
  }

  // 欄位只送改過的，未改的保留別人的內容。
  async function updateFields(now) {
    const mine = changes();
    delete mine.status;
    if (!Object.keys(mine).length) return null;
    const patch = {};
    const clearFields = [];
    for (const name of ['title', 'priority', 'reviewDate', 'project', 'notes']) {
      if (!(name in mine)) continue;
      if (mine[name]) patch[name] = mine[name];
      else clearFields.push(name);
    }
    if ('dueDate' in mine || 'dueTime' in mine) {
      if (now.dueDate) Object.assign(patch, due(now));
      else clearFields.push('due');
      if (now.dueDate && task.dateHint) clearFields.push('dateHint');
    }
    const result = await write('PATCH', `/api/tasks/${task.id}`, { expectedVersion: task.version, patch, clearFields });
    Object.assign(saved, now, { status: saved.status });
    task = result.task;
    return result;
  }

  // 狀態有專用的 API，成功後同樣記下進度與新版本。
  async function updateStatus(now) {
    if (now.status === saved.status) return null;
    const result = await setStatus(task, now.status);
    saved.status = now.status;
    task = result.task;
    return result;
  }

  // 欄位與狀態是兩個 API。「以後再說」不能有期限，因此離開它時先改狀態，其餘先改欄位。
  // 每一步成功就記下進度，中途失敗再按一次只補送剩下的。
  async function update(now) {
    const steps = saved.status === 'Someday' ? [updateStatus, updateFields] : [updateFields, updateStatus];
    let note = '';
    for (const step of steps) {
      const result = await step(now);
      if (result) note = pastNote(result) + reminderNote(result);
    }
    return `已儲存${note}`;
  }

  // 儲存期間鎖住欄位，途中補打的內容才不會在關閉時無聲消失。
  async function save(event) {
    event.preventDefault();
    forget();
    const now = read();
    if (now.dueTime && !now.dueDate) return show('有時刻就要有日期，請補上期限。');
    if (now.status === 'Someday' && now.dueDate) return show('「以後再說」不能有期限。請清除期限，或把狀態改成待辦。');
    message.hidden = true;
    saving = submit.disabled = fields.inert = true;
    const label = submit.textContent;
    submit.textContent = '儲存中…';
    try {
      const done = task ? await update(now) : await create(now);
      finished = true;
      sheet.close();
      toast(done);
      load();
    } catch (error) {
      if (error.code === 'VERSION_CONFLICT') await showConflict();
      else show(error.message);
    } finally {
      saving = submit.disabled = fields.inert = false;
      submit.textContent = label;
    }
  }

  // 列出雙方改過的欄位。預設不覆蓋任何一方，由使用者選擇。
  async function showConflict() {
    const mine = changes();
    let latest;
    try {
      latest = await readTask(task.id);
    } catch (error) {
      show(error.message);
      return;
    }
    const theirs = toForm(latest.task);
    const who = latest.events.at(-1).client;
    const text = (name, value) => !value ? '（空白）' : name === 'status' ? STATUS[value] : name === 'priority' ? PRIORITY[value] : name.endsWith('Date') ? fullDate(value) : value;
    const heading = el('h2', { tabindex: -1 }, who === data.me ? '這筆在別的畫面改過了' : `${clientName(who)} 在你編輯時改過這筆`);
    const side = (label, value) => el('dd', {}, el('span', {}, label), el('span', {}, value));
    conflict = el('p', {}, '你的修改還沒儲存。先看看差在哪裡：');
    fields.replaceWith(el('div', { class: 'conflict', role: 'alert' }, heading, conflict,
      el('dl', {}, Object.keys(FIELDS).filter(name => name in mine || theirs[name] !== saved[name]).map(name => el('div', {}, el('dt', {}, FIELDS[name]),
        side('目前內容', text(name, theirs[name])), side('你的修改', name in mine ? text(name, mine[name]) : '沒有改')))),
      el('button', { type: 'button', class: 'primary', onclick: () => openSheet(latest.task, latest.events, mine) }, '在最新內容上套用我的修改'),
      el('button', { type: 'button', class: 'second', onclick: () => openSheet(latest.task, latest.events) }, '重新讀取，放棄我的修改')));
    warned = false;
    footer.hidden = true;
    heading.focus();
    load();
  }

  if (sheet.open) form.querySelector('h1').focus(); // 換掉內容後焦點會遺失
  else sheet.showModal();
  sheet.scrollTo(0, 0);
  if (draft.status && !statuses.includes(draft.status))
    toast(`狀態沒有套用，因為這筆${STATUS[task.status]}。${Object.keys(draft).length > 1 ? '其他修改已套用，確認後再儲存。' : ''}`);
  else if (Object.keys(draft).length) toast('已套用到最新內容，確認後再儲存');
}

// 期限早於現在仍會寫入，但可能是選錯日期。
const pastNote = result => result.warnings.includes('DUE_IN_PAST') ? '，期限已經過了' : '';

/* ---------- 登入與啟動 ---------- */

// 清除已失效的 token 並回到登入畫面。
function showLogin() {
  localStorage.removeItem('token');
  $('#sheet').close();
  $('#app').hidden = true;
  $('#login').hidden = false;
}

$('#login').addEventListener('submit', async event => {
  event.preventDefault();
  const error = $('#login-error');
  error.hidden = true;
  localStorage.setItem('token', $('#token').value.trim());
  try {
    await api('/api/changes');
  } catch (problem) {
    showLogin();
    error.textContent = problem.message;
    error.hidden = false;
    return;
  }
  $('#token').value = '';
  await load();
});
$('#add').addEventListener('click', () => openSheet(null));
// 分頁記在網址，手機的返回鍵才會回到上一個分頁，重新整理也停在原處。
for (const button of document.querySelectorAll('nav button')) button.addEventListener('click', () => { location.hash = button.dataset.view; });
window.addEventListener('hashchange', () => { if (data) go(currentView()); });
// 從其他 App 切回來時更新，才看得到 AI 剛做的修改。
document.addEventListener('visibilitychange', () => { if (!document.hidden && localStorage.getItem('token')) load(); });

if (localStorage.getItem('token')) load();
else showLogin();
