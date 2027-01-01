import { api, setStatus, write } from './api.js';
import { showDifferences } from './conflict.js';
import { openReminders } from './reminder-sheet.js';
import { $, FIELDS, PRIORITY, STATUS, clientName, el, fullDate, isClosed, localTime, reminderNote, toast } from './ui.js';

let list;

// 連接清單。data 取得最新的清單資料，load 重新整理清單。由入口提供，避免兩個模組互相匯入。
export function connectList(source) {
  list = source;
}

// 一筆歷程中有意義的變更。說話日與時區等衍生欄位不列出。今天用來判斷日期要不要寫年份。
function describe(event, today) {
  if (event.type === 'Created') return '新增';
  const { dueDate, dueAtUtc, ...others } = event.changes;
  const due = side => dueDate?.[side] ? fullDate(dueDate[side], today) : dueAtUtc?.[side] ? localTime(dueAtUtc[side]) : '無';
  const show = { status: value => STATUS[value], priority: value => PRIORITY[value], reviewDate: value => fullDate(value, today) };
  const labels = { ...FIELDS, dateHint: '時間原話', remindHint: '提醒原話' };
  const parts = Object.entries(others).filter(([name]) => labels[name]).map(([name, change]) => {
    if (name === 'notes') return '備註';
    const text = value => value ? (show[name]?.(value) ?? value) : '無';
    return `${labels[name]} ${text(change.from)} → ${text(change.to)}`;
  });
  if (dueDate || dueAtUtc) parts.unshift(`期限 ${due('from')} → ${due('to')}`);
  return parts.length ? `修改 ${parts.join('、')}` : '修改';
}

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
export async function edit(id) {
  const current = ++opened;
  try {
    const { task, events } = await readTask(id);
    if (current === opened) openSheet(task, events);
  } catch (error) {
    if (current === opened) toast(error.message);
  }
}

// 顯示新增或編輯畫面，task 為 null 代表新增。draft 為衝突後要套用到最新內容的修改。
export function openSheet(task, events = [], draft = {}) {
  const data = list.data();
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
    task?.dateHint && el('div', { class: 'said' }, el('q', {}, task.dateHint), el('p', { class: 'hint' }, `你在 ${fullDate(task.dateHintRecordedOn, data.today)}說的時間。設定期限後，這句話會移除。`)),
    el('div', { class: 'pair' }, field('dueDate', el('input', { type: 'date', max: '9999-12-31' })), field('dueTime', el('input', { type: 'time' }), '不確定幾點就留空')),
    field('reviewDate', el('input', { type: 'date', max: '9999-12-31' }), '到這天再提出來看，不算逾期'),
    // 提醒有自己的版本，另開畫面逐筆儲存，這裡還沒儲存的修改不受影響。
    task && el('button', { type: 'button', class: 'second', onclick: () => openReminders(task.id) }, '提醒與投遞紀錄'),
    el('div', { class: 'pair' },
      field('status', el('select', {}, statuses.map(status => el('option', { value: status }, STATUS[status])))),
      field('project', el('input', { list: 'projects', autocomplete: 'off' }))),
    el('datalist', { id: 'projects' }, [...projects].map(name => el('option', { value: name }))),
    el('fieldset', {}, el('legend', {}, FIELDS.priority), el('div', { class: 'choices' }, Object.entries(PRIORITY).map(([key, name]) =>
      el('label', { class: 'choice' }, el('input', { type: 'radio', name: 'priority', value: key }), name)))),
    field('notes', el('textarea')),
    task && el('div', { class: 'history' }, el('h2', {}, '變更紀錄'), el('ul', {}, events.toReversed().map(event =>
      el('li', {}, `${clientName(event.client, data.me)} `, el('span', {}, `${localTime(event.occurredAtUtc)} `), describe(event, data.today))))));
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
      list.load();
    } catch (error) {
      if (error.code === 'VERSION_CONFLICT') await showConflict();
      else show(error.message);
    } finally {
      saving = submit.disabled = fields.inert = false;
      submit.textContent = label;
    }
  }

  // 讀取最新內容後改為顯示雙方差異。讀不到時留在原畫面，輸入內容不變。
  async function showConflict() {
    const mine = changes();
    let latest;
    try {
      latest = await readTask(task.id);
    } catch (error) {
      show(error.message);
      return;
    }
    const { me, today } = list.data();
    conflict = showDifferences(fields, { saved, mine, theirs: toForm(latest.task), who: latest.events.at(-1).client, me, today }, {
      apply: () => openSheet(latest.task, latest.events, mine),
      reload: () => openSheet(latest.task, latest.events),
    });
    warned = false;
    footer.hidden = true;
    list.load();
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
