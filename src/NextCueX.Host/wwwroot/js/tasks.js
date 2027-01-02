import { api, setStatus } from './api.js';
import { filterQuery, openStatuses } from './filter.js';
import { isPicking, pickBox, quickActions, resetOrganizer, showPicked, strayDraft } from './organize.js';
import { openReminders } from './reminder-sheet.js';
import { isComplete, moreReminders, nextReminders, refreshReminders, reminderError, upcoming } from './reminders.js';
import { $, addDays, clientName, el, fullDate, isClosed, nearDate, reminderNote, toast, weekday } from './ui.js';

const PAGE_SIZE = 50;

let view = currentView();
let pages = 1;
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
  return document.querySelector(`nav :is([data-view="${CSS.escape(name)}"], [href="#${CSS.escape(name)}"])`) ? name : 'today';
}

// 搜尋分頁下的檢視，各自查詢全部資料。日期以服務的今天為準，停在頁面上跨日也不會用到舊的日期。
const SEARCHES = {
  search: filterQuery,
  week: today => ({ params: [...openStatuses, ['dueFrom', today], ['dueTo', addDays(today, 6)]], title: `${fullDate(today, today)}至 ${fullDate(addDays(today, 6), today)}` }),
  waiting: () => ({ params: [['status', 'Waiting']], title: '等待中' }),
  progress: () => ({ params: [['status', 'InProgress']], title: '進行中' }),
  done: () => ({ params: [['status', 'Done']], title: '已完成' }),
  projects: () => ({ path: '/api/workspace/tasks', params: [['view', 'projects']] }),
};

// 取得前幾頁並合併，重新整理時才能維持已展開的筆數。只有目前的分頁會展開，其餘取第一頁供切換與計數。
// 兩頁之間若有異動，同一筆可能出現兩次，因此以編號去重。
async function fetchList(name, path, params) {
  const results = await Promise.all(Array.from({ length: name === view ? pages : 1 }, (_, index) =>
    api(`${path}?${new URLSearchParams([...params, ['pageSize', PAGE_SIZE], ['page', index + 1]])}`)));
  const items = [...new Map(results.flatMap(result => result.items).map(task => [task.id, task])).values()];
  return { items, total: results[0].total, today: results[0].serverToday };
}

// 搜尋分頁下目前的檢視。記下屬於哪個檢視，切換後才不會把前一個的內容當成結果。
async function fetchFound(name, today) {
  const { path = '/api/tasks', params, title } = SEARCHES[name](today);
  return { name, title, ...await fetchList(name, path, params) };
}

// 摘要讀不到時只影響今天，其他清單仍可使用。token 失效則整個作廢。
async function fetchSummary() {
  try {
    return await api('/api/summary');
  } catch (error) {
    if (error.code === 'UNAUTHORIZED') throw error;
    return { error };
  }
}

let latestLoad = 0;

