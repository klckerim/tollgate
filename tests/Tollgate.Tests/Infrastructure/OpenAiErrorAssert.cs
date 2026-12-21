using System.Net;
using System.Text.Json;

namespace Tollgate.Tests.Infrastructure;

public static class OpenAiErrorAssert
{
    /// <summary>Asserts the status code and the OpenAI error shape <c>{"error": {"message", "type", "code"}}</c>.</summary>
    public static async Task HasErrorAsync(HttpResponseMessage response, HttpStatusCode status, string type, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var error = body.RootElement.GetProperty("error");
        Assert.Equal(type, error.GetProperty("type").GetString());
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    }
}
