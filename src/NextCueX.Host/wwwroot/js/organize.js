import { api, setStatus, write } from './api.js';
import { differences, toForm } from './conflict.js';
import { $, STATUS, addDays, el, fullDate, isClosed, pastNote, reminderNote, toast, zonedTime } from './ui.js';

// 服務的訊息寫給 AI 看，這裡改成使用者看得懂的說法。沒有列出的錯誤沿用原訊息。
const REASON = {
  VERSION_CONFLICT: '這筆剛被改過，還沒有修改。',
  SOMEDAY_DUE_CONFLICT: '「以後再說」不能有期限，要先清除期限或改成其他狀態。',
  INVALID_STATUS_TRANSITION: '這筆已經結束，要先改回待辦。',
};
const OUTCOMES = { done: '已完成修改', failed: '沒有修改', unknown: '不確定有沒有改到', skipped: '還沒送出' };
// 沒收到完整回應，無法確定服務是否已寫入。
const LOST = ['OFFLINE', 'UNEXPECTED'];

const dialog = $('#batch');
let list;
let menu = null; // 展開快捷操作的待辦。moving 為移專案的草稿，重畫清單時沿用它的表單，輸入才不會遺失
let selected = null; // 選取中的待辦，以勾選當時的內容為準。null 代表不在選取模式
let job = null; // 進行中的批次
let session = 0; // 登出時遞增，用來辨識屬於前一個帳號的結果

// 連接清單。data 取得資料，load 重新讀取，render 只重畫，settle 避免清單上移後誤觸下一筆。由入口提供，避免互相匯入。
export function connectOrganizer(source) {
  list = source;
}

// 是否在選取模式，清單依此改為整列勾選。
export const isPicking = () => selected !== null;

// 切換檢視或條件時收起快捷操作並清除選取，看不見的待辦才不會被一起修改。
export function resetOrganizer() {
  menu = selected = null;
}

// 登出時一併關閉批次畫面並清空內容，進行中的批次也就此作廢。
export function closeOrganizer() {
  resetOrganizer();
  session++;
  job = null;
  dialog.close();
  $('#batch-body').replaceChildren();
}

// 顯示給使用者的失敗原因。
const reason = error => REASON[error.code] ?? error.message;

// 將焦點移到一筆待辦。該筆已不在清單上時移到頁面標題，鍵盤與朗讀才不會回到頁面開頭。
function focusCard(id, part) {
  const target = $(`#list [data-id="${id}"] .${part}`) ?? $('#top h1');
  if (target.matches('h1')) target.tabIndex = -1;
  target.focus({ preventScroll: true });
}

// 局部修改一筆待辦，以使用者看到的版本送出。
const update = (task, patch, clearFields = []) => write('PATCH', `/api/tasks/${task.id}`, { expectedVersion: task.version, patch, clearFields });

// 將期限改到指定日期。含時刻的保留原時區與當地時刻，純日期不補時刻。設定期限後時間原話不再需要，與編輯畫面相同。
async function setDue(task, date) {
  const clear = task.dateHint ? ['dateHint'] : [];
  if (!task.dueAt) return update(task, { dueDate: date }, clear);
  return update(task, { dueAt: zonedTime(date, task.dueAt.slice(11, 19), task.timeZone, list.data().today) }, clear);
}

// 送出一項快捷操作。成功後收起，失敗時維持展開，內容過時則先更新清單，由使用者確認後再按。
// 不確定有沒有寫入時也收起，只提供重送原請求。清單可能已是新內容，再按一次「延一週」會延成兩週。
async function quick(task, send, describe) {
  const node = menu?.task.id === task.id ? menu.node : null;
  if (node) node.inert = true;
  const close = () => { if (menu?.task.id === task.id) menu = null; };
  try {
    const result = await send(task);
    close();
    await list.load();
    list.settle();
    toast(describe(result));
  } catch (error) {
    if (node) node.inert = false;
    if (LOST.includes(error.code)) {
      close();
      list.render();
      toast(`不確定有沒有改到。${error.message}`, '再試一次', () => quick(task, send, describe));
      clearTimeout(toast.timer); // 確認結果前一直留著
    } else {
      if (error.code === 'VERSION_CONFLICT') await list.load();
      toast(error.code === 'VERSION_CONFLICT' ? '這筆剛被改過，清單已更新。確認後再按一次。' : reason(error));
    }
  }
  if (isIdle(task.id)) focusCard(task.id, 'act');
}

