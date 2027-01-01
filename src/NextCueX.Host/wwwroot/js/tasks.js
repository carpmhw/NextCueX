import { api, setStatus } from './api.js';
import { openReminders } from './reminder-sheet.js';
import { isComplete, moreReminders, nextReminders, refreshReminders, reminderError, upcoming } from './reminders.js';
import { $, STATUS, clientName, el, fullDate, isClosed, nearDate, reminderNote, toast, weekday } from './ui.js';

const PAGE_SIZE = 50;

let view = currentView();
let pages = 1;
let query = '';
let withClosed = false;
let data = null;
let openTask;

// 設定點選待辦時的處理。由入口連接編輯畫面，避免兩個模組互相匯入。
export function onOpen(handler) {
  openTask = handler;
}

// 目前的清單資料，尚未載入時為 null。每次重新讀取都會換新，呼叫端不可留存。
export const listData = () => data;

// 由網址取得分頁，無法辨識時顯示今天。
export function currentView() {
  const name = location.hash.slice(1);
  return document.querySelector(`nav [data-view="${CSS.escape(name)}"]`) ? name : 'today';
}

// 取得前幾頁並合併，重新整理時才能維持已展開的筆數。
async function fetchList(params) {
  const results = await Promise.all(Array.from({ length: pages }, (_, index) =>
    api(`/api/tasks?${new URLSearchParams([...params, ['pageSize', PAGE_SIZE], ['page', index + 1]])}`)));
  return { items: results.flatMap(result => result.items), total: results[0].total };
}

let latestLoad = 0;

// 重新讀取畫面需要的資料。連續觸發時只採用最後一次，避免較慢的舊回應蓋掉新內容。
export async function load() {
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
    refreshReminders(enoughReminders); // 待辦先顯示，提醒查到後再補上
  } catch (error) {
    if (current !== latestLoad || error.code === 'UNAUTHORIZED') return;
    toast(error.message, '重試', load);
    if (!data) clearTimeout(toast.timer); // 還沒有內容可看時，重試要一直留著
  }
}

// 別人在一天內的異動。自己剛改的不必提醒。
function recentChange(task) {
  const change = data.changes.get(task.id);
  if (!change || change.client === data.me) return null;
  const minutes = Math.max(0, Math.floor((Date.now() - new Date(change.occurredAtUtc)) / 6e4));
  const ago = minutes < 1 ? '剛剛' : minutes < 60 ? `${minutes} 分鐘前` : `${Math.floor(minutes / 60)} 小時前`;
  return `${clientName(change.client, data.me)} ${ago}${{ Created: '新增', StatusChanged: '改了狀態' }[change.type] ?? '修改'}`;
}

// 提醒的時間。服務固定以台北時間回傳，直接取用，不受手機時區影響。
const reminderTime = reminder => `${nearDate(reminder.remindAt.slice(0, 10), data.today)} ${reminder.remindAt.slice(11, 16)}`;

// 清單上還沒結束的待辦。已結束的不會有等待送出的提醒，不需要查。
const openRows = () => [...document.querySelectorAll('#list .item:not(.closed)')];

// 目前畫面需要的提醒是否都找到了，找齊就不必再取下一頁。
function enoughReminders() {
  if (view === 'reminders') return upcoming().length > 0;
  const next = nextReminders();
  return openRows().every(row => next.has(Number(row.dataset.id)));
}

// 在清單填入下次提醒。還沒查完又找不到時如實標示，不可讓人以為沒有提醒。
// 只改文字而不重建清單，提醒較晚查到時，按到一半的點擊與焦點才不會遺失。
function fillReminders() {
  const error = reminderError();
  $('#remind-error').hidden = !error;
  $('#remind-error span').textContent = error ? `提醒還沒查完。${error}` : '';
  if (view === 'reminders') return;
  const next = nextReminders();
  for (const row of openRows()) {
    const reminder = next.get(Number(row.dataset.id));
    const node = row.querySelector('.remind');
    node.textContent = reminder ? `提醒 ${reminderTime(reminder)}` : isComplete() ? '' : '提醒尚未確認';
    node.hidden = !node.textContent;
  }
}

