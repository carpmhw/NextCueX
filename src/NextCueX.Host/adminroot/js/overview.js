import { api } from './api.js';
import { entry } from './pages.js';
import { KINDS, whenOf } from './summaries.js';
import { ago, between, button, el, fact, fullTime, lastTime, timeOf } from './ui.js';

const CERTIFICATE = '自動產生的憑證重新啟動服務即會更新，自備憑證請更換檔案後重新啟動。';
const RETRY = '請查看服務日誌，再重新整理。';
// 每次建立新的連結，因為同一個節點不能同時放在兩處。
const deliveries = () => el('a', { href: '#deliveries' }, '投遞診斷');

// 各項異常的名稱與查核方向，順序由服務決定。
const WARNINGS = {
  CERTIFICATE_EXPIRED: ['後台憑證已過期', CERTIFICATE],
  CERTIFICATE_EXPIRING: ['後台憑證將在 30 天內到期', CERTIFICATE],
  DATABASE_UNREADABLE: ['無法讀取資料庫統計', RETRY],
  BACKUP_UNREADABLE: ['無法讀取備份目錄', '無法判斷備份是否正常。請確認服務有目錄的讀取權限，再查看服務日誌。'],
  BACKUP_STALE: ['超過 48 小時沒有成功的備份', '請查看服務日誌的「每日備份失敗」，並確認磁碟空間與備份目錄的寫入權限。'],
  BACKUP_COPY_STALE: ['超過 48 小時沒有複製到另一台裝置', '請確認 copy-backups.sh 的排程，以及另一台裝置是否可以連線。'],
  NOTIFICATION_UNREADABLE: ['無法讀取通知狀態', RETRY],
  NOTIFICATION_FAILING: ['手機通知連續失敗', '請到', deliveries, '查看失敗原因。'],
  NOTIFICATION_ISOLATED: ['通知隔離中', '不會送出任何通知。確認資料後，在主機移除 NextCueX__NotificationIsolation 並重建容器。'],
};

// 列出異常。未列出的代碼直接顯示，日後新增時不會被忽略。
const alerts = codes => el('section', { class: 'panel pad gap' }, el('h2', {}, '需要處理'),
  codes.length === 0 ? el('p', {}, '目前沒有需要處理的項目。') : el('ol', { class: 'alerts' }, codes.map(code => {
    const [title, ...advice] = WARNINGS[code] ?? [code, RETRY];
    return el('li', {}, el('b', { class: 'error' }, title), el('p', {}, advice.map(part => typeof part === 'function' ? part() : part)));
  })));

// 讀取失敗的項目，不可顯示成零或沒有紀錄。
const unreadable = name => fact(name, '無法取得', { class: 'error' });
// 檔案大小。不足 1 KB 的部分進位，避免顯示為 0。
const sizeOf = bytes => bytes < 1048576 ? `${Math.ceil(bytes / 1024)} KB` : `${(bytes / 1048576).toFixed(1)} MB`;

// 一組資訊。hint 補充數字的意義。
const card = (title, facts, ...hint) => el('section', { class: 'panel pad' }, el('h2', {}, title), el('dl', { class: 'facts' }, facts), el('p', { class: 'hint' }, hint));

// 手機通知。隔離優先於停用，兩者都沒有下次時間。
function notificationCard(data) {
  if (!data) return card('手機通知', unreadable('狀態'));
  return card('手機通知', [
    fact('狀態', data.isolated ? '隔離中' : data.enabled ? '啟用中' : '已停用'),
    fact('待送提醒', `${data.pendingReminders} 筆`),
    fact('連續失敗', data.failing ? `${data.failing} 筆` : '沒有', { class: data.failing > 0 && 'error' }),
    fact('最近一次 ntfy 接受', lastTime(data.lastAcceptedAtUtc)),
    fact('最近一次確定未送出', lastTime(data.lastFailedAtUtc)),
    fact('最近一次結果未知', lastTime(data.lastUnknownAtUtc)),
    data.summaries.map(item => fact(`下次${KINDS[item.kind]}`, whenOf(item))),
  ].flat(), '「ntfy 已接受」不代表手機已收到。待送提醒不含摘要，已排定而等待重試的通知請看', deliveries(), '。');
}

