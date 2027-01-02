import { api } from './api.js';

const PAGE_SIZE = 100;

// 卡片與總覽共用同一份等待送出的提醒，不替每張卡片各發請求。
// latest 為最近一次開始的查詢，shown 為畫面採用的結果。新的查詢有回應後才替換，重新整理時畫面不會先變成空白。
let latest = null;
let shown = null;
let changed;

// 設定提醒資料更新時的處理。由入口提供，避免與清單互相匯入。
export function onReminders(handler) {
  changed = handler;
}

// 登出時清空，並讓還沒回應的查詢作廢，下一個帳號才不會看到先前的內容。
export function clearReminders() {
  latest = shown = null;
}

// 還沒到時間的提醒，依時間再依編號排列。時間已過但還沒送出的不算「下次」。
export const upcoming = () => !shown ? [] : [...shown.items.values()]
  .filter(reminder => Date.parse(reminder.remindAt) > Date.now())
  .sort((a, b) => Date.parse(a.remindAt) - Date.parse(b.remindAt) || a.id - b.id);

// 各待辦最早的一筆。由後往前填入，同一待辦會留下時間較早的。
export const nextReminders = () => new Map(upcoming().reverse().map(reminder => [reminder.taskId, reminder]));

// 是否已查完全部。沒查完時，找不到提醒不代表沒有提醒。
export const isComplete = () => shown !== null && shown.page * PAGE_SIZE >= shown.total;
export const reminderError = () => shown?.error ?? null;

// 重新從第一頁查詢。enough 回傳 true 時不再取下一頁。總數在第一頁回應前未知，不可當成沒有提醒。
export function refreshReminders(enough) {
  latest = { items: new Map(), page: 0, total: Infinity, error: null };
  return moreReminders(enough);
}

// 接續目前的進度，依序取頁。任何失敗都立即停止，由使用者決定何時再查，遇到限流才不會繼續消耗額度。
// 兩頁之間若有新增，同一筆可能出現兩次，因此以編號去重。
export async function moreReminders(enough) {
  const round = latest;
  round.error = null;
  try {
    do {
      const result = await api(`/api/reminders?${new URLSearchParams({ status: 'Pending', pageSize: PAGE_SIZE, page: round.page + 1 })}`);
      if (round !== latest) return;
      round.page = result.page;
      round.total = result.total;
      for (const reminder of result.items) round.items.set(reminder.id, reminder);
      shown = round;
      changed();
    } while (!isComplete() && !enough());
  } catch (error) {
    if (round !== latest) return;
    round.error = error.message;
    shown = round;
    changed();
  }
}