// 焦點不在其他地方。等待結果的期間可能已在另一筆輸入，不可搶走焦點。
function isIdle(id) {
  const active = document.activeElement;
  return active === document.body || active.closest(`#list [data-id="${id}"]`) !== null;
}

// 改期限並說明結果，以服務回傳的內容為準。
const postpone = (task, date) => quick(task, () => setDue(task, date), result => {
  const { dueDate, dueAt } = result.task;
  return `期限改到 ${fullDate(dueDate ?? dueAt.slice(0, 10), list.data().today)}${dueAt ? ` ${dueAt.slice(11, 16)}` : ''}${task.dateHint ? '，時間原話已移除' : ''}${pastNote(result)}`;
});

// 開始移專案。保留開啟時的待辦，清單在填寫期間更新也不換用新版本，別人的修改才不會被默默覆蓋。
// latest 為衝突後讀到的最新內容，使用者看過差異再按一次，才以它的版本送出。
function startMove(task) {
  const input = el('input', { id: 'quick-project', list: 'project-names', autocomplete: 'off', enterkeyhint: 'done', value: task.project });
  const draft = { saved: task, latest: null, error: '', input, node: el('form', { class: 'quick', onsubmit: event => {
    event.preventDefault();
    move(draft);
  } }) };
  menu.moving = draft;
  showMove(draft);
  list.render();
  input.focus();
}

// 依草稿目前的狀況重畫表單，輸入欄沿用同一個。
function showMove(draft) {
  const { saved, latest, error, input, node } = draft;
  node.replaceChildren(...[
    latest ? el('div', { class: 'conflict', role: 'alert' }, el('h3', { tabindex: -1 }, error),
      differences({ saved: toForm(saved), mine: { project: input.value.trim() }, theirs: toForm(latest), today: list.data().today }))
      : error && el('p', { class: 'error', role: 'alert' }, error),
    el('label', { for: input.id }, '專案'), input,
    el('button', { type: 'submit' }, latest ? '仍要套用我的修改' : '移過去'),
    el('button', { type: 'button', onclick: () => cancelMove(draft) }, latest ? '保留目前內容' : '取消'),
  ].filter(Boolean));
}

// 放棄草稿。先前沒收到回應時，服務可能已經寫入，因此重新讀取實際結果。
function cancelMove({ saved, error }) {
  menu = null;
  list.render();
  focusCard(saved.id, 'act');
  if (error) list.load();
}

// 送出移專案，留空代表移出。失敗時保留草稿，相同內容再送會沿用原請求識別碼，不會重複修改。
async function move(draft) {
  const { saved, latest, input, node } = draft;
  const current = session;
  const project = input.value.trim();
  const task = latest ?? saved;
  node.inert = true;
  try {
    await (project ? update(task, { project }) : update(task, undefined, ['project']));
  } catch (error) {
    await failMove(draft, error, current);
    return;
  }
  if (current !== session) return;
  if (menu?.moving === draft) menu = null;
  await list.load();
  if (current !== session) return;
  list.settle();
  toast(project ? `已移到「${project}」` : '已移出專案');
  if (isIdle(saved.id)) focusCard(saved.id, 'act');
}

// 保留草稿並說明原因。內容過時就讀取最新內容供比對，讀不到時維持原版本，再送仍會被擋下而不會覆蓋。
// 其他失敗沿用原本比對的版本，再送才會是同一個請求。
async function failMove(draft, error, current) {
  const { saved, input, node } = draft;
  draft.error = LOST.includes(error.code) ? `不確定有沒有改到。${error.message}` : reason(error);
  if (error.code === 'VERSION_CONFLICT') {
    draft.latest = null;
    try {
      draft.latest = (await api(`/api/tasks/${saved.id}`)).task;
    } catch (problem) {
      draft.error += `讀不到目前內容：${problem.message}`;
    }
  }
  if (current !== session) return;
  node.inert = false;
  if (menu?.moving !== draft) { // 等待期間已離開這張清單，沒有地方可顯示草稿，改為更新清單以呈現實際結果
    await list.load();
    if (current === session) toast(`「${saved.title}」的專案：${draft.error}`);
    return;
  }
  const idle = isIdle(saved.id);
  showMove(draft);
  list.render();
  if (idle) (node.querySelector('h3') ?? input).focus();
  if (draft.latest) await list.load(); // 清單也換成比對的內容
}

