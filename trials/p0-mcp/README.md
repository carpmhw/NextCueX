# P0 客戶端讀寫實測

拋棄式測試伺服器，只有假資料，資料存在記憶體，停止即清空。全程請勿輸入真實待辦或機密。結果填入 [results.md](results.md)。

## 1. 啟動與停止

需要 .NET 10 SDK。在本目錄執行：

~~~bash
# 無驗證模式（ChatGPT 使用）
dotnet run server.cs | tee /tmp/p0-client.log

# Bearer 模式（測試客戶端能否附帶 token）
export TRIAL_TOKEN=$(openssl rand -hex 24)
dotnet run server.cs | tee /tmp/p0-client.log
~~~

- 端點：`http://127.0.0.1:18765/mcp`，傳輸方式為 Streamable HTTP。
- 停止：在同一個終端機按 `Ctrl+C`。
- 確認已關閉：`ss -ltn | grep ':18765 '` 沒有輸出。
- 本機寫入後讀回：另開終端機執行 `python3 verify_local.py`。Bearer 模式須先設定相同的 `TRIAL_TOKEN`。

每個請求輸出一行 JSON，包含 HTTP 狀態、工具名稱、協定版本、客戶端名稱與驗證方式，不記錄 token 內容。

## 2. 官方限制（查核日期 2026-12-23）

| 項目 | 目前說明 | 與計畫 §4、§8 的差異 |
|---|---|---|
| ChatGPT 方案 | 說明中心只列 Business、Enterprise、Edu 有完整 MCP，未提到 Pro、Plus、Free。Business 僅管理員與擁有者可新增 | **已變動**：原記載 Pro 可唯讀，現行頁面已無此句 |
| ChatGPT 平台 | 僅網頁版可連接自訂 MCP | 相同 |
| ChatGPT 入口 | Plugins → 加號 → Add custom MCP server，不必先開 Developer Mode | 新資訊 |
| ChatGPT 驗證 | OAuth、無驗證、兩者混用。沒有 Bearer token 選項 | 相同 |
| ChatGPT 傳輸 | SSE 與 Streamable HTTP | 新資訊 |
| ChatGPT 寫入確認 | 寫入預設需確認，可在同一對話記住選擇。未標 `readOnlyHint` 視為寫入 | 相同 |
| Secure MCP Tunnel | 文件列出個人帳號的設定方式，需 Platform 的 Tunnels 權限與執行用 API key。能否在個人 ChatGPT 選用仍待實測 | 原記載為企業客戶推出 |
| Claude 方案 | 自訂連接器適用 Free（限一個）、Pro、Max、Ultra、Team、Enterprise | 新增的替代客戶端 |
| Claude 驗證 | OAuth、無驗證、**固定 Bearer token 或 API key** | P1 的 API token 可直接使用 |
| Claude 平台 | 網頁、桌面、手機。連線由 Anthropic 雲端發出，須公開 HTTPS 443 埠 | — |
| C# MCP SDK | 最新 2.5.0（2026-12-18）。移除 .NET 8、9，.NET 10 專案的相依套件升至 11.0.1。2.4.x 不再維護 | 計畫下限 2.3.1 仍成立，建議 P2 鎖定 2.5.0 |
| ntfy iOS | 自架仍須設定 `upstream-base-url` | 相同 |

