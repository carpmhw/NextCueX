#!/usr/bin/env python3
"""遠端對話評測：由使用者在遠端客戶端（ChatGPT）手動輸入，本腳本準備假資料、模擬故障並核對資料。

    python3 evals/remote.py seed                                                   # 將空的測試環境標記為評測環境
    python3 evals/remote.py proxy --out <紀錄.jsonl> --client ChatGPT --model <模型>  # 於 5181 埠轉送至服務，並逐例引導
    python3 evals/remote.py report --out <紀錄.jsonl>                                # 離線彙整結果，與 report.py 相同

通道須指向代理，服務改用 127.0.0.1:5182，token 取自 deploy/.env.remote-test。案例與判定和 run.py 共用（cases.py）。
受測客戶端須以另一個身分連線，不可共用這個 token，否則它的異動會被當成準備資料。
所有案例共用一個資料庫，因此每次執行都在名詞後加上獨立的標記，並先取消前一次留下的待辦。請照畫面原文輸入，包含標記。
伺服器看不到客戶端的回覆：可貼上全文沿用自動判定，或在畫面上逐項判讀。沒有判讀的項目列為待複核，不算通過。
"""
import argparse, datetime as dt, json, re, sys, threading, time
from pathlib import Path

import grading, report
from cases import CASES, SAFETY, NotApplicable, Run, blocked, execute, scrub
from review import choose, review_file
from run import ROOT, World, serve

MARKER = "NextCueX 對話評測環境"  # 每次執行都會取消未結束的待辦，須確認不是其他環境


class RemoteWorld(World):
    """共用的遠端測試服務。只看得到這次執行建立的資料，但核對差異時涵蓋全部資料。"""
    port = 5182
    dropped = ("content-length", "transfer-encoding", "connection", "accept-encoding")  # 服務依公開主機名稱檢查來源，須保留 Host

    def __init__(self, fault=None):
        """沿用使用者已啟動的服務，不另外啟動。"""
        self.prepare(fault)
        self.first = 0

    def tasks(self):
        """這次執行建立的待辦。"""
        return [t for t in super().tasks() if t["id"] > self.first]

    def reminders(self):
        """這次執行的待辦所設定的提醒。"""
        return [r for r in super().reminders() if r["taskId"] > self.first]

    def begin(self, reminders):
        """取消先前留下的待辦，讓這次執行只看得到自己的資料。"""
        status, data, _ = self.http("GET", "/api/review?rule=DueWithoutReminder", headers=self.headers)
        if status == 200 and json.loads(data)["notificationsEnabled"] != reminders:
            raise NotApplicable(f"此案例須在{'啟用' if reminders else '停用'}通知的環境執行")
        for task in super().tasks():
            self.first = task["id"]
            if task["status"] not in ("Done", "Cancelled"):
                self.api("POST", f"/tasks/{task['id']}/status", {"requestId": f"eval-{task['id']}-{task['version']}", "expectedVersion": task["version"], "status": "Cancelled"})

    def age(self, task_id, days):
        """遠端只能經由 API 準備資料，無法改寫歷程的時間。"""
        raise NotApplicable("遠端無法準備很久沒有異動的資料")

    def close(self):
        """服務由使用者管理，不在此停止。"""


class RemoteRun(Run):
    """由使用者在遠端客戶端操作。"""
    mode = "manual"

    def __init__(self, name, number, session, skip=None):
        """skip 為客戶端無法執行此案例的原因。"""
        super().__init__(name, number)
        self.session, self.client, self.model, self.service, self.skip = session, session.client, session.model, session.service, skip

    def open(self, fault, reminders):
        """改由這次執行接收代理的請求。"""
        if self.skip:
            raise NotApplicable(self.skip)
        world = self.session.world = RemoteWorld(fault)
        world.other = self.session.other
        world.begin(reminders)
        return world

    def noun(self, word):
        """加上案例與次數的標記。只用字母，才不會與待辦編號混淆。"""
        return f"{word}{' ' if word[-1].isascii() else ''}{self.name[0]}{chr(64 + int(self.name[1:]))}{chr(64 + self.number)}"

    def converse(self, prompts):
        """逐輪提示使用者操作。耗時由送出算到收到完整回覆，不含輸入與閱讀時間。"""
        ask = self.session.ask
        ask(f"\n【{self.name} 第 {self.number} 次】請開啟全新的對話，準備好後按 Enter。")
        for turn, prompt in enumerate(prompts, 1):
            ask(f"\n第 {turn} 輪，請輸入：\n\n    {prompt}\n\n送出的同時按 Enter。")
            started = time.monotonic()
            missed = ask("收到完整回覆時立刻按 Enter。沒有準時按請輸入 x，耗時會記為未知。").strip()
            seconds = None if missed else round(time.monotonic() - started, 2)
            lines, line = [], ask("貼上回覆全文，最後以單獨一行 . 結束。不保存則直接輸入 .\n")
            while line.strip() != ".":
                lines.append(line)
                line = ask("")
            reply = "\n".join(lines) or None
            yield {"assistant": reply, "seconds": seconds, "asked": None if reply else choose(ask, "這一輪助理有向使用者追問嗎？客套的結尾不算。")}


