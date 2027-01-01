using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task<bool> BrowseMixtureAsync(AgentHost host, ChatViewModel chat, Func<bool> current,
        string command, CancellationToken token)
    {
        while (current())
        {
            var preset = await Task.Run(host.Mixtures.Read, token);
            if (!current()) return false;
            if (command is "setup" or "clear")
            {
                if (await EditMixtureAsync(host, preset, command == "clear", current, token) && current())
                {
                    chat.ShowNotice(command == "clear" ? "Mixture preset cleared." : "Mixture preset saved. Use /moa QUESTION to review a prompt.");
                    return true;
                }
                return false;
            }

            var receipts = chat.Id is { } id
                ? await Task.Run(() => host.Store.Mixtures(id, 8), token) : [];
            if (!current()) return false;
            var sheet = new Sheet("Mixture of Agents", null, 725, 650);
            sheet.Form.Children.Add(Ui.Label($"PRIVATE   ·   {host.Profile.Name}   ·   ONE QUESTION", "signal"));
            sheet.Form.Children.Add(Ui.Label("Ask two or three advisors for independent answers. Review the answers and decide whether to send them to one model for a combined reply.", "section"));
            if (preset == null)
                sheet.Form.Children.Add(Ui.Label("Choose models for this profile to get started. Setup makes no model requests."));
            else
            {
                int index = 0;
                foreach (var advisor in preset.Advisors()) Describe("Advisor " + ++index, advisor);
                Describe("Aggregator", preset.Aggregator);
                sheet.Form.Children.Add(Ui.Label("Type /moa followed by your question. Both stages need approval and may incur charges. The next ordinary chat turn still uses your usual model.", "muted"));
            }
            sheet.Form.Children.Add(Ui.Label("Only the reviewed question goes to the advisors. No chat history, files, tools or profile memory are included. A successful turn saves your question and the combined answer in this chat.", "muted"));
            if (receipts.Count > 0)
            {
                var labels = host.Mixtures.Labels(preset);
                sheet.Form.Children.Add(new Separator());
                sheet.Form.Children.Add(Ui.Label("Recent requests in this chat", "section"));
                foreach (var receipt in receipts)
                {
                    sheet.Form.Children.Add(Ui.Label($"{receipt.StartedAt.ToLocalTime():g}   ·   {receipt.Status}", "section"));
                    foreach (var request in receipt.Requests)
                    {
                        string route = labels.DescribeRoute(request.Model, request.Origin, request.RouteId);
                        string usage = request.Usage is { } count
                            ? $"{count.InputTokens:N0} in, {count.OutputTokens:N0} out" : "Usage unknown";
                        string role = request.Aggregator ? "Aggregator" : "Advisor " + (request.Index + 1);
                        sheet.Form.Children.Add(Ui.Label($"{role}   ·   {route}\n{request.Status}   ·   {usage}", "muted"));
                    }
                    if (receipt.Status == MixtureStatus.Incomplete)
                        sheet.Form.Children.Add(Ui.Label("Active or interrupted. No request will be replayed automatically.", "muted"));
                }
            }
            bool clear = false;
            sheet.Actions.Children.Insert(0, Ui.Button(preset == null ? "Set up models" : "Edit models", (_, _) => sheet.Close(true), "primary"));
            if (preset != null) sheet.Actions.Children.Insert(0, Ui.Button("Clear preset", (_, _) =>
            {
                clear = true;
                sheet.Close(true);
            }, "outline"));
            if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) return true;
            await EditMixtureAsync(host, preset, clear, current, token);

            void Describe(string role, FallbackEndpoint route)
            {
                var labels = new StackPanel { Spacing = 3 };
                labels.Children.Add(Ui.Label(route.Model, "section"));
                labels.Children.Add(Ui.Label(route.Protocol + "   ·   " + route.BaseUrl, "muted"));
                sheet.Form.Children.Add(Ui.Columns(Ui.Label(role, "signal"), labels, "134,*"));
            }
        }
        return false;
    }

    private async Task<bool> EditMixtureAsync(AgentHost host, MixturePreset? before, bool clear,
        Func<bool> current, CancellationToken token)
    {
        MixturePreset? after = null;
        if (!clear)
        {
            var edit = new Sheet("Choose mixture models", "Review preset", 780, 630);
            edit.Form.Children.Add(Ui.Label("Choose a different model for each advisor. The aggregator receives your question and the answers only after a second review.", "muted"));
            var first = new FallbackEditor.RouteEditor(before?.First, "Advisor 1");
            var second = new FallbackEditor.RouteEditor(before?.Second, "Advisor 2");
            var third = new FallbackEditor.RouteEditor(before?.Third, "Advisor 3");
            var aggregator = new FallbackEditor.RouteEditor(before?.Aggregator, "Aggregator");
            var extra = new CheckBox { Content = "Include a third advisor", IsChecked = before?.Third != null };
            var thirdTab = new TabItem { Header = "Advisor 3", Content = third.Form, IsVisible = extra.IsChecked == true };
            var tabs = new TabControl
            {
                Items =
                {
                    new TabItem { Header = "Advisor 1", Content = first.Form },
                    new TabItem { Header = "Advisor 2", Content = second.Form },
                    thirdTab,
                    new TabItem { Header = "Aggregator", Content = aggregator.Form }
                },
                SelectedIndex = 0
            };
            extra.IsCheckedChanged += (_, _) =>
            {
                if (tabs.SelectedItem == thirdTab) tabs.SelectedIndex = 0;
                thirdTab.IsVisible = extra.IsChecked == true;
            };
            edit.Form.Children.Add(extra);
            edit.Form.Children.Add(tabs);
            edit.Form.Children.Add(Ui.Label("Use environment variable names for keys. Use separate keys for different endpoints. This preset never inherits your temporary chat key or sign-in.", "muted"));
            edit.Save = () =>
            {
                after = new(first.Read(), second.Read(), aggregator.Read(), extra.IsChecked == true ? third.Read() : null);
                MixtureSettings.Validate(after);
                return Task.CompletedTask;
            };
            if (!await edit.OpenAsync(this, first.Model, token) || !current()) return false;
        }
        if (host.Mixtures.Read() != before) throw new InvalidOperationException("The saved preset changed. Open the model list again.");
        var review = host.Mixtures.Review(after);
        var sheet = new Sheet(clear ? "Clear mixture preset?" : "Review mixture preset",
            clear ? "Clear preset" : "Save preset", 730, 610);
        ShowReviewText(sheet, review.Approval.Details, "Mixture settings", 18);
        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) return false;
        host.Mixtures.Apply(review);
        return true;
    }
}