// 提醒資料更新後補到畫面上。
export const showReminders = () => view === 'reminders' ? render() : fillReminders();

// 一筆待辦的列。圓圈直接完成，其餘範圍開啟編輯。
function row(task) {
  const date = task.dueDate ?? task.dueAt?.slice(0, 10);
  const due = date && [nearDate(date, data.today), task.dueAt?.slice(11, 16), task.timeZone !== 'Asia/Taipei' && `（${task.timeZone}）`, task.isOverdue && '到期'].filter(Boolean).join(' ');
  return el('li', { class: `item${isClosed(task) ? ' closed' : ''}`, 'data-id': task.id },
    el('button', { type: 'button', class: 'done', 'aria-label': `${isClosed(task) ? '重新開啟' : '完成'}「${task.title}」`, onclick: event => toggle(task, event) }),
    el('button', { type: 'button', class: 'open', onclick: () => openTask(task.id) },
      el('b', {}, task.title),
      el('span', { class: 'facts' },
        task.priority === 'High' && el('span', { class: 'late' }, '重要'),
        due && el('span', { class: task.isOverdue ? 'late' : null }, due),
        el('span', { class: 'remind', hidden: true }),
        task.dateHint && el('span', {}, `你說「${task.dateHint}」`),
        task.project && el('span', {}, task.project),
        recentChange(task) && el('span', { class: 'ai' }, recentChange(task)))));
}

// 總覽的一筆提醒，點選後開啟所屬的待辦。
const reminderRow = reminder => el('li', { class: 'item', 'data-id': reminder.id },
  el('button', { type: 'button', class: 'open', onclick: () => openTask(reminder.taskId) },
    el('b', {}, reminder.taskTitle),
    el('span', { class: 'facts' }, el('span', {}, reminderTime(reminder)))),
  el('button', { type: 'button', class: 'adjust', 'aria-label': `調整「${reminder.taskTitle}」的提醒`, onclick: () => openReminders(reminder.taskId) }, '調整'));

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
  reminders() {
    const list = upcoming();
    const rest = !isComplete() && !reminderError() && el('button', { type: 'button', class: 'more', onclick: event => {
      event.target.disabled = true;
      moreReminders(() => upcoming().length > list.length);
    } }, '載入更多提醒');
    if (list.length) return [el('ul', { class: 'plain' }, list.map(reminderRow)), rest];
    return isComplete() ? [empty('沒有即將到來的提醒', '打開一筆待辦，就能設定要在什麼時候提醒你。')] : [empty('提醒還沒查完', '查到之後會列在這裡。')];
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
        el('h1', { 'aria-label': `${fullDate(data.today, data.today)}` }, `${Number(data.today.slice(5, 7))} 月 星期${weekday(data.today)}`),
        el('p', {}, due ? `今天到期 ${due} 件` : '今天沒有到期的事')))];
  }
  const [title, text] = {
    overdue: ['逾期', '改個日期，或取消不做了。'],
    review: ['待回顧', '現在要做、再等等，還是算了？'],
    inbox: ['收件匣', '想清楚要做的，就把狀態改成待辦。'],
    reminders: ['提醒', '即將到來的提醒，以台北時間顯示。'],
    search: ['搜尋'],
  }[view];
  return [el('div', { class: 'title' }, el('h1', {}, title), text && el('p', {}, text)), view === 'search' && searchBox()].filter(Boolean);
}

// 提醒沒查完時，由使用者決定再查一次，從中斷的那一頁繼續。
export const retryReminders = () => moreReminders(enoughReminders);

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
  fillReminders();
  if (focused) $(`#list [data-id="${focused.dataset.id}"] .${part}`)?.focus({ preventScroll: true });

  const count = { today: data.groups.dueInPeriod.length, overdue: data.groups.overdue.length, review: data.groups.review.length, inbox: data.inbox.total };
  for (const button of document.querySelectorAll('nav button')) {
    if (button.dataset.view === view) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
    if (button.dataset.view in count) button.querySelector('small').textContent = count[button.dataset.view] || '';
  }
}

// 切換分頁。先以現有資料顯示，再於背景更新。
export function go(next) {
  view = next;
  pages = 1;
  render();
  scrollTo(0, 0);
  load();
}
