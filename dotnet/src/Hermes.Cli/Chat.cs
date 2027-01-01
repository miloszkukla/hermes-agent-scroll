using Hermes.Application;
using Hermes.Core;
using Hermes.Routines;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private TerminalEditor? _editor;
    internal TerminalPaste? InputKeys { get; init; }

    private void UseEditor(bool gateway = false, TerminalSideQuestions? questions = null)
    {
        var surface = gateway ? TerminalSurface.Connected : _args.Command == "local" ? TerminalSurface.Local : TerminalSurface.Private;
        bool chat = gateway || _args.Command is "chat" or "local";
        if (chat) StartDisplay(surface);
        var keys = !ReferenceEquals(input, Console.In) && !ReferenceEquals(output, Console.Out) &&
            !ReferenceEquals(diagnostics, Console.Error) ? InputKeys : null;
        if (Interactive && terminal && (keys != null || ReferenceEquals(input, Console.In) &&
            ReferenceEquals(diagnostics, Console.Error) && TerminalEditor.Supported))
        {
            string[] commands = !chat ? [] : TerminalCatalog.BuiltIns(surface).Select(row => row.Name)
                .Concat(surface == TerminalSurface.Private ? SkillCommands().Keys.Where(key => !DisplayCommand(key)) : []).Distinct().ToArray();
            _editor = new TerminalEditor(diagnostics, commands, keys)
            {
                Questions = questions,
                PaletteEntries = chat ? () => PaletteEntries(surface) : null,
                BundleInput = line => WriteControlReason(line) == BundleRefusal
            };
            if (!gateway && _args.Command == "chat" && _host.Settings.Allows(Toolset.Skills))
                SetBundleShortcuts(_host.Bundles.List());
            _editor.EnableBracketedPaste();
        }
    }

    private sealed class Conversation(TerminalSideQuestions questions) : IDisposable
    {
        public TerminalSideQuestions Questions { get; } = questions;
        public SessionInfo? Session;
        public string? Workspace;
        public bool SelectedWorkspace;
        public HeldInput? ReferenceDraft;
        public HeldInput? Held;
        public QueuePermit? Permit;
        public string[]? SeenQueue;
        public IReadOnlyList<RoutineSuggestion>? DisplayedSuggestions;
        public Dictionary<string, string> BusyDrafts { get; } = new(StringComparer.Ordinal);
        public string? SendingBusyDraft;
        public bool QueueHeld;
        public MixtureDraft? Mixture;
        public RewindEdit? Rewind;
        public string? Model;
        public bool SessionModel;
        public ReasoningSelection? Reasoning;
        public List<ChatAttachment> Files { get; } = [];
        public Dictionary<string, StagedInput> Parked { get; } = new(StringComparer.Ordinal);
        public string? Skill;
        public BrowserConnection? Browser;
        public FastSelection? Fast;
        public LiveReplyShare? Live;
        public SessionInfo? WhenArmed;
        public bool WatchWorkers;
        public bool First = true;
        public string Personality = "none";
        private readonly Dictionary<string, string> _styles = [];

        public void Dispose()
        {
            DisconnectReader();
            StopLive();
        }

        public void DisconnectReader()
        {
            Browser?.Dispose();
            Browser = null;
        }

        public void StopLive()
        {
            Live?.Dispose();
            Live = null;
            WhenArmed = null;
        }

        public void SwitchTo(SessionInfo? session, bool inheritStyle)
        {
            DisconnectReader();
            Fast = null;
            Reasoning = null;
            if (SessionModel) Model = null;
            SessionModel = false;
            StopLive();
            Questions.Cancel();
            Questions.Jobs.Detach();
            ReferenceDraft = null;
            Held = null;
            Permit = null;
            SeenQueue = null;
            DisplayedSuggestions = null;
            QueueHeld = false;
            WatchWorkers = false;
            Rewind = null;
            if (Session != null)
                _styles[Session.Id] = Personality;
            if (!inheritStyle)
                Personality = session == null ? "none" : _styles.GetValueOrDefault(session.Id, "none");
            Session = session;
            First = true;
            if (session != null)
                Workspace = session.Workspace;
        }
    }

    private string? ChatWorkspace()
    {
        if (_args.Get("project") is { } project)
            return ProjectWorkspace(FindProject(project), _args.Get("folder"), _args.Get("label"));
        if (_args.Get("workspace") is { } path)
            return Workspace(path);
        if (_host.Settings.Access == AccessMode.Chat)
            return null;
        return Workspace(_host.Settings.Workspace ?? Environment.CurrentDirectory);
    }

    private bool Interactive => _args.Has("interactive") || terminal && !_args.Quiet &&
        !_args.Has("oneshot") && !_args.Has("query-file") && _args.Command != "ask";

    private async Task<string?> InitialQueryAsync(int offset, CancellationToken token)
    {
        if (_args.Get("format") is not (null or "text" or "json" or "stream-json"))
            throw new ArgumentException("Choose text, json or stream-json.");
        if (Interactive && (_args.Quiet || _args.Get("query-file") == "-"))
            throw new ArgumentException("Interactive chat needs text output and an available input stream.");
        if (_args.At(offset) != null && (_args.Has("query") || _args.Has("query-file")))
            throw new ArgumentException("Supply only one question.");
        if (_args.Get("query-file") is { } path)
            return await ReadTextAsync(path, token);
        if (_args.Get("query") is { } query)
            return query;
        if (_args.At(offset) != null)
            return _args.Join(offset);
        if (!terminal && !Interactive)
            return await input.ReadToEndAsync(token);
        return null;
    }

    private async Task<List<ChatAttachment>> ReadFilesAsync(CancellationToken token)
    {
        var files = new List<ChatAttachment>();
        foreach (var path in _args.All("attach"))
        {
            if (files.Count >= Attachments.Limit)
                throw new ArgumentException($"Attach at most {Attachments.Limit} files.");
            files.Add(await ReadChatAttachmentAsync(path, token));
        }
        return files;
    }

    private static async Task<ChatAttachment> ReadChatAttachmentAsync(string path, CancellationToken token)
    {
        var file = await Attachments.ReadAsync(path, token);
        LiveReplyShare.RejectInvitation("", [file]);
        return file;
    }

    private async Task<string?> PromptAsync(CancellationToken token, Conversation? chat = null,
        TerminalSideQuestions? gateway = null)
    {
        var edit = chat?.Rewind;
        string? speed = chat?.Fast is { } fast && edit == null ? FastCommand.Word(fast.Mode) : null;
        if (chat?.Reasoning is { } reasoning && edit == null) speed = "reasoning " + reasoning.Effort;
        if (chat?.Browser != null) speed = "reader";
        if (chat != null && _toolProgress.Focus && edit == null)
            speed = speed == null ? "focus" : speed + " · focus";
        if (chat != null && CanReviewLocalInput && chat.Live == null && edit == null)
        {
            if (_editor != null && chat.Browser == null && chat.Reasoning == null && _host.BusyInput.Current is not BusyInputMode.Default and var mode)
                speed = (speed == null ? "" : speed + " · ") + "busy " + mode.ToString().ToLowerInvariant();
            if (chat.Session != null && chat.BusyDrafts.ContainsKey(chat.Session.Id))
                diagnostics.WriteLine(BusyDraftHint);
        }
        if (edit != null) DiscardTerminalInput(token);
        if (_editor != null)
        {
            if (chat != null)
                PrepareBar(chat.Session?.Id, chat.Model ?? chat.Session?.Model ?? _host.Settings.Model,
                    _host.Settings.ContextWindow, chat.QueueHeld, chat.Files.Count);
            ReferenceCompletion? complete = CanReviewLocalInput && chat is { SelectedWorkspace: true, Workspace: not null }
                ? (text, cursor, ct) => _host.SuggestWorkspaceReferencesAsync(chat.Session?.Id, text, cursor, chat.Workspace, ct)
                : null;
            if (edit != null) return await _editor.ReadAsync(token, "edit", edit.Text, complete);
            return await _editor.ReadAsync(token, suggest: complete, rewind: CanReviewLocalInput && chat?.Session != null,
                history: chat?.Live == null && chat?.Browser == null, speed: speed);
        }
        if (edit != null) ShowPlainEdit(edit);
        if (speed != null) diagnostics.Write($"[{speed}] ");
        diagnostics.Write(edit == null ? "you › " : "edit › ");
        diagnostics.Flush();
        var notices = chat?.Questions ?? gateway;
        var lineRead = ReadLineAsync(token, prompt: true);
        while (edit == null && notices?.Ready is { } ready && await Task.WhenAny(ready, lineRead) == ready)
        {
            token.ThrowIfCancellationRequested();
            notices.PublishReady();
            if (!lineRead.IsCompleted)
            {
                    if (speed != null) diagnostics.Write($"[{speed}] ");
                    diagnostics.Write("you › ");
                diagnostics.Flush();
            }
        }
        string? text = await lineRead;
        while (text?.EndsWith('\\') == true)
        {
            diagnostics.Write("  … › ");
            diagnostics.Flush();
            if (await ReadLineAsync(token, prompt: true) is not { } line)
                break;
            text = text[..^1] + "\n" + line;
        }
        return text;
    }

    private async Task<int> ChatAsync(CancellationToken token)
    {
        string? question = await InitialQueryAsync(1, token);
        GuardWriteControl(question);
        using var questions = new TerminalSideQuestions(diagnostics, token);
        UseEditor(questions: questions);
        if (_editor != null && PrivateWriteTerminal && _args.Resume == null && question == null &&
            _args.Keys.All(key => key is "home" or "profile" or "interactive"))
        {
            var (run, ask) = _host.Retention.StartPrivateClient(token);
            if (run.Ran) diagnostics.WriteLine(Clean(run.Summary));
            if (ask) diagnostics.WriteLine("Low disk space. Use /autoprune to review the 90-day chat retention option.");
        }
        using var chat = new Conversation(questions) { Model = _args.Get("model") };
        chat.SelectedWorkspace = _args.Has("workspace") || _args.Has("project") || _host.Settings.Workspace != null;
        chat.Files.AddRange(await ReadFilesAsync(token));
        if (!Interactive && (_args.Has("name") || _args.Has("create-if-missing")) &&
            string.IsNullOrWhiteSpace(question) && chat.Files.Count == 0 && !_args.Has("skills"))
            throw new ArgumentException("Supply a prompt or create an empty chat with sessions new --name TITLE.");
        if (_args.Resume is { } selector)
        {
            chat.Session = StartPrivateChat(selector, chat.Model, token);
            chat.SelectedWorkspace = true;
            if (_args.Has("project") &&
                (chat.Session.Workspace == null || !SamePath(AbsoluteFolder(chat.Session.Workspace), ChatWorkspace()!)))
                throw new ArgumentException("This chat is bound to another folder. Select its original member or start a new chat.");
            if (_args.Get("workspace") is { } selected && chat.Session.Workspace != Workspace(selected))
                throw new ArgumentException("This chat is bound to another workspace. Start a new conversation in the selected folder.");
        }
        chat.Workspace = chat.Session != null ? chat.Session.Workspace : ChatWorkspace();
        var skills = _args.All("skills").SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries)).Distinct(StringComparer.OrdinalIgnoreCase);
        chat.Skill = await LoadSkillsAsync(skills, false, token);
        if (_args.Get("name") is { } name)
            chat.Session = PrivateWriteTerminal
                ? _host.Sessions.NewInteractive(name, chat.Workspace, chat.Model)
                : _host.Sessions.New(name, chat.Workspace, chat.Model);
        if (Interactive)
        {
            diagnostics.WriteLine(Clean($"Hermes • {_host.Profile.Name} • {chat.Model ?? chat.Session?.Model ?? _host.Settings.Model}   /help for commands"));
            if (CanReviewLocalInput && _host.Pause.IsPaused) diagnostics.WriteLine(Clean(PauseText(_host.Pause.Read())));
            if (chat.Session != null)
            {
                diagnostics.WriteLine("Session " + chat.Session.Id);
                History(chat.Session);
            }
        }

        do
        {
            bool typed = false;
            if (question == null && Interactive)
            {
                question = await PromptAsync(token, chat);
                if (question == null)
                    break;
                typed = true;
            }
            token.ThrowIfCancellationRequested();
            try
            {
                if (HasLiveInvitation(question)) throw new ArgumentException(InvitationRefusal);
                if (chat.Live != null && question != null && SplitCommand(question).Command == "/busy")
                    throw new InvalidOperationException(BusyInputSettings.PrivateOnly);
                if ((chat.Live != null || chat.Rewind != null) && ImageCommand.Matches(question))
                    throw new InvalidOperationException(ImageCommand.Hint);
                if ((chat.Live != null || chat.Rewind != null) && ToolControlCommand.Matches(question))
                    throw new InvalidOperationException(ToolControlCommand.Hint);
                if ((chat.Live != null || chat.Rewind != null) && FileRecoveryCommand.Matches(question))
                    throw new InvalidOperationException(FileRecoveryCommand.Hint);
                if (question != null && IsGoalInput(question) &&
                    (chat.Live != null || chat.Rewind != null || !GoalCommand.IsContractControl(question)))
                    throw new InvalidOperationException(GoalContractRefusal);
                if (chat.Live != null && (chat.Rewind != null || question?.TrimStart().StartsWith('/') == true &&
                    SplitCommand(question).Command != "/live"))
                {
                    chat.StopLive();
                    diagnostics.WriteLine("Live sharing stopped before this command.");
                }
                if (typed && chat.Rewind != null)
                {
                    if (string.IsNullOrWhiteSpace(question))
                    {
                        chat.Rewind = null;
                        diagnostics.WriteLine("Edit cancelled. No message sent.");
                        continue;
                    }
                    // A stored prompt can start with a command. An editor submission is always message text.
                    if (chat.Rewind.Mixture || _editor != null || !question.StartsWith('/'))
                    {
                        await SubmitEditAsync(chat, question, token);
                        continue;
                    }
                    chat.Rewind = null;
                }
                bool controls = typed && _editor?.LiteralInput != true;
                if (!controls) GuardWriteControl(question);
                if (chat.Browser != null && controls && question?.TrimStart().StartsWith('/') == true)
                    CheckReaderControl(question);
                if (chat.Mixture != null && (!controls || !AllowedWhileMixtureHeld(question!)))
                    throw new InvalidOperationException(MixtureDraftHint);
                if (controls && BusyDraftCommand(chat, question!))
                {
                    await ReviewBusyDraftAsync(chat, question!, token);
                    continue;
                }
                if (controls && question == "/draft" && chat.Held is { } held)
                {
                    await SubmitHeldAsync(chat, held, token);
                    continue;
                }
                if (controls && question == "/draft")
                {
                    if (chat.ReferenceDraft == null && chat.Session != null && chat.Parked.ContainsKey(chat.Session.Id))
                    {
                        RestoreStage(chat, discard: false);
                        continue;
                    }
                    var draft = chat.ReferenceDraft ?? throw new InvalidOperationException("There is no unsent workspace draft.");
                    chat.ReferenceDraft = null;
                    await SubmitConversationAsync(chat, draft.Question, token, typedLine: draft.TypedLine, shortcut: draft.Shortcut);
                    continue;
                }
                if (controls && QueueCommand.IsCommand(question))
                {
                    await PrivateQueueAsync(chat, QueueCommand.Parse(question!), token);
                    continue;
                }
                if (typed && (chat.ReferenceDraft != null || chat.Held != null) && string.IsNullOrWhiteSpace(question))
                    continue;
                if (controls && (question!.StartsWith('/') || TerminalEditor.IsPrivateCommand(question) ||
                    WriteControlReason(question) == BundleRefusal))
                {
                    if (!await SlashAsync(chat, question, token))
                        break;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(question) && chat.Files.Count == 0 && string.IsNullOrEmpty(chat.Skill))
                {
                    if (!Interactive)
                        throw new ArgumentException("Enter a question with -z, attach a file or pipe a prompt on stdin.");
                    continue;
                }
                int code = chat.Live != null
                    ? await SubmitSharedTurnAsync(chat, question!, token)
                    : await SubmitConversationAsync(chat, question, token, typedLine: typed ? question : null,
                        fast: DirectFastMode(chat, question, typed), browser: DirectBrowser(chat, question, typed),
                        reasoning: DirectReasoning(chat, question, typed));
                if (!Interactive)
                    return code;
            }
            catch (Exception ex) when (Interactive && !token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                diagnostics.WriteLine(SafeError(ex));
            }
            finally
            {
                question = null;
                if (chat.Browser is { } reader && (reader.Closed || reader.SessionId != chat.Session?.Id))
                {
                    chat.DisconnectReader();
                    diagnostics.WriteLine(BrowserCommand.Disconnected);
                }
                if (chat.Reasoning is { } reasoning && reasoning.SessionId != chat.Session?.Id)
                {
                    chat.Reasoning = null;
                    diagnostics.WriteLine("Reasoning choice cleared. Use /reasoning to review it for this chat.");
                }
                if (chat.Fast is { } choice && choice.SessionId != chat.Session?.Id)
                {
                    chat.Fast = null;
                    diagnostics.WriteLine("Speed choice cleared. Use /fast in the new chat to review it again.");
                }
            }
        }
        while (Interactive && !token.IsCancellationRequested);
        return token.IsCancellationRequested ? 130 : 0;
    }

    private async Task<bool> SlashAsync(Conversation chat, string command, CancellationToken token)
    {
        var (action, argument) = SplitCommand(command);
        SessionInfo Current() => chat.Session == null
            ? throw new InvalidOperationException("Send a message or resume a chat first.")
            : _host.Store.Get(chat.Session.Id) ?? throw new InvalidOperationException("The selected conversation is unavailable.");

        if (IsSessionCommand(action) && (!CanReviewLocalInput || !LocalTerminal || _editor?.RestoredSteering == true))
            throw new InvalidOperationException("Select private chats in an interactive terminal.");
        if (TerminalNavigation(TerminalSurface.Private, action, argument)) return true;
        if (WriteCommand.Parse(action, argument) is { } write)
        {
            await ReviewWritesAsync(write, token);
            return true;
        }
        if (IsTemplateCommand(action))
        {
            await TemplateCommandAsync(chat, action, argument, token);
            return true;
        }

        switch (action)
        {
            case "/verbose":
                ChangeProgress(command, argument);
                break;
            case "/focus":
                diagnostics.WriteLine("Use /verbose focus [on|off|status] instead of /focus.");
                break;
            case "/billing":
                await BillingCommandAsync(command, argument, token);
                break;
            case "/browser":
                await BrowserAsync(chat, command, argument, token);
                break;
            case "/fast":
                await FastCommandAsync(chat, command, argument, token);
                break;
            case "/live":
                await LiveCommandAsync(chat, command, argument, token);
                break;
            case "/discard":
                throw new InvalidOperationException(DiscardRefusal);
            case "/quit" or "/exit":
                return false;
            case "/help" or "/?":
                output.WriteLine(SlashHelp);
                output.WriteLine(TerminalCatalog.Help);
                output.WriteLine("Use /help skills to list private skill shortcuts.");
                break;
            case "/pause":
                PauseSlash(argument);
                break;
            case "/agents" or "/tasks":
                NativeWorkerCommand(chat, WorkerCommand.Parse(argument));
                break;
            case "/bg" or "/background" or "/review":
                await PrivateJobAsync(chat, action, argument, token);
                break;
            case "/btw":
                await SideQuestionAsync(chat.Questions, chat.Session?.Id, argument, model: chat.Model);
                break;
            case "/prompt" or "/compose":
                await ComposePromptAsync(chat, action, argument, token);
                break;
            case "/new" or "/clear" or "/reset":
                var previous = PrepareDeparture(chat);
                var nextModel = chat.SessionModel ? _host.Settings.Model : chat.Model ?? chat.Session?.Model;
                var fresh = PrivateWriteTerminal
                    ? _host.Sessions.NewInteractive(argument.Length == 0 ? null : argument, chat.Workspace, nextModel)
                    : _host.Sessions.New(argument.Length == 0 ? null : argument, chat.Workspace, nextModel);
                if (action == "/clear" && _editor != null)
                    diagnostics.Write("\u001b[2J\u001b[H");
                SelectChat(chat, fresh, previous);
                diagnostics.WriteLine("New session " + fresh.Id);
                chat.First = false;
                break;
            case "/draft" when argument == "discard":
                if (chat.ReferenceDraft != null || chat.Held != null)
                {
                    chat.ReferenceDraft = null;
                    chat.Held = null;
                    diagnostics.WriteLine("Discarded the unsent draft.");
                }
                else RestoreStage(chat, discard: true);
                break;
            case "/retry":
                if (argument.Length != 0)
                    throw new ArgumentException("Use /retry without arguments to repeat the last prompt in a branch.");
                await RetryAsync(chat, Current(), token);
                break;
            case "/personality":
                Personality(chat, argument);
                break;
            case "/sessions" or "/list":
                ShowSessions(_host.Store.List(limit: 30));
                break;
            case "/resume" or "/continue":
                await ResumeChatAsync(chat, action, argument, token);
                break;
            case "/recall":
                Recall(argument, token, chat);
                break;
            case "/search":
                Search(argument);
                break;
            case "/checkpoints":
                var checkpoints = _host.Checkpoints(Current().Id);
                if (checkpoints.Count == 0)
                    output.WriteLine("No checkpoints in this process.");
                foreach (var item in checkpoints)
                    output.WriteLine(Clean($"{item.Id}  {item.CreatedAt.LocalDateTime:HH:mm}  {item.Description}  {string.Join(", ", item.Paths)}"));
                break;
            case "/undo" or "/rewind":
                await RewindAsync(chat, Current(), RewindCommand.Parse(action, argument), token);
                break;
            case "/diff":
                await WorkspaceDiffAsync(chat.Session?.Id, chat.Workspace, argument, token);
                break;
            case "/file-history" or "/checkpoint-diff" or "/save-version":
                await FileHistoryAsync(Current().Id, action, argument, token);
                break;
            case "/retain-version" or "/retained" or "/compare-retained" or "/save-retained" or "/forget-retained":
                await TerminalFileRecoveryAsync(chat, command, token);
                break;
            case "/rollback":
                var snapshot = _host.Checkpoints(Current().Id).FirstOrDefault(c => argument.Length == 0 || c.Id == argument)
                    ?? throw new InvalidOperationException("No matching checkpoint in this process.");
                var result = await _host.RestoreAsync(Current().Id, snapshot.Id, ApproveAsync, token);
                output.WriteLine(Clean(result.Content));
                break;
            case "/learn":
                if (!CanAsk)
                    throw new InvalidOperationException("Learning requires interactive approval.");
                var review = await _host.LearnAsync(Current().Id, new(Approve: ApproveAsync), argument, token);
                output.WriteLine(Clean(review.Message));
                break;
            case "/history":
                History(Current());
                break;
            case "/plan" or "/init":
                await ProjectCommandAsync(chat, action, argument, token);
                break;
            case "/activity":
                if (argument.Length > 0) throw new ArgumentException("Use /activity to view the current task list.");
                ShowPlan(Current().Id);
                break;
            case "/goal": case "/subgoal":
                if (!await GoalAsync(chat, action, argument, token)) return false;
                break;
            case "/loop":
                await LoopAsync(chat, argument, token);
                break;
            case "/rename" or "/title":
                TitleChat(chat, argument);
                break;
            case "/pin" or "/unpin":
                _host.Store.Pin(Current().Id, action == "/pin");
                break;
            case "/branch" or "/fork":
                var source = _host.Sessions.Capture(Current().Id);
                if (source.MessageCount == 0) throw new InvalidOperationException("Send a message before branching this chat.");
                var pending = PrepareDeparture(chat);
                var branch = _host.Sessions.Branch(source, SessionSelector.BranchTitle(argument));
                SelectChat(chat, branch, pending, inheritStyle: true);
                diagnostics.WriteLine("Branch created   " + branch.Id);
                break;
            case "/compact" or "/compress":
                await CompactAsync(Current().Id, argument, token);
                break;
            case "/context" or "/ctx":
                if (!PrivateWriteTerminal || chat.Session?.ApiManaged == true)
                    throw new InvalidOperationException("Inspect context in a private local chat.");
                ShowContext(chat.Session?.Id, ExpandedContext(argument), token, chat.Workspace);
                break;
            case "/insights":
                InsightsCommand(Arguments.Parse(["insights", .. argument.Split((char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries)]), token, chat: true);
                break;
            case "/usage" or "/status":
                if (!PrivateWriteTerminal || chat.Session?.ApiManaged == true)
                    throw new InvalidOperationException("Inspect session usage in a private local chat.");
                if (argument.Length != 0) throw new ArgumentException(ReportArgumentsRefusal);
                ShowSessionReport(chat.Session?.Id, chat.Workspace, chat.Model, action == "/status", token);
                break;
            case "/export":
                await ExportAsync(Current().Id, argument.Length == 0 ? null : argument, token);
                break;
            case "/save":
                await SaveTranscriptAsync(chat, argument, token);
                break;
            case "/projects":
            case "/project" when argument.Length == 0:
                ShowProjects();
                break;
            case "/project":
                var parts = argument.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var project = ProjectWorkspace(FindProject(parts[0]), parts.ElementAtOrDefault(1), null);
                SelectChat(chat, null, PrepareDeparture(chat));
                chat.Workspace = project;
                chat.SelectedWorkspace = true;
                output.WriteLine(Clean(chat.Workspace));
                break;
            case "/workspace" or "/cd":
                if (argument.Length != 0)
                {
                    var folder = Workspace(argument);
                    SelectChat(chat, null, PrepareDeparture(chat));
                    chat.Workspace = folder;
                    chat.SelectedWorkspace = true;
                }
                output.WriteLine(Clean(chat.Workspace ?? "(none)"));
                break;
            case "/model" or "/reasoning":
                await SessionModelAsync(chat, command, action, argument, token);
                break;
            case "/models":
                await ModelsAsync(token);
                break;
            case "/config" or "/settings":
                ShowSettings();
                break;
            case "/skills":
                ShowSkills();
                if (argument.Length == 0) WriteHint("skills");
                break;
            case "/bundles":
                ChatBundles(chat, argument);
                break;
            case "/plugins":
                ChatPlugins(chat, argument, token);
                break;
            case "/curator":
                await CuratorAsync(token, chat, argument);
                break;
            case "/autoprune":
                await AutopruneAsync(token, chat, argument);
                break;
            case "/platform" or "/gateway":
                diagnostics.WriteLine("Use /platforms instead.");
                break;
            case "/platforms":
                await PlatformsAsync(token, chat, argument);
                break;
            case "/busy":
                BusyCommand(chat, argument);
                break;
            case "/sethome" or "/set-home" or "/handoff" or "/topic":
                await TerminalTransferAsync(chat, action, argument, token);
                break;
            case "/moa":
                await MixtureSlashAsync(chat, argument, token);
                break;
            case "/worktree":
                await WorktreeAsync(token, chat, argument);
                break;
            case "/skill":
                if (argument.Length == 0)
                {
                    ShowSkills();
                    break;
                }
                chat.Skill = await LoadSkillsAsync([argument], false, token);
                diagnostics.WriteLine("Skill loaded for the next turn.");
                break;
            case "/tools" or "/toolsets" or "/mcp" or "/reload" or "/reload-mcp" or "/reload-skills":
                if (!await TerminalToolControlsAsync(chat, command, token)) return false;
                break;
            case "/memory":
                ShowMemory(argument.Length == 0 ? "memory" : argument);
                if (argument.Length == 0) WriteHint("memory");
                break;
            case "/journey":
                if (argument is not ("" or "--include-memory"))
                    throw new ArgumentException("Use /journey [--include-memory].");
                await JourneyAsync(token, argument.Length != 0);
                break;
            case "/inbox":
                ShowInbox(argument.Length == 0 ? null : argument);
                break;
            case "/cron" or "/routines":
                ShowRoutines();
                break;
            case "/image":
                await StageImageAsync(chat, command, token);
                break;
            case "/copy" or "/paste":
                await ClipboardCommandAsync(chat, command, action, argument, token);
                break;
            case "/attach":
                if (chat.Files.Count == Attachments.Limit)
                    throw new ArgumentException("Attachment limit reached.");
                chat.Files.Add(await ReadChatAttachmentAsync(argument, token));
                diagnostics.WriteLine($"{chat.Files.Count} files attached.");
                break;
            case "/detach":
                chat.Files.Clear();
                break;
            default:
                if (IsBundleControl(action))
                {
                    await InvokeBundleAsync(chat, action, argument, token);
                    break;
                }
                await InvokeSkillsAsync(chat, action, argument, command, token);
                break;
        }
        return true;
    }

    private const string SlashHelp = """
        Conversation
        /new [TITLE]   /reset [TITLE]   /clear   /resume [ID | TITLE | N]   /sessions   /search QUERY   /history
        /resume all   /resume full   /resume search TEXT   /continue [ID | TITLE]
        /save <json|md|html> ["filename"] [redact]   Review a private transcript export.
        /pause [REASON]   /pause status   /pause off   Hold or resume new work for this profile.

        Tasks and side questions
        /agents [watch|status]   /tasks   /agents tail ID   /agents steer ID TEXT   /agents stop ID
        During a native turn, Ctrl+T toggles live worker updates.
        /btw QUESTION   /btw --cancel   Ask separately without changing the conversation.
        /live share   /live watch   /live status   /live stop   Preview one reply in another local window.
        /fast [status|normal|fast|auto|cold|ultrafast]   Review speed and possible extra cost for this chat.
        /billing   /billing plan   Read the balance or plan for this Nous sign-in.
        /browser [connect|status|disconnect]   Remember approved public pages across direct text turns.
        /verbose [off|new|all|verbose]   /verbose focus [on|off|status]   Adjust tool progress.
        /bg TEXT   /background TEXT   /review [FOCUS]   Run a separately approved background task.
        /bg --list   /bg --show ID   /bg --stop ID   /bg -- TEXT

        Prompts and context
        /prompt [TEXT] or /compose [TEXT]   Review a message in an external editor.
        /recall [QUERY]   /recall @session:PROFILE/ID [#MESSAGE]
        /retry repeats the last prompt in a new branch.   /personality [NAME] changes the reply style.
        /undo [N] branches N turns back.   /rewind [N | fork N] selects a prompt from the start.
        /title [NAME]   /rename NAME   /pin   /unpin   /branch [--here] [NAME]   /fork [NAME]   /usage
        /plan [TASK] previews a project plan.   /activity shows the task list.
        /init [NOTES] reviews project files and proposes an AGENTS.md update.
        /goal [OBJECTIVE]   /goal help   /subgoal add TEXT
        /loop [INTERVAL] TASK [--times N] [--until CONDITION]   /loop help
        /compact [--preview] [here N | --keep N | FOCUS]   /compress
        /context [all]   /ctx   /insights [N | --days N] [--source native]

        Profile, tools and automation
        /projects   /project ID [DIR]    /workspace [DIR]
        /export [FILE]   /model [ID|pick|reset] [--session] [--reasoning LEVEL]   /models   /status
        /reasoning [LEVEL|status|reset] [--session]   Review effort for direct messages in this chat.
        /settings   /skills   /skill NAME   /tools   /memory [user]   /cron
        /tools list   /tools enable|disable GROUP...   /toolsets   /mcp [list|status|manage]   /reload [mcp|skills]
        /bundles [show NAME|reload]   /BUNDLE-NAME [INSTRUCTIONS]   Review a group of skills
        /plugins    Inspect this profile's Python plugin settings without loading code
        /curator [status|run|dry-run|pause|resume|list-archived|recover]
        /curator pin|unpin|archive NAME   /curator restore ARCHIVE_ID
        /autoprune [status|on|off|later]   Review automatic deletion of eligible archived chats
        /moa [status]   /moa [--] TEXT   Review two or three advisors and an aggregator
        /moa --draft   /moa --discard   Review or discard a held mixture question
        /blueprint [NAME [key=value ...]]   /bp   /suggestions   /suggest
        Use /suggestions catalog, from-chat, accept NUMBER, dismiss NUMBER or clear.
        /memory or /skills followed by pending, approval [on|off|status], diff ID, approve ID or reject ID.
        Use approve all or reject all for individual reviews. Decline to stop the list.
        /journey [--include-memory]   /inbox [RUN_ID]

        Workspace and attachments
        /copy [NUMBER] copies a reply.   /paste stages a clipboard image in the current draft.
        /image PATH stages one workspace image. Quote paths containing spaces.
        /attach PATH   /detach   /checkpoints   /rollback [ID]   /learn [FOCUS]   /help   /quit
        /diff [working|staged|all|session] [--stat] [PATH]
        /worktree list   /worktree audit [ID]   /worktree new NAME   /worktree prune --dry-run
        /platforms [list|pause NAME|resume NAME]   Review messaging reconnect attempts
        /busy [status|queue|steer|interrupt|default]   Choose what Enter does during a reply
        /sethome [approve ID|revoke]   /handoff [telegram|status|cancel]   Review a private continuation note
        /file-history [PATH]   /checkpoint-diff [--before|--after] ID PATH   /save-version ID PATH --as NEW_PATH
        /retain-version CHECKPOINT PATH   /retained   /compare-retained ID   /save-retained ID --as NEW_PATH   /forget-retained ID

        Keyboard and queue
        Type a skill's name with a leading slash to run it now. Stack up to five before a question.
        Tab completes commands and local paths. Type @file:path:2-5 or @folder:src/ to review a selection.
        Esc twice opens the prompt picker on an empty line. Use ↑ and ↓ for history.
        /draft retries held input or restores parked files and skills. /draft discard drops the pending draft.
        Alt+Enter or a trailing backslash starts a new line.
        /queue or /q [list | add TEXT | edit N TEXT | rm N | move A B | clear | hold | drain]
        During a turn use /steer TEXT or /s TEXT or Ctrl+G to adjust it. /stop or Ctrl+C interrupts it.
        """;
}
