using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Windows.Automation;
using GhostStage.Native;

namespace GhostStage.Core;

internal static class SemanticWorkflow
{
    private sealed record Target(string? AutomationId, string? Name, string? ControlType, int? ControlId = null);
    private sealed record Check(Target Target, string Property, string Value);
    private sealed record Step(string Action, Target Target, string? Text, Check? Expect);
    private sealed record Recipe(string Process, string WindowClass, Step[] Steps, string? Executable = null, ControlProfile.AppIdentity? ProfileApp = null);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, ControlType> ControlTypes = typeof(ControlType)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(field => field.FieldType == typeof(ControlType))
        .ToDictionary(field => field.Name, field => (ControlType)field.GetValue(null)!, StringComparer.Ordinal);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wp,
        string text, uint flags, uint timeout, out IntPtr result);

    public static async Task<(bool Ok, object Result)> RunAsync(StageManager stage, JsonElement args, CancellationToken ct)
    {
        if (!Gate.Wait(0)) return (false, new { ok = false, message = "A semantic workflow is already running." });
        int completed = 0;
        try
        {
            string operation = args.GetProperty("action").GetString() ?? "";
            string name = args.GetProperty("name").GetString() ?? "";
            if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,64}\z") || name.Equals("proteus-rc", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a workflow name of 1–64 ASCII letters, digits, underscores or hyphens.");
            IntPtr hwnd = new(args.GetProperty("hwnd").GetInt64());
            var (pid, process) = Win32.GetProcessInfo(hwnd);
            string windowClass = Win32.GetWindowClassName(hwnd);
            if (pid == 0 || !stage.ListStagedWindows().Any(w => w.Hwnd == hwnd && w.ProcessId == pid))
                throw new InvalidOperationException("The target window must be staged.");
            if (Win32.GetForegroundWindow() == hwnd)
                throw new InvalidOperationException("The staged target currently has the foreground.");

            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostStage", "workflows");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, name + ".json");
            string? executable = ExecutablePath(pid);
            Recipe recipe = operation switch
            {
                "run" or "run_and_save" => new(process, windowClass, args.GetProperty("steps").Deserialize<Step[]>(Json) ?? [], executable),
                "replay" => JsonSerializer.Deserialize<Recipe>(File.ReadAllText(path), Json)
                    ?? throw new InvalidOperationException("The saved workflow is invalid."),
                _ => throw new InvalidOperationException("Choose run, run_and_save or replay.")
            };
            if (recipe.Process != process || ClassIdentity(recipe.WindowClass) != ClassIdentity(windowClass) ||
                (recipe.Executable is not null && !string.Equals(recipe.Executable, executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The target does not match the saved application and window class.");
            if (recipe.ProfileApp is { } recordedApp) ControlProfile.Validate(recordedApp, hwnd, pid);
            if (recipe.Steps.Length is < 1 or > 30)
                throw new InvalidOperationException("A workflow requires 1–30 steps.");
            if (recipe.Steps.Any(step => step.Target?.ControlId.HasValue == true || step.Expect?.Target?.ControlId.HasValue == true))
            {
                if (operation == "replay" || !args.TryGetProperty("profile", out var profileName) || profileName.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("Numeric control IDs require a saved control profile for this window.");
                var profile = ControlProfile.Load(profileName.GetString()!, hwnd, pid);
                var byId = profile.Controls.ToDictionary(entry => entry.Control.Id, entry => entry.Selector);
                recipe = recipe with { ProfileApp = profile.App, Steps = recipe.Steps.Select(step => step with
                {
                    Target = ResolveIndex(step.Target),
                    Expect = step.Expect is { } check ? check with { Target = ResolveIndex(check.Target) } : null
                }).ToArray() };

                Target ResolveIndex(Target target)
                {
                    if (target.ControlId is not int id) return target;
                    if (target.AutomationId is not null || target.Name is not null || target.ControlType is not null ||
                        !byId.TryGetValue(id, out var selector) || selector is null)
                        throw new InvalidOperationException($"Control {id} has no unique saved selector. Rescan the target window.");
                    return new(selector.AutomationId, selector.Name, selector.ControlType);
                }
            }
            foreach (var step in recipe.Steps)
            {
                if (!ValidTarget(step.Target) ||
                    (step.Action == "set_value" && (step.Text is null || step.Text.Length > 4000)) ||
                    (step.Action is "invoke" or "toggle" or "scroll" && step.Expect is null) ||
                    step.Action is not ("set_value" or "invoke" or "toggle" or "select" or "expand" or "collapse"
                        or "set_range" or "scroll" or "wait") ||
                    (step.Action == "wait" && step.Expect is null) ||
                    (step.Action == "set_range" && (!double.TryParse(step.Text, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))) ||
                    (step.Action == "scroll" && step.Text is not ("up" or "down" or "left" or "right")) ||
                    (step.Expect is { } check && (!ValidTarget(check.Target) ||
                        check.Property is not ("present" or "value" or "selected" or "toggle" or "enabled"
                            or "name" or "expanded" or "range" or "scroll_horizontal" or "scroll_vertical"))))
                    throw new InvalidOperationException("Each step needs an exact control selector, a supported action and a verifiable result.");
                if (step.Action == "toggle" && windowClass.StartsWith("WindowsForms10.", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This WinForms toggle provider can activate the window. No workflow steps were sent.");
            }
            foreach (var step in recipe.Steps)
            {
                await Task.Run(() => ExecuteStep(hwnd, pid, step, stage, ct), ct);
                completed++;
            }
            if (operation == "run_and_save")
            {
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(recipe, Json));
                File.Move(temp, path, overwrite: true);
            }
            return (true, new { ok = true, name, completed, screenshots = 0, saved = operation == "run" ? null : path });
        }
        catch (Exception ex)
        {
            return (false, new { ok = false, completed, message = ex.Message });
        }
        finally { Gate.Release(); }
    }

    private static void ExecuteStep(IntPtr hwnd, uint pid, Step step, StageManager stage, CancellationToken ct)
    {
        void CheckWindow()
        {
            ct.ThrowIfCancellationRequested();
            if (stage.PanicLocked)
                throw new InvalidOperationException("GhostStage stopped the workflow.");
            if (Win32.GetProcessInfo(hwnd).pid != pid)
                throw new InvalidOperationException("The target window closed or was replaced.");
            IntPtr foreground = Win32.GetForegroundWindow();
            if (foreground != IntPtr.Zero && Win32.GetWindowThreadProcessId(foreground, out uint foregroundPid) != 0
                && foregroundPid == pid)
                throw new InvalidOperationException("The target process acquired the foreground.");
        }

        CheckWindow();
        if (step.Action == "wait")
        {
            Verify(step.Expect!);
            return;
        }
        var target = Resolve(hwnd, pid, step.Target) ?? throw new InvalidOperationException("The target control is absent. Rescan the target window for its current selector.");
        if (!target.Current.IsEnabled || target.Current.IsPassword)
            throw new InvalidOperationException("The target is disabled or a password control.");
        var style = Win32.GetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        bool added = (style & Win32.WS_EX_NOACTIVATE) == 0;
        if (added) Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, new(style | Win32.WS_EX_NOACTIVATE));
        try
        {
            if (step.Action == "set_value")
            {
                if (!target.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) ||
                    pattern is not ValuePattern value || value.Current.IsReadOnly)
                    throw new InvalidOperationException("The control has no writable ValuePattern.");
                var native = new IntPtr(target.Current.NativeWindowHandle);
                string kind = Win32.GetWindowClassName(native);
                if (IsWindowOfProcess(native, pid)
                    && (kind.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                        || kind.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase)))
                {
                    if (SendMessageTimeout(native, 0x000C, IntPtr.Zero, step.Text!, 3, 1000, out var result) == IntPtr.Zero
                        || result == IntPtr.Zero)
                        throw new InvalidOperationException("The native edit control refused the text.");
                }
                else
                    value.SetValue(step.Text!);
                Verify(new(step.Target, "value", step.Text!));
            }
            else if (step.Action == "invoke")
            {
                if (!target.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || pattern is not InvokePattern invoke)
                    throw new InvalidOperationException("The control has no InvokePattern.");
                if (!TryNativeButton(target, pid))
                    invoke.Invoke();
            }
            else
            {
                switch (step.Action)
                {
                    case "toggle":
                        var toggle = Pattern<TogglePattern>(target, TogglePattern.Pattern);
                        toggle.Toggle();
                        break;
                    case "select":
                        Pattern<SelectionItemPattern>(target, SelectionItemPattern.Pattern).Select();
                        Verify(new(step.Target, "selected", "true"));
                        break;
                    case "expand":
                    case "collapse":
                        var expand = Pattern<ExpandCollapsePattern>(target, ExpandCollapsePattern.Pattern);
                        if (step.Action == "expand") expand.Expand(); else expand.Collapse();
                        Verify(new(step.Target, "expanded", step.Action == "expand" ? "Expanded" : "Collapsed"));
                        break;
                    case "set_range":
                        var range = Pattern<RangeValuePattern>(target, RangeValuePattern.Pattern);
                        double number = double.Parse(step.Text!, CultureInfo.InvariantCulture);
                        if (range.Current.IsReadOnly || number < range.Current.Minimum || number > range.Current.Maximum)
                            throw new InvalidOperationException("The numeric value is outside the writable range.");
                        range.SetValue(number);
                        Verify(new(step.Target, "range", step.Text!));
                        break;
                    case "scroll":
                        var scroll = Pattern<ScrollPattern>(target, ScrollPattern.Pattern);
                        var horizontal = step.Text switch { "left" => ScrollAmount.SmallDecrement, "right" => ScrollAmount.SmallIncrement, _ => ScrollAmount.NoAmount };
                        var vertical = step.Text switch { "up" => ScrollAmount.SmallDecrement, "down" => ScrollAmount.SmallIncrement, _ => ScrollAmount.NoAmount };
                        scroll.Scroll(horizontal, vertical);
                        break;
                }
            }
            if (step.Expect is { } check) Verify(check);
            CheckWindow();
        }
        finally
        {
            if (added && Win32.GetProcessInfo(hwnd).pid == pid)
            {
                var current = Win32.GetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE).ToInt64();
                Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, new(current & ~Win32.WS_EX_NOACTIVATE));
            }
        }

        void Verify(Check check)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline)
            {
                CheckWindow();
                var element = Resolve(hwnd, pid, check.Target);
                if (element is not null && element.Current.IsPassword)
                    throw new InvalidOperationException("A password control cannot be used for verification.");
                string? actual = check.Property switch
                {
                    "present" => (element is not null).ToString(),
                    "value" when element?.TryGetCurrentPattern(ValuePattern.Pattern, out var p) == true => ((ValuePattern)p).Current.Value,
                    "selected" when element?.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) == true => ((SelectionItemPattern)p).Current.IsSelected.ToString(),
                    "toggle" when element?.TryGetCurrentPattern(TogglePattern.Pattern, out var p) == true => ((TogglePattern)p).Current.ToggleState.ToString(),
                    "enabled" when element is not null => element.Current.IsEnabled.ToString(),
                    "name" when element is not null => element.Current.Name,
                    "expanded" when element?.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var p) == true => ((ExpandCollapsePattern)p).Current.ExpandCollapseState.ToString(),
                    "range" when element?.TryGetCurrentPattern(RangeValuePattern.Pattern, out var p) == true => ((RangeValuePattern)p).Current.Value.ToString("R", CultureInfo.InvariantCulture),
                    "scroll_horizontal" when element?.TryGetCurrentPattern(ScrollPattern.Pattern, out var p) == true => ((ScrollPattern)p).Current.HorizontalScrollPercent.ToString("R", CultureInfo.InvariantCulture),
                    "scroll_vertical" when element?.TryGetCurrentPattern(ScrollPattern.Pattern, out var p) == true => ((ScrollPattern)p).Current.VerticalScrollPercent.ToString("R", CultureInfo.InvariantCulture),
                    _ => null
                };
                if (string.Equals(actual, check.Value, check.Property is "value" or "name" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return;
                if (check.Property is "range" or "scroll_horizontal" or "scroll_vertical"
                    && double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out double actualNumber)
                    && double.TryParse(check.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double expected)
                    && Math.Abs(actualNumber - expected) < 0.00001) return;
                Thread.Sleep(100);
            }
            throw new InvalidOperationException($"The expected {check.Property} was not verified for {check.Target.AutomationId}.");
        }
    }

    private static bool IsWindowOfProcess(IntPtr hwnd, uint processId) =>
        hwnd != IntPtr.Zero && Win32.GetWindowThreadProcessId(hwnd, out uint owner) != 0 && owner == processId;

    private static bool TryNativeButton(AutomationElement target, uint pid)
    {
        var native = new IntPtr(target.Current.NativeWindowHandle);
        if (!IsWindowOfProcess(native, pid) ||
            !Win32.GetWindowClassName(native).StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase))
            return false;
        var parent = GetParent(native);
        if (!IsWindowOfProcess(parent, pid)) return false;
        if (!Win32.PostMessage(parent, 0x0111, new(GetDlgCtrlID(native) & 0xFFFF), native))
            throw new InvalidOperationException("The native button command was rejected.");
        return true;
    }

    private static bool ValidTarget(Target? target) => target is not null &&
        (!string.IsNullOrWhiteSpace(target.AutomationId) ||
         (!string.IsNullOrWhiteSpace(target.Name) && !string.IsNullOrWhiteSpace(target.ControlType)));

    private static T Pattern<T>(AutomationElement target, AutomationPattern pattern) where T : class =>
        target.TryGetCurrentPattern(pattern, out object? result) && result is T typed
            ? typed : throw new InvalidOperationException($"The control does not expose {pattern.ProgrammaticName}.");

    internal static string? ExecutablePath(uint pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById((int)pid); return process.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { return null; }
    }

    internal static string ClassIdentity(string value)
    {
        // MFC encodes per-process handles in generated class names. Retain its stable style field.
        if (value.StartsWith("Afx:", StringComparison.Ordinal))
        {
            string[] fields = value.Split(':');
            if (fields.Length == 6 && fields.Skip(1).All(field => field.Length > 0 && field.All(Uri.IsHexDigit)))
                return "Afx:" + fields[2].ToUpperInvariant();
        }
        // WinForms adds a runtime-specific application suffix to otherwise stable control classes.
        int suffix = value.StartsWith("WindowsForms10.", StringComparison.Ordinal)
            ? value.IndexOf(".app.", StringComparison.Ordinal) : -1;
        return suffix < 0 ? value : value[..suffix];
    }

    private static AutomationElement? Resolve(IntPtr hwnd, uint pid, Target target)
    {
        var conditions = new List<Condition>
        {
            new PropertyCondition(AutomationElement.ProcessIdProperty, (int)pid),
            Automation.ControlViewCondition
        };
        if (!string.IsNullOrWhiteSpace(target.AutomationId))
            conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, target.AutomationId));
        if (target.Name is not null)
            conditions.Add(new PropertyCondition(AutomationElement.NameProperty, target.Name));
        if (target.ControlType is not null)
        {
            if (!ControlTypes.TryGetValue(target.ControlType, out var type)) return null;
            conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        }
        var condition = new AndCondition(conditions.ToArray());
        var matches = AutomationElement.FromHandle(hwnd).FindAll(TreeScope.Subtree, condition);
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException($"The selector {target.AutomationId} is ambiguous.")
        };
    }
}
