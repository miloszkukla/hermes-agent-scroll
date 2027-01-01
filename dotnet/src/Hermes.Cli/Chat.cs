using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private TerminalEditor? _editor;

    private void UseEditor(bool gateway = false, TerminalSideQuestions? questions = null)
    {
        if (Interactive && terminal && ReferenceEquals(input, Console.In) && ReferenceEquals(diagnostics, Console.Error)
            && TerminalEditor.Supported)
        {
            string[] commands = _args.Command == "local" ? LocalChatCommands :
                gateway ? ["/help", "/context", "/ctx", "/activity", "/plan", "/controls", "/agents", "/tasks", "/btw",
                    "/bg", "/background", "/review",
                    "/queue", "/q", "/steer", "/s", "/stop", "/quit", "/exit"] :
                SlashHelp.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Where(s => s.StartsWith('/')).Concat(SkillCommands().Keys).Distinct().ToArray();
            _editor = new TerminalEditor(diagnostics, commands) { Questions = questions };
        }
    }

    private sealed class Conversation(TerminalSideQuestions questions)
    {
        public TerminalSideQuestions Questions { get; } = questions;
        public SessionInfo? Session;
        public string? Workspace;
        public bool SelectedWorkspace;
        public string? ReferenceDraft;
        public HeldInput? Held;
        public QueuePermit? Permit;
        public string[]? SeenQueue;
        public bool QueueHeld;
        public RewindEdit? Rewind;
        public string? Model;
        public List<ChatAttachment> Files { get; } = [];
        public string? Skill;
        public bool WatchWorkers;
        public bool First = true;
        public string Personality = "none";
        private readonly Dictionary<string, string> _styles = [];

        public void SwitchTo(SessionInfo? session, bool inheritStyle)
        {
            Questions.Cancel();
            Questions.Jobs.Detach();
            ReferenceDraft = null;
            Held = null;
            Permit = null;
            SeenQueue = null;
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
            files.Add(await Attachments.ReadAsync(path, token));
        }
        return files;
    }

    private async Task<string?> PromptAsync(CancellationToken token, Conversation? chat = null,
        TerminalSideQuestions? gateway = null)
    {
        var edit = chat?.Rewind;
        if (edit != null) DiscardTerminalInput(token);
        if (_editor != null)
        {
            ReferenceCompletion? complete = CanReviewLocalInput && chat is { SelectedWorkspace: true, Workspace: not null }
                ? (text, cursor, ct) => _host.SuggestWorkspaceReferencesAsync(chat.Session?.Id, text, cursor, chat.Workspace, ct)
                : null;
            if (edit != null) return await _editor.ReadAsync(token, "edit", edit.Text, complete);
            return await _editor.ReadAsync(token, suggest: complete, rewind: CanReviewLocalInput && chat?.Session != null);
        }
        if (edit != null) ShowPlainEdit(edit);
        diagnostics.Write(edit == null ? "you › " : "edit › ");
        diagnostics.Flush();
        var notices = chat?.Questions ?? gateway;
        var lineRead = ReadLineAsync(token);
        while (edit == null && notices?.Ready is { } ready && await Task.WhenAny(ready, lineRead) == ready)
        {
            token.ThrowIfCancellationRequested();
            notices.PublishReady();
            if (!lineRead.IsCompleted)
            {
                diagnostics.Write("you › ");
                diagnostics.Flush();
            }
        }
        string? text = await lineRead;
        while (text?.EndsWith('\\') == true)
        {
            diagnostics.Write("  … › ");
            diagnostics.Flush();
            if (await ReadLineAsync(token) is not { } line)
                break;
            text = text[..^1] + "\n" + line;
        }
        return text;
    }

    private async Task<int> ChatAsync(CancellationToken token)
    {
        string? question = await InitialQueryAsync(1, token);
        using var questions = new TerminalSideQuestions(diagnostics, token);
        UseEditor(questions: questions);
        var chat = new Conversation(questions) { Model = _args.Get("model") };
        chat.SelectedWorkspace = _args.Has("workspace") || _args.Has("project") || _host.Settings.Workspace != null;
        chat.Files.AddRange(await ReadFilesAsync(token));
        if (_args.Resume is { } selector)
        {
            try
            {
                chat.Session = RequirePrivate(Resolve(selector));
                chat.SelectedWorkspace = true;
            }
            catch (KeyNotFoundException) when (_args.Has("create-if-missing"))
            {
                chat.Session = _host.CreateChat(selector == "latest" ? null : selector, ChatWorkspace());
            }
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
        if (Interactive)
        {
            diagnostics.WriteLine(Clean($"Hermes • {_host.Profile.Name} • {chat.Model ?? chat.Session?.Model ?? _host.Settings.Model}   /help for commands"));
            if (CanReviewLocalInput && _host.Pause.IsPaused) diagnostics.WriteLine(Clean(PauseText(_host.Pause.Read())));
            if (chat.Session != null)
                History(chat.Session);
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
                if (typed && chat.Rewind != null)
                {
                    if (string.IsNullOrWhiteSpace(question))
                    {
                        chat.Rewind = null;
                        diagnostics.WriteLine("Edit cancelled. No message sent.");
                        continue;
                    }
                    // A stored prompt can start with a command. An editor submission is always message text.
                    if (_editor != null || !question.StartsWith('/'))
                    {
                        await SubmitEditAsync(chat, question, token);
                        continue;
                    }
                    chat.Rewind = null;
                }
                if (typed && question == "/draft" && chat.Held is { } held)
                {
                    await SubmitHeldAsync(chat, held, token);
                    continue;
                }
                if (typed && question == "/draft")
                {
                    question = chat.ReferenceDraft ?? throw new InvalidOperationException("There is no unsent workspace draft.");
                    chat.ReferenceDraft = null;
                }
                if (typed && QueueCommand.IsCommand(question))
                {
                    await PrivateQueueAsync(chat, QueueCommand.Parse(question!), token);
                    continue;
                }
                if (typed && (chat.ReferenceDraft != null || chat.Held != null) && string.IsNullOrWhiteSpace(question))
                    continue;
                if (typed && (question!.StartsWith('/') || TerminalEditor.IsPrivateCommand(question)))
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
                int code = await SubmitConversationAsync(chat, question, token, typedLine: typed ? question : null);
                if (!Interactive)
                    return code;
            }
            catch (Exception ex) when (Interactive && !token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                diagnostics.WriteLine(SafeError(ex));
            }
            finally { question = null; }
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

        void Select(SessionInfo? session, bool inheritStyle = false)
        {
            chat.SwitchTo(session, inheritStyle);
            chat.Skill = null;
            chat.Files.Clear();
            if (session != null)
                History(session);
        }

        switch (action)
        {
            case "/quit" or "/exit":
                return false;
            case "/help" or "/?":
                output.WriteLine(SlashHelp);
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
            case "/new" or "/clear" or "/reset":
                if (action == "/clear" && _editor != null)
                    diagnostics.Write("\u001b[2J\u001b[H");
                var fresh = _host.CreateChat(argument.Length == 0 ? null : argument, chat.Workspace, chat.Model ?? chat.Session?.Model);
                Select(fresh);
                diagnostics.WriteLine("New session " + fresh.Id);
                chat.First = false;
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
                Select(RequirePrivate(Resolve(argument.Length == 0 ? "latest" : argument)));
                chat.SelectedWorkspace = true;
                chat.Model = _args.Get("model");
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
                await GoalAsync(chat, action, argument, token);
                break;
            case "/loop":
                await LoopAsync(chat, argument, token);
                break;
            case "/rename" or "/title":
                ArgumentException.ThrowIfNullOrWhiteSpace(argument);
                _host.Store.Rename(Current().Id, argument);
                break;
            case "/pin" or "/unpin":
                _host.Store.Pin(Current().Id, action == "/pin");
                break;
            case "/branch" or "/fork":
                Select(_host.Store.Branch(Current().Id), inheritStyle: true);
                break;
            case "/compact" or "/compress":
                await CompactAsync(Current().Id, argument, token);
                break;
            case "/context" or "/ctx":
                ShowContext(chat.Session?.Id, ExpandedContext(argument), token, chat.Workspace);
                break;
            case "/insights":
                InsightsCommand(Arguments.Parse(["insights", .. argument.Split((char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries)]), token, chat: true);
                break;
            case "/usage":
                var session = Current();
                output.WriteLine($"Session {session.Id} • {session.MessageCount} messages • {session.InputTokens} in • {session.OutputTokens} out");
                break;
            case "/export":
                await ExportAsync(Current().Id, argument.Length == 0 ? null : argument, token);
                break;
            case "/projects":
            case "/project" when argument.Length == 0:
                ShowProjects();
                break;
            case "/project":
                var parts = argument.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                chat.Workspace = ProjectWorkspace(FindProject(parts[0]), parts.ElementAtOrDefault(1), null);
                chat.SelectedWorkspace = true;
                Select(null);
                output.WriteLine(Clean(chat.Workspace));
                break;
            case "/workspace" or "/cd":
                if (argument.Length != 0)
                {
                    chat.Workspace = Workspace(argument);
                    chat.SelectedWorkspace = true;
                    Select(null);
                }
                output.WriteLine(Clean(chat.Workspace ?? "(none)"));
                break;
            case "/model":
                if (argument.Equals("pick", StringComparison.OrdinalIgnoreCase))
                    argument = await PickModelAsync(_host.Settings, chat.Model ?? chat.Session?.Model ?? _host.Settings.Model, token) ?? "";
                if (argument.Length != 0)
                {
                    if (chat.Session != null)
                    {
                        var choice = _host.ReviewProvider(chat.Session.Id);
                        if (choice.NeedsConfirmation && !await ConfirmOnceAsync(ProviderWarning(choice, argument), token))
                            break;
                        chat.Session = _host.ChooseChatModel(choice, argument, confirmProvider: choice.NeedsConfirmation);
                    }
                    chat.Questions.Cancel();
                    chat.Model = argument;
                    chat.ReferenceDraft = null;
                    chat.Held = null;
                }
                output.WriteLine(Clean(chat.Model ?? chat.Session?.Model ?? _host.Settings.Model));
                break;
            case "/models":
                await ModelsAsync(token);
                break;
            case "/status":
                Status(false);
                break;
            case "/config" or "/settings":
                ShowSettings();
                break;
            case "/skills":
                ShowSkills();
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
            case "/tools":
                PrintTools(await _host.DescribeToolsAsync(chat.Workspace, token));
                break;
            case "/memory":
                ShowMemory(argument.Length == 0 ? "memory" : argument);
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
            case "/attach":
                if (chat.Files.Count == Attachments.Limit)
                    throw new ArgumentException("Attachment limit reached.");
                chat.Files.Add(await Attachments.ReadAsync(argument, token));
                diagnostics.WriteLine($"{chat.Files.Count} files attached.");
                break;
            case "/detach":
                chat.Files.Clear();
                break;
            default:
                await InvokeSkillsAsync(chat, action, argument, command, token);
                break;
        }
        return true;
    }

    private const string SlashHelp = """
        /new [TITLE]   /reset [TITLE]   /clear   /resume [ID]   /sessions   /search QUERY   /history
        /pause [REASON]   /pause status   /pause off   Hold or resume new work for this profile.
        /agents [watch|status]   /tasks   /agents tail ID   /agents steer ID TEXT   /agents stop ID
        During a native turn, Ctrl+T toggles live worker updates.
        /btw QUESTION   /btw --cancel   Ask separately without changing the conversation.
        /bg TEXT   /background TEXT   /review [FOCUS]   Run a separately approved background task.
        /bg --list   /bg --show ID   /bg --stop ID   /bg -- TEXT
        /recall [QUERY]   /recall @session:PROFILE/ID [#MESSAGE]
        /retry repeats the last prompt in a new branch.   /personality [NAME] changes the reply style.
        /undo [N] branches N turns back.   /rewind [N | fork N] selects a prompt from the start.
        /rename TITLE  /pin   /unpin  /branch   /usage
        /plan [TASK] previews a project plan.   /activity shows the task list.
        /init [NOTES] reviews project files and proposes an AGENTS.md update.
        /goal [OBJECTIVE]   /goal help   /subgoal add TEXT
        /loop [INTERVAL] TASK [--times N] [--until CONDITION]   /loop help
        /compact [--preview] [here N | --keep N | FOCUS]   /compress
        /context [all]   /ctx   /insights [N | --days N] [--source native]
        /projects   /project ID [DIR]    /workspace [DIR]
        /export [FILE]   /model [ID|pick]   /models   /status
        /settings   /skills   /skill NAME   /tools   /memory [user]   /cron
        /journey [--include-memory]   /inbox [RUN_ID]
        /attach PATH   /detach   /checkpoints   /rollback [ID]   /learn [FOCUS]   /help   /quit
        /diff [working|staged|all|session] [--stat] [PATH]
        /file-history [PATH]   /checkpoint-diff [--before|--after] ID PATH   /save-version ID PATH --as NEW_PATH
        Type a skill's name with a leading slash to run it now. Stack up to five before a question.
        Tab completes commands and local paths. Type @file:path:2-5 or @folder:src/ to review a selection.
        Esc twice opens the prompt picker on an empty line. Use ↑ and ↓ for history.
        /draft retries held input or reopens a declined reference in a plain terminal.
        Alt+Enter or a trailing backslash starts a new line.
        /queue or /q [list | add TEXT | edit N TEXT | rm N | move A B | clear | hold | drain]
        During a turn use /steer TEXT or /s TEXT or Ctrl+G to adjust it. /stop or Ctrl+C interrupts it.
        """;
}
