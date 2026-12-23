using System.Text.Json.Nodes;

namespace NextCueX.Tests;

public class ImportTests
{
    // P0 實際試用的樣本，由專案檔複製到輸出目錄。
    static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", name));

    static int Count(TestApp app) => app.Sql<int>("SELECT COUNT(*) FROM Tasks");

    [Fact]
    public void 預覽列出內容但不寫入也不備份()
    {
        using var app = new TestApp();
        app.Stop();
        var before = Directory.GetFiles(app.Paths.Backups).Length;
        var (code, output) = app.Admin(["import"], Sample("md-001-006.md"));
        Assert.Equal(0, code);
        Assert.Contains("新增 6、已存在 0、衝突 0、無效 0", output);
        Assert.Contains("MD-001", output);
        Assert.Contains("2026-12-26（週六）", output);
        Assert.Equal(0, Count(app));
        Assert.Equal(before, Directory.GetFiles(app.Paths.Backups).Length);
    }

    [Fact]
    public async Task 正式匯入先備份並保留所有欄位()
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import", "--commit"], Sample("md-001-006.md"));
        Assert.True(code == 0, output);
        Assert.Contains("已匯入 6 筆", output);
        Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-import.db"));

        async Task Has(int id, string expected)
        {
            var actual = await app.Task(id);
            foreach (var (name, value) in JsonNode.Parse(expected)!.AsObject())
                Assert.True(JsonNode.DeepEquals(value, actual[name]), $"{id}.{name} 預期 {value}，實際 {actual[name]}");
        }
        await Has(1, """{"title":"更新 NAS 憑證","sourceId":"MD-001","status":"Todo","dueDate":"2026-12-26","priority":"Normal","project":"NAS","createdAtUtc":"2026-12-21T16:00:00Z","version":1}""");
        await Has(2, """{"sourceId":"MD-002","dateHint":"下個月","dateHintRecordedOn":"2026-12-22","reviewDate":"2027-01-01","dueDate":null,"dueAtUtc":null,"remindHintRecordedOn":null}""");
        await Has(3, """{"sourceId":"MD-003","dueAt":"2026-12-23T09:00:00+08:00","dueAtUtc":"2026-12-23T01:00:00Z","priority":"High","dueDate":null}""");
        await Has(4, """{"sourceId":"MD-004","status":"Someday","project":"監控"}""");
        await Has(5, """{"sourceId":"MD-005","remindHint":"明早八點","remindHintRecordedOn":"2026-12-22","reviewDate":"2026-12-23","dateHintRecordedOn":null}""");
        await Has(6, """{"sourceId":"MD-006","status":"Done","completedAtUtc":"2026-12-21T12:15:00Z","createdAtUtc":"2026-12-09T16:00:00Z","notes":"備註寫在縮排引言中，可有多行。"}""");

