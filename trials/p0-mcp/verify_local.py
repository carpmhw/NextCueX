"""P0 測試伺服器的本機驗證：以真實 HTTP 請求完成寫入後讀回。

用法：python3 verify_local.py [MCP 網址]
伺服器以 TRIAL_TOKEN 啟動時，執行本程式也須設定相同的 TRIAL_TOKEN。
"""

import json
import os
import sys
import unittest
import urllib.error
import urllib.request
import uuid

URL = "http://127.0.0.1:18765/mcp"
TOKEN = os.environ.get("TRIAL_TOKEN")


def post(method, params, token=TOKEN, protocol="2025-11-25"):
    """送出一個 JSON-RPC 請求並取回 (HTTP 狀態碼, 訊息)。

    刻意不使用 MCP SDK，避免客戶端與伺服器共用同一套實作而掩蓋協定問題。
    """
    headers = {
        "Content-Type": "application/json",
        "Accept": "application/json, text/event-stream",
        "MCP-Protocol-Version": protocol,
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    body = {"jsonrpc": "2.0", "id": 1, "method": method, "params": params}
    request = urllib.request.Request(URL, json.dumps(body).encode(), headers)
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            text = response.read().decode()
            if response.headers.get_content_type() == "text/event-stream":
                text = next(l[5:] for l in text.splitlines() if l.startswith("data:"))
            return response.status, json.loads(text)
    except urllib.error.HTTPError as error:
        error.close()
        return error.code, None


def call(tool, arguments):
    """呼叫工具並取回文字內容解析後的 JSON。"""
    _, message = post("tools/call", {"name": tool, "arguments": arguments})
    return json.loads(message["result"]["content"][0]["text"])


class LocalReadWrite(unittest.TestCase):
    def test_initialize_negotiates_requested_version(self):
        status, message = post("initialize", {
            "protocolVersion": "2025-11-25",
            "capabilities": {},
            "clientInfo": {"name": "verify-local", "version": "1"},
        })
        self.assertEqual(200, status)
        self.assertEqual("2025-11-25", message["result"]["protocolVersion"])

    def test_exposes_one_read_and_one_write_tool(self):
        _, message = post("tools/list", {})
        read_only = {t["name"]: t["annotations"]["readOnlyHint"] for t in message["result"]["tools"]}
        self.assertEqual({"list_trial_tasks": True, "add_trial_task": False}, read_only)

    def test_written_task_can_be_read_back(self):
        title = f"假資料-{uuid.uuid4().hex[:8]}"
        written = call("add_trial_task", {"title": title})
        self.assertEqual(title, written["title"])
        self.assertIn(written, call("list_trial_tasks", {})["tasks"])

    def test_blank_title_is_rejected_without_writing(self):
        before = call("list_trial_tasks", {})["tasks"]
        _, message = post("tools/call", {"name": "add_trial_task", "arguments": {"title": "  "}})
        self.assertTrue(message["result"]["isError"])
        self.assertEqual(before, call("list_trial_tasks", {})["tasks"])

    @unittest.skipUnless(TOKEN, "未設定 TRIAL_TOKEN，伺服器為無驗證模式")
    def test_missing_or_wrong_token_is_rejected(self):
        self.assertEqual(401, post("tools/list", {}, token=None)[0])
        self.assertEqual(401, post("tools/list", {}, token="wrong")[0])


if __name__ == "__main__":
    if len(sys.argv) > 1:
        URL = sys.argv.pop(1)
    unittest.main(verbosity=2)
