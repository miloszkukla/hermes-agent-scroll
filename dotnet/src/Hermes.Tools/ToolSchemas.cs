using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Core;

namespace Hermes.Tools;

internal static class ToolSchemas
{
    private static readonly JsonSerializerOptions SchemaOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static object Text(string description) => new { type = "string", description };
    private static object Flag => new { type = "boolean" };
    private static object Options(params string[] values) => new { type = "string", @enum = values };
    private static object Number(int min, int max, string description) =>
        new { type = "integer", minimum = min, maximum = max, description };
    private static object Items(object properties, params string[] required) =>
        new { type = "array", items = new { type = "object", properties, required, additionalProperties = false } };
    private static ToolDefinition Define(string name, string description, object properties, params string[] required) =>
        new(name, description, JsonSerializer.Serialize(new { type = "object", properties, required, additionalProperties = false }, SchemaOptions));

    internal static readonly ToolDefinition Read = Define("read_file",
        "Read a workspace text file with 1-based line numbers or list a folder. Extracts notebook, PDF, DOCX, XLSX, PPTX and OpenDocument text. Closed SQLite snapshots show table and column names, types and row counts. Continue with next_offset on truncated reads.",
        new
        {
            path = Text("Relative path within the selected workspace."),
            offset = Number(-2_000, int.MaxValue, "First line, default 1. Negative values select the last N lines."),
            limit = Number(1, 2000, "Maximum lines to return, default 2,000.")
        }, "path");

    internal static readonly ToolDefinition Write = Define("write_file",
        "Write a complete text file in the workspace with user approval. Read every page before replacing an existing file. Omit read_file line numbers. JSON and YAML must parse before saving. Creates parent folders.",
        new { path = Text("Workspace file path."), content = Text("Complete new text.") }, "path", "content");

    internal static readonly ToolDefinition Patch = Define("patch",
        "Replace exact text at path with old_string and new_string. Use unique context or set replace_all for exact matches. A single whole-line block can tolerate indentation or line-ending differences. Alternatively pass a complete V4A patch alone. Every change needs approval.",
        new
        {
            path = Text("Workspace file path."),
            old_string = Text("Existing text to match exactly."),
            new_string = Text("Replacement. An empty string deletes the matched text."),
            replace_all = Flag,
            patch = Text("V4A body with *** Begin Patch, *** Add File:, *** Update File:, *** Move File: a -> b or *** Delete File:, and *** End Patch. Use @@ hunks with space, - or + lines.")
        });

    internal static readonly ToolDefinition Search = Define("search_files",
        "Search workspace text by regular expression or find files and folders by glob. Broad searches skip hidden, ignored and generated paths. Select an allowed subfolder directly. Links and credentials stay excluded.",
        new
        {
            pattern = Text("Regex for content or a glob relative to path. Use src/*.cs for direct names, src/**/*.cs for descendants and a trailing slash for folders only."),
            target = Options("content", "files"),
            path = Text("Workspace file or folder. Defaults to the selected workspace."),
            file_glob = Text("Optional filename glob for content search, e.g. *.cs."),
            limit = Number(1, 200, "Maximum results, default 50."),
            offset = Number(0, 100_000, "Results to skip, default 0."),
            order = Options("discovery", "modified"),
            output_mode = Options("content", "files_only", "count"),
            context = Number(0, 10, "Lines before and after the matching line, default 0.")
        }, "pattern");

    internal static readonly ToolDefinition Vision = Define("vision_analyze",
        "Load a local workspace image into the conversation. Supports PNG, JPEG, GIF and WebP. No network or data URLs.",
        new
        {
            image_url = Text("Relative workspace path to an image."),
            question = Text("Question to answer from the image."),
            region = new
            {
                type = "array", items = new { type = "integer" }, minItems = 4, maxItems = 4,
                description = "Optional crop [x1, y1, x2, y2] in original pixels."
            }
        }, "image_url", "question");

    internal static readonly ToolDefinition Terminal = TerminalDefinition(false);
    internal static readonly ToolDefinition DockerTerminal = TerminalDefinition(true);
    internal static readonly ToolDefinition SshTerminal = TerminalDefinition(false, ssh: true);

