/** 可直接顯示給使用者的錯誤。code 為服務的錯誤代碼，連不到服務時為 OFFLINE。 */
class Problem extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

let signOut;

// 設定 token 失效時的處理。由入口提供，連線模組不需要認識登入畫面。
export function onUnauthorized(handler) {
  signOut = handler;
}

// 呼叫 API。token 失效時交由入口處理。儲存期間畫面會鎖住，因此必須有逾時。
export async function api(path, options = {}) {
  const token = localStorage.getItem('token');
  let response;
  try {
    response = await fetch(path, { ...options, signal: AbortSignal.timeout(15000), headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' } });
  } catch {
    throw new Problem('OFFLINE', '連不到服務。確認手機連著家裡的 Wi-Fi，再試一次。');
  }
  if (response.status === 401) {
    if (token === localStorage.getItem('token')) signOut(); // 同時送出的請求較晚才失敗時，不可清掉剛輸入的新 token
    throw new Problem('UNAUTHORIZED', 'token 不正確，或已經停用。');
  }
  let body;
  try {
    body = await response.json();
  } catch {
    // 錯誤頁不是 JSON，或連線在傳送途中中斷。即使狀態為成功也視為失敗，重送才會沿用原識別碼。
    throw new Problem('UNEXPECTED', response.ok ? '沒收到完整的回應，請再試一次。' : `服務回應異常（${response.status}），請稍後再試。`);
  }
  if (!response.ok) throw new Problem(body.code, body.message);
  return body;
}

const unconfirmed = new Map();

// 送出寫入。沒收到成功回應時，相同內容重送會沿用原識別碼，服務才能認出是同一次操作而不重複寫入。
// 修改的內容含版本，不會誤認。新增沒有版本，須以 attempt 區分不同次的表單，否則日後新增相同內容會只拿到舊結果。
export async function write(method, path, body, attempt = '') {
  const key = `${attempt} ${method} ${path} ${JSON.stringify(body)}`;
  // 區網以 http 連線，瀏覽器不提供 crypto.randomUUID。
  const requestId = unconfirmed.get(key) ?? [...crypto.getRandomValues(new Uint8Array(16))].map(byte => byte.toString(16).padStart(2, '0')).join('');
  unconfirmed.set(key, requestId);
  const result = await api(path, { method, body: JSON.stringify({ requestId, ...body }) });
  unconfirmed.delete(key);
  return result;
}

// 以讀到的版本變更狀態，資料已被改過時由服務拒絕。
export const setStatus = (task, status) => write('POST', `/api/tasks/${task.id}/status`, { expectedVersion: task.version, status });