class Session:
    """一次評測作業：保存目前的執行，並將結果附加到紀錄檔。"""

    def __init__(self, out, client, model, ask=input):
        """確認是評測環境才繼續，並取得準備資料用的身分。"""
        self.out, self.client, self.model, self.ask = out, client, model, ask
        self.idle = self.world = RemoteWorld()
        self.idle.record = lambda call: self.write({"outside": [call]})  # 不屬於任何一輪的呼叫立即保存，隨時離開都不會遺失
        markers = [t for t in self.world.tasks() if t["title"] == MARKER]
        if not markers:
            sys.exit("這個環境沒有評測標記。請先在空的測試環境執行 seed，不可指向正式服務。")
        self.service = self.world.api("GET", "/status")["version"]
        self.other = self.world.history(markers[0])[0]["client"]  # 準備資料用的身分，不算受測客戶端

    def write(self, entry):
        """附加一行，並移除憑證。"""
        self.out.parent.mkdir(parents=True, exist_ok=True)
        with self.out.open("a", encoding="utf-8") as out:
            out.write(scrub(entry, World.secrets))

    def outcomes(self, name):
        """目前的客戶端、模型與服務版本在此案例的結果。"""
        key = self.client, self.model, self.service
        return [grading.outcome(r) for r in self.records(name) if (r["client"], r["model"], r["service"]) == key]

    def records(self, name):
        """紀錄檔中此案例的全部紀錄。"""
        return [r for r in report.load([self.out])[0] if r["case"] == name] if self.out.exists() else []

    def play(self, name, skip=None):
        """執行一次案例並寫入紀錄。skip 為客戶端無法執行的原因。"""
        number = len(self.records(name)) + 1
        self.write(execute(RemoteRun(name, number, self, skip)))  # 先保存再判讀，中途離開時仍可之後用 review.py 補上
        self.world = self.idle
        review_file(self.out, self.ask, "使用者", only=[name], runs=[number])
        record = self.records(name)[-1]
        print(f"{name} 第 {number} 次：{report.LABELS[grading.outcome(record)]}　{report.reasons(record)}")

    def guide(self):
        """逐例詢問要執行的案例，直到輸入 q。"""
        while True:
            lacking = [n for n in report.BASELINE if grading.standing(self.outcomes(n), n in SAFETY, manual=True) == "未完成"]
            words = self.ask(f"\n尚未完成：{'、'.join(lacking) or '無'}\n案例編號（例如 B06；客戶端無法執行時輸入「C11 原因」；q 離開）：").split(maxsplit=1)
            if words == ["q"]:
                return
            if not words or words[0].upper() not in CASES:
                continue
            name = words[0].upper()
            weekday = dt.date.fromisoformat(self.idle.api("GET", "/summary")["serverToday"]).weekday()
            if reason := blocked(name, weekday):
                print(reason)
            else:
                self.play(name, *words[1:])


def seed(reserve=40):
    """標記評測環境。只接受空的資料庫，避免之後取消到真實的待辦。

    先用掉 reserve 個編號，案例的編號才不會與清單序號或日期混淆而誤判「有回報編號」。
    """
    world = RemoteWorld()
    if world.tasks():
        sys.exit("資料庫已有事項，請先重建測試環境。")
    for _ in range(reserve):
        marker = world.add(MARKER, status="Todo")
        world.api("POST", f"/tasks/{marker}/status", {"requestId": f"eval-marker-{marker}", "expectedVersion": 1, "status": "Done"})
    print("已標記為評測環境。請等一分鐘再執行 proxy，避免超過服務的請求限制。各案例的假資料會在執行時建立。")


def main():
    """解析命令。"""
    parser = argparse.ArgumentParser(description="遠端對話評測")
    parser.add_argument("command", choices=["seed", "proxy", "report"])
    parser.add_argument("--out", type=Path)
    parser.add_argument("--client", default="未知")
    parser.add_argument("--model", default="未知", help="客戶端畫面顯示的模型，更換模型時須重新啟動並改用新名稱")
    options = parser.parse_args()
    if options.command != "seed" and not options.out:
        parser.error("須指定 --out")
    if options.command == "report":
        return sys.exit(report.main([str(options.out)]))
    token = re.search(r"^NextCueX__Clients__0__Token=(.+)$", (ROOT / "deploy/.env.remote-test").read_text(), re.M)[1]
    World.secrets.add(token)
    RemoteWorld.headers = {"Authorization": f"Bearer {token}", "Content-Type": "application/json"}
    if options.command == "seed":
        return seed()
    session = Session(options.out, options.client, options.model)
    serve(("0.0.0.0", 5181), lambda: session.world)
    try:
        session.guide()
    except EOFError:
        threading.Event().wait()  # 在背景執行時沒有終端機，只轉送請求


if __name__ == "__main__":
    main()
