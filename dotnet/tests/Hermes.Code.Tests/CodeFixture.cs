using System.Text.Json;
using Hermes.Core;

namespace Hermes.Code.Tests;

public abstract class CodeFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-python-test-");

    protected string Root => _root.FullName;
    protected string Home => Path.Join(Root, "profiles", "default");
    protected string Project { get; }
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static readonly ApprovalHandler Allow = (_, _) => Task.FromResult(true);
    protected static readonly ApprovalHandler Deny = (_, _) => Task.FromResult(false);

    protected static readonly string Interpreter = Environment.GetEnvironmentVariable("HERMES_TEST_PYTHON") ??
        (OperatingSystem.IsLinux() ? "/usr/bin/python3" : "");
    public static bool PythonAvailable => File.Exists(Interpreter);

    protected static readonly CodeOptions Options = new(Interpreter, TimeoutSeconds: 15);
    protected static ToolDefinition Tool(string name) => new(name, name, "{}");
    protected static ToolCall Command(string code) => new("id", "execute_code", JsonSerializer.Serialize(new { code }));

    protected CodeFixture()
    {
        Project = _root.CreateSubdirectory("project").FullName;
    }

    protected Task<ToolResult> Run(string code, CodeOptions? options = null, ApprovalHandler? approval = null,
        IEnumerable<ToolDefinition>? enabled = null, Func<ToolCall, CancellationToken, Task<ToolResult>>? dispatch = null,
        IReadOnlyList<string>? secrets = null, CancellationToken? token = null) =>
        CodeTool.ExecuteAsync(options ?? Options, Home, Project, Command(code), enabled ?? [],
            dispatch ?? ((_, _) => throw new InvalidOperationException("Unexpected dispatch.")), approval ?? Allow, secrets, token ?? Token)
            .WaitAsync(TimeSpan.FromSeconds(25), Token);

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
