using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ProviderCooldownTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const ProviderKind Chat = ProviderKind.ChatCompletions;
    private const HttpStatusCode Limited = HttpStatusCode.TooManyRequests;
    private const HttpStatusCode Busy = HttpStatusCode.ServiceUnavailable;
    private const string Secret = "synthetic-private-value";

    private static HttpResponseMessage Limit(string? seconds = null, string? milliseconds = null,
        string? json = null, HttpStatusCode status = Limited)
    {
        var response = new HttpResponseMessage(status) { ReasonPhrase = Secret };
        if (seconds != null) response.Headers.TryAddWithoutValidation("Retry-After", seconds);
        if (milliseconds != null) response.Headers.TryAddWithoutValidation("RETRY-AFTER-ms", milliseconds);
        if (json != null) response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return response;
    }

    private static HttpChatProvider Client(ProviderFixture wire, bool retries, ProviderKind kind = Chat) =>
        new(new HttpClient(wire, false), new ProviderOptions(kind, "https://private-host.test/v1", "fixture", Secret)
            { AllowRequestRetries = retries });

    private static async Task<string> Rejected(HttpResponseMessage response, bool retries = true, ProviderKind kind = Chat)
    {
        var status = response.StatusCode;
        using var wire = new ProviderFixture();
        wire.Add(response);
        wire.AddJson(Reply(kind));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(wire, retries, kind).CompleteAsync(Prompt, Tools, _ => Assert.Fail("Unexpected model output."),
                _ => Assert.Fail("Unexpected usage."), Token));
        Assert.Single(wire.Requests);
        Assert.Equal(status, error.StatusCode);
        Assert.Contains("HTTP " + (int)status, error.Message);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.DoesNotContain("private-host", error.ToString());
        Assert.Null(error.InnerException);
        return error.Message;
    }

    [Theory]
    [InlineData(" 6.5 ", null, "7 seconds")]
    [InlineData("120", null, "2 minutes")]
    [InlineData("5.001", null, "6 seconds")]
    [InlineData(null, "7500", "8 seconds")]
    [InlineData("0", "9000", "9 seconds")]
    [InlineData("800", "9000", "9 seconds")]
    [InlineData("12", "invalid", "12 seconds")]
    [InlineData("1209601", null, "extended wait")]
    public async Task HonorsTheRequestedCooldownWithoutRetryingPastFiveSeconds(string? seconds, string? milliseconds, string hint)
    {
        foreach (var status in new[] { Limited, Busy })
        {
            var message = await Rejected(Limit(seconds, milliseconds, status: status));
            Assert.Contains(hint, message);
        }
    }

    [Theory]
    [InlineData("3", "20", "1 second")]
    [InlineData("2", "1500", "2 seconds")]
    [InlineData("4", "soon", "4 seconds")]
    [InlineData("0.1", null, "1 second")]
    public async Task SingleAttemptRequestsStillShowTheDelay(string seconds, string? milliseconds, string hint)
    {
        foreach (var kind in Enum.GetValues<ProviderKind>())
            Assert.Contains(hint, await Rejected(Limit(seconds, milliseconds), retries: false, kind));
    }

    [Fact]
    public async Task HttpDateAndAbsoluteJsonFormatsUseFutureInstants()
    {
        var future = DateTimeOffset.UtcNow.AddSeconds(50);
        string httpDate = future.ToString("R", CultureInfo.InvariantCulture);
        Assert.Contains("seconds", await Rejected(Limit(httpDate)));
        foreach (object instant in new object[] { future.ToUnixTimeSeconds(), future.ToUnixTimeMilliseconds(),
            future.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), future.ToString("O"), httpDate })
        {
            string body = JsonSerializer.Serialize(new { error = new { message = Secret, resets_at = instant, resets_in_seconds = 756 } });
            string message = await Rejected(Limit(json: body));
            Assert.Contains("seconds", message);
            Assert.DoesNotContain("13 minutes", message);
        }
    }

    [Theory]
    [InlineData(null, """{"error":{"resets_in_seconds":756}}""", "13 minutes")]
    [InlineData(null, """{"retry_after":"10.01"}""", "11 seconds")]
    [InlineData(null, """{"error":{"retry_after":15},"retry_after":22}""", "15 seconds")]
    [InlineData(null, """{"error":{"reset_at":"bad","retry_after":15},"retry_after":22}""", "15 seconds")]
    [InlineData(null, """{"error":{"reset_at":1,"resets_in_seconds":20},"retry_after":22}""", "20 seconds")]
    [InlineData("0", """{"error":{"retry_after":-1},"retry_after":19}""", "19 seconds")]
    [InlineData("-1", """{"error":"rejected","retry_after":19}""", "19 seconds")]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT", """{"error":{},"retry_after":19}""", "19 seconds")]
    [InlineData("35", """{"error":{"retry_after":11},"retry_after":19}""", "35 seconds")]
    public async Task SafeStructuredFallbacksDoNotLoseAValidSibling(string? header, string body, string expected)
    {
        Assert.Contains(expected, await Rejected(Limit(header, json: body)));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("-2")]
    [InlineData("Infinity")]
    [InlineData("6 minutes")]
    [InlineData("1e999")]
    [InlineData("0, 60")]
    [InlineData(Secret)]
    public async Task MalformedDurationsCannotCauseAReplayOrEchoProviderInput(string value)
    {
        var body = JsonSerializer.Serialize(new { error = new { message = Secret, retry_after = value } });
        foreach (var response in new[] { Limit(value), Limit(milliseconds: value), Limit(json: body) })
            Assert.DoesNotContain("suggests waiting", await Rejected(response));
    }

    [Fact]
    public async Task RejectsConflictingDuplicateAndOversizedWaits()
    {
        var duplicate = Limit("1");
        Assert.True(duplicate.Headers.TryAddWithoutValidation("Retry-After", "90"));
        await Rejected(duplicate);
        await Rejected(Limit(json: """{"retry_after":10,"retry_after":0}"""));
        await Rejected(Limit(new string('9', 400)));
        await Rejected(Limit(json: "{\"retry_after\":" + new string('9', 400) + "}"));
        await Rejected(Limit(json: """{"retry_after":true}"""));
        await Rejected(Limit(json: new string(' ', 20 * 1024) + "{}"));
    }

    [Theory]
    [InlineData(Limited)]
    [InlineData(Busy)]
    public async Task ASmallWaitIsConsumedBeforeOneIdenticalAttemptAndNeverAThird(HttpStatusCode status)
    {
        using var wire = new ProviderFixture();
        wire.Add(Limit("0.01", status: status));
        wire.Add(Limit("0.02", status: status));
        wire.AddJson(Reply(Chat));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(wire, true).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(2, wire.Requests.Count);
        Assert.Equal(wire.Requests[0].Body.GetRawText(), wire.Requests[1].Body.GetRawText());
        Assert.Contains("1 second", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task WaitMetadataNeverEnablesRetriesOnOtherStatuses(HttpStatusCode status)
    {
        string message = await Rejected(Limit("0.01", json: """{"retry_after":10}""", status: status));
        Assert.DoesNotContain("suggests waiting", message);
    }
}
