import { write } from './api.js';
import { $, ago, ask, busy, button, close, el, field, flag, fullTime, notify, show } from './ui.js';

const AUTH = { Bearer: 'Bearer Token', Cloudflare: 'Cloudflare Access' };
const ACCESS = { ReadOnly: '唯讀', ReadWrite: '讀寫' };

// 錯誤代碼對應的欄位與說明。其他代碼顯示在表單下方。
const FIELD_ERRORS = {
  CLIENT_NAME_INVALID: ['name', '請填寫 1 至 100 字的名稱，不可使用保留名稱 system。'],
  CLIENT_NAME_TAKEN: ['name', '已有其他 Client 使用這個名稱（不分大小寫）。'],
  CLIENT_AUDIENCE_INVALID: ['audience', '請填寫 Access 應用程式的 AUD。'],
  CLIENT_AUDIENCE_TAKEN: ['audience', '已有其他 Client 使用這個 AUD，每個 Client 須使用各自的應用程式。'],
  CLIENT_EMAIL_INVALID: ['email', '請填寫一個完整的信箱。'],
  CLIENT_EXPIRY_INVALID: ['expiresAt', '到期時間須晚於現在。'],
  CLIENT_PURPOSE_INVALID: ['purpose', '最多 100 字。'],
  CLIENT_DEVICE_INVALID: ['device', '最多 100 字。'],
};

const mobile = matchMedia('(max-width: 990px)');
const filter = { q: '', state: '' };
let selected; // 選取中的編號，異動後仍停在同一個 Client
let reload;
let loginAvailable;

const label = (name, on) => el('span', { class: on ? 'on' : 'off' }, name);
const stateOf = client => label(client.enabled ? '啟用中' : '已停用', client.enabled);
const lastAccess = client => client.lastAccessAtUtc ? ago(client.lastAccessAtUtc) : '尚未存取';

// 需要留意的狀態，依序為名稱、處理方式與樣式。是否符合由服務判斷。
const hintsOf = client => [
  client.expired && ['已到期', '這個 Token 已無法使用，須重設才能恢復存取。', 'error'],
  client.expiringSoon && ['即將到期', '剩餘時間在 7 天以內，請安排時間重設 Token。', 'error'],
  client.idle && ['閒置', '至少 30 天沒有成功存取。確認不再使用時可以停用，系統不會自動撤銷。'],
].filter(Boolean);

// 到期時間的輸入框。瀏覽器可能在其他時區，因此固定當成台北時間，與畫面其他時間一致。
const expiryInput = () => el('input', { type: 'datetime-local', name: 'expiresAt', autocomplete: 'off', max: '9000-12-30T23:59' });
const expiryOf = input => input.value ? `${input.value}+08:00` : undefined;

// 建立清單頁並回傳標題旁的新增按鈕。refresh 重新讀取並重繪，回傳最新名單。
export function renderClients(page, list, session, refresh) {
  reload = refresh;
  loginAvailable = session.loginAvailable;
  const rows = el('div');
  const side = el('aside', { class: 'panel pad detail', 'aria-label': 'Client 詳情' });
  const q = el('input', { type: 'search', name: 'search', autocomplete: 'off', spellcheck: 'false', placeholder: '搜尋名稱…', 'aria-label': '搜尋 Client 名稱' });
  const state = el('select', { name: 'state', autocomplete: 'off', 'aria-label': '篩選狀態' },
    [['', '全部狀態'], ['on', '啟用中'], ['off', '已停用']].map(([value, text]) => el('option', { value }, text)));
  [q.value, state.value] = [filter.q, filter.state];

  // 只更新結果區，輸入位置不會跑掉。選取的項目被篩掉時改選第一筆，避免誤改看不到的 Client。
  function draw() {
    [filter.q, filter.state] = [q.value, state.value];
    const text = filter.q.trim().toLowerCase();
    const matches = list.items.filter(c => c.name.toLowerCase().includes(text) && (!filter.state || c.enabled === (filter.state === 'on')));
    const current = matches.find(c => c.id === selected) ?? matches[0];
    selected = current?.id;
    side.hidden = !current;
    side.replaceChildren(...current ? [el('small', {}, 'Client 詳情'), details(current)] : []);
    if (!current) {
      rows.replaceChildren(el('p', { class: 'pad' }, list.total ? '找不到符合條件的 Client，請調整搜尋或篩選。' : '尚無 Client，請新增第一個。'));
      return;
    }
    rows.replaceChildren(
      el('div', { class: 'row head', 'aria-hidden': 'true' }, ['名稱 / 最近存取', '驗證方式', '權限', '狀態'].map(text => el('span', {}, text))),
      ...matches.map(client => row(client, side, rows)));
  }
  q.addEventListener('input', draw);
  state.addEventListener('change', draw);
  draw();
  page.append(el('p', {}, `共 ${list.total} 個 Client，${list.enabled} 個啟用中`),
    el('div', { class: 'layout' }, el('section', { class: 'panel', 'aria-label': 'Client 清單' }, el('search', {}, q, state), rows), side));
  return button('新增 Client', () => edit(), { class: 'primary' });
}