// 填寫中的待辦因重新整理而離開清單時，另外列在清單上方，草稿才不會無聲消失。須在清單重畫後呼叫。
export function strayDraft() {
  const draft = menu?.moving;
  if (!draft || draft.node.isConnected) return [];
  return [el('section', { class: 'stray', 'data-id': draft.saved.id }, el('h2', {}, draft.saved.title),
    el('p', { class: 'hint' }, '這筆已不在目前的清單上，還沒送出的專案保留在這裡。'), draft.node)];
}

// 展開後的操作。已結束的待辦只能選取，要先重新開啟才能整理。
function actions(task) {
  const button = (name, onclick) => el('button', { type: 'button', onclick }, name);
  const { today } = list.data();
  return el('div', { class: 'quick' },
    !isClosed(task) && [
      button('明天', () => postpone(task, addDays(today, 1))),
      button('延一週', () => postpone(task, addDays(task.dueDate ?? task.dueAt?.slice(0, 10) ?? today, 7))),
      task.priority !== 'High' && button('設為重要', () => quick(task, current => update(current, { priority: 'High' }), () => '已設為重要')),
      button('移專案', () => startMove(task)),
    ],
    button('選取多筆', () => { selected = new Map([[task.id, task]]); menu = null; list.render(); focusCard(task.id, 'pick'); }));
}

// 一筆待辦的快捷操作按鈕，展開時附上操作。清單更新後改用最新的版本，因為使用者看到的就是新內容。
export function quickActions(task) {
  const open = menu?.task.id === task.id;
  if (open) Object.assign(menu, { task, node: menu.moving?.node ?? actions(task) });
  return [el('button', { type: 'button', class: 'act', 'aria-expanded': String(open), 'aria-label': `整理「${task.title}」`, onclick: () => {
    menu = open ? null : { task };
    list.render();
  } }, '⋯'), open && menu.node];
}

// 選取模式的核取方塊。版本以勾選當時為準，之後被改過就會列為衝突，而不是默默覆蓋。
export const pickBox = task => el('input', { type: 'checkbox', class: 'pick', id: `pick-${task.id}`, checked: selected.has(task.id), onchange: event => {
  if (event.target.checked) selected.set(task.id, task);
  else selected.delete(task.id);
  showPicked();
} });

// 選取模式以批次操作取代底部分頁。
export function showPicked() {
  const picking = isPicking();
  $('#picked').hidden = !picking;
  $('#tabs').hidden = $('#add').hidden = picking;
  if (!picking) return;
  $('#picked span').textContent = `已選 ${selected.size} 筆`;
  for (const button of document.querySelectorAll('#picked [data-change]')) button.disabled = !selected.size;
}

// 開啟批次畫面，先列出要修改的待辦，選好內容並確認後才送出。前一批還在送出時，回到它的進度。
function openBatch(kind) {
  if (!job?.running) {
    job = { kind, items: [...selected.values()].map(task => ({ task, title: task.title })), running: false };
    showConfirm();
  }
  dialog.showModal();
}

// 確認畫面。不預選內容，避免沒看清楚就送出。
function showConfirm() {
  const { kind, items } = job;
  const status = kind === 'status';
  $('#batch-title').textContent = `改 ${items.length} 筆的${status ? '狀態' : '期限'}`;
  const input = status
    ? el('select', { id: 'batch-value', required: true }, el('option', { value: '' }, '請選擇'), Object.entries(STATUS).map(([value, name]) => el('option', { value }, name)))
    : el('input', { id: 'batch-value', type: 'date', required: true, max: '9999-12-31' });
  $('#batch-body').replaceChildren(el('form', { onsubmit: event => {
    event.preventDefault();
    job.value = input.value;
    run(items);
  } },
  el('label', { for: 'batch-value' }, status ? '改成' : '改到'), input,
  !status && el('p', { class: 'hint' }, '有時刻的會保留原本的時刻，只改日期。'),
  el('ul', {}, items.map(({ title }) => el('li', {}, title))),
  el('button', { type: 'submit', class: 'primary' }, `確定修改 ${items.length} 筆`)));
}

