#!/usr/bin/env python3
"""離線測試用的假客戶端：依腳本呼叫 MCP 工具並回覆，不啟動模型。

以 claude 的名稱放在 PATH 前面時，會以相同的輸入輸出格式代替 Claude Code。腳本由環境變數 EVAL_FAKE_PLAN 指定，
每段對話取用一份，內容為各輪的 {"calls": [[工具, 參數], …], "reply": 回覆}。參數中的 $request 換成最近一次取得的識別碼。
"""
import http.client, json, os, sys
from pathlib import Path
from urllib.parse import urlsplit


class FakeClient:
    """以 HTTP 呼叫 MCP 工具。"""

    def __init__(self, url, token, chunked=False):
        """chunked 模擬通道以分塊方式傳送內容。"""
        self.url, self.headers, self.chunked, self.request = urlsplit(url), {"Authorization": f"Bearer {token}"}, chunked, ""

    def call(self, tool, arguments):
        """呼叫一次工具並回傳狀態碼，不自動重試。"""
        body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {
            "name": tool, "arguments": json.loads(json.dumps(arguments).replace("$request", self.request))}}).encode()
        connection = http.client.HTTPConnection(self.url.hostname, self.url.port, timeout=30)
        connection.request("POST", self.url.path, iter([body]) if self.chunked else body, {
            **self.headers, "Content-Type": "application/json", "Accept": "application/json, text/event-stream"}, encode_chunked=self.chunked)
        response = connection.getresponse()
        text = response.read().decode()
        connection.close()
        if tool == "get_context" and response.status == 200:
            data = next(json.loads(line[5:]) for line in text.splitlines() if line.startswith("data:"))
            self.request = json.loads(data["result"]["content"][0]["text"])["newRequestId"]
        return response.status


def main():
    """依腳本扮演 Claude Code。"""
    if "--version" in sys.argv:
        return print("0.0.0 (Claude Code)")
    plan = Path(os.environ["EVAL_FAKE_PLAN"])
    conversations = json.loads(plan.read_text())
    plan.write_text(json.dumps(conversations[1:]))
    server = json.loads(sys.argv[sys.argv.index("--mcp-config") + 1])["mcpServers"]["todo"]
    client = FakeClient(server["url"], server["headers"]["Authorization"].removeprefix("Bearer "))
    print(json.dumps({"type": "system", "subtype": "init", "model": "fake-model", "claude_code_version": "0.0.0", "mcp_servers": [{"status": "connected"}]}), flush=True)
    for turn in conversations[0]:
        sys.stdin.readline()
        for tool, arguments in turn["calls"]:
            client.call(tool, arguments)
        if "error" in turn:
            print(json.dumps({"type": "result", "is_error": True, "result": turn["error"]}), flush=True)
            return
        print(json.dumps({"type": "result", "result": turn["reply"]}), flush=True)


if __name__ == "__main__":
    main()
