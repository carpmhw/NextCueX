"""check_todo.py 的測試。期望值皆由人工對照計畫 §4 P0 與 §3.2 寫定。"""

import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).parent


def check(path, today="2026-12-23"):
    """以命令列實際執行檢查程式，回傳 (結束碼, 輸出行)。"""
    result = subprocess.run(
        [sys.executable, HERE / "check_todo.py", path, "--today", today],
        capture_output=True, text=True,
    )
    return result.returncode, result.stdout.splitlines()


def check_text(text):
    """檢查一段臨時內容。"""
    with tempfile.NamedTemporaryFile("w", suffix=".md", encoding="utf-8") as file:
        file.write(text)
        file.flush()
        return check(file.name)


class ValidFiles(unittest.TestCase):
    def test_blank_template_is_valid(self):
        self.assertEqual((0, ["共 0 筆，無錯誤"]), check(HERE / "TODO.md"))

    def test_plan_sample_categories(self):
        code, lines = check(HERE / "samples/md-001-006.md")
        self.assertEqual(0, code)
        self.assertEqual([
            "未來　MD-001　更新 NAS 憑證",
            "無期限　MD-002　確認 Linode 費用",
            "精確時間　MD-003　交報表",
            "無期限　MD-004　研究 Grafana Alloy",
            "待回顧　MD-005　備份",
            "已完成　MD-006　續約網域（備註 1 行）",
            "共 6 筆，無錯誤",
        ], lines)

    def test_today_sample_unescapes_pipe_and_keeps_multiline_notes(self):
        code, lines = check(HERE / "samples/today.md")
        self.assertEqual(0, code)
        self.assertEqual([
            "今天　MD-101　繳停車費",
            "無期限　MD-102　比較 A | B 兩種方案",
            "逾期　MD-103　整理網路櫃（備註 2 行）",
            "無期限　MD-104　等廠商回覆",
            "共 4 筆，無錯誤",
        ], lines)


class InvalidLines(unittest.TestCase):
    def test_every_bad_line_is_reported_with_its_number(self):
        code, lines = check(HERE / "samples/invalid.md")
        self.assertEqual(1, code)
        reported = [line.split("：")[0] for line in lines[:-1]]
        self.assertEqual([f"第 {n} 行" for n in range(4, 18)], reported)

    def test_reason_names_the_problem(self):
        _, lines = check(HERE / "samples/invalid.md")
        for number, keyword in {
            4: "第 3 行", 5: "due", 6: "不可並存", 7: "勾選", 9: "completed",
            11: "時差", 12: "跳脫", 13: "Someday", 14: "hintOn", 15: "id", 16: "Doing",
        }.items():
            self.assertIn(keyword, next(l for l in lines if l.startswith(f"第 {number} 行")))

    def test_note_without_task_is_reported(self):
        code, lines = check_text("# 待辦\n  > 孤立備註\n")
        self.assertEqual(1, code)
        self.assertTrue(lines[0].startswith("第 2 行"))

    def test_note_after_bad_task_is_not_reported_twice(self):
        _, lines = check_text("- [ ] 缺編號 | status=Todo | created=2026-12-22\n  > 備註\n")
        self.assertEqual("共 1 個錯誤，請修正後再匯入", lines[-1])

    def test_compact_date_is_rejected(self):
        code, _ = check_text("- [ ] 甲 | id=MD-1 | status=Todo | due=20261226 | created=2026-12-22\n")
        self.assertEqual(1, code)


if __name__ == "__main__":
    unittest.main()
