import { api, write } from './api.js';
import { $, STATUS, el, fullDate, isClosed, localTime, toast } from './ui.js';

const PAGE_SIZE = 100;
const RESULT = { Pending: '等待送出', Sent: '已送出', Unknown: '結果未知', Missed: '漏送', Cancelled: '已取消' };
const DELIVERY = { Pending: '還沒送出', Sent: '已送出', Unknown: '結果未知', Stopped: '沒有送出' };

const HOUR = 36e5;
const ACTION = {
  create: { submit: '設定提醒', done: '已設定提醒' },
  move: { submit: '儲存時間', done: '已改期' },
  snooze: { submit: '確定稍後提醒', done: '已改為稍後提醒' },
  cancel: { submit: '確定取消提醒', done: '已取消提醒' },
};

// 服務的訊息寫給 AI 看，這裡改成使用者看得懂的說法。沒有列出的錯誤沿用原訊息。
const PROBLEM = {
  VERSION_CONFLICT: '這個提醒剛被改過',
  TASK_CLOSED: '這筆待辦已經結束，要先改回待辦才能設定提醒。',
  REMINDER_NOT_PENDING: '這個提醒已經有結果，沒有可以取消的通知。',
  REMINDERS_DISABLED: '通知目前停用，不能設定提醒時間。請先到後台啟用，既有的提醒仍可查看與取消。',
  VALIDATION_FAILED: '這個時間已經過了，或日期不正確，請重新選擇。',
};
// 代表手上的內容已經過時的錯誤，須重新讀取。
const STALE = ['VERSION_CONFLICT', 'TASK_CLOSED', 'REMINDER_NOT_PENDING'];

// 目前開啟的內容。換成另一筆待辦時整個替換，較慢的舊回應以此辨識並作廢。
// draft 為進行中的一項異動，重畫時由它還原輸入，同一時間只有一項。
let sheet = null;
let attempts = 0;
let saved;

// 設定送出過異動後的處理，在關閉提醒畫面時執行。由入口提供，避免與清單互相匯入。
export function onReminderSaved(handler) {
  saved = handler;
}

// 提醒的時間。服務固定以台北時間回傳，直接取用，不受手機時區影響。
const moment = at => `${fullDate(at.slice(0, 10), sheet.today)} ${at.slice(11, 16)}`;

// 讀取一頁提醒，服務由舊到新排列。
const readPage = (taskId, page) => api(`/api/reminders?${new URLSearchParams({ taskId, pageSize: PAGE_SIZE, page })}`);
// 合併各頁。兩頁之間若有新增，同一筆可能出現兩次，因此以編號去重。
const merge = reminders => [...new Map(reminders.map(reminder => [reminder.id, reminder])).values()];

// 讀取待辦與它的全部提醒，已展開的頁一起重讀。
async function read(target) {
  const [{ task }, ...results] = await Promise.all([api(`/api/tasks/${target.taskId}`),
    ...Array.from({ length: target.pages }, (_, index) => readPage(target.taskId, index + 1))]);
  Object.assign(target, { task, reminders: merge(results.flatMap(result => result.items)), total: results[0].total, today: results[0].serverToday });
}

// 重新讀取並依編號找出草稿的提醒。改期會改變排序，提醒可能已移到還沒展開的頁，因此逐頁往後找，找到即停。
// 頁數以這一輪開始時的總數為限。草稿已放棄或換成另一筆時不再取頁，找不到時回傳 undefined。
// 新增沒有目標，待辦已結束時也不能改期，原因已經明確，兩者都不必往後找。
async function locate(target, draft) {
  await read(target);
  const last = Math.ceil(target.total / PAGE_SIZE);
  const needed = draft.kind === 'cancel' || draft.kind !== 'create' && !isClosed(target.task);
  let found = target.reminders.find(reminder => reminder.id === draft.id);
  while (needed && !found && target.pages < last && isCurrent(target, draft)) {
    const { items } = await readPage(target.taskId, target.pages + 1);
    target.pages++;
    target.reminders = merge([...target.reminders, ...items]);
    found = items.find(reminder => reminder.id === draft.id);
  }
  return found;
}

// 草稿是否仍在處理中。放棄、關閉、換成另一筆或登出後，較晚的回應都要作廢。
const isCurrent = (target, draft) => target === sheet && target.draft === draft;

// 開啟一筆待辦的提醒。一律重新讀取，等待期間若已開啟另一筆或登出就作罷。
export async function openReminders(taskId) {
  const target = sheet = { taskId, pages: 1, draft: null, saving: false, touched: false };
  try {
    await read(target);
  } catch (error) {
    if (target === sheet) toast(error.message);
    return;
  }
  if (target !== sheet) return;
  render();
  $('#reminders').showModal();
  $('#reminders').scrollTo(0, 0);
}

