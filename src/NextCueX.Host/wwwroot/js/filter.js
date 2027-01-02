import { $, STATUS, el, isClosed, toast } from './ui.js';

const KEY = 'filters';
const CHOICES = { open: '所有未完成', all: '全部，含已結束', ...STATUS };
const fields = { q: $('#filter-q'), project: $('#filter-project'), status: $('#filter-status') };

export const openStatuses = Object.keys(STATUS).filter(status => !isClosed({ status })).map(status => ['status', status]);

let changed;
let typing;

// 設定條件改變時的處理。由入口提供，避免與清單互相匯入。
export function onFilter(handler) {
  changed = handler;
}

// 目前的條件。以畫面上的欄位為準，不另外保存一份。
const current = () => ({ q: fields.q.value.trim(), project: fields.project.value.trim(), status: fields.status.value });

// 轉成查詢參數，並附上清單的標題。標題跟著這次查詢，之後又改了條件也不會對不上內容。
export function filterQuery() {
  const { q, project, status } = current();
  const statuses = status === 'open' ? openStatuses : status === 'all' ? [] : [['status', status]];
  return { params: [...statuses, ['q', q], ['project', project]], title: [q && `符合「${q}」`, project, CHOICES[status]].filter(Boolean).join('．') };
}

// 將條件填回欄位。
const fill = filter => Object.entries(fields).forEach(([name, input]) => { input.value = filter[name]; });

// 改變條件後重新查詢。
function search(delay) {
  clearTimeout(typing);
  typing = setTimeout(() => changed(), delay);
}

// 瀏覽器可能封鎖儲存空間或內容損毀，這時視為沒有儲存過。
function read() {
  try {
    return JSON.parse(localStorage.getItem(KEY)) ?? [];
  } catch {
    return [];
  }
}

// 只保存名稱與條件，不含查詢結果。回傳是否成功。
function store(filters) {
  try {
    localStorage.setItem(KEY, JSON.stringify(filters));
  } catch {
    toast('這個瀏覽器無法儲存常用篩選，目前的條件仍可使用。');
    return false;
  }
  showSaved();
  return true;
}

// 列出常用篩選。刪除後可復原，因此不另外確認。
function showSaved() {
  const filters = read();
  $('#saved').replaceChildren(...filters.map(filter => el('li', {},
    el('button', { type: 'button', onclick: () => { fill(filter); search(0); } }, filter.name),
    el('button', { type: 'button', class: 'remove', 'aria-label': `刪除常用篩選「${filter.name}」`, onclick: () => {
      if (store(filters.filter(item => item !== filter))) toast(`已刪除「${filter.name}」`, '復原', () => store(filters));
      fields.q.focus(); // 按鈕已移除，焦點不可遺失
    } }, '×'))));
}

// 登出時清除，下一個帳號才不會看到先前的條件。
export function clearFilters() {
  clearTimeout(typing);
  localStorage.removeItem(KEY);
  fill({ q: '', project: '', status: 'open' });
  $('#filter form').reset();
  $('#filter details').open = false;
  showSaved();
}

fields.status.append(...Object.entries(CHOICES).map(([value, name]) => el('option', { value }, name)));
// 停止輸入片刻才查詢。注音組字期間不查，避免清單隨著未選定的字跳動。
for (const input of [fields.q, fields.project]) {
  input.addEventListener('input', event => { if (!event.isComposing) search(250); });
  input.addEventListener('compositionend', () => search(250));
}
fields.status.addEventListener('change', () => search(0));
$('#filter form').addEventListener('submit', event => {
  event.preventDefault();
  const name = $('#filter-name').value.trim();
  if (!store([...read().filter(filter => filter.name !== name), { name, ...current() }])) return;
  event.target.reset();
  $('#filter details').open = false;
  toast(`已儲存「${name}」`);
});
showSaved();
