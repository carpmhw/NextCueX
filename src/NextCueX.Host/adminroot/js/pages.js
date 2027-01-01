import { api } from './api.js';
import { $, ago, busy, button, el, field, flag, timeOf } from './ui.js';

const ACTIONS = {
  Initialize: '建立管理員', ImportClients: '匯入', ResetPassword: '在主機重設密碼', Login: '登入', Logout: '登出', ChangePassword: '修改密碼',
  CreateClient: '新增', UpdateClient: '編輯', EnableClient: '啟用', DisableClient: '停用', ResetToken: '重設 Token', DeleteClient: '刪除',
  ImportNotifications: '匯入', UpdateNotifications: '編輯', TestNotificationConnection: '測試連線', SendTestNotification: '傳送測試通知', ResetNotifications: '在主機清除憑證',
  UpdateSummaries: '編輯', SendTestSummary: '傳送模擬摘要',
};
const RESULTS = {
  LOGIN_FAILED: '密碼不正確', SETUP_CODE_INVALID: '設定碼不正確', SETUP_COMPLETED: '已有管理員', PASSWORD_MISMATCH: '目前密碼不正確', PASSWORD_INVALID: '密碼不符規則', VERSION_CONFLICT: '已被其他操作修改',
  CLIENT_NOT_FOUND: '已不存在', CLIENT_NAME_INVALID: '名稱無效', CLIENT_NAME_TAKEN: '名稱重複', CLIENT_AUTH_INVALID: '驗證方式不符',
  CLIENT_AUDIENCE_INVALID: 'AUD 無效', CLIENT_AUDIENCE_TAKEN: 'AUD 重複', CLIENT_EMAIL_INVALID: '信箱無效', CLOUDFLARE_TEAM_MISSING: '未設定 Cloudflare 團隊',
  NOTIFY_URL_INVALID: '網址無效', NOTIFY_TOPIC_INVALID: 'Topic 無效', NOTIFY_TOKEN_INVALID: 'Token 無效或未填', NOTIFY_CLIENT_ID_INVALID: 'Client ID 無效或未填',
  NOTIFY_CLIENT_SECRET_INVALID: 'Client Secret 無效或未填', NOTIFY_KEY_UNAVAILABLE: '無法使用金鑰目錄', NOTIFY_ISOLATED: '通知隔離中', NOTIFY_NOT_CONFIGURED: '尚未設定', NOTIFY_DISABLED: '通知已停用', SUMMARY_DAYS_INVALID: '星期無效',
  NOTIFY_REJECTED: '驗證或授權遭拒', NOTIFY_REDIRECTED: '被要求轉址', NOTIFY_ANONYMOUS: '被視為未登入', NOTIFY_UNREACHABLE: '無法連線', NOTIFY_FAILED: '伺服器回應錯誤',
  VALIDATION_FAILED: '內容無效', REQUEST_ID_REUSED: '重複的請求',
};

// 一筆紀錄。未列出的代碼直接顯示，日後新增時不會變成空白。
const entry = item => el('li', { class: 'entry' }, timeOf(item.occurredAtUtc),
  el('span', {}, `${ACTIONS[item.action] ?? item.action}${item.target ? `「${item.target}」` : ' Client'}`, item.detail && el('small', {}, item.detail)),
  item.result === 'OK' ? el('small', {}, '成功') : item.result === 'NOTIFY_UNKNOWN' ? el('small', {}, '結果未知') : el('small', { class: 'error' }, `失敗：${RESULTS[item.result] ?? item.result}`));

// 總覽：統計、最近存取與最近五筆操作。
export async function renderOverview(page, list) {
  const { items } = await api('GET', '/audit?limit=5');
  const latest = list.items.filter(c => c.lastAccessAtUtc).sort((a, b) => b.lastAccessAtUtc.localeCompare(a.lastAccessAtUtc))[0];
  const totals = [['全部 Client', list.total], ['啟用中', list.enabled], ['已停用', list.disabled], ['可寫入', list.writable]];
  page.append(
    el('div', { class: 'totals' }, totals.map(([name, count]) => el('dl', {}, el('dt', {}, name), el('dd', {}, String(count))))),
    el('p', {}, latest ? `最近存取：${latest.name}，${ago(latest.lastAccessAtUtc)}` : '尚無存取紀錄'),
    el('section', { class: 'panel pad gap' }, el('h2', {}, '最近操作'), el('ol', { class: 'entries' }, items.map(entry))));
}