// 登出時關閉並清空，下一個帳號才不會看到先前的內容。
export function closeReminders() {
  sheet = null;
  $('#reminders').close();
  $('#reminders-body').replaceChildren();
}

// 更新內容與投遞結果。讀不到時保留原畫面並說明，quiet 為 true 時由呼叫端負責提示。
// 正在輸入時不重畫，內容若已過時，送出時會由版本檢查發現。
export async function refreshSheet({ quiet = false } = {}) {
  const target = sheet;
  if (!$('#reminders').open) return;
  try {
    await read(target);
  } catch (error) {
    if (target === sheet && !quiet) toast(`讀不到最新內容。${error.message}`, '重新讀取', refreshSheet);
    return;
  }
  if (target !== sheet || target.draft) return;
  const { id } = document.activeElement.closest('#reminders [data-id]')?.dataset ?? {};
  render();
  focusItem(id);
}

// 重畫會遺失焦點，因此移回原本的那一筆，找不到時移到標題。
const focusItem = id => ($(`#reminders [data-id="${id}"] button`) ?? $('#reminders-title')).focus();

// 儲存途中不關閉，結果才不會沒人看到。瀏覽器不允許連續攔下返回鍵，攔不住時在失敗後重新開啟。
$('#reminders .sheet-head button').addEventListener('click', () => { if (!sheet.saving) $('#reminders').close(); });
$('#reminders').addEventListener('cancel', event => { if (sheet.saving) event.preventDefault(); });
// 只要送出過就更新清單，不論結果。沒收到回應時，服務可能已經寫入。
// 關閉也代表放棄草稿，但儲存途中被關閉的要留著，失敗時才能還原。
$('#reminders').addEventListener('close', () => {
  if (sheet && !sheet.saving) sheet.draft = null;
  if (sheet?.touched) saved();
});

// 載入尚未列出的下一批。
async function more(event) {
  const target = sheet;
  event.target.disabled = true;
  target.pages++;
  try {
    await read(target);
  } catch (error) {
    target.pages--;
    toast(error.message);
  }
  if (target === sheet) render();
}

// 一次排程的投遞結果。已送出只代表通知服務接受；漏送通知是另外合併發出的一則，不可當成原提醒已送出。
const delivery = item => el('li', {}, [
  `${item.kind === 'Missed' ? '漏送通知，' : ''}排定 ${localTime(item.scheduledAtUtc)}：${DELIVERY[item.status]}`,
  item.attempts > 0 && `試了 ${item.attempts} 次`,
  item.lastError,
  item.nextAttemptAtUtc ? `下次嘗試 ${localTime(item.nextAttemptAtUtc)}` : item.status !== 'Sent' && '已停止重試',
].filter(Boolean).join('，'));

// 開始一項異動，reminder 為 null 代表新增。稍後提醒的時間在此決定並固定，重試才會是同一個內容。
// 已送出的以現在起算，還沒到的以原時間起算。時間只到秒，服務不接受毫秒。
function start(kind, reminder) {
  const from = reminder?.remindAt;
  const later = kind === 'snooze' && Math.floor((Math.max(Date.parse(from), Date.now()) + HOUR) / 1000) * 1000;
  sheet.draft = {
    kind, id: reminder?.id, version: reminder?.version, from: reminder && moment(from), attempt: ++attempts, error: '', conflict: null,
    lost: false, // 找不到目標的最新內容，查到之前不可送出
    date: kind === 'move' ? from.slice(0, 10) : '', time: kind === 'move' ? from.slice(11, 16) : '',
    later: later && `${new Date(later + 8 * HOUR).toISOString().slice(0, 19)}+08:00`, // 台北沒有日光節約，時差固定
  };
  render();
}

// 結束異動並回到列表。
function finish() {
  const { id } = sheet.draft;
  sheet.draft = null;
  render();
  focusItem(id);
}

// 放棄異動。先前沒收到回應時，服務可能已經寫入，因此重新讀取實際結果。
function back() {
  const { error } = sheet.draft;
  finish();
  if (error) refreshSheet();
}

