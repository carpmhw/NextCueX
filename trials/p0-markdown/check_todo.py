"""檢查 TODO.md 能否安全匯入，並列出每筆事項的分類。

用法：python3 check_todo.py TODO.md [--today YYYY-MM-DD]
有錯誤時逐行指出行號與原因，結束碼為 1。只讀取，不修改檔案。
"""

import argparse
import re
import sys
from datetime import date, datetime

STATUSES = {"Inbox", "Todo", "InProgress", "Waiting", "Someday", "Done", "Cancelled"}
PRIORITIES = {"Low", "Normal", "High"}
DATE_FIELDS = {"due", "review", "hintOn", "created"}
TIME_FIELDS = {"dueAt", "completed"}
FIELDS = DATE_FIELDS | TIME_FIELDS | {"id", "status", "priority", "project", "hint", "remind"}

TASK = re.compile(r"- \[([ x])\] (.*)")
NOTE = re.compile(r"\s+> ?(.*)")
DATE = re.compile(r"\d{4}-\d{2}-\d{2}")
TIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?[+-]\d{2}:\d{2}")


def parse_task(checked, content):
    """解析一行事項，回傳 (事項, 錯誤清單)。

    一次收集該行所有錯誤，讓使用者不必改一個、重跑一次。
    """
    title, *segments = [s.strip().replace(r"\|", "|") for s in re.split(r"(?<!\\)\|", content)]
    task, errors = {"title": title, "notes": []}, []
    if not title:
        errors.append("缺少標題")

    for segment in segments:
        key, equals, value = segment.partition("=")
        if not equals or key not in FIELDS:
            errors.append(rf"無法辨識的欄位「{segment}」，標題中的直線須跳脫為 \|")
        elif not value:
            errors.append(f"{key} 為空，空欄位請直接省略")
        elif key in task:
            errors.append(f"{key} 重複出現")
        else:
            task[key] = value

    for key in ("id", "status", "created"):
        if key not in task:
            errors.append(f"缺少 {key}")
    if task.get("status", "Todo") not in STATUSES:
        errors.append(f"status 不可為 {task['status']}")
    if task.get("priority", "Normal") not in PRIORITIES:
        errors.append(f"priority 不可為 {task['priority']}")

    # fromisoformat 會接受 20261226 等寬鬆寫法，所以先以格式把關，再由它判斷日期是否存在。
    for keys, pattern, kind, hint in (
        (DATE_FIELDS, DATE, date, "須為存在的 YYYY-MM-DD"),
        (TIME_FIELDS, TIME, datetime, "須為存在且含時差的時間，例如 2026-12-23T09:00+08:00"),
    ):
        for key in sorted(keys & task.keys()):
            try:
                if not pattern.fullmatch(task[key]):
                    raise ValueError
                task[key] = kind.fromisoformat(task[key])
            except ValueError:
                errors.append(f"{key}={task[key]} 無效，{hint}")

    if "due" in task and "dueAt" in task:
        errors.append("due 與 dueAt 不可並存")
    if task.get("status") == "Someday" and ("due" in task or "dueAt" in task):
        errors.append("Someday 不可有期限")
    if ("hint" in task or "remind" in task) and "hintOn" not in task:
        errors.append("有 hint 或 remind 時須以 hintOn 記錄說話日期")
    done = task.get("status") == "Done"
    if checked != done:
        errors.append("勾選與 status 矛盾，只有 Done 使用 [x]")
    elif done != ("completed" in task):
        errors.append("completed 與 status 矛盾，只有 Done 須有完成時間")
    return task, errors


def parse(text):
    """解析整份檔案，回傳 (事項清單, [(行號, 原因)])。

    無法辨識的行一律視為錯誤：略過會讓使用者誤以為內容已匯入。
    """
    tasks, errors, seen, current = [], [], {}, None
    for number, line in enumerate(text.splitlines(), 1):
        if not line.strip() or line.startswith("#"):
            continue
        if match := TASK.fullmatch(line):
            current, reasons = parse_task(match[1] == "x", match[2])
            task_id = current.get("id")
            if task_id in seen:
                reasons.append(f"id={task_id} 與第 {seen[task_id]} 行重複")
            elif task_id:
                seen[task_id] = number
            errors += [(number, reason) for reason in reasons]
            tasks.append(current)
        elif (match := NOTE.fullmatch(line)) and current:
            current["notes"].append(match[1])
        else:
            errors.append((number, "無法辨識，須為事項、縮排引言備註或 # 標題"))
    return tasks, errors


def category(task, today):
    """回傳 P0 驗收用的分類。僅供人工核對，不是 P1 的摘要分組規則。"""
    if task["status"] == "Done":
        return "已完成"
    if task["status"] == "Cancelled":
        return "已取消"
    if "dueAt" in task:
        return "精確時間"
    if "due" in task:
        return "逾期" if task["due"] < today else "今天" if task["due"] == today else "未來"
    if "review" in task and task["review"] <= today:
        return "待回顧"
    return "無期限"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="檢查 TODO.md 並列出分類")
    parser.add_argument("file")
    parser.add_argument("--today", type=date.fromisoformat, default=date.today())
    options = parser.parse_args()
    with open(options.file, encoding="utf-8") as file:
        tasks, errors = parse(file.read())
    if errors:
        for number, reason in errors:
            print(f"第 {number} 行：{reason}")
        print(f"共 {len(errors)} 個錯誤，請修正後再匯入")
        sys.exit(1)
    for task in tasks:
        notes = f"（備註 {len(task['notes'])} 行）" if task["notes"] else ""
        print(f"{category(task, options.today)}　{task['id']}　{task['title']}{notes}")
    print(f"共 {len(tasks)} 筆，無錯誤")