const PAGE_SIZE = 50;

// 操作紀錄，由新到舊，每次載入一頁。
export async function renderHistory(page) {
  const rows = el('ol', { class: 'entries' });
  const error = el('p', { class: 'error', role: 'alert' });
  const more = button('載入更早的紀錄', () => busy(more, load, error));
  let last;
  async function load() {
    const { items } = await api('GET', `/audit?limit=${PAGE_SIZE}${last ? `&before=${last}` : ''}`);
    rows.append(...items.map(entry));
    last = items.at(-1)?.id;
    more.hidden = items.length < PAGE_SIZE;
  }
  await load();
  page.append(el('section', { class: 'panel pad gap' }, rows, error, more));
}

const password = (name, autocomplete, props = {}) => el('input', { type: 'password', name, autocomplete, required: true, ...props });
// 固定的帳號欄位，讓密碼管理工具能正確儲存。
const userName = () => field('帳號', el('input', { name: 'username', value: 'admin', readonly: true, autocomplete: 'username', spellcheck: 'false' }));

// 登入表單。done 在登入成功後執行。
export function renderLogin(page, done) {
  const input = password('password', 'current-password', { enterkeyhint: 'go' });
  const error = el('p', { class: 'error', role: 'alert' });
  const submit = el('button', { type: 'submit', class: 'primary' }, '登入');
  page.append(el('form', {
    class: 'panel pad narrow',
    onsubmit: async event => {
      event.preventDefault();
      await busy(submit, async () => {
        await api('POST', '/login', { password: input.value });
        await done();
      }, error);
      if (error.textContent) input.select();
    },
  }, el('h2', {}, '管理員登入'), userName(), field('密碼', input), error, submit));
}

// 首次設定。done 在建立管理員並登入後執行。
export function renderSetup(page, done) {
  const code = el('input', { name: 'code', required: true, autocomplete: 'off', autocapitalize: 'characters', spellcheck: 'false' });
  const next = password('password', 'new-password', { minlength: 8, maxlength: 200 });
  const repeat = password('repeat', 'new-password', { enterkeyhint: 'go' });
  const error = el('p', { class: 'error', role: 'alert' });
  const submit = el('button', { type: 'submit', class: 'primary' }, '建立並登入');
  page.append(el('form', {
    class: 'panel pad narrow',
    onsubmit: async event => {
      event.preventDefault();
      flag(repeat);
      if (next.value !== repeat.value) return flag(repeat, '兩次輸入的密碼不同。');
      await busy(submit, async () => {
        await api('POST', '/setup', { code: code.value, password: next.value });
        await done();
      }, error);
      if (error.textContent) code.select();
    },
  }, el('h2', {}, '建立管理員'),
  el('p', {}, '設定碼在服務日誌中，每次重新啟動都會更換。如果先前已經建立過管理員，請先停止服務，確認資料夾是否正確。'),
  field('設定碼', code), userName(), field('密碼（至少 8 字元）', next), field('再次輸入密碼', repeat), error, submit));
}

// 修改密碼。成功後所有登入都失效，由 done 切換到登入畫面。
export function renderAccount(page, done) {
  const current = password('current', 'current-password');
  const next = password('next', 'new-password', { minlength: 8, maxlength: 200 });
  const repeat = password('repeat', 'new-password');
  const error = el('p', { class: 'error', role: 'alert' });
  const submit = el('button', { type: 'submit', class: 'primary' }, '更新密碼');
  page.append(el('form', {
    class: 'panel pad narrow',
    onsubmit: async event => {
      event.preventDefault();
      flag(repeat);
      if (next.value !== repeat.value) return flag(repeat, '兩次輸入的新密碼不同。');
      await busy(submit, async () => {
        await api('POST', '/password', { currentPassword: current.value, newPassword: next.value });
        await done();
      }, error);
      if (error.textContent) current.select();
    },
  }, el('h2', {}, '修改密碼'), el('p', {}, '更新後所有裝置都會登出，須以新密碼重新登入。忘記密碼時只能在主機重設。'), userName(),
  field('目前密碼', current), field('新密碼（至少 8 字元）', next), field('再次輸入新密碼', repeat), error, submit));
}
