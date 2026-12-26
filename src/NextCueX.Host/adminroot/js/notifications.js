import { api, write } from './api.js';
import { $, ask, busy, button, close, el, field, flag, notify } from './ui.js';

const FIELD_ERRORS = {
  NOTIFY_URL_INVALID: ['url', '請填寫 http 或 https 的根網址，不含帳號密碼、路徑與查詢。http 只能連到內網，啟用 Cloudflare Access 時須使用 https。'],
  NOTIFY_TOPIC_INVALID: ['topic', 'Topic 只可使用英數字、- 與 _，最多 64 字元。'],
  NOTIFY_TOKEN_INVALID: ['token', '請填寫這個伺服器的 Token。內容不可含空白，也不要連同標頭名稱一起貼上。'],
  NOTIFY_CLIENT_ID_INVALID: ['accessClientId', '請填寫 Client ID。內容不可含空白，也不要連同標頭名稱一起貼上。'],
  NOTIFY_CLIENT_SECRET_INVALID: ['accessClientSecret', '請填寫與 Client ID 成對的 Client Secret，更換 Client ID 時須一起更換。'],
};

const COMMON = {
  Rejected: '驗證或授權遭拒，可能來自 Cloudflare Access 或 ntfy。請核對兩邊的憑證，以及帳號對此 Topic 的發送權限。',
  Redirected: '伺服器要求轉址，沒有跟隨。可能是登入頁，請核對網址與 Access 的 Service Auth 政策。',
  Unreachable: '無法連線，請核對網址、網域解析與 HTTPS 憑證。使用 http 時只能連到內網位址。',
  Failed: '伺服器回應錯誤，請查看 ntfy 的日誌。',
};
const CONNECTION = {
  ...COMMON,
  Succeeded: '連線與帳號驗證成功。沒有發布訊息，因此尚未確認 Topic 的發送權限。',
  Anonymous: '已連到 ntfy，但被視為未登入，請核對 Token。',
  Unknown: '無法確認。回應逾時，或內容不是 ntfy 的帳號資訊。',
};
const MESSAGE = {
  ...COMMON,
  Succeeded: 'ntfy 已接受測試通知。這不代表手機已收到，請查看手機。',
  Unknown: '結果未知，通知可能已經送出。請先查看手機，再決定是否重新傳送。',
};

const originOf = text => URL.canParse(text) ? new URL(text).origin : text;