// 依序送出，每筆各自成功或失敗，已成功的不會因為後面失敗而復原。
// 沒有權限、遇到限流或收不到回應時停止，其餘留待使用者決定，避免逐筆等到逾時。
async function run(items) {
  const current = job;
  const { kind, value } = current;
  current.running = true;
  current.stopped = null;
  for (const item of items) item.state = 'skipped';
  for (const [index, item] of items.entries()) {
    $('#batch-body').replaceChildren();
    $('#batch-progress').textContent = `正在修改第 ${index + 1} 筆，共 ${items.length} 筆…`;
    try {
      const result = await (kind === 'status' ? setStatus(item.task, value) : setDue(item.task, value));
      if (job !== current) return; // 已登出，其餘不可用下一個帳號送出
      Object.assign(item, { state: 'done', note: (kind === 'status' ? reminderNote(result) : pastNote(result)).slice(1), detail: null });
      selected?.delete(item.task.id);
    } catch (error) {
      if (job !== current) return;
      if (error.code === 'RATE_LIMITED') {
        current.stopped = error;
        break;
      }
      Object.assign(item, { state: LOST.includes(error.code) ? 'unknown' : 'failed', note: reason(error) });
      if (error.code === 'VERSION_CONFLICT') await compare(item, current);
      if (job !== current) return;
      if (item.state === 'unknown' || error.code === 'FORBIDDEN') {
        current.stopped = error;
        break;
      }
    }
  }
  await list.load();
  if (job !== current) return;
  current.running = false;
  showOutcome();
  if (!dialog.open) dialog.showModal(); // 途中被返回鍵關閉時，仍須看到結果
}

// 讀取最新內容並列出差異。看過差異後仍勾選的，下次才以最新版本送出。讀不到時維持原版本，不會覆蓋。
async function compare(item, { kind, value }) {
  try {
    const { task } = await api(`/api/tasks/${item.task.id}`);
    item.detail = differences({ saved: toForm(item.task), mine: { [kind === 'status' ? 'status' : 'dueDate']: value }, theirs: toForm(task), today: list.data().today });
    if (selected?.has(task.id)) selected.set(task.id, task);
  } catch (error) {
    item.note = `這筆剛被改過，還沒有修改。讀不到目前內容：${error.message}`;
  }
}

// 分開列出各種結果。沒有權限時再試也不會成功，不提供重試。
function showOutcome() {
  const { items, stopped } = job;
  const rest = items.filter(item => item.state === 'unknown' || item.state === 'skipped');
  $('#batch-progress').textContent = `${items.filter(item => item.state === 'done').length} 筆已修改，共 ${items.length} 筆。${stopped?.code === 'RATE_LIMITED' ? stopped.message : ''}`;
  $('#batch-body').replaceChildren(
    ...Object.entries(OUTCOMES).map(([state, title]) => [title, items.filter(item => item.state === state)]).filter(([, group]) => group.length)
      .map(([title, group]) => el('section', {}, el('h2', {}, title, el('span', {}, `${group.length} 筆`)),
        el('ul', {}, group.map(({ title, note, detail }) => el('li', {}, el('b', {}, title), note && el('p', { class: 'hint' }, note), detail))))),
    ...(rest.length && stopped?.code !== 'FORBIDDEN' ? [el('button', { type: 'button', class: 'primary', onclick: () => run(rest) }, `再試這 ${rest.length} 筆`)] : []));
  $('#batch-title').focus(); // 換掉內容後焦點會遺失
}

// 送出途中不關閉，結果才不會在看到之前消失。
dialog.addEventListener('cancel', event => { if (job?.running && event.cancelable) event.preventDefault(); });
// 看過結果後，已不在清單上的不再勾選，否則會留下看不見的選取。只是返回時維持原本的選取。
dialog.addEventListener('close', () => {
  if (!job || job.running) return;
  const { id } = job.items[0].task;
  if (selected && job.items.some(item => item.state)) {
    for (const id of selected.keys()) if (!$(`#pick-${id}`)) selected.delete(id);
    if (!selected.size) selected = null;
  }
  job = null;
  $('#batch-progress').textContent = '';
  list.render();
  if (!isPicking()) focusCard(id, 'act'); // 開啟批次的按鈕已隱藏
});
$('#batch .sheet-head button').addEventListener('click', () => { if (!job?.running) dialog.close(); });
for (const button of document.querySelectorAll('#picked [data-change]')) button.addEventListener('click', () => openBatch(button.dataset.change));
$('#picked .cancel').addEventListener('click', () => {
  const [id] = selected.keys();
  resetOrganizer();
  list.render();
  focusCard(id, 'act');
});
