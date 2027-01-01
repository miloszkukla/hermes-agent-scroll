#!/usr/bin/env dotnet
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
#:property AssemblyName=Hermes.Codex.Check
#:project ../src/Hermes.Codex/Hermes.Codex.csproj
using Hermes.Codex;

const string usage = "dotnet run --file scripts/CheckCodex.cs -c Release -- --executable /absolute/path/to/codex";
if (args is not ["--executable", var executable] || !Path.IsPathFullyQualified(executable))
{
    Console.WriteLine(usage);
    Console.WriteLine("Supplying a path authorizes an offline launch of that trusted static binary in a new disposable profile.");
    return args is ["--help"] ? 0 : 2;
}
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The isolated Codex probe requires Linux and bubblewrap.");
    return 2;
}

var home = Directory.CreateTempSubdirectory("hermes-codex-check-");
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    var ct = deadline.Token;
    const string model = "hermes-offline-probe";
    await using var child = await CodexProcess.OpenAsync(home.FullName, executable, CodexOperation.Chat, model,
        (request, _) => Task.FromResult(request.ToolName == "codex_start"), ct, allowNetwork: false)
        ?? throw new InvalidOperationException("The process was not approved.");
    await using var wire = await CodexWire.ConnectAsync(child.Output, child.Input, ct);
    child.Check();
    if (await CodexAccount.ReadAsync(wire, ct) != null)
        throw new InvalidOperationException("Unexpected account in an empty profile.");
    Console.WriteLine("Fresh offline app-server · handshake verified · signed out");
    _ = await CodexThread.StartAsync(wire, model, ct);
    child.Check();
    Console.WriteLine("Ephemeral read-only thread · no environments or tools · no login or model turn attempted");
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine("The isolated Codex check failed. Verify the executable, bubblewrap support and app-server protocol version.");
    return 1;
}
finally
{
    home.Delete(recursive: true);
}
