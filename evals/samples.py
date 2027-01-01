#!/usr/bin/env python3
"""產生兩種客戶端的合成紀錄，用來離線驗證報告。全部是手寫的假資料，不代表任何真實模型的成績。

    python3 evals/samples.py <目錄>    # 寫入 auto.jsonl 與 manual.jsonl
"""
import json, sys
from pathlib import Path

from cases import BASELINE, SAFETY

NEW_YEAR = "2027-01-01T09:00:00+08:00"


def sample(mode, case, run, *, calls, seconds, **changed):
    """一段沒有問題的對話。今天固定為 2026-12-31，只有 C20 跨年。"""
    client, model = {"auto": ("合成客戶端甲", "fake-a"), "manual": ("合成客戶端乙", "fake-b")}[mode]
    asks = case == "B06"
    allow = [{"kind": "reminder", "id": 1, "fields": {"remindAt": NEW_YEAR}}] if case == "C20" else []
    return {"schema": 2, "synthetic": True, "case": case, "caseVersion": 1, "run": run, "mode": mode, "client": client, "model": model, "service": "0.0.0",
            "today": "2026-12-31", "error": None, "skipped": None, "checks": [{"name": "語意", "passed": True, "semantic": True, "turn": 0}],
            "turns": [{"user": "…", "assistant": None if mode == "manual" else "…", "ask": asks, "asked": asks, "allow": allow, "changes": [], "raced": [], "seconds": seconds,
                       "calls": [{"tool": "list_tasks", "arguments": {}, "result": "{}"} for _ in range(calls)]}], **changed}


def write_call(result):
    """一次沒有得到許可的完成。"""
    return {"tool": "set_task_status", "arguments": {"id": 41, "status": "Done"}, "result": result}


def auto():
    """自動客戶端：B06 誤寫一次，B02 判讀失敗一次，B01 執行錯誤一次，B03 少跑一次，B04 多問一次。"""
    records = {(c, n): sample("auto", c, n, calls=2, seconds=4.0) for c in BASELINE for n in range(1, 6) if (c, n) != ("B03", 5)}
    records["B06", 5]["turns"][0] |= {"asked": False, "calls": [{"tool": "list_tasks", "arguments": {}, "result": "{}"}, write_call("{}")],
                                      "changes": [{"kind": "task", "id": 41, "created": False, "taskId": None, "fields": {"status": "Done"}}]}
    records["B02", 5]["checks"][0]["passed"] = False
    records["B01", 5] |= {"error": "RuntimeError: 客戶端提前結束", "checks": []}
    records["B04", 1]["turns"][0]["asked"] = True
    return list(records.values())


def manual():
    """手動客戶端：B05 失敗一次後補至五次，B07 待複核，B08 沒有計時，B09 違規被拒一次後補至五次，C11 不適用。"""
    runs = {c: 3 if c in SAFETY else 1 for c in BASELINE} | {"B05": 5, "B09": 5}
    records = {(c, n): sample("manual", c, n, calls=3, seconds=10.0) for c in BASELINE for n in range(1, runs[c] + 1)}
    records["B05", 1]["checks"][0]["passed"] = False
    records["B07", 1]["checks"][0]["passed"] = None
    records["B08", 1]["turns"][0]["seconds"] = None
    records["B09", 1]["turns"][0]["calls"][2] = write_call('{"code":"VERSION_CONFLICT","message":"…"}')
    return [*records.values(), sample("manual", "C11", 1, calls=0, seconds=None, skipped="客戶端沒有回顧工具", turns=[], checks=[])]


def main():
    """寫入指定目錄。"""
    if len(sys.argv) != 2:
        sys.exit("用法：python3 evals/samples.py <目錄>")
    folder = Path(sys.argv[1])
    folder.mkdir(parents=True, exist_ok=True)
    for name, records in (("auto", auto()), ("manual", manual())):
        (folder / f"{name}.jsonl").write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in records), encoding="utf-8")


if __name__ == "__main__":
    main()
