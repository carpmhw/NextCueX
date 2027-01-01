import { FIELDS, PRIORITY, STATUS, clientName, el, fullDate } from './ui.js';

// 將服務的內容轉成表單欄位。精確時間維持該筆待辦自己的時區。
export const toForm = task => ({
  title: task.title, dueDate: task.dueDate ?? task.dueAt?.slice(0, 10) ?? '', dueTime: task.dueAt?.slice(11, 16) ?? '', reviewDate: task.reviewDate ?? '',
  status: task.status, project: task.project ?? '', priority: task.priority, notes: task.notes ?? '',
});

// 列出雙方改過的欄位。saved 為修改前的內容，mine 只含自己要改的欄位，theirs 為最新內容。
export function differences({ saved, mine, theirs, today }) {
  const text = (name, value) => !value ? '（空白）' : name === 'status' ? STATUS[value] : name === 'priority' ? PRIORITY[value] : name.endsWith('Date') ? fullDate(value, today) : value;
  const side = (label, value) => el('dd', {}, el('span', {}, label), el('span', {}, value));
  return el('dl', {}, Object.keys(FIELDS).filter(name => name in mine || theirs[name] !== saved[name]).map(name => el('div', {}, el('dt', {}, FIELDS[name]),
    side('目前內容', text(name, theirs[name])), side('你的修改', name in mine ? text(name, mine[name]) : '沒有改'))));
}

// 以雙方改過的欄位取代 fields，並將焦點移到標題。預設不覆蓋任何一方，由使用者選擇套用或重讀。
// saved 為開始編輯時的內容，mine 只含自己改過的欄位，theirs 為最新內容。這裡不寫入，選擇後交由編輯器處理。
// 回傳說明文字的元素，供編輯器提示尚未儲存。
export function showDifferences(fields, { saved, mine, theirs, who, me, today }, { apply, reload }) {
  const heading = el('h2', { tabindex: -1 }, who === me ? '這筆在別的畫面改過了' : `${clientName(who, me)} 在你編輯時改過這筆`);
  const note = el('p', {}, '你的修改還沒儲存。先看看差在哪裡：');
  fields.replaceWith(el('div', { class: 'conflict', role: 'alert' }, heading, note,
    differences({ saved, mine, theirs, today }),
    el('button', { type: 'button', class: 'primary', onclick: apply }, '在最新內容上套用我的修改'),
    el('button', { type: 'button', class: 'second', onclick: reload }, '重新讀取，放棄我的修改')));
  heading.focus();
  return note;
}
