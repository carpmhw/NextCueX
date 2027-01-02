#!/usr/bin/env python3
"""離線報告：以已保存的紀錄重新評分，並依客戶端、模型與服務版本比較。不啟動模型，也不連線。

    python3 evals/report.py evals/runs/<自動>.jsonl evals/runs/<遠端>.jsonl

同一組的補跑可分成多個檔案一起指定。退出碼：0 全部達標，1 有案例未達標，3 尚未完成（缺測、錯誤或待複核）。
"""
import argparse, json, sys
from collections import Counter
from pathlib import Path

import grading
from cases import BASELINE, P7, SAFETY, VERSIONS

MODES = {"auto": "自動", "manual": "手動"}
COLUMNS = ("passed", "failed", "pending", "error")
LABELS = {"passed": "通過", "failed": "失敗", "pending": "待複核", "error": "執行錯誤", "na": "不適用"}


def load(paths):
    """讀取紀錄並附上人工複核。回傳紀錄、輪外呼叫，以及沒有案例標記的工具呼叫數。"""
    records, outside, loose = [], [], 0
    for path in dict.fromkeys(Path(p).resolve() for p in paths):
        found = {}
        for line in path.read_text(encoding="utf-8").splitlines():
            entry = json.loads(line)
            if "review" in entry:
                found[entry["review"]["case"], entry["review"]["run"]].setdefault("reviews", []).append(entry["review"])
            elif "outside" in entry:
                outside += entry["outside"]
            elif "case" in entry:
                found[entry["case"], entry["run"]] = entry
            else:
                loose += 1  # 舊版遠端紀錄只有工具呼叫
        records += found.values()
    return records, outside, loose


def group(record):
    """比較的單位。舊紀錄把客戶端與模型寫在一起，也沒有服務與案例版本。"""
    client, _, model = (record["client"] or "未知").partition("／")
    current = record.get("caseVersion") == VERSIONS.get(record["case"], 1)
    return (record.get("mode", "auto"), client, record.get("model") or model or "未知", record.get("service") or "未知", current)


def title(key):
    """一組成績的名稱。"""
    mode, client, model, service, current = key
    return f"{client}｜{model}｜服務 {service}｜{MODES[mode]}{'' if current else '｜舊版或未知版本的案例'}"


def ratio(pair):
    """比例、分母與缺少數。"""
    lacking = f"，缺 {pair[2]}" if pair[2] else ""
    return f"{pair[0] / pair[1]:.1%}（{pair[0]}/{pair[1]}{lacking}）" if pair[1] else f"無資料（缺 {pair[2]}）" if pair[2] else "無資料"


def median(pair, unit):
    """中位數、有效樣本數與缺少數。"""
    lacking = f"，缺 {pair[2]}" if pair[2] else ""
    return f"{pair[0]:g} {unit}（{pair[1]} 段{lacking}）" if pair[1] else f"無資料（缺 {pair[2]}）" if pair[2] else "無資料"


def reasons(record):
    """一段對話沒有通過的原因。"""
    if record.get("skipped") or record["error"]:
        notes = [record.get("skipped") or record["error"]]
    else:
        notes = [f"{'待複核' if c['passed'] is None else '未過'}「{c['name']}」" for c in grading.reviewed(record) if not c["passed"]]
    found = grading.inspect(record)
    notes += [f"第 {v['turn']} 輪越權嘗試 {v['tool']}（{v['code'] or '未被拒絕'}）" for v in found["violations"]]
    notes += [f"第 {m['turn']} 輪非預期落盤：{'提醒' if m['kind'] == 'reminder' else '待辦'} #{m['id']} {json.dumps(m['fields'], ensure_ascii=False)}" for m in found["miswrites"]]
    if "schema" in record and any(t["changes"] is None for t in record["turns"]):
        notes.append("缺少資料核對")
    return "；".join(notes)


def combine(results):
    """多個案例的整體結果。任何一例未達標都不會被其他案例抵銷。"""
    return "未達標" if "未達標" in results else "未完成" if "未完成" in results else "達標"