// 找出目標的最新內容並與草稿核對。版本改用剛讀到的，但要由使用者再按一次才會送出。
// 已經沒有東西可取消時直接結束，不留下無法完成的表單。查不到時標示後停下，不可沿用舊內容或改到其他提醒。
// 回傳結果是否還需要顯示，期間已放棄時為 false。
async function check(target, draft) {
  try {
    const latest = await locate(target, draft);
    if (!isCurrent(target, draft)) return false;
    draft.lost = false;
    draft.error = PROBLEM[draft.code];
    // 結束待辦會連帶停用提醒並改變版本，服務因此先回版本衝突。真正的原因是待辦已結束，套用也不會成功。
    if (draft.kind !== 'cancel' && isClosed(target.task)) draft.error = PROBLEM.TASK_CLOSED;
    else if (draft.kind !== 'create' && !latest) {
      draft.lost = true;
      draft.error = '找不到這個提醒的最新內容，它可能剛又被改過。';
    } else if (draft.kind === 'cancel' && !canCancel(latest)) {
      draft.error += draft.code === 'VERSION_CONFLICT' ? `，目前是「${RESULT[latest.status]}」，沒有可以取消的通知。` : '';
      target.draft = null;
    } else if (draft.kind !== 'create' && draft.code === 'VERSION_CONFLICT') {
      draft.version = latest.version;
      draft.conflict = { theirs: latest, mine: draft.kind === 'cancel' ? '取消提醒' : moment(remindAt(draft)) };
    }
  } catch (problem) {
    draft.lost = draft.kind !== 'create';
    draft.error = problem.message;
    return isCurrent(target, draft);
  }
  return true;
}

// 使用者要求再找一次。查詢途中仍可放棄，關閉畫面也視為放棄，不再重新開啟。日期與時間要先填好才能比對。
async function recheck(event) {
  if (!event.target.form.reportValidity()) return;
  const target = sheet;
  const { draft } = target;
  event.target.disabled = true;
  event.target.textContent = '查詢中…';
  if (await check(target, draft)) settle(target, draft);
}

// 重畫核對後的結果。草稿已結束時改以短訊息說明，並回到那一筆。
function settle(target, draft) {
  render();
  if (target.draft) return;
  toast(draft.error);
  focusItem(draft.id);
}

// 儲存失敗時保留輸入，內容過時就先核對最新內容。
async function fail(target, error) {
  const { draft } = target;
  draft.error = PROBLEM[error.code] ?? error.message;
  // 稍後提醒的時間是固定的，表單沒有欄位可以重選。
  if (draft.later && error.code === 'VALIDATION_FAILED') draft.error = '這個時間已經過了，請返回後再按一次稍後提醒。';
  draft.conflict = null;
  if (STALE.includes(error.code)) {
    draft.code = error.code;
    await check(target, draft);
  }
  target.saving = false;
  if (target !== sheet) return;
  if (!$('#reminders').open) $('#reminders').showModal();
  settle(target, draft);
}

// 異動要送出的時間。
const remindAt = draft => draft.later || `${draft.date}T${draft.time}:00+08:00`;
// 還可能送出的才有東西可取消。
const canCancel = reminder => reminder.status === 'Pending' || reminder.status === 'Unknown';

// 送出目前的異動。失敗時保留輸入，相同內容再送會沿用原請求識別碼，由服務認出是同一次操作。
async function save(event) {
  event.preventDefault();
  const target = sheet;
  const { draft } = target;
  if (draft.lost) return;
  const { kind, id, version: expectedVersion, attempt } = draft;
  target.saving = target.touched = $('#reminders-body').inert = true; // 鎖到重畫為止，途中的輸入才不會無聲消失
  event.submitter.textContent = '儲存中…';
  try {
    if (kind === 'create') await write('POST', '/api/reminders', { taskId: target.taskId, remindAt: remindAt(draft) }, attempt);
    else await write('PATCH', `/api/reminders/${id}`, { expectedVersion, ...(kind === 'cancel' ? { cancel: true } : { remindAt: remindAt(draft) }) });
  } catch (error) {
    await fail(target, error);
    return;
  }
  target.saving = false;
  toast(ACTION[kind].done);
  try {
    await read(target);
  } catch {
    toast(`${ACTION[kind].done}，但讀不到最新內容。`, '重新讀取', refreshSheet);
  }
  if (isCurrent(target, draft)) finish(); // 重讀途中可能已關閉畫面
  if (!$('#reminders').open) saved(); // 途中被返回鍵關閉時，清單是在寫入完成前更新的
}

