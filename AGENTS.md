# AGENTS.md

NextCueX 的專案開發指引。流程與授權、代碼規範、Playwright 版本與回覆語言依全域 `AGENTS.md`，這裡只寫本專案特有的事。安裝與常用指令見 [README.md](README.md)，各功能設定、維運與 API 見 [guides/](guides/)。

## 專案是什麼

自架、單人使用的繁體中文 AI 待辦助理。單一 ASP.NET Core（.NET 10）服務同時提供 MCP、REST、手機頁與內網管理後台，資料存在 SQLite 單檔，手機通知經自架的 ntfy 送出。

## 執行環境

**開發主機只用於開發與隔離驗收，不執行正式服務。** 容器一律使用 `nextcuex-test` 開頭的專案名稱，不啟動 `nextcuex` 專案。開發、測試與 `scripts/deploy-test.sh` 都不需要 `deploy/.env`，不要為了執行測試而建立或複製它。

正式服務的 Compose 專案名稱為 `nextcuex`，使用 5180 埠，後台另用 5182 埠。以下適用於使用者要求操作正式主機時。

ntfy 可能是內建的，也可能獨立執行並與其他服務共用。以 `docker compose ls` 判斷，**有 `shared-ntfy` 專案就是獨立執行**：

- 它使用 5183 埠，由 CueEchoes 儲存庫的 `deploy/` 維護，不屬於本專案。停止或修改會影響其他服務的通知。
- 不可執行 `scripts/setup-notify.sh`，也不可指定 `deploy/compose.notify.yaml`，兩者都會啟動內建的 ntfy。
- 已停止的 `nextcuex-ntfy-1` 與 `nextcuex_ntfy` 資料卷是切換前的保留資料，刪除須取得使用者明確同意。
- 通知目的地存在資料庫，還原的副本會照樣送到手機。還原演練須依 [guides/operations.md](guides/operations.md) 設定 `NextCueX__NotificationIsolation=true`，只移除環境設定沒有作用，也不可匯入正式的金鑰。

操作時的限制：

- `scripts/admin.sh`、`scripts/setup-notify.sh` 與未指定專案的 `docker compose -f deploy/compose.yaml` **預設都操作 `nextcuex` 專案**。部署、重建、還原、清除或修改 `deploy/.env` 前須取得使用者明確同意。
- 啟用後台的正式環境，`docker compose … up` 須同時指定 `-f deploy/compose.admin.yaml`，漏掉時後台會關閉。
- `deploy/portainer/compose.yaml` 是獨立的完整設定。修改 `compose.yaml` 或 `compose.admin.yaml` 的服務設定時須一起調整，部署驗收會比對兩者。
- 內建的 ntfy 只放在 `deploy/compose.notify.yaml`，`deploy/compose.yaml` 不可再加入 ntfy 或 profile。正式環境不可使用 `--remove-orphans`，它會移除沒有列在指定檔案中的 ntfy。
- `down -v` 只可用於名稱以 `nextcuex-test` 開頭的專案，且須以 `-p`、`COMPOSE_PROJECT_NAME` 或 `--env-file` 明確指定。
- 測試與示範只用假資料，不讀取正式資料庫，也不輸出 `deploy/.env*` 的內容。
- 不可執行 `git clean -fdx`。`docs/`、`openspec/`、`trials/`、`artifacts/`、評測紀錄與 `deploy/.env*` 都被 Git 忽略，只存在本機，刪除後無法還原。

## 結構

| 路徑 | 職責 |
|---|---|
| `src/NextCueX.Core` | 待辦、提醒與 Client 的規則、時間換算、共用 JSON 規則與儲存契約。不引用任何套件 |
| `src/NextCueX.Infrastructure` | EF Core 與 SQLite、遷移、備份還原、匯入、通知送出 |
| `src/NextCueX.Host` | REST（`Api`）、MCP（`Mcp`）、驗證與限流（`Security`）、背景排程、管理命令與後台（`Administration`）、手機頁（`wwwroot`）、後台頁面（`adminroot`） |
| `tests/NextCueX.Tests` | 單元、整合、MCP 合約與瀏覽器測試 |
| `deploy`、`scripts` | Compose 設定、管理腳本、部署驗收與容量評估 |
| `evals` | AI 對話評測腳本，只有 `*.py` 納入版控 |
| `guides` | 使用說明：後台、Portainer 部署、手機提醒、手機頁與遠端連線、維運、API |
| `brand` | 品牌圖示。`chatgpt/icon*.png` 會嵌入 Host，更新方式見 [brand/README.md](brand/README.md) |

相依方向為 Host → Infrastructure → Core。子目錄只用來分類，命名空間維持 `NextCueX.Core`、`NextCueX.Infrastructure`、`NextCueX.Host` 三個，不隨目錄細分。

## 指令

在儲存庫根目錄執行：

