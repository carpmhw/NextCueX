import { api, onUnauthorized } from './js/api.js';
import { connectList, edit, openSheet } from './js/editor.js';
import { clearFilters, onFilter } from './js/filter.js';
import { closeOrganizer, connectOrganizer } from './js/organize.js';
import { closeReminders, onReminderSaved, refreshSheet } from './js/reminder-sheet.js';
import { clearReminders, onReminders } from './js/reminders.js';
import { currentView, filterChanged, go, listData, load, onOpen, render, retryReminders, settle, showReminders } from './js/tasks.js';
import { $ } from './js/ui.js';

// 清除已失效的 token 並回到登入畫面。
function showLogin() {
  localStorage.removeItem('token');
  clearFilters();
  clearReminders();
  closeReminders();
  closeOrganizer();
  $('#sheet').close();
  $('#toast').hidePopover(); // 提示中的「復原」屬於前一個帳號
  $('#app').hidden = true;
  $('#login').hidden = false;
}

onUnauthorized(showLogin);
onOpen(edit);
onFilter(filterChanged);
onReminders(showReminders);
onReminderSaved(load);
connectList({ data: listData, load });
connectOrganizer({ data: listData, load, render, settle });

$('#login').addEventListener('submit', async event => {
  event.preventDefault();
  const error = $('#login-error');
  error.hidden = true;
  localStorage.setItem('token', $('#token').value.trim());
  try {
    await api('/api/changes');
  } catch (problem) {
    showLogin();
    error.textContent = problem.message;
    error.hidden = false;
    return;
  }
  $('#token').value = '';
  await load();
});
$('#remind-error button').addEventListener('click', retryReminders);
$('#add').addEventListener('click', () => openSheet(null));
// 分頁記在網址，手機的返回鍵才會回到上一個分頁，重新整理也停在原處。
for (const button of document.querySelectorAll('nav button')) button.addEventListener('click', () => { location.hash = button.dataset.view; });
window.addEventListener('hashchange', () => { if (listData()) go(currentView()); });
// 從其他 App 切回來時更新，才看得到 AI 剛做的修改。
document.addEventListener('visibilitychange', () => {
  if (document.hidden || !localStorage.getItem('token')) return;
  load();
  refreshSheet({ quiet: true }); // 讀不到時，清單已經會提示
});

if (localStorage.getItem('token')) load();
else showLogin();
