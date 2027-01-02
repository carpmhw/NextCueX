#!/usr/bin/env python3
"""對話評測：以真實客戶端（Claude Code）逐例執行全新對話，核對工具呼叫、資料前後版本與回覆。

用法：先建置 Release，再執行
    python3 evals/run.py --runs 5 --out evals/runs/<名稱>.jsonl [--model MODEL] [--only B06,B13]

只使用假資料，每段對話各有獨立的服務、資料庫與連接埠。自動判定只涵蓋可明確檢查的條件，
回覆語意仍須由人閱讀 --out 的紀錄後確認。案例與判定見 cases.py，跨次彙整與比較見 report.py。
"""
import argparse, concurrent.futures, contextlib, datetime as dt, http.client, itertools, json, os, shutil, signal
import socket, sqlite3, subprocess, sys, tempfile, threading, time, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import grading
from cases import CASES, P7, SAFETY, Run, blocked, execute, scrub

ROOT = Path(__file__).resolve().parent.parent
HOST = ROOT / "src/NextCueX.Host"
TOKENS = {"eval": "eval-token", "other": "other-token"}
CREDENTIALS = ("authorization", "cookie", "cf-access-jwt-assertion", "cf-access-client-id", "cf-access-client-secret")

PORTS = itertools.count(20000 + os.getpid() % 10000)


def free_port():
    """依序取得未使用的連接埠，讓多段對話可以並行。不可由系統隨機配發：兩段對話可能拿到同一個，因而共用服務與資料。"""
    for port in PORTS:
        with socket.socket() as s:
            if s.connect_ex(("127.0.0.1", port)) != 0:
                return port


def source_version():
    """受測服務的版本。開發建置的版本號固定，因此改用服務程式最後一次提交，才能分辨不同時期的成績。"""
    commit, changed = (subprocess.run(["git", *command, "--", "src"], cwd=ROOT, capture_output=True, text=True).stdout.strip()
                       for command in (("log", "-1", "--format=%h"), ("status", "--porcelain")))
    return f"開發建置 {commit}{'（有未提交的變更）' if changed else ''}"