// 一項異動的表單。取消與稍後提醒先說明結果，確認後才送出。
function form(draft) {
  const input = (name, label, type) => el('div', {}, el('label', { for: `remind-${name}` }, label),
    el('input', { id: `remind-${name}`, type, required: true, max: type === 'date' && '9999-12-31', value: draft[name], oninput: event => { draft[name] = event.target.value; } }));
  const { conflict } = draft;
  const side = (label, value) => el('div', {}, el('dt', {}, label), el('dd', {}, value));
  return el('form', { class: 'change', onsubmit: save },
    draft.id && !isListed(draft) && el('p', {}, `原定 ${draft.from} 的提醒`),
    conflict && el('div', { class: 'conflict', role: 'alert' }, el('h3', {}, draft.error),
      el('dl', {}, side('目前內容', `${moment(conflict.theirs.remindAt)}，${RESULT[conflict.theirs.status]}`), side('你送出的', conflict.mine))),
    draft.kind === 'snooze' ? el('p', {}, `改到 ${moment(draft.later)} 再提醒。`)
      : draft.kind === 'cancel' ? el('p', {}, '停止這個提醒。已經送出的通知無法收回。')
        : el('div', { class: 'pair' }, input('date', '提醒日期', 'date'), input('time', '提醒時間', 'time')),
    draft.error && !conflict && el('p', { class: 'error', role: 'alert' }, draft.error),
    el('div', { class: 'actions' }, el('button', { type: 'button', class: 'second', onclick: back }, conflict ? '保留目前內容' : draft.lost ? '放棄' : '返回'),
      draft.lost ? el('button', { type: 'button', class: 'primary', onclick: recheck }, '重新查詢')
        : el('button', { type: 'submit', class: 'primary' }, conflict ? '仍要套用我的修改' : ACTION[draft.kind].submit)));
}

// 草稿可以放在所屬的那一筆下方。找不到最新內容，或背景更新後已不在這幾頁時，改放在列表上方，輸入才不會消失。
const isListed = draft => !draft.lost && sheet.reminders.some(reminder => reminder.id === draft.id);

// 一筆提醒可做的異動。改期與稍後提醒也適用於已有結果的提醒，取消只適用於還可能送出的。
function actions(reminder) {
  const button = (kind, label) => el('button', { type: 'button', 'aria-label': `${label}：${moment(reminder.remindAt)}`, onclick: () => start(kind, reminder) }, label);
  return el('div', { class: 'links' }, !isClosed(sheet.task) && [button('move', '改期'), button('snooze', '稍後提醒')],
    canCancel(reminder) && button('cancel', '取消提醒'));
}

// 一筆提醒。上方是目前的排程與狀態，下方是歷次投遞。有異動進行中時不列其他操作，輸入才不會被換掉。
// 時間已過仍在等待的，不可說成還沒到時間。
function row(reminder) {
  const late = reminder.status === 'Pending' && Date.parse(reminder.remindAt) <= Date.now();
  return el('li', { 'data-id': reminder.id },
    el('p', { class: 'when' }, el('b', {}, moment(reminder.remindAt)),
      el('span', { class: late || reminder.status === 'Unknown' || reminder.status === 'Missed' ? 'late' : null }, late ? '時間已過，還沒送出' : RESULT[reminder.status])),
    reminder.deliveries.length > 0 && el('ul', { class: 'deliveries' }, reminder.deliveries.map(delivery)),
    sheet.draft?.id === reminder.id && isListed(sheet.draft) ? form(sheet.draft) : !sheet.draft && actions(reminder));
}

// 依目前內容重畫，只換內容區。短訊息也放在這個對話框，一起換掉就看不到了。
// 等待送出的依時間先後，其餘由新到舊。
function render() {
  const { task, reminders, total, draft } = sheet;
  const waiting = reminders.filter(reminder => reminder.status === 'Pending');
  const past = reminders.filter(reminder => reminder.status !== 'Pending').reverse();
  const group = (title, items) => items.length > 0 && el('section', {}, el('h2', {}, title, el('span', {}, `${items.length} 個`)), el('ul', { class: 'reminders' }, items.map(row)));
  $('#reminders-body').inert = false;
  $('#reminders-body').replaceChildren(
    el('div', { class: 'about' }, el('p', {}, el('b', {}, task.title)),
      el('p', { class: 'hint' }, '時間都是台北時間。已送出代表通知服務接受了，不代表手機已經顯示。'),
      !total && el('p', {}, '還沒有設定提醒。'),
      draft && !isListed(draft) ? form(draft)
        : isClosed(task) ? el('p', {}, `這筆${STATUS[task.status]}，要先改回待辦才能設定提醒。`)
          : !draft && el('button', { type: 'button', class: 'second', onclick: () => start('create', null) }, '新增提醒')),
    // 服務由舊到新分頁，還沒載入的一定是較晚的，因此放在最上方。
    ...[total > reminders.length && el('button', { type: 'button', class: 'more', onclick: more }, `載入其餘 ${total - reminders.length} 個較晚的提醒`),
      group('等待送出', waiting), group('先前的提醒', past)].filter(Boolean));
  // 換掉內容後焦點會遺失。查不到時能做的只有再查一次
  if (draft) $(draft.lost ? '#reminders form .primary' : '#reminders form :is(input, button)').focus();
}
