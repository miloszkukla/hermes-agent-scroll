using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Images.Tests;

public abstract class ImageFixture : IDisposable
{
    // One synthetic pixel. No photograph, provider, prompt rendering or network connection is used.
    protected const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    protected const string Prompt = "Synthetic offline fixture.";
    protected const string Key = "fixture-only-credential";
    protected static readonly ImageOptions Options = new("https://images.example.invalid/v1", "fixture/model");
    protected static readonly ApprovalHandler Allow = (_, _) => Task.FromResult(true);
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-images-");
    protected string Root => _root.FullName;
    protected string Home => Path.Join(Root, "profile");
    protected string Folder => Path.Join(Home, "cache", "generated", "images");

    protected static ToolCall Command(string? aspect = null) =>
        new("fixture", "image_generate", JsonSerializer.Serialize(aspect == null
            ? (object)new { prompt = Prompt } : new { prompt = Prompt, aspect_ratio = aspect }));

    protected static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    protected static HttpResponseMessage Success(string base64 = Pixel) =>
        Reply(JsonSerializer.Serialize(new { data = new[] { new { b64_json = base64, revised_prompt = "private provider data" } } }));

    protected sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null)
        : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return send == null ? Task.FromResult(Success()) : send(request, cancellationToken);
        }
    }

    protected ImageGenerator Generator(FixtureHandler? handler = null, Func<string, string?>? read = null) =>
        new(Home, handler ?? new FixtureHandler(), read ?? (_ => throw new InvalidOperationException("Unexpected credential lookup.")));

    protected static JsonElement Result(ToolResult result)
    {
        Assert.False(result.IsError, result.Content);
        return JsonSerializer.Deserialize<JsonElement>(result.Content);
    }

    public void Dispose()
    {
        _root.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