來源：[OpenAI 說明中心](https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt)、[自訂 MCP 文件](https://developers.openai.com/api/docs/guides/custom-mcp-server)、[Secure MCP Tunnel](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels)、[Claude 自訂連接器](https://support.claude.com/en/articles/11175166-get-started-with-custom-connectors-using-remote-mcp)、[Claude 連接器驗證](https://claude.com/docs/connectors/building/authentication)、[C# SDK 發行紀錄](https://github.com/modelcontextprotocol/csharp-sdk/releases)、[ntfy 已知問題](https://docs.ntfy.sh/known-issues/)。

## 3. ChatGPT 實測步驟（由使用者操作）

### 3.1 先看帳號有沒有入口

1. 用電腦瀏覽器登入 ChatGPT，記下方案名稱。
2. 開啟 <https://chatgpt.com/plugins>，按加號，看有沒有 **Add custom MCP server**。
3. 沒有的話，在 results.md 將「新增自訂 MCP」記為失敗，直接跳到第 4 節。

### 3.2 建立外網通道（擇一）

以無驗證模式啟動伺服器後：

**A. Secure MCP Tunnel（優先，不公開伺服器）**

1. 到 <https://platform.openai.com/settings/organization/tunnels> 建立 tunnel，關聯到你的 ChatGPT workspace，並下載 `tunnel-client`。
2. 執行下列命令。API key 只輸入在自己的終端機，不要貼給 Agent。

~~~bash
read -rs CONTROL_PLANE_API_KEY && export CONTROL_PLANE_API_KEY
tunnel-client init --profile p0-trial --tunnel-id <你的 tunnel_id> --mcp-server-url http://127.0.0.1:18765/mcp
tunnel-client doctor --profile p0-trial --explain
tunnel-client run --profile p0-trial
~~~

**B. Cloudflare Quick Tunnel（臨時公開網址）**

~~~bash
cloudflared tunnel --url http://127.0.0.1:18765
~~~

MCP 網址為輸出的 `https://….trycloudflare.com/mcp`。知道網址的人都能存取，測完立即關閉。官方註明 Quick Tunnel 不支援 SSE，而本伺服器以 SSE 格式回應，因此可能連不上。此時將結果記為「通道失敗」，不要記為 ChatGPT 不支援，並改用 A 或自己的 HTTPS 網域。

**C. 既有的 Cloudflare Tunnel**

cloudflared 與測試伺服器在同一台主機時，service 填 `http://127.0.0.1:18765`，不需要改綁定。cloudflared 在另一台機器時：

~~~bash
# 只放行 cloudflared 那台機器
sudo ufw allow from <cloudflared 主機 IP> to any port 18765 proto tcp
unset TRIAL_TOKEN
TRIAL_HOST=0.0.0.0 dotnet run server.cs | tee /tmp/p0-client.log
~~~

在 Tunnel 新增 public hostname，使用不易猜到的臨時子網域，service 填 `http://<測試主機的區網 IP>:18765`。MCP 網址為 `https://<子網域>/mcp`。

- 不要在此網域套用 Cloudflare Access 登入，ChatGPT 無法通過。
- ChatGPT 只能用無驗證模式，因此知道網址的人都能讀寫假資料。測完立即移除 public hostname，並執行 `sudo ufw delete allow from <cloudflared 主機 IP> to any port 18765 proto tcp`。

### 3.3 連線與讀寫

1. 在 Add custom MCP server 填入名稱 `P0 Trial`，Connection 填網址或選 Tunnel，驗證選 **No authentication**，確認風險後建立並安裝。
2. 開新對話，輸入 `@` 選取 P0 Trial，依序說：
   - 讀取：「用 P0 Trial 列出所有測試待辦」。應看到「假資料：更新 NAS 憑證」。
   - 寫入：「用 P0 Trial 新增測試待辦：假資料 ChatGPT 寫入測試」。記下是否跳出確認。
   - 再寫一筆，記下是否再次要求確認。
3. 另開新對話再讀取一次，確認剛才寫入的項目還在。
4. 用手機 App 開啟 ChatGPT，試著選取 P0 Trial 讀取與寫入。
5. 將 `/tmp/p0-client.log` 中的 `versionHeader`、`userAgent` 填入 results.md。

判定寫入成功須同時符合：紀錄出現 `add_trial_task` 且 `status` 為 200，並且新對話讀得到該筆。只有 ChatGPT 說「已新增」不算。

## 4. 替代客戶端（ChatGPT 無法寫入時至少測一款）

### Claude 網頁與手機

1. 以 Bearer 模式啟動伺服器，並建立公開 HTTPS 通道（3.2 的 B 或自己的網域）。
2. 到 <https://claude.ai/customize/connectors> → Add → Add custom connector，填入 `https://…/mcp`。
3. Sign-in method 選 **API key**，貼上 `TRIAL_TOKEN` 的值，Send as 選 **Authorization: Bearer**。
4. 重複 3.3 的第 2 至 5 步。

### Codex CLI 與 Claude Code（本機，不需外網通道）

以 Bearer 模式啟動伺服器，在設定了相同 `TRIAL_TOKEN` 的另一個終端機執行。下列寫法只影響該次執行，不修改個人設定：

~~~bash
codex -c 'mcp_servers.trial.url="http://127.0.0.1:18765/mcp"' \
      -c 'mcp_servers.trial.bearer_token_env_var="TRIAL_TOKEN"'

claude --strict-mcp-config --mcp-config '{"mcpServers":{"trial":{"type":"http","url":"http://127.0.0.1:18765/mcp","headers":{"Authorization":"Bearer ${TRIAL_TOKEN}"}}}}'
~~~

說法同 3.3 第 2、3 步，將「P0 Trial」換成「trial」。

## 5. 結束

1. `Ctrl+C` 停止通道與測試伺服器，並執行第 1 節的關閉確認。使用既有 Cloudflare Tunnel 時，移除 public hostname 與 ufw 規則，不要停掉整個 Tunnel。
2. 在 ChatGPT 與 Claude 移除 P0 Trial，刪除 Platform 的測試 tunnel 並撤銷該 API key。
3. 在 results.md 填寫關閉時間。
