export const $ = selector => document.querySelector(selector);

// 建立元素。內容一律以文字節點放入，Client 名稱不會被當成 HTML。
export function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (value === true) node.setAttribute(key, '');
    else if (value !== false && value != null) node.setAttribute(key, value);
  }
  node.append(...children.flat().filter(child => child != null && child !== false));
  return node;
}

// 不會送出表單的按鈕。
export const button = (text, onclick, props = {}) => el('button', { type: 'button', onclick, ...props }, text);

// 顯示操作結果。元素固定存在，螢幕報讀才會讀出變化。
export const notify = text => { $('#status').textContent = text; };

// 重新讀取後說明結果。原本的按鈕已重繪，因此將焦點移回表單。
export async function reload(refresh, message) {
  await refresh();
  notify(message);
  $('#page [type=submit]')?.focus();
}

const modal = $('#modal');
// 以 Esc 關閉時也移除內容。事件會延後觸發，此時可能已開啟下一個，不可清掉它的內容。
modal.addEventListener('close', () => { if (!modal.open) modal.replaceChildren(); });
// 顯示 token 時誤按 Esc 會再也看不到，因此只能以按鈕關閉。
modal.addEventListener('cancel', event => { if (modal.getAttribute('closedby') === 'none') event.preventDefault(); });

// 開啟對話框或替換內容。沒有指定焦點時停在標題，內容較長時才不會一開啟就捲到按鈕。locked 為 true 時只能以內容中的按鈕關閉。
export function show(title, nodes, locked = false) {
  modal.setAttribute('closedby', locked ? 'none' : 'closerequest');
  modal.replaceChildren(el('h1', { id: 'heading', tabindex: -1 }, title), ...nodes);
  if (!modal.open) modal.showModal();
  const target = modal.querySelector('[autofocus]');
  (target ?? $('#heading')).focus();
  if (!target) modal.scrollTop = 0; // showModal 已先捲到第一個按鈕
}

// 關閉並立即移除內容，一次性的 token 才不會留在頁面。
export function close() {
  modal.close();
  modal.removeAttribute('closedby');
  modal.replaceChildren();
}

// 換頁或登出時關閉對話框。只顯示一次的 token 仍須留著，直到使用者自行關閉。
export function dismiss() {
  if (modal.getAttribute('closedby') !== 'none') close();
}

// 確認後才執行。預設停在取消，避免按 Enter 誤觸。失敗時留在原處，可直接重試。
// nodes 為說明之後的補充內容或欄位，有時內容較長，改停在標題，矮螢幕才看得到開頭的警告。
export function ask(title, description, run, ...nodes) {
  const error = el('p', { class: 'error', role: 'alert' });
  const confirm = button(title, () => busy(confirm, run, error), { class: 'danger' });
  show(title, [el('p', {}, description), ...nodes, error, el('div', { class: 'actions' }, button('取消', close, { autofocus: nodes.length === 0 }), confirm)]);
}

// 執行期間停用按鈕，避免重複送出。無法處理的錯誤顯示在 error。
export async function busy(control, run, error) {
  error.textContent = '';
  control.disabled = true;
  try {
    await run();
  } catch (problem) {
    if (!problem.code) throw problem; // 程式錯誤照常拋出，不當成操作失敗
    error.textContent = problem.message;
  } finally {
    control.disabled = false;
  }
}

// 說明清單中的一項。
export const fact = (name, value, props) => el('div', {}, el('dt', {}, name), el('dd', props, value));

// 建立附標籤與錯誤位置的欄位。
export function field(title, control) {
  control.id = `field-${control.name}`;
  return el('div', { class: 'field' }, el('label', {}, title, control), el('p', { class: 'error', id: `${control.id}-error` }));
}

// 標示欄位錯誤並移到該欄位，報讀時會一併讀出原因。message 為空時清除。
export function flag(control, message = '') {
  const note = document.getElementById(`${control.id}-error`);
  note.textContent = message;
  control.setAttribute('aria-invalid', String(message !== ''));
  if (!message) return control.removeAttribute('aria-describedby');
  control.setAttribute('aria-describedby', note.id);
  control.focus();
}

const dateTime = new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
const fullDateTime = new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', dateStyle: 'medium', timeStyle: 'medium', hourCycle: 'h23' });
const relative = new Intl.RelativeTimeFormat('zh-TW');

// 台北時間。非今年的紀錄可由 title 看到完整日期。
export const timeOf = utc => el('time', { datetime: utc, title: fullDateTime.format(new Date(utc)) }, dateTime.format(new Date(utc)));

// 最近一次的時間，從未發生時說明沒有紀錄。
export const lastTime = utc => utc ? timeOf(utc) : '沒有紀錄';

// 含年份與秒的台北時間，用於可能跨年或需要核對的時刻。
export const fullTime = utc => el('time', { datetime: utc }, fullDateTime.format(new Date(utc)));

// 兩個時間的間隔，取最大的兩個單位以內。
export function between(from, to) {
  const seconds = Math.round((new Date(to) - new Date(from)) / 1000);
  if (seconds < 60) return `${seconds} 秒`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes} 分鐘`;
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? `${hours} 小時 ${minutes % 60} 分鐘` : `${Math.floor(hours / 24)} 天 ${hours % 24} 小時`;
}

// 距今多久，超過一週改用日期。
export function ago(utc) {
  const minutes = Math.floor((Date.now() - new Date(utc)) / 6e4);
  if (minutes < 1) return '剛剛';
  if (minutes < 60) return relative.format(-minutes, 'minute');
  if (minutes < 1440) return relative.format(-Math.floor(minutes / 60), 'hour');
  return minutes < 10080 ? relative.format(-Math.floor(minutes / 1440), 'day') : dateTime.format(new Date(utc));
}
