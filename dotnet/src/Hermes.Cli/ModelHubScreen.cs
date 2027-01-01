using Hermes.Application;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Cli;

internal sealed class ModelHubScreen(TextWriter terminal, TerminalPaste keys, IModelHubFixture? fixture,
    CancellationToken lifetime) : TerminalReviewScreen(terminal, keys, fixture, lifetime, "Hugging Face", "HUB",
    "Enlarge the terminal to at least 72 columns and 14 rows, or use the desktop model library."), IProgress<ModelStageProgress>
{
    private (string? Phase, int Step) _last;

    public void Report(ModelStageProgress value)
    {
        lock (Gate)
        {
            if (Unavailable || value.TotalBytes <= 0 ||
                value.CompletedBytes < 0 || value.CompletedBytes > value.TotalBytes) return;
            Check();
            string phase = value.Phase switch
            {
                "Downloading model" or "Downloading parts" or "Verifying parts" or "Planning output" or
                "Rechecking parts" or "Assembling model" or "Verifying model" => value.Phase,
                _ => "Processing model"
            };
            int percent = (int)(100m * value.CompletedBytes / value.TotalBytes);
            int step = percent / 10;
            if (_last.Phase == phase && step <= _last.Step) return;
            _last = (phase, step);
            Terminal.WriteLine($"{phase}   {percent}%   {Size(value.CompletedBytes)} of {Size(value.TotalBytes)}");
            Terminal.Flush();
        }
    }
}
