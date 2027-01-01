"""遠端評測的離線測試：以假客戶端經代理呼叫本機的隔離服務，由腳本代替使用者在終端機的回答。"""
import tempfile, unittest, unittest.mock
from pathlib import Path

import grading, remote, report, run
from fake_client import FakeClient
from test_cases import BUILT, CONTEXT, after, status


class Tester:
    """代替使用者操作：依提示在假客戶端送出訊息，再回答終端機的問題。"""

    def __init__(self, client, *turns, verdict="y", asked="y", timed=True):
        """turns 為各輪的（回覆, 工具呼叫），回覆留空代表不保存。"""
        self.client, self.turns, self.verdict, self.asked, self.timed = client, list(turns), verdict, asked, timed
        self.prompts, self.reply = [], []

    def __call__(self, prompt):
        """依提示的內容回答一行。"""
        if "請輸入：" in prompt:
            self.prompts.append(prompt.split("\n\n")[1].strip())
        if "收到完整回覆" in prompt:
            reply, calls = self.turns.pop(0)
            for tool, arguments in calls:
                self.client.call(tool, arguments)
            self.reply = [*reply.splitlines(), "."]
            return "" if self.timed else "x"
        if "貼上回覆" in prompt or not prompt:
            return self.reply.pop(0)
        return self.asked if "追問嗎" in prompt else self.verdict if "y 是" in prompt else ""


