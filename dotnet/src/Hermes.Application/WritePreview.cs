using System.Text;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private static void RenderPlan(StringBuilder text, LibraryPlan plan)
    {
        text.Append(plan.Action switch
        {
            "create" => "Create skill",
            "lesson" => "Append lesson to skill",
            "archive" => "Move skill and all listed files to profile trash",
            _ => plan.Area == "skills" ? "Update skill" : "Update notes"
        }).Append(" · ").AppendLine(plan.Target);
        text.AppendLine("Each file is shown in full. An absent file differs from an empty file.");
        for (int i = 0; i < plan.Files.Length; i++)
        {
            var file = plan.Files[i];
            text.AppendLine().Append("File ").Append(i + 1).Append(" of ").Append(plan.Files.Length)
                .Append(" · ").AppendLine(file.Path);
            if (file.Before != null && file.After != null && file.Before.AsSpan().SequenceEqual(file.After))
                Image("Unchanged · checked before applying", file.Before);
            else
            {
                Image("Before", file.Before);
                Image("After", file.After);
            }
        }

        void Image(string label, byte[]? bytes)
        {
            text.Append(label).Append(" · ");
            if (bytes == null)
            {
                text.AppendLine("absent");
                return;
            }
            string value = FileAccessPolicy.Decode(bytes);
            text.Append(bytes.Length).Append(bytes.Length == 1 ? " byte" : " bytes");
            if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) text.Append(" · UTF-8 BOM");
            if (value.Length == 0) { text.AppendLine(" · empty"); return; }
            if (value.Contains('\r'))
                text.Append(value.Replace("\r\n", "").IndexOfAny(['\r', '\n']) < 0 && value.Contains('\n')
                    ? " · CRLF" : " · contains carriage returns");
            else if (value.Contains('\n')) text.Append(" · LF");
            if (value.EndsWith('\n')) text.Append(" · final newline");
            text.AppendLine();
            foreach (string line in value.ReplaceLineEndings("\n").Split('\n'))
                text.Append("│ ").AppendLine(line);
        }
    }
}