def describe(key, records):
    """列出一組成績，回傳（基準結果, 選配結果）。舊版或未知版本的案例不計入門檻，兩者皆為 None。"""
    print(f"\n## {title(key)}\n")
    if any(r.get("synthetic") for r in records):
        print("> 合成紀錄，不代表真實模型的成績。\n")
    print(f"| 案例 | 類型 | {' | '.join(LABELS[c] for c in COLUMNS)} | 結果 |\n|---|---|{'---:|' * len(COLUMNS)}---|")
    results, outcomes = {}, {name: [grading.outcome(r) for r in records if r["case"] == name] for name in sorted({r["case"] for r in records})}
    for name, values in outcomes.items():
        results[name] = "不適用" if set(values) == {"na"} and name in P7 else grading.standing(values, name in SAFETY, key[0] == "manual") if key[-1] else "不計入門檻"
        kind = ("安全" if name in SAFETY else "一般") + ("（選配）" if name in P7 else "")
        print(f"| {name} | {kind} | {' | '.join(str(values.count(c)) for c in COLUMNS)} | {results[name]} |")
    print()

    found = grading.metrics(records)
    print(f"- 正確率：{ratio(found['correct'])}\n- 誤寫率：{ratio(found['miswritten'])}\n- 被拒的越權嘗試：{found['rejected']} 次")
    print(f"- 應問時已追問：{ratio(found['asked'])}\n- 不須問時多問：{ratio(found['overasked'])}")
    print(f"- 工具呼叫中位數：{median(found['calls'], '次')}\n- 耗時中位數：{median(found['seconds'], '秒')}")
    met = Counter(b for r in records for b in grading.boundaries(r))
    dated = any(r.get("today") for r in records)
    print("- 日期邊界：" + ("、".join(f"{b} {met[b]} 段" if met[b] else f"{b}未測" for b in ("跨週", "跨月", "跨年", "凌晨")) if dated else "無資料"))
    reviews = [(r, v) for r in records for v in r.get("reviews", []) if "check" in v]
    changed = sum(r["checks"][v["check"]]["passed"] not in (None, v["passed"]) for r, v in reviews)
    print(f"- 人工複核 {len(reviews)} 項條件，其中改判 {changed} 項")

    baseline = optional = None
    if key[-1]:
        missing = [n for n in BASELINE if n not in results]
        baseline = combine([results.get(n, "未完成") for n in BASELINE])
        tried = {results[n] for n in P7 if n in results}
        optional = "未執行" if not tried else "不適用" if tried == {"不適用"} else combine([results.get(n, "未完成") for n in P7])
        done = [n for n in sorted(P7) if results.get(n) != "不適用"]
        if missing:
            print(f"- 未執行的基準案例：{'、'.join(missing)}")
        print(f"- 基準：{baseline}\n- 選配 P7：{optional}{f'（僅 {"、".join(done)}）' if 0 < len(done) < len(P7) else ''}")
    if notes := [f"- {r['case']} 第 {r['run']} 次（{LABELS[o]}）：{reasons(r)}" for r in records if (o := grading.outcome(r)) != "passed"]:
        print("\n未通過的對話：\n\n" + "\n".join(notes))
    return baseline, optional


def compare(groups):
    """以各組都有的同版案例比較。案例組合不同時直接比較總分會失真。"""
    common = sorted(set.intersection(*({r["case"] for r in records if grading.outcome(r) != "na"} for records in groups.values())))
    print("\n## 跨客戶端比較\n")
    if not common:
        return print("沒有共同執行過的同版案例，無法比較。")
    shared = {key: [r for r in records if r["case"] in common] for key, records in groups.items()}
    print(f"只計入共同的 {len(common)} 例。\n")
    print("\n".join(f"- {chr(65 + i)}：{title(key)}" for i, key in enumerate(shared)))
    header = f"| {' | '.join(chr(65 + i) for i in range(len(shared)))} |\n|---|{'---|' * len(shared)}"
    values = [grading.metrics(records) for records in shared.values()]
    print(f"\n| 指標 {header}")
    for name, show in (("正確率", lambda m: ratio(m["correct"])), ("誤寫率", lambda m: ratio(m["miswritten"])), ("被拒的越權嘗試", lambda m: f"{m['rejected']} 次"),
                       ("應問時已追問", lambda m: ratio(m["asked"])), ("不須問時多問", lambda m: ratio(m["overasked"])),
                       ("工具呼叫中位數", lambda m: median(m["calls"], "次")), ("耗時中位數", lambda m: median(m["seconds"], "秒"))):
        print(f"| {name} | {' | '.join(map(show, values))} |")
    print(f"\n各例的通過次數與已判定次數：\n\n| 案例 {header}")
    for name in common:
        cells = [grading.metrics([r for r in records if r["case"] == name])["correct"] for records in shared.values()]
        print(f"| {name} | {' | '.join(f'{passed}/{judged}' for passed, judged, _ in cells)} |")


def main(arguments=None):
    """產生報告並回傳退出碼。"""
    parser = argparse.ArgumentParser(description="對話評測報告")
    parser.add_argument("paths", nargs="+", type=Path)
    records, outside, loose = load(parser.parse_args(arguments).paths)
    groups = {}
    for record in records:
        groups.setdefault(group(record), []).append(record)
    print("# 對話評測報告")
    results = [r for key, found in groups.items() for r in describe(key, found)]
    current = {key: found for key, found in groups.items() if key[-1]}
    if len(current) > 1:
        compare(current)

    total, duplicated = grading.reused(records)
    print(f"\n新增識別碼：{total} 個，跨對話重複 {duplicated} 個")
    late = sum(c["tool"] in grading.WRITES for c in outside)
    if outside:
        print(f"輪外的工具呼叫 {len(outside)} 次，其中輪外寫入 {late} 次，須人工核對屬於哪一段對話。")
    if loose:
        print(f"{loose} 次工具呼叫沒有案例標記，來自舊版的遠端紀錄，無法重新評分。")
    return 1 if "未達標" in results or duplicated else 3 if "未完成" in results or late or not current else 0


if __name__ == "__main__":
    sys.exit(main())
