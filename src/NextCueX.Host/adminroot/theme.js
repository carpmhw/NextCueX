// 在畫面繪製前套用已選擇的外觀，避免先閃過另一種配色。CSP 不允許行內指令碼，因此獨立成檔。
try {
  const saved = localStorage.getItem('nextcuex-admin-theme');
  if (saved === 'dark' || saved === 'light') document.querySelector('meta[name=color-scheme]').content = saved;
} catch {
  // 瀏覽器禁止儲存時跟隨系統。
}
