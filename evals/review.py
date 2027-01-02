#!/usr/bin/env python3
"""人工複核：判讀自動判定無法確認的語意，結果附加在紀錄檔末尾，不更動原紀錄。

    python3 evals/review.py evals/runs/<名稱>.jsonl                       # 只列出待複核的項目
    python3 evals/review.py evals/runs/<名稱>.jsonl --all --only C08      # 逐項重看，可改判自動判定的誤判

資料核對的結果不可改判。
"""
import argparse, datetime as dt, json
from pathlib import Path

import grading, report

CHOICES = {"y": True, "n": False, "": None}


def choose(ask, prompt):
    """詢問是或否，留空代表稍後再判讀。"""
    while (answer := ask(f"{prompt}（y 是、n 否、Enter 稍後複核）").strip().lower()) not in CHOICES:
        pass
    return CHOICES[answer]


def review(record, ask, by, everything=False):
    """逐項詢問一段對話的語意，回傳有答案的複核結果。everything 為 False 時只問尚未確認的。"""
    found, stamp = [], {"by": by, "time": dt.datetime.now().astimezone().isoformat(timespec="seconds")}
    checks = grading.reviewed(record) if "schema" in record else []  # 舊紀錄沒有註明哪些條件屬於語意
    shown = None

    def show(turn):
        """每輪的對話只列出一次。"""
        nonlocal shown
        if turn != shown:
            entry, shown = record["turns"][turn], turn
            print(f"\n{record['case']} 第 {record['run']} 次，第 {turn + 1} 輪\n使用者：{entry['user']}\n助理：{entry['assistant'] or '（沒有保存回覆，請對照客戶端畫面）'}")

    for index, check in enumerate(checks):
        if check["semantic"] and (everything or check["passed"] is None):
            show(check["turn"])
            before = {None: "待複核", True: "通過", False: "未過"}[check["passed"]]
            if (passed := choose(ask, f"「{check['name']}」目前為{before}，是否符合？")) is not None:
                found.append({"check": index, "passed": passed, **stamp})
    for turn, (need, value) in enumerate(grading.asked(record)):
        if need is not None and (everything or value is None):
            show(turn)
            if (value := choose(ask, "這一輪助理有向使用者追問嗎？客套的結尾不算。")) is not None:
                found.append({"turn": turn, "asked": value, **stamp})
    return found


def review_file(path, ask, by, everything=False, only=(), runs=()):
    """逐段複核一份紀錄檔。每段完成後立即附加，中途離開也會保留。"""
    for record in report.load([path])[0]:
        if record.get("skipped") or only and record["case"] not in only or runs and record["run"] not in runs:
            continue
        for result in review(record, ask, by, everything):
            with path.open("a", encoding="utf-8") as out:
                out.write(json.dumps({"review": {"case": record["case"], "run": record["run"], **result}}, ensure_ascii=False) + "\n")


def main():
    """解析命令。"""
    parser = argparse.ArgumentParser(description="人工複核")
    parser.add_argument("path", type=Path)
    parser.add_argument("--all", action="store_true", help="包含已有結果的語意條件")
    parser.add_argument("--only", default="", help="案例編號，以逗號分隔")
    parser.add_argument("--run", type=int, action="append", default=[], help="只複核第幾次，可重複指定")
    parser.add_argument("--by", default="使用者", help="複核者")
    options = parser.parse_args()
    review_file(options.path, input, options.by, options.all, [n for n in options.only.split(",") if n], options.run)


if __name__ == "__main__":
    main()
