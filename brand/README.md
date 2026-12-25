# NextCueX 品牌圖示「下一步」

N 的斜筆接上完成勾號。保留原始 64 × 64 畫布比例與兩筆交接位置，勿拉伸、加陰影或裁切右上尖端。

| 背景或用途 | 向量檔 | N 主筆 | 勾號 |
|---|---|---|---|
| 淺色 | [light.svg](svg/light.svg) | `#00694A` | `#39BA88` |
| 深色 | [dark.svg](svg/dark.svg) | `#72CFA7` | `#C8F87E` |
| 單色印刷 | [ink.svg](svg/ink.svg) | `#14231B` | 同主筆 |
| 深底反白 | [white.svg](svg/white.svg) | `#FFFFFF` | 同主筆 |

`png/` 的四款透明圖示均有 16、24、32、48、64、128、256、512、1024 px。獨立排版時四周建議至少留圖寬的 1/8。與 NextCueX 字樣並列時圖示可用空白替代文字，單獨代表品牌時使用「NextCueX」。

## 私人 ChatGPT 外掛

NextCueX 在建置時將 `chatgpt/icon.png` 和 `chatgpt/icon-dark.png` 嵌入 Host，供 MCP 初始化使用。更新素材後須重新建置服務，客戶端才能在下一次初始化時取得新版本。

將 `chatgpt/` 內四個檔案放入外掛的 `assets/`。這裡只有圖檔，沒有伺服器設定、憑證或可安裝的外掛封存檔。

| 欄位 | 路徑 | 尺寸 |
|---|---|---|
| `logo` | `./assets/logo.png` | 512 px |
| `logoDark` | `./assets/logo-dark.png` | 512 px |
| `composerIcon` | `./assets/icon.png` | 128 px |
| `composerIconDark` | `./assets/icon-dark.png` | 128 px |

## 管理頁與重新匯出

管理頁與分頁使用 `icon.svg`、`icon-dark.svg`。手機捷徑使用白底留邊的 `apple-touch-icon.png`（180 px）及 `icon-192.png`（192 px）。若系統沿用快取，可移除舊捷徑後重新加入主畫面。

幾何原稿為 `src/NextCueX.Host/wwwroot/icon.svg`。在有 Python 3、PyGObject、GdkPixbuf 及 librsvg 載入器的 Linux 環境，從儲存庫根目錄執行 `/usr/bin/python3 brand/export.py` 可重新產生衍生檔。一般建置與部署不需要這些工具。
