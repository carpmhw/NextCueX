export const $ = selector => document.querySelector(selector);
export const STATUS = { Inbox: '收件匣', Todo: '待辦', InProgress: '進行中', Waiting: '等待中', Someday: '以後再說', Done: '已完成', Cancelled: '已取消' };
export const PRIORITY = { Low: '低', Normal: '一般', High: '重要' };
export const FIELDS = { title: '標題', dueDate: '期限', dueTime: '時刻', reviewDate: '回顧日', status: '狀態', project: '專案', priority: '優先級', notes: '備註' };
const CLIENTS = { chatgpt: 'ChatGPT', 'claude-code': 'Claude Code', system: '匯入工具' };

// 建立元素。內容一律以文字節點放入，待辦文字不會被當成 HTML。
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

// 已結束的事項不列入未完成，也只能先重開為待辦。
export const isClosed = task => task.status === 'Done' || task.status === 'Cancelled';
// 將設定中的客戶端名稱換成使用者認得的說法。me 為目前登入的客戶端。
export const clientName = (client, me) => client === me ? '這支手機' : CLIENTS[client] ?? client;
// 以 UTC 解讀純日期，避免手機時區讓星期差一天。
export const weekday = date => '日一二三四五六'[new Date(date).getUTCDay()];

// 往後推算日期，以 UTC 計算，不受手機時區的日光節約影響。
export const addDays = (date, days) => new Date(Date.parse(date) + days * 864e5).toISOString().slice(0, 10);

// 日期附上星期，非今年才寫年份。今天由呼叫端傳入，跨日後才不會沿用舊的日期。
export function fullDate(date, today) {
  const [year, month, day] = date.split('-').map(Number);
  return `${year === Number(today.slice(0, 4)) ? '' : `${year}/`}${month}/${day}（${weekday(date)}）`;
}

// 清單上的日期，近期改用較容易判讀的說法。
export function nearDate(date, today) {
  const gap = (new Date(date) - new Date(today)) / 864e5;
  return { '-1': '昨天', 0: '今天', 1: '明天', 2: '後天' }[gap] ?? fullDate(date, today);
}

// 將 UTC 時刻寫成台北時間。
export const localTime = utc => new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(new Date(utc));

// 指定時區在某個時刻的時差，格式為 +08:00。
const offsetAt = (zone, at) =>
  new Intl.DateTimeFormat('en-US', { timeZone: zone, timeZoneName: 'longOffset' }).formatToParts(at).find(part => part.type === 'timeZoneName').value.slice(3) || '+00:00';

// 將當地日期與時刻加上時差，作為期限送出。夏令時間使該時刻不存在或出現兩次時，無法判斷要用哪一個，因此拋出說明而不猜測。
// 前後一天的時差涵蓋當天可能的兩種，換算回來仍是同一個時差才成立。
export function zonedTime(date, time, zone, today) {
  const near = Date.parse(`${date}T${time}Z`);
  const offsets = new Set([near - 864e5, near + 864e5].map(at => offsetAt(zone, at)));
  const found = [...offsets].map(offset => `${date}T${time}${offset}`).filter(at => offsetAt(zone, Date.parse(at)) === at.slice(19));
  if (found.length === 1) return found[0];
  const clock = time.slice(0, 5);
  throw new Error(`因為夏令時間，${zone} 的 ${fullDate(date, today)}${found.length ? ` ${clock} 會出現兩次` : `沒有 ${clock}`}，請另外指定時刻。`);
}

// 期限早於現在仍會寫入，但可能是選錯日期。
export const pastNote = result => result.warnings.includes('DUE_IN_PAST') ? '，期限已經過了' : '';

// 結束待辦會一併停用提醒，須告知使用者。
export const reminderNote = result => result.cancelledReminders ? `，${result.cancelledReminders.length} 個提醒已停用` : '';

const box = $('#toast');

// 顯示短訊息，可附一個動作。重複呼叫時以最新的為準。
export function toast(text, action, run) {
  clearTimeout(toast.timer);
  box.replaceChildren(el('span', {}, text));
  if (action) box.append(el('button', { type: 'button', onclick: () => { box.hidePopover(); run(); } }, action));
  // 對話框開啟時，畫面以外的按鈕都無法點擊，因此移入最上層的那一個。提醒會疊在編輯畫面之上，在文件中也排在後面。
  ([...document.querySelectorAll('dialog[open]')].at(-1) ?? document.body).append(box);
  box.showPopover();
  toast.timer = setTimeout(() => box.hidePopover(), action ? 7000 : 4000);
}
