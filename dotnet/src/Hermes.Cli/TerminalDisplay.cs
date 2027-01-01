using Hermes.Application;
using Hermes.Context;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private TerminalSurface? _displaySurface;
    private DisplayPreferences _display = new();
    private ToolProgressDisplay _toolProgress = new();
    private const string ProgressRefusal = "Use /verbose directly in an idle private chat. Nothing was sent or changed.";
    private bool _showBar;
    private string? _contextSession;
    private int _reportedWindow;
    private int? _reportedContext;
    private bool _estimated;
    private long? _lastInput;
    private readonly TerminalBattery _power = new();

    internal TimeProvider DisplayClock { get; init; } = TimeProvider.System;
    internal Func<int?>? BatteryPercent { get; init; }

    private void StartDisplay(TerminalSurface surface)
    {
        if (!Interactive || !LocalTerminal || _args.Json || _args.StreamJson) return;
        _displaySurface = surface;
        _showBar = true;
        if (surface == TerminalSurface.Connected) return;
        try { _display = DisplayPreferences.Read(_host.Profile); }
        catch (Exception ex) when (DisplayError(ex))
        {
            diagnostics.WriteLine("Display preferences unavailable. Using terminal defaults.");
        }
        if (surface == TerminalSurface.Private) _toolProgress = new(Focus: _display.FocusView);
    }

    internal static void GuardProgressControl(string text)
    {
        if (ControlReason(text, null) == ProgressRefusal) throw new ArgumentException(ProgressRefusal);
    }

    private void ChangeProgress(string line, string argument, bool active = false)
    {
        if (!PrivateWriteTerminal || _displaySurface != TerminalSurface.Private || line.Any(char.IsControl))
            throw new InvalidOperationException(ProgressRefusal);
        var (next, message) = _toolProgress.Choose(argument);
        if (next.Focus != _toolProgress.Focus)
        {
            try { _display = DisplayPreferences.SetFocus(_host.Profile, next.Focus); }
            catch (Exception ex) when (DisplayError(ex))
            {
                diagnostics.WriteLine("Focus unchanged. Check this profile’s display.json and try again.");
                return;
            }
        }
        if (_toolProgress != next) _toolProgress = next;
        (active ? diagnostics : output).WriteLine(message);
    }

    private static bool DisplayError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException;

    internal static bool DisplayCommand(string command) => command is "/ts" or "/timestamps" or "/sb" or "/statusbar" or
        "/battery" or "/indicator" or "/skin";

    private void ChangeDisplay(TerminalSurface surface, string command, string argument)
    {
        if (command is "/battery" or "/indicator")
        {
            diagnostics.WriteLine($"Use /statusbar {command[1..]} instead of {command}.");
            return;
        }
        if (_displaySurface != surface || _editor is { LiteralInput: true } or { RestoredSteering: true })
        {
            diagnostics.WriteLine("Use display commands at the idle prompt of an interactive text terminal.");
            return;
        }

        bool connected = surface == TerminalSurface.Connected;
        string scope = connected ? "this terminal" : "this profile";
        string option = argument.ToLowerInvariant();
        try
        {
            if (command == "/skin")
            {
                ChangeSkin(option, connected, scope);
                return;
            }
            if (command is "/timestamps" or "/ts")
            {
                if (option is not ("status" or "?"))
                {
                    if (Toggle(option, _display.Timestamps == true) is not { } enabled)
                    {
                        diagnostics.WriteLine("Use /timestamps [on|off|status].");
                        return;
                    }
                    _display = connected ? _display with { Timestamps = enabled } :
                        DisplayPreferences.SetTimestamps(_host.Profile, enabled);
                }
                output.WriteLine($"Message timestamps {OnOff(_display.Timestamps == true)} for {scope}.");
                return;
            }

            var parts = option.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            string value = parts.ElementAtOrDefault(1) ?? "";
            if (parts.FirstOrDefault() == "indicator")
            {
                if (value is not ("" or "status" or "?"))
                {
                    BusyIndicator? style = value switch
                    {
                        "ascii" => BusyIndicator.Ascii, "emoji" => BusyIndicator.Emoji,
                        "kaomoji" => BusyIndicator.Kaomoji, "unicode" => BusyIndicator.Unicode, _ => null
                    };
                    if (!style.HasValue)
                    {
                        diagnostics.WriteLine("Use /statusbar indicator [status|ascii|emoji|kaomoji|unicode].");
                        return;
                    }
                    _display = connected ? _display with { Indicator = style.Value } :
                        DisplayPreferences.SetIndicator(_host.Profile, style.Value);
                }
                output.WriteLine($"Busy indicator {_display.Indicator.ToString().ToLowerInvariant()} for {scope}   " +
                    TerminalStatus.Mark(_display.Indicator));
                return;
            }

            if (parts.FirstOrDefault() == "battery")
            {
                bool status = value is "status" or "show" or "?";
                if (!status)
                {
                    if (Toggle(value, _display.Battery) is not { } enabled)
                    {
                        diagnostics.WriteLine("Use /statusbar battery [on|off|status].");
                        return;
                    }
                    _display = connected ? _display with { Battery = enabled } :
                        DisplayPreferences.SetBattery(_host.Profile, enabled);
                }
                string reading = "";
                if (status || _display.Battery)
                    reading = ReadBattery(refresh: true) is { } level ? $"   Local battery {level}%." : "   Local battery unavailable.";
                output.WriteLine($"Battery display {OnOff(_display.Battery)} for {scope}." + reading);
                return;
            }

            if (option is not ("status" or "?"))
            {
                if (Toggle(option, _showBar) is not { } enabled)
                {
                    diagnostics.WriteLine("Use /statusbar [on|off|status|indicator|battery].");
                    return;
                }
                _showBar = enabled;
            }
            output.WriteLine($"Status bar {OnOff(_showBar)} for this terminal." +
                (_editor == null && _showBar ? "   A full terminal editor is required to show it." : ""));
        }
        catch (Exception ex) when (DisplayError(ex))
        {
            diagnostics.WriteLine("Display settings unchanged. Check this profile’s display.json and try again.");
        }

        static string OnOff(bool value) => value ? "on" : "off";
        static bool? Toggle(string text, bool current) => text switch
        {
            "" or "toggle" => !current,
            "on" or "enable" or "true" or "yes" or "1" => true,
            "off" or "disable" or "false" or "no" or "0" => false,
            _ => null
        };
    }

    private int? ReadBattery(bool refresh = false)
    {
        int? level = BatteryPercent != null ? BatteryPercent() : _power.Read(refresh);
        return level is >= 0 and <= 100 ? level : null;
    }

    private bool TimeLabels => _displaySurface != null && _display.Timestamps == true;

    private string LiveTime() => DisplayPreferences.MessageTime(DisplayClock.GetUtcNow());

    private void LiveUser()
    {
        string label = TimeLabels ? "user " + LiveTime() : "";
        if (_displaySurface != null && _showBar && _editor != null)
            label += (label.Length == 0 ? "" : "   ") + TerminalStatus.Mark(_display.Indicator) + " Working";
        if (label.Length != 0) diagnostics.WriteLine(label);
    }

    private string AssistantLabel() => TimeLabels ? $"assistant {LiveTime()} › " : "";

    private void RecordContext(string? id, ContextBreakdown report)
    {
        _contextSession = id;
        _reportedWindow = report.ContextMax;
        _reportedContext = report.ContextUsed;
        _estimated = report.ContextEstimated;
        _lastInput = null;
    }

    private void RecordInput(string? id, long? tokens)
    {
        _contextSession = id;
        _lastInput = tokens is >= 0 ? tokens : null;
        _reportedContext = null;
        _reportedWindow = 0;
    }

    private void PrepareBar(string? id, string? model, int window, bool held = false, int files = 0)
    {
        if (_editor == null) return;
        ApplySkin();
        _editor.Status = null;
        if (!_showBar || _displaySurface is not { } surface) return;
        bool same = _contextSession == id;
        string label = model is { Length: > 0 and <= 512 }
            ? TerminalText.Visible(_host.RedactCredentials(model), TerminalSecrets(), 120) : "";
        _editor.Status = new(surface, label, same && _reportedWindow > 0 ? _reportedWindow : window,
            same ? _reportedContext : null, _estimated, same ? _lastInput : null, held, files,
            _display.Battery ? ReadBattery() : null);
    }
}