// 清單的一列。桌面更新側欄，窄螢幕改以對話框顯示詳情。
function row(client, side, rows) {
  const node = button(null, () => {
    selected = client.id;
    for (const other of rows.querySelectorAll('button')) other.setAttribute('aria-pressed', other === node);
    side.replaceChildren(el('small', {}, 'Client 詳情'), details(client));
    if (mobile.matches) show('Client 詳情', [details(client), el('div', { class: 'actions' }, button('關閉', close))]);
  }, { class: 'row', 'aria-pressed': String(client.id === selected) });
  node.append(el('span', {}, el('b', {}, client.name), el('small', {}, lastAccess(client))), el('span', {}, AUTH[client.auth]), el('span', {}, ACCESS[client.access]),
    el('span', {}, stateOf(client), hintsOf(client).map(([name, , style]) => el('small', { class: style }, name))), el('span', { class: 'arrow', 'aria-hidden': 'true' }, '›'));
  return node;
}

// 詳情與可用操作，側欄與對話框共用。
function details(client) {
  const facts = [['驗證方式', AUTH[client.auth]], ['存取權限', ACCESS[client.access]], ['最近存取', lastAccess(client)]];
  if (client.auth === 'Cloudflare') facts.push(['Application AUD', client.audience], ['允許的信箱', client.email]);
  else {
    // 匯入與升級前的資料沒有記錄，不可說成尚未發生
    facts.push(['首次建立', client.bearerCreatedAtUtc ? fullTime(client.bearerCreatedAtUtc) : '未知'],
      ['最近輪替', client.rotatedAtUtc ? fullTime(client.rotatedAtUtc) : client.bearerCreatedAtUtc ? '尚未輪替' : '未知'],
      ['到期時間', client.expiresAtUtc ? fullTime(client.expiresAtUtc) : '無期限']);
  }
  facts.push(['用途', client.purpose ?? '未填寫'], ['裝置', client.device ?? '未填寫']);
  const path = `/clients/${client.id}`;
  const version = { expectedVersion: client.version };
  const toggle = client.enabled ? '停用' : '啟用';
  const effect = client.enabled ? `「${client.name}」的下一次請求起無法存取待辦，可隨時重新啟用。`
    : client.expired ? `「${client.name}」的 Token 已到期，啟用後仍須重設才能存取待辦。`
      : `「${client.name}」將恢復${ACCESS[client.access]}權限，沿用原本的憑證。`;
  return el('div', { class: 'detail-box' }, stateOf(client), el('h2', {}, client.name),
    hintsOf(client).map(([name, advice, style]) => el('p', { class: 'hint' }, el('b', { class: style }, name), `：${advice}`)),
    el('dl', {}, facts.flatMap(([name, value]) => [el('dt', {}, name), el('dd', {}, value)])),
    el('div', { class: 'actions' },
      button('編輯', () => edit(client), { class: 'primary' }),
      button(toggle, () => ask(toggle, effect,
        () => change(client, () => write('POST', `${path}/enabled`, { ...version, enabled: !client.enabled }), `已${toggle}「${client.name}」`))),
      client.auth === 'Bearer' && button('重設 Token', () => rotate(client)),
      button('刪除', () => ask('刪除', `永久移除「${client.name}」，無法復原。待辦歷程與操作紀錄仍會保留名稱。`,
        () => change(client, () => write('DELETE', path, version), `已刪除「${client.name}」`)), { class: 'danger' })));
}