    private static ToolDefinition TerminalDefinition(bool docker, bool ssh = false) => Define("terminal",
        (ssh ? "Run a command on the operator's SSH host after explicit approval. Local files are not synchronized. " :
            docker ? "Run a command in the configured Docker image with /workspace mounted after explicit approval. " :
            "Run a shell command as the local user after explicit approval. ") +
        "Use background=true for a tracked job and process_manage for results. " +
        (docker || ssh ? "No interactive input." : "Also set interactive=true to keep a local background job's input pipe open. No PTY."),
        new
        {
            command = Text(ssh ? "Complete /bin/sh command on the remote host." :
                docker ? "Complete /bin/sh command inside the container." : "Complete shell command using cmd.exe on Windows or /bin/sh on Unix."),
            background = Flag,
            interactive = docker || ssh ? null : Flag,
            timeout = Number(1, 600, "Time limit in seconds, default 180."),
            workdir = Text(ssh ? "Optional relative POSIX subdirectory of the remote directory." : "Optional subdirectory within the workspace.")
        }, "command");

    internal static readonly ToolDefinition Process = ProcessDefinition(true);
    internal static readonly ToolDefinition RemoteProcess = ProcessDefinition(false);

    private static ToolDefinition ProcessDefinition(bool local) => Define("process_manage",
        "Inspect background jobs from this chat. Poll shows recent output, log pages retained lines, wait pauses without stopping on expiry, and kill stops the job." +
        (local ? " For interactive jobs, write sends text, submit appends a newline and close sends EOF. Each input requires approval." : ""),
        new
        {
            action = local ? Options("list", "poll", "log", "wait", "kill", "write", "submit", "close") :
                Options("list", "poll", "log", "wait", "kill"),
            session_id = Text("The exact session_id from terminal. Required except for list."),
            data = local ? Text("Input for write or submit. Omit for a blank submit. Up to 16 KiB UTF-8 including the newline. Never send secrets.") : null,
            timeout = Number(1, 600, "Seconds to wait, default 30. Does not extend the command deadline."),
            offset = Number(0, int.MaxValue, "First retained log line, zero based. Omit for the end of the log."),
            limit = Number(1, 2_000, "Maximum log lines, default 200.")
        }, "action");

    internal static readonly ToolDefinition Memory = Define("memory",
        "Save compact durable user preferences or agent notes with user approval. Apply one target's operations atomically. Use todo_list for temporary task state.",
        new
        {
            target = Options("memory", "user"),
            operations = Items(new
            {
                action = Options("add", "patch", "remove"),
                content = Text("New entry for add or replacement text for patch."),
                old_text = Text("Unique text within an existing entry for patch or remove. Remove deletes that entire entry.")
            }, "action")
        }, "target", "operations");

    internal static readonly ToolDefinition ListSkills = Define("skills_list",
        "List skills available to this profile. Use skill_view to read a complete skill.",
        new { category = Text("Optional category filter.") });

    internal static readonly ToolDefinition ViewSkill = Define("skill_view",
        "Read the SKILL.md of a named skill or read one linked text file from within its directory. No scripts run.",
        new { name = Text("Skill name."), file_path = Text("Optional relative path, e.g. references/usage.md.") }, "name");

    internal static readonly ToolDefinition ManageSkill = Define("skill_manage",
        "With user approval, edit one profile skill per batch. For create, include YAML frontmatter with name and description. Use patch for focused edits or write_file for linked text.",
        new
        {
            operations = Items(new
            {
                action = Options("create", "patch", "write_file", "remove_file", "delete"),
                name = Text("Lowercase name with digits, underscores or hyphens, up to 64 characters."),
                category = Text("Optional category for create."),
                content = Text("Full SKILL.md for create or a complete rewrite."),
                old_string = Text("Unique text to change with patch."),
                new_string = Text("Replacement text."),
                replace_all = Flag,
                file_path = Text("Supporting file path under references/, scripts/, templates/ or assets/."),
                file_content = Text("New text of the supporting file.")
            }, "action", "name")
        }, "operations");

    internal static readonly ToolDefinition Todos = Define("todo_list",
        "Track steps in this session. With no arguments, read the current list. Supply todos to replace the list, or merge by id.",
        new
        {
            todos = Items(new
            {
                id = Text("Stable task ID."),
                content = Text("Short task description."),
                status = Options("pending", "in_progress", "completed", "cancelled"),
                parent = Text("Optional parent task ID.")
            }, "id", "content", "status"),
            merge = Flag
        });
}