        var created = Assert.Single(await app.Events(1));
        Assert.Equal("Imported", (string?)created!["type"]);
        Assert.Equal("system", (string?)created["client"]);
    }

    [Fact]
    public async Task 直線跳脫與多行備註不遺失()
    {
        using var app = new TestApp();
        Assert.Equal(0, app.Admin(["import", "--commit"], Sample("today.md")).Code);
        Assert.Equal("比較 A | B 兩種方案", (string?)(await app.Task(2))["title"]);
        Assert.Equal("第一行備註\n第二行含直線 | 與 id=MD-999，仍是備註", (string?)(await app.Task(3))["notes"]);
    }

    [Fact]
    public async Task 重複匯入新增零筆_即使事項之後已被修改()
    {
        using var app = new TestApp();
        app.Admin(["import", "--commit"], Sample("md-001-006.md"));
        await app.SetStatus(1, 1, "Done");
        var (code, output) = app.Admin(["import", "--commit"], Sample("md-001-006.md"));
        Assert.Equal(0, code);
        Assert.Contains("新增 0、已存在 6、衝突 0、無效 0", output);
        Assert.Equal(6, Count(app));
        Assert.Equal("Done", (string?)(await app.Task(1))["status"]);
        Assert.Single(Directory.GetFiles(app.Paths.Backups, "*-pre-import.db"));
    }

    [Theory]
    [InlineData("due=2026-12-26", "due=2026-12-27")]
    [InlineData("created=2026-12-22", "created=2026-12-21")]
    [InlineData("更新 NAS 憑證", "更新 VPN 憑證")]
    public void 同編號不同內容視為衝突並整批不寫(string from, string to)
    {
        using var app = new TestApp();
        app.Admin(["import", "--commit"], Sample("md-001-006.md"));
        var changed = Sample("md-001-006.md");
        changed = changed[..changed.IndexOf(from, StringComparison.Ordinal)] + to + changed[(changed.IndexOf(from, StringComparison.Ordinal) + from.Length)..]
            + "\n- [ ] 全新事項 | id=MD-900 | status=Todo | created=2026-12-22\n";
        var (code, output) = app.Admin(["import", "--commit"], changed);
        Assert.Equal(1, code);
        Assert.Contains("新增 1、已存在 5、衝突 1、無效 0", output);
        Assert.Contains("衝突　第 3 行　MD-001", output);
        Assert.Equal(6, Count(app));
    }

    [Fact]
    public void 無效樣本逐行指出且零寫入()
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import", "--commit"], Sample("invalid.md"));
        Assert.Equal(1, code);
        for (var line = 4; line <= 17; line++)
            Assert.Contains($"無效　第 {line} 行", output);
        Assert.Contains("新增 1、", output); // 第 3 行正常，但不可單獨寫入
        Assert.Equal(0, Count(app));
        Assert.Equal(0, app.Sql<int>("SELECT COUNT(*) FROM TaskEvents"));
        Assert.Empty(Directory.GetFiles(app.Paths.Backups, "*-pre-import.db"));
    }

    [Theory]
    [InlineData("- [ ] 甲 | id=MD-1 | status=Todo | hintOn=2026-12-22 | created=2026-12-22", "hintOn")]
    [InlineData("- [ ] 甲 | id=MD-1 | status=Todo | due=20261226 | created=2026-12-22", "due")]
    [InlineData("- [ ] 甲 | id=MD-1 | status=Todo | due= | created=2026-12-22", "due")]
    [InlineData("- [ ] 甲 | id=MD-1 | status=Todo | id=MD-2 | created=2026-12-22", "id")]
    [InlineData("- [ ] 甲 | id=MD-1 | status=0 | created=2026-12-22", "status")]
    [InlineData("- [ ] 甲 | id=MD-1 | status=Todo | created=0001-01-01", "created")]
    [InlineData("  > 孤立備註", "無法辨識")]
    [InlineData("- [ ]  | id=MD-1 | status=Todo | created=2026-12-22", "title")]
    public void 其他無效寫法也會指出原因(string line, string keyword)
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import"], line);
        Assert.Equal(1, code);
        Assert.Contains(keyword, output.Split('\n').First(l => l.StartsWith("無效　第 1 行")));
    }

    [Fact]
    public async Task 備註可隔空行或標題_縮排保留()
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import", "--commit"], """
            - [ ] 甲 | id=MD-1 | status=Todo | created=2026-12-22
              >   縮排的第一行

            ## 分類
              > 第二行
            """);
        Assert.True(code == 0, output);
        Assert.Equal("  縮排的第一行\n第二行", (string?)(await app.Task(1))["notes"]);
    }

    [Fact]
    public void 接受_BOM_與_CRLF()
    {
        using var app = new TestApp();
        var (code, output) = app.Admin(["import"], "\uFEFF" + Sample("md-001-006.md").ReplaceLineEndings("\r\n"));
        Assert.True(code == 0, output);
        Assert.Contains("新增 6", output);
    }

    [Fact]
    public void 資料庫不存在時拒絕匯入()
    {
        using var app = new TestApp();
        var paths = app.Paths with { Database = app.DatabasePath + ".missing" };
        Assert.Equal(1, app.Admin(["import", "--commit"], Sample("md-001-006.md"), paths).Code);
        Assert.False(File.Exists(paths.Database));
    }
}
