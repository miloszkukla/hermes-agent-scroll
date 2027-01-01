using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Mcp;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Tests substitute a single window's manager without launching the configured process or HTTP client.
    internal Func<string?, string?, Func<bool>, CancellationToken, Task<McpManager>>? McpOpener { get; set; }

    private async Task<bool> ManageMcpAsync(AgentHost host, ChatViewModel chat, Func<bool> canSave, CancellationToken token)
    {
        var model = chat.Model;
        var files = chat.Files.ToArray();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool SideWorkIdle() => _ownedJobs.Count == 0 && _sideQuestion?.Running != true;
        bool Current() => !lifetime.IsCancellationRequested && canSave() && SideWorkIdle() && chat.Submitting && chat.CanPost &&
            !chat.BusyDraft && !chat.BrowsingInput && !chat.HasReplyTarget && !chat.HasBrowser && chat.Model == model &&
            chat.LocalQueue.Count == 0 && chat.SavingInput is not { IsCompleted: false } && chat.Files.SequenceEqual(files);
        if (!Current())
        {
            chat.Warning = SideWorkIdle() ? ToolControlCommand.Hint :
                "Finish or stop background tasks and side questions before managing MCP.";
            return false;
        }

        // Retire stale reviews even if an edit is undone. Some changes (a tab switch or a queue) don't
        // notify the chat, so also retire an outstanding connection when its owner goes away.
        void Check(object? sender, EventArgs e)
        {
            if (!Current()) lifetime.Cancel();
        }
        var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        guard.Tick += Check;
        chat.PropertyChanged += Check;
        chat.Files.CollectionChanged += Check;
        guard.Start();
        try
        {
            using var manager = await (McpOpener ?? host.OpenMcpManagerAsync)(chat.Id, chat.Workspace, Current, lifetime.Token);
            if (!Current()) return false;
            var result = await PickMcpServerAsync(manager, Current, lifetime.Token);
            if (!Current()) return false;
            if (result == true)
            {
                if (_sideQuestion == null) HideInspector();
                chat.ShowNotice($"MCP choices saved for profile {manager.ProfileName}. They apply to future turns.");
            }
            else if (result == false) chat.ShowNotice("MCP settings unchanged. The review was declined or the selection already applies.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (McpPolicyFile.RecoveryNeeded ex)
        {
            if (Current()) chat.Warning = ex.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) chat.Warning = "Couldn’t confirm the MCP operation. Check Ask access, pause, active work and " +
                "the profile’s mcp.json. Reopen /mcp manage to check the saved choices.";
        }
        finally
        {
            guard.Stop();
            chat.PropertyChanged -= Check;
            chat.Files.CollectionChanged -= Check;
        }
        return Current();
    }

    private async Task<bool?> PickMcpServerAsync(McpManager manager, Func<bool> current, CancellationToken token)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = owner.Token;
        var picker = new Sheet("MCP servers", null, 760, 650);
        var inventory = manager.Inventory;
        bool editable = inventory.Enabled && manager.GroupEnabled;
        var submit = new Button { Classes = { "primary" }, IsVisible = false };
        picker.Actions.Children.Add(submit);
        McpServerInfo? selected = null;
        McpToolList? tools = null;
        Task? work = null;
        bool? result = null;
        bool Current() => !ct.IsCancellationRequested && picker.IsVisible && current();

        ShowMcpServers(picker, manager.ProfileName, inventory, manager.GroupEnabled, Choose);
        picker.Closed += (_, _) => owner.Cancel();
        try { await picker.OpenAsync(this, picker.Cancel, ct); }
        finally
        {
            await owner.CancelAsync();
            if (work != null) await work;
        }
        return result;

        void Choose(McpServerInfo server, bool inspect)
        {
            if (!Current() || !editable || selected != null || inspect && !server.Enabled) return;
            selected = server;
            work = ExecuteAsync(server, inspect, null);
        }

        void Save(IReadOnlyList<string> names)
        {
            if (!Current() || selected == null || tools == null || work is { IsCompleted: false } || !submit.IsVisible) return;
            work = ExecuteAsync(selected, false, names);
        }

        async Task ExecuteAsync(McpServerInfo server, bool inspect, IReadOnlyList<string>? names)
        {
            submit.IsVisible = false;
            picker.Cancel.Content = "Cancel";
            picker.Form.Children.Clear();
            picker.Form.Children.Add(Ui.Label(server.Name, "section"));
            var status = Ui.Label("Waiting for review…", "muted");
            picker.Form.Children.Add(status);
            bool asked = false;
            bool accepted = false;
            try
            {
                if (inspect)
                {
                    tools = await manager.ProbeAsync(server, Review, ct);
                    if (!Current()) return;
                    if (tools != null && accepted)
                    {
                        ShowMcpTools(picker, manager.ProfileName, server, tools, submit, Save);
                        return;
                    }
                    result = false;
                }
                else
                {
                    result = names == null
                        ? await manager.SetEnabledAsync(server, !server.Enabled, Review, ct)
                        : await manager.SelectToolsAsync(server, tools!, names, Review, ct);
                    if (result == true && !accepted) throw new InvalidOperationException();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch
            {
                if (picker.IsVisible) picker.Close(false);
                throw;
            }
            if (picker.IsVisible) picker.Close(false);

            async Task<bool> Review(ApprovalRequest request, CancellationToken pending)
            {
                using var review = CancellationTokenSource.CreateLinkedTokenSource(ct, pending);
                return await OnDispatcherAsync(async () =>
                {
                    if (asked || !Current() || request.ToolName != (inspect ? "mcp_connect" : "mcp_policy")) return false;
                    asked = true;
                    var dialog = new Sheet(inspect ? "Review MCP connection" : "Review MCP changes",
                        inspect ? "Connect once" : "Save for profile", 720, 600);
                    dialog.Form.Children.Add(Ui.Label(request.Description, "section"));
                    dialog.Form.Children.Add(new SelectableTextBlock
                    {
                        Text = request.Details, FontFamily = Ui.Font("MonoFont"),
                        TextWrapping = TextWrapping.Wrap, LineHeight = 22
                    });
                    accepted = await dialog.OpenAsync(picker, dialog.Cancel, review.Token, this) &&
                        !review.IsCancellationRequested && Current();
                    if (accepted) status.Text = inspect ? "Reading tool names…" : "Saving for future turns…";
                    return accepted;
                }, review.Token);
            }
        }
    }
}
