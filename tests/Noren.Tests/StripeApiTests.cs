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

public class StripeApiTests
{
    static StripeApi Api(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(new FixedHttp(new FixedHandler(status, body, mediaType)));

    [Test]
    public async Task Stripeのエラーはmessageを出す()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.BadRequest, """{"error":{"message":"No such checkout.session"}}""").GetCheckoutSession("cs_test_x"));
        await Assert.That(e!.Message).IsEqualTo("Stripe: 400 No such checkout.session");
        await Assert.That(e.Status).IsEqualTo(400);
    }

    [Test]
    public async Task JSONでないエラー応答でも状態コードと本文が残る()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.BadGateway, "<html>Bad Gateway</html>", "text/html").GetCheckoutSession("cs_test_x"));
        await Assert.That(e!.Message).IsEqualTo("Stripe: 502 <html>Bad Gateway</html>");
        await Assert.That(e.Status).IsEqualTo(502);
    }

    [Test]
    public async Task 成功なのにJSONでなければStripeException()
    {
        var e = await Assert.ThrowsAsync<StripeException>(() =>
            Api(HttpStatusCode.OK, "not json", "text/plain").GetCheckoutSession("cs_test_x"));
        await Assert.That(e!.Message).IsEqualTo("Stripe: 応答が JSON ではありません");
    }
}