// 說明步驟並選擇新期限後重設。欄位不放進表單，否則在欄位按 Enter 就會直接送出。
function rotate(client) {
  const expires = expiryInput();
  const preview = el('p', { class: 'hint' });
  const draw = () => {
    preview.replaceChildren(...expires.validity.badInput ? ['請填寫完整的日期與時間。'] : expires.value ? ['新 Token 將於 ', fullTime(expiryOf(expires)), ' 到期。'] : ['新 Token 沒有期限。']);
  };
  expires.addEventListener('input', draw);
  draw();
  ask('重設 Token', `「${client.name}」的舊 Token 將立即失效，換上新的 Token 之前無法存取待辦。`, async () => {
    flag(expires);
    if (!expires.reportValidity()) return; // 只填一半時值是空的，不可當成無期限
    try {
      await change(client, () => write('POST', `/clients/${client.id}/token`, { expectedVersion: client.version, expiresAt: expiryOf(expires) }), `已重設「${client.name}」的 Token`,
        '若先前的重設沒有收到回應，舊 Token 可能已經失效，請核對「最近輪替」。');
    } catch (problem) {
      if (problem.code !== 'CLIENT_EXPIRY_INVALID') throw problem;
      flag(expires, FIELD_ERRORS[problem.code][1]);
    }
  }, el('ol', { class: 'steps' },
    el('li', {}, '先確認可以修改使用端的設定。'),
    el('li', {}, '重設後立即保存新 Token。它只顯示一次，遺失時須再重設一次。'),
    el('li', {}, '在使用端換上新 Token 並測試連線，成功後這裡的「最近存取」會更新。')),
  field('到期時間（台北時間，留空為無期限）', expires), preview);
}

// 送出已確認的操作並更新清單。資料已被改過時不重試，載入最新內容由使用者重新決定，advice 補充此時要核對的事。
async function change(client, send, message, advice = '') {
  let result;
  try {
    result = await send();
  } catch (problem) {
    if (problem.code !== 'VERSION_CONFLICT' && problem.code !== 'CLIENT_NOT_FOUND') throw problem;
    await finish(`「${client.name}」已被其他操作修改，沒有執行這次的動作。已載入最新內容，請確認後再試。${advice}`);
    return;
  }
  await finish(message, message.startsWith('已重設') && result);
}

// 原本的按鈕已重繪，因此將焦點移回選取的列。
const focusSelected = () => (document.querySelector('.row[aria-pressed=true]') ?? $('#top button'))?.focus();

// 關閉對話框、重新讀取並回報結果。token 須先顯示，否則清單讀取失敗時就再也看不到。
async function finish(message, reveal) {
  close();
  if (reveal) showToken(reveal);
  try {
    await reload();
    notify(message);
  } catch (problem) {
    if (!problem.code) throw problem;
    if (problem.code !== 'UNAUTHORIZED') notify(`${message}，但清單無法更新，請重新整理頁面。`);
  }
  focusSelected();
}

// 顯示新 token。重送成功的請求不會再附上 token，此時須明說，不能讓使用者以為已取得。
function showToken({ client, token }) {
  const done = () => {
    close();
    focusSelected();
  };
  if (!token) {
    show('無法顯示 Token', [
      el('p', {}, `「${client.name}」已處理完成，但先前的回應遺失，Token 無法再次顯示。請再重設一次以取得新的 Token。`),
      el('div', { class: 'actions' }, button('關閉', done, { autofocus: true })),
    ]);
    return;
  }
  const input = el('input', { class: 'secret', name: 'token', readonly: true, autocomplete: 'off', spellcheck: 'false', value: token });
  input.addEventListener('focus', () => input.select());
  const result = el('p', { role: 'status' });
  const copy = button('複製', async () => {
    try {
      await navigator.clipboard.writeText(token);
      result.textContent = '已複製到剪貼簿。';
    } catch {
      input.focus();
      result.textContent = '瀏覽器不允許自動複製，已選取內容，請手動複製。';
    }
  }, { autofocus: true });
  show(`「${client.name}」的 Token`, [
    el('p', {}, '只顯示這一次，關閉後無法再查看。請立即存到要使用的裝置，並測試連線。'),
    el('label', {}, 'Token', input), result,
    el('div', { class: 'actions' }, copy, button('我已保存', done, { class: 'primary' })),
  ], true);
}