// 重新讀取畫面需要的資料。連續觸發時只採用最後一次，避免較慢的舊回應蓋掉新內容。
export async function load() {
  const current = ++latestLoad;
  const target = view;
  try {
    const review = fetchList('review', '/api/workspace/tasks', [['view', 'review']]);
    const [summary, reviewed, overdue, inbox, changes, found] = await Promise.all([
      fetchSummary(),
      review,
      fetchList('overdue', '/api/workspace/tasks', [['view', 'overdue']]),
      fetchList('inbox', '/api/tasks', [['status', 'Inbox']]),
      api('/api/changes'),
      target === 'week' ? review.then(({ today }) => fetchFound(target, today)) : target in SEARCHES ? fetchFound(target) : null,
    ]);
    if (current !== latestLoad) return;
    const groups = summary.error ? null : Object.fromEntries(summary.groups.map(group => [group.group, group.items]));
    data = {
      today: reviewed.today, groups, review: reviewed, overdue, inbox, found, me: changes.client,
      changes: new Map(changes.items.map(change => [change.taskId, change])),
    };
    const names = new Set([...Object.values(groups ?? {}), ...[reviewed, overdue, inbox, found].map(list => list?.items ?? [])].flat().map(task => task.project).filter(Boolean));
    $('#project-names').replaceChildren(...[...names].map(name => el('option', { value: name })));
    $('#login').hidden = true;
    $('#app').hidden = false;
    render();
    refreshReminders(enoughReminders); // 待辦先顯示，提醒查到後再補上
    if (summary.error && view === 'today') toast(summary.error.message, '重試', load); // 其他清單不受影響，不必遮住內容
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

// 一筆待辦的列。圓圈直接完成，其餘範圍開啟編輯，右側展開快捷操作。選取模式改為整列勾選。
function row(task) {
  const date = task.dueDate ?? task.dueAt?.slice(0, 10);
  const due = date && [nearDate(date, data.today), task.dueAt?.slice(11, 16), task.timeZone !== 'Asia/Taipei' && `（${task.timeZone}）`, task.isOverdue && '到期'].filter(Boolean).join(' ');
  const content = [el('b', {}, task.title),
    el('span', { class: 'facts' },
      task.priority === 'High' && el('span', { class: 'late' }, '重要'),
      due && el('span', { class: task.isOverdue ? 'late' : null }, due),
      el('span', { class: 'remind', hidden: true }),
      task.dateHint && el('span', {}, `你說「${task.dateHint}」`),
      task.project && el('span', {}, task.project),
      recentChange(task) && el('span', { class: 'ai' }, recentChange(task)))];
  return el('li', { class: `item${isClosed(task) ? ' closed' : ''}`, 'data-id': task.id }, isPicking() ? [pickBox(task), el('label', { class: 'open', for: `pick-${task.id}` }, content)] : [
    el('button', { type: 'button', class: 'done', 'aria-label': `${isClosed(task) ? '重新開啟' : '完成'}「${task.title}」`, onclick: event => toggle(task, event) }),
    el('button', { type: 'button', class: 'open', onclick: () => openTask(task.id) }, content),
    ...quickActions(task)]);
}

// 總覽的一筆提醒，點選後開啟所屬的待辦。
const reminderRow = reminder => el('li', { class: 'item', 'data-id': reminder.id },
  el('button', { type: 'button', class: 'open', onclick: () => openTask(reminder.taskId) },
    el('b', {}, reminder.taskTitle),
    el('span', { class: 'facts' }, el('span', {}, reminderTime(reminder)))),
  el('button', { type: 'button', class: 'adjust', 'aria-label': `調整「${reminder.taskTitle}」的提醒`, onclick: () => openReminders(reminder.taskId) }, '調整'));

let settling = false;

// 整理後清單會上移，手指可能落在另一筆的圓圈，因此清單更新後片刻內不接受點擊。鍵盤依焦點操作，不受影響。
export function settle() {
  settling = true;
  clearTimeout(settle.timer);
  settle.timer = setTimeout(() => { settling = false; }, 400);
}

// 切換完成狀態。以清單上的版本送出，內容過時就不會寫入。
async function toggle(task, event) {
  if (settling && event.detail > 0) return;
  try {
    const closing = !isClosed(task);
    const result = await setStatus(task, closing ? 'Done' : 'Todo');
    await load();
    settle();
    const title = task.title.length > 20 ? `${task.title.slice(0, 20)}…` : task.title;
    if (closing) toast(`已完成「${title}」${reminderNote(result)}`, '復原', () => undo(task.status, result));
    else toast(`已重新開啟「${title}」，回到待辦`);
  } catch (error) {
    if (error.code === 'VERSION_CONFLICT') await load();
    toast(error.code === 'VERSION_CONFLICT' ? '這筆剛被改過，清單已更新。確認後再按一次。' : error.message);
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
// 一組待辦。分批顯示時，標題仍寫總件數，不知道總數時由呼叫端說明。
const section = (title, tasks, count = `${tasks.length} 件`) => el('section', {},
  el('h2', {}, title, el('span', {}, count)), el('ul', {}, tasks.map(row)));

// 尚有未顯示的項目時提供下一批。
const more = list => list.total > list.items.length && el('button', { type: 'button', class: 'more', onclick: () => { pages++; load(); } },
  `再顯示 ${Math.min(PAGE_SIZE, list.total - list.items.length)} 件`);

// 搜尋分頁下一個檢視的結果。還沒查到時留白，不可說成沒有。
function found(title, text) {
  if (data.found?.name !== view) return [];
  return data.found.total ? [section(data.found.title, data.found.items, `${data.found.total} 件`), more(data.found)] : [empty(title, text)];
}

const VIEWS = {
  // 逾期另有分頁，這裡只列今天要處理的，沒有內容的組別不顯示。
  today() {
    if (!data.groups) return [empty('讀不到今天的安排', '其他分頁仍可使用。'), el('button', { type: 'button', class: 'more', onclick: load }, '再讀一次')];
    const shown = [['dueInPeriod', '今天到期'], ['inProgress', '進行中'], ['waiting', '等待中']].filter(([group]) => data.groups[group].length);
    return shown.length ? shown.map(([group, title]) => section(title, data.groups[group])) : [empty('今天沒有安排', '想到什麼就按新增，或直接跟 ChatGPT 說。')];
  },
  overdue: () => [data.overdue.total ? rows(data.overdue.items) : empty('沒有逾期的事', '過了期限還沒完成的事會出現在這裡。'), more(data.overdue)],
  review: () => [data.review.total ? rows(data.review.items) : empty('沒有待回顧的事', '設定了回顧日的事，到那天會出現在這裡。'), more(data.review)],
  inbox: () => [data.inbox.total ? rows(data.inbox.items) : empty('收件匣是空的', '還沒整理的想法會先放在這裡。'), more(data.inbox)],
  // 沒輸入條件時列出所有未完成，讓沒有日期的事也找得到。
  search: () => found('找不到符合的事', '換個關鍵字或狀態。專案名稱要完全相同。'),
  week: () => found('這七天沒有到期的事', '今天起七天內到期、還沒完成的事會出現在這裡。'),
  waiting: () => found('沒有在等的事', '狀態改成等待中的事會出現在這裡。'),
  progress: () => found('沒有進行中的事', '狀態改成進行中的事會出現在這裡。'),
  done: () => found('還沒有完成的事', '完成的事會出現在這裡。'),
  // 同專案在服務端已相鄰。還有下一頁時，最後一組可能還沒列完，不可把已顯示的件數當成總數。
  projects() {
    if (data.found?.name !== view) return [];
    const { items, total } = data.found;
    if (!total) return [empty('沒有未完成的事', '未完成的事會依專案列在這裡。')];
    const groups = [...Map.groupBy(items, task => task.project)];
    return [...groups.map(([project, tasks], index) => section(project ?? '沒有專案', tasks,
      index === groups.length - 1 && total > items.length ? `已顯示 ${tasks.length} 件` : undefined)), more(data.found)];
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
    const due = data.groups?.dueInPeriod.length;
    return [el('div', { class: `leaf${weekday(data.today) === '日' ? ' sunday' : ''}` },
      el('span', { class: 'day', 'aria-hidden': 'true' }, String(day)),
      el('div', {},
        el('h1', { 'aria-label': `${fullDate(data.today, data.today)}` }, `${Number(data.today.slice(5, 7))} 月 星期${weekday(data.today)}`),
        data.groups && el('p', {}, due ? `今天到期 ${due} 件` : '今天沒有到期的事')))];
  }
  const [title, text] = {
    overdue: ['逾期', '改個日期，或取消不做了。'],
    review: ['待回顧', '現在要做、再等等，還是算了？'],
    inbox: ['收件匣', '想清楚要做的，就把狀態改成待辦。'],
    reminders: ['提醒', '即將到來的提醒，以台北時間顯示。'],
  }[view] ?? ['搜尋'];
  return [el('div', { class: 'title' }, el('h1', {}, title), text && el('p', {}, text))];
}

// 提醒沒查完時，由使用者決定再查一次，從中斷的那一頁繼續。
export const retryReminders = () => moreReminders(enoughReminders);

// 篩選條件改變後從第一頁重新查詢。先重畫以離開選取模式，查詢較慢或失敗時，舊畫面才不會留著無法使用的勾選。
export function filterChanged() {
  pages = 1;
  resetOrganizer();
  render();
  load();
}

// 依目前資料重畫。檢視標籤與篩選欄位固定在頁面上，只切換顯示，輸入途中才不會失去焦點。
export function render() {
  const searching = view in SEARCHES;
  $('#top').replaceChildren(...head());
  $('#views').hidden = !searching;
  $('#filter').hidden = view !== 'search';
  const active = document.activeElement;
  const focused = active.closest('#list [data-id]');
  $('#list').replaceChildren(...VIEWS[view]().filter(Boolean));
  $('#list').prepend(...strayDraft());
  fillReminders();
  showPicked();
  // 填寫中的表單會沿用，其餘元素都已換新，改到同一筆的相同位置。
  if (focused) (active.isConnected ? active : $(`#list [data-id="${focused.dataset.id}"] .${active.className || 'act'}`))?.focus({ preventScroll: true });

  const count = { today: data.groups?.dueInPeriod.length, overdue: data.overdue.total, review: data.review.total, inbox: data.inbox.total };
  for (const tab of document.querySelectorAll('nav :is(button, a)')) {
    const name = tab.dataset.view ?? tab.hash.slice(1);
    if (name === view || tab.dataset.view === 'search' && searching) tab.setAttribute('aria-current', 'page');
    else tab.removeAttribute('aria-current');
    if (name in count) tab.querySelector('small').textContent = count[name] || '';
  }
}

// 切換分頁。先以現有資料顯示，再於背景更新。
export function go(next) {
  view = next;
  pages = 1;
  resetOrganizer();
  render();
  scrollTo(0, 0);
  $('#views [aria-current]')?.scrollIntoView({ block: 'nearest', inline: 'center' });
  load();
}
