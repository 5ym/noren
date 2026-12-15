using System.Net;
using System.Text;
using Noren.Services;

namespace Noren.Tests;

/// <summary>決まった応答を返すだけの HttpMessageHandler。</summary>
sealed class FixedHandler(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
}

sealed class FixedHttp(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

[TestClass]
public class StripeApiTests
{
    static StripeApi Api(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(new FixedHttp(new FixedHandler(status, body, mediaType)));

    [TestMethod]
    public async Task Stripeのエラーはmessageを出す()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.BadRequest, """{"error":{"message":"No such checkout.session"}}""").GetCheckoutSession("cs_test_x"));
        Assert.AreEqual("Stripe: 400 No such checkout.session", e!.Message);
        Assert.AreEqual(400, e.Status);
    }

    [TestMethod]
    public async Task JSONでないエラー応答でも状態コードと本文が残る()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.BadGateway, "<html>Bad Gateway</html>", "text/html").GetCheckoutSession("cs_test_x"));
        Assert.AreEqual("Stripe: 502 <html>Bad Gateway</html>", e!.Message);
        Assert.AreEqual(502, e.Status);
    }

    [TestMethod]
    public async Task 成功なのにJSONでなければStripeException()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.OK, "not json", "text/plain").GetCheckoutSession("cs_test_x"));
        Assert.AreEqual("Stripe: 応答が JSON ではありません", e!.Message);
    }
}