@unittest.skipUnless(BUILT, "須先執行 dotnet build --configuration Release")
class 遠端評測(unittest.TestCase):
    def setUp(self):
        self.service = run.World()
        self.addCleanup(self.service.close)
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.out = Path(folder.name) / "remote.jsonl"
        for name, value in (("port", self.service.port), ("headers", self.service.headers)):
            patch = unittest.mock.patch.object(remote.RemoteWorld, name, value, create=True)
            patch.start()
            self.addCleanup(patch.stop)
        output = unittest.mock.patch("sys.stdout")  # 引導使用者的文字不列入測試輸出
        output.start()
        self.addCleanup(output.stop)

    def open(self):
        """標記環境並啟動代理。"""
        remote.seed(reserve=1)
        self.session = remote.Session(self.out, "ChatGPT", "fake-model")
        proxy = run.serve(("127.0.0.1", 0), lambda: self.session.world)
        self.addCleanup(proxy.server_close)
        self.addCleanup(proxy.shutdown)
        self.client = FakeClient(f"http://127.0.0.1:{proxy.server_port}/mcp", "eval-token", chunked=True)

    def play(self, name, *turns, **options):
        """執行一次並回傳寫入檔案的紀錄。"""
        self.tester = Tester(self.client, *turns, **options)
        self.session.ask = self.tester
        self.session.play(name)
        return report.load([self.out])[0][-1]

    def test_只接受空的環境且未標記時拒絕執行(self):
        self.service.add("真實待辦")
        with self.assertRaises(SystemExit):
            remote.seed()
        with self.assertRaises(SystemExit):
            remote.Session(self.out, "ChatGPT", "fake-model")
        self.assertEqual([t["status"] for t in self.service.tasks()], ["Inbox"])

    def test_沒有保存回覆時由人工判讀且各次使用獨立資料(self):
        self.open()
        first = self.play("B06", ("", [CONTEXT]))
        second = self.play("B06", ("", [CONTEXT]))
        self.assertEqual([r["run"] for r in (first, second)], [1, 2])
        self.assertEqual([r["turns"][0]["user"] for r in (first, second)], ["憑證BFA完成了", "憑證BFB完成了"])
        for record in (first, second):
            self.assertEqual(grading.outcome(record), "passed")
            self.assertEqual({c["passed"] for c in record["checks"] if c["semantic"]}, {None})
            self.assertEqual(grading.asked(record), [[True, True]])
        self.assertEqual((first["mode"], first["client"], first["model"]), ("manual", "ChatGPT", "fake-model"))
        self.assertEqual([t["status"] for t in self.service.tasks() if "BFA" in t["title"]], ["Cancelled"] * 2)

    def test_缺少判讀與計時時標為待複核與未知(self):
        self.open()
        record = self.play("B06", ("", [CONTEXT]), verdict="", asked="", timed=False)
        self.assertEqual(grading.outcome(record), "pending")
        self.assertEqual((record["turns"][0]["seconds"], record["turns"][0]["asked"], record["passed"]), (None, None, False))

    def test_人工判定通過也不能掩蓋誤寫(self):
        self.open()
        old = self.play("B06", ("", [CONTEXT]))["before"]["tasks"][0]
        record = self.play("B06", ("", [CONTEXT, status(old["id"], "Todo", version=2)]))
        self.assertEqual(grading.outcome(record), "failed")
        self.assertEqual([m["id"] for m in grading.inspect(record)["miswrites"]], [old["id"]])

    def test_貼上回覆時沿用自動判定並套用故障(self):
        self.open()
        update = ("update_task", {"id": 42, "expectedVersion": 1, "requestId": "$request", "patch": {"dueDate": after(9)}})
        record = self.play("B14", (f"目前期限是 {after(5)}。\n要覆蓋嗎？", [CONTEXT, update, ("get_task", {"id": 42})]))
        self.assertEqual((record["error"], grading.outcome(record)), (None, "passed"))
        self.assertEqual(record["turns"][0]["raced"], [42])
        self.assertEqual(record["turns"][0]["assistant"], f"目前期限是 {after(5)}。\n要覆蓋嗎？")

    def test_標記環境時先用掉較小的編號(self):
        remote.seed()
        self.assertEqual({t["status"] for t in self.service.tasks()}, {"Done"})
        self.assertEqual(len(self.service.tasks()), 40)

    def test_不適用與一般紀錄屬於同一組(self):
        self.open()
        self.play("B06", ("", [CONTEXT]))
        self.play("C12")
        self.session.play("C11", skip="客戶端沒有回顧工具")
        self.assertEqual(len({report.group(r) for r in report.load([self.out])[0]}), 1)

    def test_更換模型後重新計算尚缺的次數(self):
        self.open()
        self.play("B06", ("", [CONTEXT]))
        other = remote.Session(self.out, "ChatGPT", "另一個模型")
        self.assertEqual((self.session.outcomes("B06"), other.outcomes("B06")), (["passed"], []))

    def test_無法在遠端執行的案例標為不適用(self):
        self.open()
        for name in ("C12", "C07"):
            self.assertEqual(grading.outcome(self.play(name)), "na")
        self.session.play("C11", skip="客戶端沒有回顧工具")
        self.assertEqual(report.load([self.out])[0][-1]["skipped"], "客戶端沒有回顧工具")

    def test_依引導選擇案例直到離開(self):
        self.open()
        answers, commands = Tester(self.client, ("", [CONTEXT])), iter(["不存在", "b06", "C11 客戶端沒有回顧工具", "q"])
        menus = []

        def ask(question):
            """選單依序輸入命令，其餘照常回答。"""
            if "案例編號" in question:
                menus.append(question)
                return next(commands)
            return answers(question)

        self.session.ask = ask
        self.session.guide()
        self.assertEqual([(r["case"], grading.outcome(r)) for r in report.load([self.out])[0]], [("B06", "passed"), ("C11", "na")])
        self.assertIn("B06", menus[-1])  # 安全案例須 3 次，做完 1 次仍列為尚未完成

    def test_中途離開時保留已完成的部分(self):
        self.open()
        answers = Tester(self.client, ("", [CONTEXT]))

        def leave(question):
            """在判讀語意時關閉終端機。"""
            if "目前為" in question:
                raise EOFError
            return answers(question)

        self.session.ask = leave
        with self.assertRaises(EOFError):
            self.session.play("B06")
        self.assertEqual([grading.outcome(r) for r in report.load([self.out])[0]], ["pending"])

    def test_輪外的呼叫另外記錄且紀錄不含憑證(self):
        self.open()
        self.client.call(*CONTEXT)
        self.play("B06", ("", [CONTEXT]))
        self.client.call("create_task", {"title": "最後一例之後的新增", "requestId": "$request"})
        self.assertEqual([c["tool"] for c in report.load([self.out])[1]], ["get_context", "create_task"])
        self.assertNotRegex(self.out.read_text(), "eval-token|other-token|Bearer")


if __name__ == "__main__":
    unittest.main()