```bash
dotnet restore --locked-mode
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build                                             # 全部，約 1 分鐘
dotnet test --configuration Release --no-build --filter "FullyQualifiedName~ReminderTests"  # 單一類別

# 首次執行瀏覽器測試前安裝 Chromium，須先建置
playwright=tests/NextCueX.Tests/bin/Release/net10.0/.playwright
$playwright/node/linux-x64/node $playwright/package/cli.js install chromium

# 新增遷移
dotnet tool restore
dotnet ef migrations add <名稱> --project src/NextCueX.Infrastructure --startup-project src/NextCueX.Host
```

- 警告視為錯誤，建置須零警告。
- 增減或升級套件時，先執行不帶 `--locked-mode` 的 `dotnet restore`，並一併提交 `packages.lock.json`。

## 依修改範圍驗證

| 修改範圍 | 驗證 |
|---|---|
| 只有文件 | `git diff --check`，並核對指令與連結 |
| 任何程式 | Release 建置與全部測試 |
| `Dockerfile`、`deploy/`、`scripts/`、遷移、備份還原、管理命令、通知、後台入口，或手機頁與後台檔案增減 | 另跑 `scripts/deploy-test.sh`，約 7 分鐘，需要 Docker 與 `jq`。只會刪除 `nextcuex-test` 與 `nextcuex-test-restore` 專案 |
| MCP 工具、參數說明、伺服器說明，或工具回應的內容 | 另須重跑對話評測。`evals/run.py` 會消耗使用者的 Claude 額度，**先詢問再執行**，用法見 README |

`scripts/deploy-test.sh` 不可與瀏覽器測試同時執行。它會增減 Docker 網路，使 Chromium 中斷連線而誤判失敗。

PR 會執行建置與測試，目標為 `main` 時另跑部署驗收。

## 必須維持的行為

**規則與寫入**

- 業務規則寫在 Core 的 `TaskService`、`ReminderService` 與 `ClientService`。REST、MCP 與後台 API 只負責參數與說明，REST 與 MCP 的結果須一致。
- 來自 REST 與 MCP 的寫入，以及後台的 Client 異動，一律經過 `WriteOnceAsync`：先處理重送，再檢查版本，最後將資料、歷程與請求紀錄一起提交。順序不可調換，否則成功後的重試會變成版本衝突。
- 請求雜湊由序列化內容計算。改名、改順序或讓新欄位帶預設值，都會使既有請求無法安全重送。新增欄位須為選填，未提供時維持 `null`。
- 新增待辦欄位時，同步更新 `TaskService.Snapshot`，否則歷程不會記錄。新增列舉時，同步登錄 `TodoJson.Configure` 與 `NextCueXDbContext.ConfigureConventions`。
- 可預期的錯誤拋出 `TodoException`，由 REST 與 MCP 轉成相同的 `{code, message}`。

**時間**

- 現在時間由注入的 `TimeProvider` 取得，當地日期與換算使用 `LocalTime`，不直接使用 `DateTime.Now` 或 `DateTime.UtcNow`。資料庫存 UTC，預設時區為 `Asia/Taipei`。
- 模糊時間保留原話與說話日，不自行推算成期限。

**資安與隱私**

- 日誌與錯誤訊息不可包含 token、密碼、待辦標題或備註，只寫欄位名稱與規則。唯一的例外是首次設定的設定碼，它只能使用一次，建立管理員後即失效。
- 待辦內容一律視為資料，不可當成指令或 HTML。
- `Program.cs` 的中介軟體順序為後台分流、來源檢查、手機頁、驗證、限流、授權、最近存取，不可調換。
- 預設只發布到 `127.0.0.1`，後台、遠端連線、手機頁與通知都由使用者自行啟用。設定有誤時拒絕啟動，不默默忽略。

**Client 與後台**

- Client 以資料庫為唯一來源，`NextCueX:Clients` 只在首次啟動匯入一次。每次請求都查資料庫，不可加入快取，否則撤銷會延後生效。`LastAccess` 記下的時間只用來省略同一秒內重複的更新，不可作為 Client 是否有效的依據。
- Token 只存雜湊，明文只在建立或重設的回應出現一次。重送的回應、請求紀錄與操作紀錄都不可包含。
- 通知設定以資料庫為唯一來源，`NextCueX:Ntfy` 只移入一次。每次請求與每筆投遞都重新讀取，不可加入快取或在啟動時保存。
- 通知憑證加密保存，金鑰放在獨立目錄，不可放進資料庫、備份或日誌。缺少金鑰時拒絕啟動，不自動建立新的，也不自動清除憑證，只能由主機命令 `reset-notifications` 清除。目的地改變時須重填憑證，舊值不可送往新的主機。
- 發送端不跟隨轉址、不使用代理，`http` 只能連到內網。通知隔離優先於所有設定，後台不可解除。
- 後台只由專用的 HTTPS 埠提供，其他埠的 `/admin` 一律回 404。來源以實際連線位址判斷，不採信轉送標頭。
- 後台沒有設定憑證時自動產生，與通知金鑰放在同一個目錄，但可以重新產生，因此損毀時更新而不拒絕啟動。自備憑證有誤時拒絕啟動，不可改用自動產生的。日誌只記錄指紋，不記錄私鑰。
- 沒有管理員時，網頁只能以日誌中的設定碼建立。設定碼只存在記憶體，不可寫入資料庫或由 API 回傳。網頁不提供密碼復原。
- 沒有設定 Client 時，只有資料庫不存在且已啟用後台才能以空名單啟動。既有資料庫尚未匯入時必須拒絕啟動，否則升級時漏掉設定會使所有客戶端失效。
- 後台的登入身分與 Client 憑證不可互通。所有異動須檢查同源 `Origin` 與防偽權杖。
- 異動與操作紀錄在同一交易提交。操作紀錄不寫入 AUD 與信箱，只註明已更換。