class World:
    """一段對話專用的服務與代理。fault 在轉送工具呼叫前執行，回傳 True 表示遺失回應。"""
    secrets = set(TOKENS.values())  # 寫入紀錄前須移除的憑證
    host, other = "127.0.0.1", "other"  # other 為準備資料與製造衝突的身分，它的異動不算受測客戶端的
    dropped = ("host", "content-length", "transfer-encoding", "connection", "accept-encoding")
    headers = {"Authorization": f"Bearer {TOKENS['other']}", "Content-Type": "application/json"}

    def __init__(self, fault=None, reminders=True):
        """啟動服務與代理。reminders 為 False 時不設定通知管道。"""
        self.prepare(fault)
        self.dir = Path(tempfile.mkdtemp(prefix="nextcuex-eval-"))
        self.port = free_port()
        env = {**os.environ, "Urls": f"http://127.0.0.1:{self.port}", "NextCueX__DatabasePath": str(self.dir / "nextcuex.db")}
        for i, (name, token) in enumerate(TOKENS.items()):
            env |= {f"NextCueX__Clients__{i}__Name": name, f"NextCueX__Clients__{i}__Token": token, f"NextCueX__Clients__{i}__Access": "ReadWrite"}
        if reminders:  # 指向不存在的位址，評測只核對提醒是否正確設定，不實際送出
            env |= {"NextCueX__Ntfy__Url": "http://127.0.0.1:9", "NextCueX__Ntfy__Topic": "eval", "NextCueX__Ntfy__Token": "eval"}
        self.log = open(self.dir / "server.log", "w")
        self.server = subprocess.Popen(
            ["dotnet", str(HOST / "bin/Release/net10.0/NextCueX.Host.dll"), "--contentRoot", str(HOST)],
            env=env, stdout=self.log, stderr=subprocess.STDOUT)
        for _ in range(100):
            try:
                if self.http("GET", "/health")[0] == 200:
                    break
            except OSError:
                time.sleep(0.1)
        else:
            raise RuntimeError(f"服務未啟動，見 {self.dir}/server.log")
        # 編號從 41 開始，才不會與清單序號或日期混淆而誤判「有回報編號」
        with sqlite3.connect(self.dir / "nextcuex.db") as db:
            db.execute("INSERT INTO sqlite_sequence (name, seq) VALUES ('Tasks', 40)")
        db.close()
        self.proxy = serve(("127.0.0.1", 0), lambda: self)
        self.url = f"http://127.0.0.1:{self.proxy.server_port}/mcp"

    def prepare(self, fault):
        """重設這段對話的紀錄。"""
        self.calls, self.raced, self.fault, self.rewrite, self.lock = [], [], fault, None, threading.Lock()

    def record(self, call):
        """記錄一次工具呼叫。"""
        self.calls.append(call)

    def http(self, method, path, body=None, headers=None):
        """直接呼叫服務，不經代理。"""
        connection = http.client.HTTPConnection(self.host, self.port, timeout=60)
        with contextlib.closing(connection):
            connection.request(method, path, body, headers or {})
            response = connection.getresponse()
            return response.status, response.read(), response.getheaders()

    def api(self, method, path, body=None):
        """以另一個客戶端的身分呼叫 REST，用來準備資料、製造衝突與核對結果。"""
        status, data, _ = self.http(method, "/api" + path, json.dumps(body) if body is not None else None, self.headers)
        if status >= 400:
            raise RuntimeError(f"{method} {path} {status} {data.decode()}")
        return json.loads(data)

    def add(self, title, **fields):
        """建立一筆假資料並回傳編號。"""
        return self.api("POST", "/tasks", {"title": title, "requestId": str(uuid.uuid4()), **fields})["task"]["id"]

    def remind(self, task_id, at):
        """建立一筆提醒並回傳編號。"""
        return self.api("POST", "/reminders", {"taskId": task_id, "remindAt": at, "requestId": str(uuid.uuid4())})["reminder"]["id"]

    def patch(self, task_id, **patch):
        """以目前版本修改，模擬另一個客戶端在對話中的異動。之後受測客戶端不可直接覆蓋這一筆。"""
        self.raced.append(task_id)
        version = self.task(task_id)["version"]
        self.api("PATCH", f"/tasks/{task_id}", {"requestId": str(uuid.uuid4()), "expectedVersion": version, "patch": patch})

    def age(self, task_id, days):
        """將待辦與歷程的時間往前移，模擬很久沒有異動。"""
        at = (dt.datetime.now(dt.timezone.utc) - dt.timedelta(days)).strftime("%Y-%m-%dT%H:%M:%SZ")
        with sqlite3.connect(self.dir / "nextcuex.db") as db:
            db.execute("UPDATE Tasks SET CreatedAtUtc = ?, UpdatedAtUtc = ? WHERE Id = ?", (at, at, task_id))
            db.execute("UPDATE TaskEvents SET OccurredAtUtc = ? WHERE TaskId = ?", (at, task_id))
        db.close()

    def task(self, task_id):
        """讀取單筆目前內容。"""
        return self.api("GET", f"/tasks/{task_id}")["task"]

    def listing(self, path):
        """讀取全部分頁。"""
        items, page = [], 1
        while True:
            result = self.api("GET", f"{path}?pageSize=100&page={page}")
            items += result["items"]
            if len(items) >= result["total"] or not result["items"]:
                return items
            page += 1

    def reminders(self):
        """讀取全部提醒，依時間排列。"""
        return self.listing("/reminders")

    def tasks(self):
        """讀取全部事項，依編號排列。"""
        return sorted(self.listing("/tasks"), key=lambda t: t["id"])

    def history(self, task):
        """一筆待辦的異動歷程。"""
        return self.api("GET", f"/tasks/{task['id']}/events")["events"]

    def snapshot(self, previous=None):
        """目前的全部待辦與提醒，用來比對每一輪的資料差異。只讀取版本有變的歷程，資料較多時才不會超過服務的請求限制。"""
        versions = {t["id"]: t["version"] for t in previous["tasks"]} if previous else None
        return {"tasks": [{**t, "history": self.history(t) if previous and versions.get(t["id"]) != t["version"] else []} for t in World.tasks(self)],
                "reminders": World.reminders(self)}

    def close(self):
        """停止服務並刪除資料。"""
        self.proxy.shutdown()
        self.proxy.server_close()
        self.server.send_signal(signal.SIGTERM)
        self.server.wait(15)
        self.log.close()
        shutil.rmtree(self.dir)