// 新增或編輯。驗證方式建立後固定，避免在編輯時意外換掉憑證。
function edit(client, message = '') {
  const text = (name, value, props = {}) => el('input', { name, value, required: true, autocomplete: 'off', spellcheck: 'false', ...props });
  const options = (name, items, value) => {
    const select = el('select', { name, autocomplete: 'off' }, Object.entries(items).map(([key, title]) => el('option', { value: key }, title)));
    select.value = value;
    return select;
  };
  const inputs = {
    name: text('name', client?.name, { maxlength: 200, autofocus: true }),
    auth: options('auth', AUTH, client?.auth ?? 'Bearer'),
    audience: text('audience', client?.audience),
    email: text('email', client?.email, { type: 'email' }),
    access: options('access', ACCESS, client?.access ?? 'ReadOnly'),
    ...!client && { expiresAt: expiryInput() }, // 既有的 Token 只能在重設時換期限
    purpose: text('purpose', client?.purpose, { required: false, maxlength: 200 }),
    device: text('device', client?.device, { required: false, maxlength: 200 }),
  };
  inputs.auth.disabled = Boolean(client);
  inputs.auth.options[1].disabled = !client && !loginAvailable;
  const titles = { name: 'Client 名稱', auth: '驗證方式', audience: 'Application AUD', email: '允許的信箱', access: '存取權限',
    expiresAt: '到期時間（台北時間，留空為無期限）', purpose: '用途（選填）', device: '裝置（選填）' };
  const boxes = Object.fromEntries(Object.entries(inputs).map(([key, control]) => [key, field(titles[key], control)]));
  const hint = el('p', { class: 'hint' });
  const error = el('p', { class: 'error', role: 'alert' }, message);
  const save = el('button', { type: 'submit', class: 'primary' }, client ? '儲存變更' : '建立 Client');

  // 隱藏的必填欄位須一併停用，否則瀏覽器會擋下送出。
  const switchAuth = () => {
    const login = inputs.auth.value === 'Cloudflare';
    for (const key of ['audience', 'email']) inputs[key].disabled = boxes[key].hidden = !login;
    if (!client) inputs.expiresAt.disabled = boxes.expiresAt.hidden = login;
    hint.textContent = client ? (login ? '更換 AUD 或信箱後，原本的登入立即失效。' : '儲存後沿用原本的 Token。')
      : login ? '每個 Client 須使用各自的 Access 應用程式。'
        : `建立後會顯示一次 Token。${loginAvailable ? '' : '要使用 Cloudflare Access，請先在部署設定填寫 NextCueX__CloudflareTeam。'}`;
  };
  inputs.auth.addEventListener('change', switchAuth);
  switchAuth();

  const attempt = crypto.randomUUID();
  const submit = async () => {
    for (const control of Object.values(inputs)) flag(control);
    const body = { name: inputs.name.value, access: inputs.access.value, purpose: inputs.purpose.value, device: inputs.device.value };
    if (!inputs.audience.disabled) Object.assign(body, { audience: inputs.audience.value, email: inputs.email.value });
    if (!client && !inputs.expiresAt.disabled) body.expiresAt = expiryOf(inputs.expiresAt);
    try {
      const result = client ? await write('PATCH', `/clients/${client.id}`, { ...body, expectedVersion: client.version })
        : await write('POST', '/clients', { ...body, auth: inputs.auth.value }, attempt);
      selected = result.client.id;
      if (!client) Object.assign(filter, { q: '', state: '' }); // 新增的項目不可被原本的篩選藏住
      await finish(`已${client ? '更新' : '新增'}「${result.client.name}」`, !client && result.client.auth === 'Bearer' && result);
    } catch (problem) {
      if (problem.code === 'VERSION_CONFLICT') {
        const latest = (await reload()).items.find(c => c.id === client.id);
        edit(latest, '這個 Client 已被其他操作修改，沒有儲存。已載入最新內容，請重新修改。');
        return;
      }
      const [key, reason] = FIELD_ERRORS[problem.code] ?? [];
      if (!key) throw problem;
      flag(inputs[key], reason);
    }
  };
  const form = el('form', {
    onsubmit: event => {
      event.preventDefault();
      busy(save, submit, error);
    },
  }, Object.values(boxes), el('p', { class: 'hint' }, '用途與裝置會隨資料庫備份保存，請勿填寫密碼、Token 或敏感個資。'), hint, error, el('div', { class: 'actions' }, button('取消', close), save));
  show(client ? '編輯 Client' : '新增 Client', [form]);
}
