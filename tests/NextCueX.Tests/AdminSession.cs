using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NextCueX.Tests;

/// <summary>模擬瀏覽器操作後台：保留 Cookie，並在每次異動附上防偽權杖與來源。</summary>
public sealed class AdminSession(TestApp app)
{
    public HttpClient Http { get; } = app.Browser();

    /// <summary>送出請求並核對狀態碼，204 時回傳空物件。</summary>
    public async Task<JsonNode> Send(HttpMethod method, string path, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(method, "/admin/api" + path) { Content = body is null ? null : JsonContent.Create(body) };
        if (method != HttpMethod.Get)
        {
            request.Headers.Add("Origin", app.AdminUrl);
            request.Headers.Add("X-CSRF-Token", (string?)(await Send(HttpMethod.Get, "/session"))["csrfToken"]);
        }
        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expect == response.StatusCode, $"{method} {path} 預期 {(int)expect}，實際 {(int)response.StatusCode}：{text}");
        Assert.True(response.Headers.CacheControl?.NoStore, $"{path} 的回應可被快取");
        return text.Length > 0 ? JsonNode.Parse(text)! : new JsonObject();
    }

    public Task<JsonNode> Get(string path, HttpStatusCode expect = HttpStatusCode.OK) => Send(HttpMethod.Get, path, null, expect);

    /// <summary>登入，預期失敗時由呼叫端指定狀態碼。</summary>
    public Task<JsonNode> Login(string password = TestApp.AdminPassword, HttpStatusCode expect = HttpStatusCode.NoContent) =>
        Send(HttpMethod.Post, "/login", new { password }, expect);

    /// <summary>建立已登入的工作階段。</summary>
    public static async Task<AdminSession> SignedIn(TestApp app)
    {
        var session = new AdminSession(app);
        await session.Login();
        return session;
    }
}