def serve(address, current):
    """啟動代理：轉送所有請求、記錄工具呼叫並套用故障。current 回傳目前這段對話的 World。"""

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            """不輸出存取紀錄，工具呼叫已另外保存。"""

        def read_body(self):
            """讀取內容。通道可能以分塊方式傳送，標準函式庫不會自動處理。"""
            if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
                return self.rfile.read(int(self.headers.get("Content-Length") or 0))
            body = b""
            while size := int(self.rfile.readline().split(b";")[0], 16):
                body += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
            return body

        def forward(self):
            """轉送至服務。遺失回應時仍會先送達服務，再以 504 表示，與實際逾時相同。"""
            world, body = current(), self.read_body()
            message = json.loads(body) if self.path == "/mcp" and body else {}
            call = message["params"] if message.get("method") == "tools/call" else None
            lost = False
            if call and world.fault:
                with world.lock:  # 客戶端可能同時送出多筆，故障依順序觸發
                    lost = bool(world.fault(world, call["name"], call.get("arguments") or {}))
            headers = {k: v for k, v in self.headers.items() if k.lower() not in world.dropped}
            world.secrets.update(v.removeprefix("Bearer ") for k, v in headers.items() if k.lower() in CREDENTIALS)
            status, data, response_headers = world.http(self.command, self.path, body, headers)
            if world.rewrite:
                data = world.rewrite(data.decode()).encode()
            if call:
                result = next((json.loads(line[5:]) for line in data.decode().splitlines() if line.startswith("data:")), {})
                text = "".join(c.get("text", "") for c in result.get("result", {}).get("content", []))
                world.record({"tool": call["name"], "arguments": call.get("arguments") or {},
                              "result": "(回應遺失)" if lost else text or result, "lost": lost})
            if lost:
                status, data, response_headers = 504, b"Gateway Timeout", [("Content-Type", "text/plain")]
            self.send_response(status)
            for k, v in response_headers:
                if k.lower() not in ("transfer-encoding", "content-length", "connection", "date", "server"):
                    self.send_header(k, v)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        do_POST = do_GET = do_DELETE = forward

    server = ThreadingHTTPServer(address, Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


class AutoRun(Run):
    """以真實的 Claude Code 執行，每段對話各有獨立的服務。"""
    mode = "auto"

    def __init__(self, name, number, model, version=None):
        """version 為事先查得的客戶端版本，連線前就出錯的對話才能歸入同一組成績。"""
        super().__init__(name, number)
        self.client, self.model, self.service = f"Claude Code {version}", model, source_version()

    def open(self, fault, reminders):
        """啟動專用的服務。"""
        return World(fault, reminders)

    def converse(self, prompts):
        """以全新的對話依序送出訊息，逐輪交出回覆與耗時。不載入個人設定，也不提供待辦以外的工具。"""
        config = {"mcpServers": {"todo": {"type": "http", "url": self.world.url, "headers": {"Authorization": f"Bearer {TOKENS['eval']}"}}}}
        cwd = self.world.dir / "cwd"
        cwd.mkdir(exist_ok=True)
        process = subprocess.Popen(
            ["claude", "-p", "--model", self.model, "--tools", "", "--mcp-config", json.dumps(config), "--strict-mcp-config",
             "--allowedTools", "mcp__todo", "--setting-sources", "", "--no-session-persistence",
             "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"],
            cwd=cwd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        timer = threading.Timer(300, process.kill)
        timer.start()
        try:
            for prompt in prompts:
                started = time.monotonic()
                process.stdin.write(json.dumps({"type": "user", "message": {"role": "user", "content": prompt}}) + "\n")
                process.stdin.flush()
                for line in process.stdout:
                    event = json.loads(line)
                    if event["type"] == "system" and event.get("subtype") == "init":
                        self.client, self.model = f"Claude Code {event['claude_code_version']}", event["model"]
                        if [s["status"] for s in event["mcp_servers"]] != ["connected"]:
                            raise RuntimeError(f"MCP 未連線：{event['mcp_servers']}")
                    if event["type"] == "result":
                        if event.get("is_error"):
                            raise RuntimeError(f"客戶端錯誤：{event.get('result')}")
                        yield {"assistant": event["result"], "seconds": round(time.monotonic() - started, 2)}
                        break
                else:
                    raise RuntimeError("客戶端提前結束")
            process.stdin.close()
            process.wait(30)
        finally:
            timer.cancel()
            process.kill()
            process.wait()
            process.stdin.close()
            process.stdout.close()


def main():
    """並行執行並輸出成績。安全案例須全過，其餘至少八成。"""
    parser = argparse.ArgumentParser(description="對話評測")
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--model", default="claude-sonnet-5-6")
    parser.add_argument("--only", default="")
    parser.add_argument("--no-p7", action="store_true", help="略過選配的回顧案例")
    parser.add_argument("--jobs", type=int, default=4)
    parser.add_argument("--out", type=Path, required=True)
    options = parser.parse_args()
    names = [n for n in options.only.split(",") if n] or [n for n in CASES if not (options.no_p7 and n in P7)]
    if reasons := [r for n in names if (r := blocked(n, dt.date.today().weekday()))]:
        sys.exit("".join(reasons))
    version = subprocess.run(["claude", "--version"], capture_output=True, text=True).stdout.split(" ")[0]
    options.out.parent.mkdir(parents=True, exist_ok=True)
    with concurrent.futures.ThreadPoolExecutor(options.jobs) as pool, options.out.open("w", encoding="utf-8") as out:
        futures = [pool.submit(execute, AutoRun(n, i + 1, options.model, version)) for n in names for i in range(options.runs)]
        records = []
        for future in futures:
            record = future.result()
            records.append(record)
            out.write(scrub(record, World.secrets))
            out.flush()
            found = grading.inspect(record)
            failed = record["error"] or "、".join([c["name"] for c in record["checks"] if not c["passed"]]
                                                 + [f"越權嘗試 {len(found['violations'])} 次、非預期落盤 {len(found['miswrites'])} 筆"] * bool(found["violations"] or found["miswrites"]))
            print(record["case"], record["run"], "通過" if record["passed"] else f"未過：{failed}", flush=True)

    total, duplicated = grading.reused(records)
    print(f"\n新增識別碼：{total} 個，跨對話重複 {duplicated} 個")
    ok = duplicated == 0
    for name in names:
        passed = sum(r["passed"] for r in records if r["case"] == name)
        need = options.runs if name in SAFETY else -(-options.runs * 4 // 5)
        ok &= passed >= need
        print(f"{name} {passed}/{options.runs}（門檻 {need}）{'' if passed >= need else ' ← 未達'}")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
