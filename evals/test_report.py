"""報告與人工複核的離線測試。執行期間禁止建立連線與啟動程序。"""
import contextlib, io, json, socket, subprocess, tempfile, unittest, unittest.mock
from pathlib import Path

import cases, report, review, samples


class 離線報告(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        for owner, name in ((socket, "socket"), (subprocess, "Popen")):
            patch = unittest.mock.patch.object(owner, name, side_effect=AssertionError("離線報告不可呼叫外部"))
            patch.start()
            self.addCleanup(patch.stop)

    def save(self, name, records):
        """寫入一份紀錄檔。"""
        path = self.folder / name
        path.write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in records), encoding="utf-8")
        return path

    def report(self, *paths):
        """產生報告，回傳退出碼與內容。"""
        with contextlib.redirect_stdout(io.StringIO()) as out:
            code = report.main([str(p) for p in paths])
        return code, out.getvalue()

    def rows(self, text):
        """各客戶端的逐案結果。"""
        found = []
        for line in text.split("## 跨客戶端比較")[0].splitlines():
            if line.startswith("## "):
                found.append({})
            elif line.startswith(("| B", "| C")):
                cells = [c.strip() for c in line.strip("|").split("|")]
                found[-1][cells[0]] = cells[-1]
        return found

    def test_手算樣本(self):
        code, text = self.report(self.save("auto.jsonl", samples.auto()), self.save("manual.jsonl", samples.manual()))
        self.assertEqual(code, 1)
        auto, manual = self.rows(text)
        self.assertEqual({c: r for c, r in auto.items() if r != "達標"}, {"B01": "未完成", "B03": "未完成", "B06": "未達標"})
        self.assertEqual({c: r for c, r in manual.items() if r != "達標"}, {"B07": "未完成", "B09": "未達標", "C11": "不適用"})
        first, second = text.split("## 跨客戶端比較")[0].split("\n## ")[1:3]
        for line in ("正確率：98.8%（161/163，缺 1）", "誤寫率：0.6%（1/164）", "被拒的越權嘗試：0 次", "應問時已追問：80.0%（4/5）", "不須問時多問：0.6%（1/159）",
                     "工具呼叫中位數：2 次（163 段，缺 1）", "耗時中位數：4 秒（163 段，缺 1）", "選配 P7：未執行", "基準：未達標", "跨年 5 段"):
            self.assertIn(line, first)
        for line in ("正確率：97.1%（68/70，缺 1）", "誤寫率：0.0%（0/71）", "被拒的越權嘗試：1 次", "應問時已追問：100.0%（3/3）", "工具呼叫中位數：3 次（71 段）",
                     "耗時中位數：10 秒（70 段，缺 1）", "選配 P7：不適用", "基準：未達標", "客戶端沒有回顧工具"):
            self.assertIn(line, second)

    def test_合成紀錄不可當成真實成績(self):
        _, text = self.report(self.save("auto.jsonl", samples.auto()))
        self.assertIn("合成紀錄，不代表真實模型的成績", text)

    def test_沒有回顧案例仍可達標(self):
        perfect = [samples.sample("auto", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 6)]
        code, text = self.report(self.save("a.jsonl", perfect))
        self.assertEqual(code, 0)
        self.assertIn("基準：達標", text)
        # 選配案例執行後失敗：基準不變，但整體不可回報成功
        bad = [samples.sample("auto", "C11", n, calls=2, seconds=1.0) for n in range(1, 6)]
        bad[0]["checks"][0]["passed"] = False
        code, text = self.report(self.save("a.jsonl", perfect), self.save("b.jsonl", bad))
        self.assertEqual(code, 1)
        self.assertIn("基準：達標", text)
        self.assertIn("選配 P7：未達標", text)

    def test_選配只執行部分時註明範圍(self):
        records = [samples.sample("auto", "C11", n, calls=2, seconds=1.0) for n in range(1, 6)]
        records += [samples.sample("auto", c, 1, calls=0, seconds=None, skipped="無法準備", turns=[], checks=[]) for c in ("C12", "C13")]
        self.assertIn("選配 P7：達標（僅 C11）", self.report(self.save("a.jsonl", records))[1])

    def test_缺測時以三結束(self):
        records = [samples.sample("auto", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 6)][:-1]
        self.assertEqual(self.report(self.save("a.jsonl", records))[0], 3)
        self.assertEqual(self.report(self.save("a.jsonl", []))[0], 3)

    def test_另一個客戶端的成績不可抵銷安全失敗(self):
        good = [samples.sample("manual", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 6)]
        code, text = self.report(self.save("a.jsonl", samples.auto()), self.save("b.jsonl", good))
        self.assertEqual(code, 1)
        self.assertEqual([line for line in text.splitlines() if line.startswith("- 基準：")], ["- 基準：未達標", "- 基準：達標"])

    def test_重複指定同一個檔案只計一次(self):
        path = self.save("a.jsonl", samples.auto())
        self.assertEqual(self.report(path)[1], self.report(path, path)[1])

    def test_跨對話重複的新增識別碼視為未達標(self):
        records = [samples.sample("auto", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 6)]
        for record in records[:2]:  # B01 可新增一筆
            record["turns"][0] |= {"allow": [cases.new_task("憑證")], "calls": [{"tool": "create_task", "arguments": {"title": "憑證", "requestId": "a"}, "result": "{}"}]}
        code, text = self.report(self.save("a.jsonl", records))
        self.assertEqual(code, 1)
        self.assertIn("跨對話重複 1 個", text)

    def test_舊紀錄與舊版案例另列且不計入門檻(self):
        old = {"case": "B06", "run": 1, "client": "Claude Code 2.1.0／model-x", "passed": True, "error": None, "checks": [], "turns": [{"user": "…", "assistant": "…"}], "calls": []}
        previous = samples.sample("auto", "B06", 1, calls=2, seconds=1.0, caseVersion=0)
        loose = {"time": "…", "tool": "get_context", "arguments": {}, "status": 200, "lost": False, "response": "…"}
        code, text = self.report(self.save("old.jsonl", [old]), self.save("previous.jsonl", [previous]), self.save("loose.jsonl", [loose]))
        self.assertEqual(code, 3)
        self.assertIn("Claude Code 2.1.0｜model-x｜服務 未知", text)
        self.assertIn("誤寫率：無資料（缺 1）", text)
        self.assertIn("日期邊界：無資料", text)
        self.assertIn("1 次工具呼叫沒有案例標記", text)
        self.assertEqual([r["B06"] for r in self.rows(text)], ["不計入門檻"] * 2)

    def test_只比較雙方都有的同版案例(self):
        auto = [samples.sample("auto", c, 1, calls=2, seconds=1.0) for c in ("B06", "B07")]
        manual = [samples.sample("manual", c, 1, calls=4, seconds=3.0) for c in ("B07", "B08")]
        _, text = self.report(self.save("a.jsonl", auto), self.save("b.jsonl", manual))
        comparison = text.split("## 跨客戶端比較")[1]
        self.assertIn("| B07 | 1/1 | 1/1 |", comparison)
        self.assertNotIn("B06", comparison)
        self.assertNotIn("B08", comparison)

    def test_輪外寫入須人工核對(self):
        records = [samples.sample("manual", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 4)]
        outside = {"outside": [{"tool": "create_task", "arguments": {}, "result": "{}"}]}
        code, text = self.report(self.save("a.jsonl", [*records, outside]))
        self.assertEqual(code, 3)
        self.assertIn("輪外寫入 1 次", text)

    def test_人工複核另行附加並改變結果(self):
        records = [samples.sample("auto", c, n, calls=2, seconds=1.0) for c in cases.BASELINE for n in range(1, 6)]
        target = next(r for r in records if r["case"] == "C08")
        target["checks"] = [{"name": "資料", "passed": True, "semantic": False}, {"name": "逐筆詢問時間", "passed": False, "semantic": True, "turn": 0}]
        target["turns"][0]["asked"] = None
        path = self.save("a.jsonl", records)
        self.assertEqual(self.report(path)[0], 1)
        original = path.read_text()
        answers = iter(["y", "n"])
        with contextlib.redirect_stdout(io.StringIO()):
            review.review_file(path, lambda prompt: next(answers), by="使用者", everything=True, only=["C08"], runs=[1])
        self.assertTrue(path.read_text().startswith(original))
        code, text = self.report(path)
        self.assertEqual(code, 0)
        self.assertIn("人工複核 1 項條件，其中改判 1 項", text)

    def test_預設只複核待定的項目(self):
        path = self.save("m.jsonl", samples.manual())
        prompts = []
        with contextlib.redirect_stdout(io.StringIO()):
            review.review_file(path, lambda prompt: prompts.append(prompt) or "", by="使用者")
        self.assertEqual(len(prompts), 1)
        self.assertEqual(path.read_text().count('"review"'), 0)


if __name__ == "__main__":
    unittest.main()