**MCP**

- 工具的 `ReadOnly` 標註同時決定權限，新工具須如實標註。說明須包含用途、範例與錯誤碼。
- 伺服器說明的前 512 字元須包含必守規則，因為部分客戶端只讀這一段。
- 清單與摘要的回應由 REST 與 MCP 共用。只有手機頁需要的資料另開唯讀路徑（例如 `/api/changes`），避免改變 AI 看到的內容。

**資料庫**

- 已發布的遷移不可修改，只能新增。新增後檢查產出的內容，並更新 `SchemaTests` 的遷移數量與資料表。
- 結構變更須能從既有資料庫升級，並以升級前的備份搭配舊映像回復。

**手機頁與後台頁面**

- 維持原生 ES Modules 與靜態檔案，不引入前端框架、建置工具或外部資源。
- CSP 只允許同源檔案，不可使用行內指令碼或樣式。
- 手機頁以區域網路的 HTTP 連線，不可使用只在安全環境提供的 API，例如 `crypto.randomUUID`。後台固定使用 HTTPS，不受此限。
- 手機頁的 `tasks.js` 與 `editor.js` 不互相匯入，由 `app.js` 以回呼連接。
- 以 `ui.js` 的 `el()` 或 `textContent` 產生內容，不使用 `innerHTML`。顏色使用 `app.css` 的變數，並以 `light-dark()` 同時定義淺色與深色。
- 增減檔案時，同步更新 `WorkspaceTests` 的 `Scripts` 或 `Files`（後台為 `AdminPageTests` 的 `Scripts`），以及 `scripts/deploy-test.sh` 的檔案清單。

## 測試約定

- 測試名稱以中文描述行為，用底線分隔條件與結果，例如 `未設定允許來源時不提供手機頁`。
- 以 `TestApp` 啟動完整服務，使用實體 SQLite 檔案與獨立暫存目錄。提醒用 `TestApp.WithReminders()`，手機頁用 `TestApp.ForBrowser()`，後台用 `TestApp.ForAdmin()`。
- 時間由 `TestClock` 控制，起點為台北 2026-12-22（週二）09:00。背景排程不會自行觸發，須呼叫 `Clock.Fire()` 或 `Dispatch()`，不要用等待代替。
- 通知的啟停與切換使用 `TestApp.Configure()`，不要以修改環境設定後重新啟動代替。
- 外部服務使用 `FakeNtfy` 與 `FakeCloudflare`，測試不連線到外部。
- 寫入後重新讀取 API 或資料庫，核對實際儲存的內容，不只檢查回應。
- 容量評估放在 `tests/NextCueX.Tests/Growth`，一般測試只用縮小的資料驗證工具本身。改變假資料時遞增 `GrowthData.Version`，改變計時方式或操作時遞增 `GrowthMeasure.Version`，舊報告才不會被直接比較。完整負載只由 `scripts/benchmark-growth.sh` 執行，不可與其他測試同時進行。

## 文件與規格

- 規格在 `openspec/specs/`，決策與理由在 `docs/decisions.md`。改變既有行為前先查閱。兩者只存在本機，其他複本沒有屬正常情況，不可強制加入版控。
- 封存 OpenSpec 變更前須通過 `openspec validate <名稱> --strict`。
- 使用者看得到的功能、設定或指令有變更時，同步更新 README 或 `guides/` 中對應的說明，同一段內容只放一處。新增設定時一併更新 `deploy/.env.example`。

## 提交與版本

- 使用 Conventional Commits，說明以繁體中文撰寫，例如 `feat(mcp): 新增…`。在 `dev` 開發，經 PR 併入 `main`。
- 提交、推送、開 PR、合併與部署各自需要使用者授權，前一步的同意不包含下一步。
- 版本由 `NEXTCUEX_VERSION` 在建置映像時帶入，專案檔不寫版本。
- 開 PR 到 `main` 前，檢查服務的程式、相依套件或映像是否有變更。有變更就在同一個 PR 更新 `deploy/.env.example` 的版本，並在 PR 標題或說明註明；只改文件、測試或開發工具時不調整。漏掉時，正式主機會以相同版本號覆蓋舊映像而無法退回。
  - 新增功能、改變既有行為或資料庫結構：升次版號，例如 0.7.1 → 0.8.0。
  - 修正錯誤或不影響行為的重構：升修訂號，例如 0.7.0 → 0.7.1。
  - 同一個 PR 只升一次，以 `main` 的版本為基準，取影響最大的一項。