// 讀取系統資訊。
async function readSystem() {
  const view = await api('GET', '/overview');
  const { database, backup } = view;
  return [view.asOfUtc,
    alerts(view.warnings),
    el('div', { class: 'cards' },
      card('系統', [
        fact('版本', view.version),
        fact('啟動時間', fullTime(view.startedAtUtc)),
        fact('已運行', between(view.startedAtUtc, view.asOfUtc)),
        fact('後台憑證到期', fullTime(view.certificateExpiresAtUtc)),
      ], '觀測於 ', timeOf(view.asOfUtc), '，時間皆為台北時間。只在開啟頁面與重新整理時讀取。'),
      notificationCard(view.notifications),
      card('資料與備份', [
        database ? [
          fact('資料庫主檔', `${sizeOf(database.sizeBytes)}（不含 WAL）`),
          fact('待辦', `${database.tasks} 筆`), fact('歷程', `${database.events} 筆`), fact('投遞', `${database.deliveries} 筆`),
        ] : unreadable('資料庫'),
        backup ? [
          fact('本機備份', `${backup.count} 份`), fact('最近成功備份', lastTime(backup.lastBackupAtUtc)), fact('最近異機複製', lastTime(backup.lastCopiedAtUtc)),
        ] : unreadable('本機備份'),
      ].flat(), '異機複製為選用，沒有紀錄時不會警告。'))];
}

// 讀取 Client 統計、最近存取與最近五筆操作。
async function readActivity() {
  const [list, { items }] = await Promise.all([api('GET', '/clients'), api('GET', '/audit?limit=5')]);
  const latest = list.items.filter(c => c.lastAccessAtUtc).sort((a, b) => b.lastAccessAtUtc.localeCompare(a.lastAccessAtUtc))[0];
  const readOnly = list.items.filter(c => c.access === 'ReadOnly').length;
  const totals = [['全部 Client', list.total], ['啟用中', list.enabled], ['已停用', list.disabled], ['可寫入', list.writable], ['唯讀', readOnly]];
  return [new Date().toISOString(),
    el('section', { class: 'panel pad gap' }, el('h2', {}, 'Client'),
      el('div', { class: 'totals' }, totals.map(([name, count]) => el('dl', {}, el('dt', {}, name), el('dd', {}, String(count))))),
      el('p', {}, latest ? `最近存取：${latest.name}，${ago(latest.lastAccessAtUtc)}` : '尚無存取紀錄'),
      el('p', { class: 'hint' }, '「可寫入」只計啟用中的 Client，「唯讀」包含已停用的。')),
    el('section', { class: 'panel pad gap' }, el('h2', {}, '最近操作'), el('ol', { class: 'entries' }, items.map(entry)))];
}

// 一個獨立讀取的區塊，read 回傳讀取時間與內容。失敗時不影響其他區塊，並為保留的舊內容標明時間。
function region(name, read) {
  const note = el('p', { class: 'error', role: 'alert' });
  const body = el('div');
  let readAt;
  return {
    node: el('div', {}, note, body),
    // 重新讀取，回傳是否成功。登入失效時照樣拋出，讓換頁流程停下，不搶走登入畫面的焦點。
    async update() {
      try {
        const [at, ...nodes] = await read();
        readAt = at;
        body.replaceChildren(...nodes);
        note.textContent = '';
        return true;
      } catch (problem) {
        if (!problem.code || problem.code === 'UNAUTHORIZED') throw problem;
        note.textContent = readAt ? `${name}無法更新，以下是 ${fullTime(readAt).textContent} 的資料，可能已經過期。` : `無法取得${name}，請重新整理再試。`;
        return false;
      }
    },
  };
}

// 系統總覽。回傳放在標題旁的重新整理按鈕。不自動更新，否則工作階段永遠不會因閒置而失效。
export async function renderOverview(page) {
  const regions = [region('系統資訊', readSystem), region('Client 與操作紀錄', readActivity)];
  const state = el('p', { role: 'status' });
  // 同時更新所有區塊，首次載入與重新整理共用。
  const update = () => Promise.all(regions.map(r => r.update()));
  // 讀取中仍可保有焦點，因此不用 disabled，改為忽略重複的操作
  const refresh = button('重新整理', async () => {
    if (refresh.hasAttribute('aria-disabled')) return;
    refresh.setAttribute('aria-disabled', 'true');
    state.textContent = '讀取中…';
    try {
      state.textContent = (await update()).every(Boolean) ? '已更新' : '更新失敗';
    } catch (problem) {
      if (problem.code !== 'UNAUTHORIZED') throw problem; // 入口已換成登入畫面
    } finally {
      refresh.removeAttribute('aria-disabled');
    }
  });
  page.append(...regions.map(r => r.node));
  await update();
  return el('div', { class: 'tools' }, state, refresh);
}
