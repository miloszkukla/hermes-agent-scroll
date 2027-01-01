using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public abstract class ToolFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-tools-");

    protected string Home => Path.Join(_root.FullName, "profiles", "default");
    protected string Workspace { get; }
    protected string Root => _root.FullName;
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static readonly ApprovalHandler Allow = (_, _) => Task.FromResult(true);
    protected static readonly ApprovalHandler Deny = (_, _) => Task.FromResult(false);

    protected ToolFixture()
    {
        Workspace = _root.CreateSubdirectory("workspace").FullName;
    }

    protected string Seed(string path, string content)
    {
        var file = Path.Combine(Workspace, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    protected static Task<ToolResult> Call(WorkspaceTools tools, string name, object args) =>
        tools.ExecuteAsync(new ToolCall("test", name, JsonSerializer.Serialize(args)), Token);

    protected static async Task<JsonElement> Run(WorkspaceTools tools, string name, object args)
    {
        var result = await Call(tools, name, args);
        Assert.False(result.IsError, result.Content);
        return JsonSerializer.Deserialize<JsonElement>(result.Content);
    }

    public void Dispose()
    {
        _root.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
