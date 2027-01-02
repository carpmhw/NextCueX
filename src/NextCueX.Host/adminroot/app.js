import { api, onUnauthorized, session } from './js/api.js';
import { renderClients } from './js/clients.js';
import { renderDeliveries } from './js/deliveries.js';
import { renderNotifications } from './js/notifications.js';
import { renderOverview } from './js/overview.js';
import { renderAccount, renderHistory, renderLogin, renderSetup } from './js/pages.js';
import { renderSummaries } from './js/summaries.js';
import { $, dismiss, el, notify } from './js/ui.js';

const nav = $('nav');
const logout = $('#logout');
let state = { signedIn: false };

let turn = 0;

// 重繪目前頁面，並回傳最新的 Client 名單。資料到齊才換上，不會先閃過空白。
// 期間若已開始下一次重繪就放棄，較晚回應的舊頁面才不會蓋掉目前頁面，登出後也不會再出現。
async function render() {
  const mine = ++turn;
  const link = [...nav.children].find(a => a.hash === location.hash) ?? nav.children[1];
  const page = el('div', { id: 'page' });
  const top = [el('h1', {}, state.signedIn ? link.textContent : 'NextCueX 管理後台')];
  let list;
  if (!state.signedIn) (state.setupRequired ? renderSetup : renderLogin)(page, signedIn);
  else if (link.hash === '#history') await renderHistory(page);
  else if (link.hash === '#notifications') await renderNotifications(page, render);
  else if (link.hash === '#summaries') await renderSummaries(page, render);
  else if (link.hash === '#deliveries') await renderDeliveries(page);
  else if (link.hash === '#overview') top.push(await renderOverview(page));
  else if (link.hash === '#account') renderAccount(page, () => leave('密碼已更新，請以新密碼登入。'));
  else {
    list = await api('GET', '/clients');
    top.push(renderClients(page, list, state, render));
  }
  if (mine !== turn) return list;
  nav.hidden = logout.hidden = !state.signedIn;
  for (const a of nav.children) {
    if (a === link) a.setAttribute('aria-current', 'page');
    else a.removeAttribute('aria-current');
  }
  $('#top').replaceChildren(...top);
  $('#page').replaceWith(page);
  return list;
}

// 換上新內容後從頭開始瀏覽。不讓瀏覽器自行捲動，否則會捲過頁首的導覽。
function focusContent() {
  $('#content').focus({ preventScroll: true });
  scrollTo(0, 0);
}

// 執行會連線的動作，失敗時顯示原因。登入失效已由 leave 處理，不重複顯示。
async function attempt(run) {
  try {
    await run();
  } catch (problem) {
    if (!problem.code) throw problem;
    if (problem.code !== 'UNAUTHORIZED') notify(problem.message);
  }
}

// 登入成功後進入清單，並取得新身分的防偽權杖。
async function signedIn() {
  state = await session();
  notify('');
  await render();
  focusContent();
}

// 回到登入畫面並清除畫面上的資料。
async function leave(message) {
  dismiss();
  state = await session();
  await render();
  notify(message);
  $('#field-password')?.focus();
}

onUnauthorized(() => leave(state.setupRequired ? '服務已重新啟動，請使用日誌中新的設定碼。' : '登入已失效，請重新登入。'));
logout.addEventListener('click', () => attempt(async () => {
  await api('POST', '/logout');
  await leave('已登出。');
}));
// 切換頁面時關閉對話框，並從新內容開始瀏覽。跳至主要內容的連結不換頁。
addEventListener('hashchange', () => {
  if (location.hash === '#content') return;
  dismiss();
  notify('');
  attempt(async () => {
    await render();
    focusContent();
  });
});

const scheme = $('meta[name=color-scheme]');
const theme = $('#theme');
const darkOS = matchMedia('(prefers-color-scheme: dark)');
const THEME_KEY = 'nextcuex-admin-theme';

// 套用外觀，並讓瀏覽器工具列使用相同底色。
function applyTheme(value) {
  theme.value = scheme.content = value;
  $('meta[name=theme-color]').content = value === 'dark' || (value !== 'light' && darkOS.matches) ? '#0e1714' : '#f5f7f6';
}
theme.addEventListener('change', () => {
  applyTheme(theme.value);
  try {
    if (theme.value === 'light dark') localStorage.removeItem(THEME_KEY);
    else localStorage.setItem(THEME_KEY, theme.value);
  } catch {
    notify('瀏覽器不允許儲存偏好，外觀僅在本頁生效。');
  }
});
darkOS.addEventListener('change', () => applyTheme(theme.value));
// 同時開啟多個分頁時保持一致。
addEventListener('storage', event => {
  if (event.key === THEME_KEY || event.key === null) applyTheme(event.newValue ?? 'light dark');
});
applyTheme(scheme.content);

attempt(async () => {
  state = await session();
  await render();
});
