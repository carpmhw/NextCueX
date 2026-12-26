/** 可直接顯示給使用者的錯誤。code 為服務的錯誤代碼，連不到服務時為 OFFLINE。 */
class Problem extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

let csrf = '';
let signOut;

// 設定登入失效時的處理。由入口提供，連線模組不需要認識登入畫面。
export function onUnauthorized(handler) {
  signOut = handler;
}

// 送出請求。登入失效時交由入口處理，仍拋出錯誤讓呼叫端停止後續動作。
export async function api(method, path, body) {
  let response, text;
  try {
    response = await fetch(`api${path}`, {
      method, signal: AbortSignal.timeout(20000), // 通知測試最多等待上游 15 秒，須留有餘裕
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf },
      body: body && JSON.stringify(body),
    });
    text = await response.text();
  } catch {
    throw new Problem('OFFLINE', '連不到服務，結果尚未確認。請稍候再試一次。');
  }
  let result = {};
  try {
    if (text) result = JSON.parse(text);
  } catch {
    throw new Problem('UNEXPECTED', `服務回應異常（${response.status}），請稍後再試。`);
  }
  if (response.ok) return result;
  // 服務重新啟動後防偽權杖與登入都會失效，此時先收到的是防偽錯誤。
  if (response.status === 401 || (result.code === 'CSRF_INVALID' && !(await session()).signedIn)) {
    await signOut();
    throw new Problem('UNAUTHORIZED', '登入已失效，請重新登入。');
  }
  throw new Problem(result.code, result.message);
}

// 讀取登入狀態並更新防偽權杖。權杖綁定身分，登入與登出後都須重新取得。
export async function session() {
  const state = await api('GET', '/session');
  csrf = state.csrfToken;
  return state;
}

const unconfirmed = new Map();

// 送出異動。沒收到明確結果時，相同內容重送會沿用原識別碼，服務才能認出是同一次操作。
// 新增沒有版本，須以 attempt 區分不同次的表單。
export async function write(method, path, body, attempt = '') {
  const key = `${attempt} ${method} ${path} ${JSON.stringify(body)}`;
  const requestId = unconfirmed.get(key) ?? crypto.randomUUID();
  unconfirmed.set(key, requestId);
  try {
    const result = await api(method, path, { requestId, ...body });
    unconfirmed.delete(key);
    return result;
  } catch (problem) {
    if (problem.code !== 'OFFLINE' && problem.code !== 'UNEXPECTED') unconfirmed.delete(key);
    throw problem;
  }
}