// 建立通知設定頁。refresh 重新讀取並重繪。憑證不會由服務傳回，因此只顯示是否已設定。
export async function renderNotifications(page, refresh) {
  const view = await api('GET', '/notifications');
  const text = (name, value, props = {}) => el('input', { name, value, autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false', required: true, ...props });
  const check = (name, checked) => el('input', { type: 'checkbox', name, checked, autocomplete: 'off' });
  const secret = name => text(name, '', { class: 'masked', maxlength: 512, required: false });
  const inputs = {
    enabled: check('enabled', view.enabled),
    url: text('url', view.url, { type: 'url', inputmode: 'url', placeholder: 'https://ntfy.example.com' }),
    topic: text('topic', view.topic, { maxlength: 64 }),
    token: secret('token'),
    accessEnabled: check('accessEnabled', view.accessEnabled),
    accessClientId: secret('accessClientId'),
    accessClientSecret: secret('accessClientSecret'),
  };
  // 三項憑證的欄位名稱、是否已保存，以及隨輸入更新的說明。
  const secrets = [['token', 'ntfy Token', view.hasToken], ['accessClientId', 'Client ID', view.hasAccessClientId], ['accessClientSecret', 'Client Secret', view.hasAccessClientSecret]]
    .map(([name, title, saved]) => ({ input: inputs[name], saved, title, note: el('small') }));
  const boxes = secrets.map(({ input, title, note }) => field(el('span', {}, title, ' ', note), input));
  const access = el('div', {}, boxes[1], boxes[2]);
  const hint = el('p', { class: 'hint', role: 'status' });
  const error = el('p', { class: 'error', role: 'alert' });
  const save = el('button', { type: 'submit', class: 'primary' }, '儲存設定');
  // 隱藏的憑證欄位不會送出，因此不算變更。
  const changed = () => inputs.enabled.checked !== view.enabled || inputs.accessEnabled.checked !== view.accessEnabled
    || inputs.url.value !== (view.url ?? '') || inputs.topic.value !== (view.topic ?? '') || secrets.some(({ input }) => !input.disabled && input.value !== '');

  // 依目前輸入說明哪些憑證須重填，以及儲存後的影響。目的地改變時，服務不接受沿用舊憑證。
  function update() {
    const useAccess = inputs.accessEnabled.checked;
    const url = inputs.url.value.trim();
    const moved = originOf(url) !== view.url;
    access.hidden = !useAccess;
    for (const { input, saved, note } of secrets) {
      const needed = !saved || moved || (input === inputs.accessClientSecret && inputs.accessClientId.value !== '');
      input.disabled = !useAccess && input !== inputs.token;
      input.required = needed;
      note.textContent = !needed ? '已設定，留空則保留' : saved ? '須重新填寫' : '尚未設定';
    }
    const notes = [
      view.url && (moved || inputs.topic.value !== view.topic) && '儲存後，等待送出與重試中的通知也會改送到新的目的地。建議先停用通知並儲存，測試成功後再啟用。',
      view.accessEnabled && !useAccess && '儲存後會清除已保存的 Client ID 與 Client Secret，再次啟用時須重新填寫。',
      view.enabled && !inputs.enabled.checked && '停用後不會送出任何提醒與摘要，設定與既有提醒都會保留。恢復時 24 小時內的提醒會補送。',
      /^http:/i.test(url) && 'http 會以明文傳送 Token，只適合可信任的內網，建議改用 https。',
    ].filter(Boolean);
    if (hint.textContent !== notes.join('')) // 內容相同時不重繪，避免每次輸入都重複報讀
      hint.replaceChildren(...notes.flatMap((note, index) => index ? [el('br'), note] : [note]));
  }

  const submit = async () => {
    for (const name of ['url', 'topic', 'token', 'accessClientId', 'accessClientSecret']) flag(inputs[name]);
    const body = { expectedVersion: view.version, enabled: inputs.enabled.checked, url: inputs.url.value, topic: inputs.topic.value, accessEnabled: inputs.accessEnabled.checked };
    for (const { input } of secrets) if (!input.disabled && input.value !== '') body[input.name] = input.value;
    try {
      const saved = await write('PATCH', '/notifications', body);
      await reload(refresh, `已儲存，通知目前${saved.enabled ? '啟用中' : '已停用'}。`);
    } catch (problem) {
      const [name, reason] = FIELD_ERRORS[problem.code] ?? [];
      if (name) flag(inputs[name], reason);
      else if (problem.code === 'VERSION_CONFLICT') await reload(refresh, '通知設定已被其他操作修改，沒有儲存。已載入最新內容，請重新修改。');
      else throw problem;
    }
  };
  const form = el('form', {
    oninput: update,
    onsubmit: event => {
      event.preventDefault();
      busy(save, submit, error);
    },
  }, el('fieldset', { disabled: view.isolated }, el('legend', {}, '通知目的地'),
    el('label', { class: 'check' }, inputs.enabled, '啟用通知'),
    field('ntfy 伺服器網址', inputs.url), field('Topic', inputs.topic), boxes[0],
    el('label', { class: 'check' }, inputs.accessEnabled, '經由 Cloudflare Access 連線'), access, hint, error, save));
  update();

  if (view.isolated) page.append(el('p', { class: 'hint' }, '通知隔離中：由部署設定開啟，不會送出任何通知，也不可修改或測試。確認資料後，在主機移除 NextCueX__NotificationIsolation 並重建容器。'));
  page.append(el('div', { class: 'layout' }, el('section', { class: 'panel pad' }, form), tests(view, changed, refresh)));
}

// 兩種測試。只針對已儲存的內容，畫面有未儲存的變更時先要求儲存，避免誤以為測試的是新內容。
function tests(view, changed, refresh) {
  const result = el('p', { role: 'status', class: 'result' });
  const error = el('p', { class: 'error', role: 'alert' });
  const ready = () => {
    result.textContent = '';
    error.textContent = changed() ? '有尚未儲存的變更，請先儲存再測試。' : view.hasToken ? '' : '請先填寫並儲存設定。';
    return error.textContent === '';
  };
  // 執行測試並顯示結果。設定已被改過時不測試，載入最新內容由使用者重新決定。
  const run = async (path, messages) => {
    try {
      const { outcome } = await write('POST', `/notifications/${path}`, { expectedVersion: view.version });
      close();
      result.textContent = messages[outcome];
    } catch (problem) {
      if (problem.code !== 'VERSION_CONFLICT') throw problem;
      close();
      await reload(refresh, '通知設定已被其他操作修改，沒有執行測試。已載入最新內容，請確認後再試。');
    }
  };
  const connection = button('測試連線', () => {
    if (ready()) busy(connection, () => run('connection-test', CONNECTION), error);
  }, { disabled: view.isolated });
  const message = button('傳送測試通知', () => {
    if (ready()) ask('傳送測試通知', `會實際發布一則測試通知到 ${view.url} 的 Topic「${view.topic}」，訂閱的裝置都會收到。`, () => run('test-message', MESSAGE));
  }, { disabled: view.isolated });
  return el('section', { class: 'panel pad' }, el('h2', {}, '測試已儲存的設定'),
    el('p', {}, '測試連線只核對伺服器與帳號，不會發布訊息。通知停用時也可以測試。'),
    el('div', { class: 'actions' }, connection, message), result, error);
}

// 重新讀取後說明結果。原本的按鈕已重繪，因此將焦點移回表單。
async function reload(refresh, message) {
  await refresh();
  notify(message);
  $('#page [type=submit]')?.focus();
}
