using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace GrokBot.Desktop;

public sealed record GrokBotUsage(
    string? Plan,
    double? WeeklyUsagePercent,
    string? WeeklyLimit,
    string? OnDemandMonthlyLimit,
    string? ResetDate,
    string? ResetsIn,
    string? UsagePeriod,
    DateTimeOffset? ResetAt,
    GrokBotTokenUsage? Tokens);

public sealed record GrokBotTokenUsage(
    long? InputTokens,
    long? OutputTokens,
    long? CachedInputTokens,
    long? CacheWriteInputTokens);

public sealed partial class GrokBotClient
{
    private const string UsagePanelId = "sand-settings-panel-usage";
    private const string SettingsDialogName = "Grok Bot settings";
    private static readonly CultureInfo AppCulture = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Reads account usage reported by the desktop app's Usage panel.</summary>
    public Task<GrokBotUsage> GetUsageAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan duration = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        return RunAsync(ReadUsage, duration, cancellationToken);
    }

    private static GrokBotUsage ReadUsage(Operation operation)
    {
        var root = FindWindow().Root;
        var settings = Find(root, SettingsDialogName);
        var previousPanel = settings?.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group))
            .Cast<AutomationElement>().FirstOrDefault(element =>
                !element.Current.IsOffscreen
                && element.Current.AutomationId.StartsWith("sand-settings-panel-", StringComparison.Ordinal));
        string? previousTab = previousPanel?.Current.Name;
        var panel = FindUsagePanel(root);
        if (panel is not null)
            return ReadStableUsage(root, operation);

        bool openedSettings = false;
        bool switchedTab = false;
        bool openedAccountMenu = false;
        try
        {
            if (settings is null)
            {
                if (Find(root, "Settings", ControlType.MenuItem) is null)
                {
                    var accountButton = operation.Until(() => Find(root, "Open account menu", ControlType.Button));
                    operation.Check();
                    if (accountButton.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
                    {
                        var menu = (ExpandCollapsePattern)expand;
                        if (menu.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                        {
                            menu.Expand();
                            openedAccountMenu = true;
                        }
                    }
                    else
                    {
                        Invoke(accountButton, "open the account menu");
                        openedAccountMenu = true;
                    }
                }

                var destination = operation.Until(() => FindUsageMenuItem(root)
                    ?? Find(root, "Settings", ControlType.MenuItem));
                operation.Check();
                openedSettings = true;
                Invoke(destination, "open account settings");

                settings = operation.Until(() => Find(root, SettingsDialogName));
            }

            panel = FindUsagePanel(root);
            if (panel is null)
            {
                var usageTab = operation.Until(() => Find(settings, "Usage", ControlType.Button));
                operation.Check();
                switchedTab = true;
                Invoke(usageTab, "open the Usage tab");
            }

            return ReadStableUsage(root, operation);
        }
        finally
        {
            RestoreUsageNavigation(root, openedSettings, switchedTab ? previousTab : null);
            if (openedAccountMenu)
                CloseAccountMenu(root);
        }
    }

    // Returns usage only after the panel's contents have stopped changing.
    private static GrokBotUsage ReadStableUsage(AutomationElement root, Operation operation)
    {
        GrokBotUsage? previous = null;
        var unchanged = Stopwatch.StartNew();
        return operation.Until(() =>
        {
            var usage = ReadUsagePanel(FindUsagePanel(root));
            if (usage is null || usage != previous)
            {
                previous = usage;
                unchanged.Restart();
                return null;
            }

            return unchanged.Elapsed >= ListStability ? usage : null;
        });
    }

    private static void CloseAccountMenu(AutomationElement root)
    {
        try
        {
            var accountButton = Find(root, "Open account menu", ControlType.Button);
            if (accountButton?.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand) == true
                && ((ExpandCollapsePattern)expand).Current.ExpandCollapseState == ExpandCollapseState.Expanded)
            {
                ((ExpandCollapsePattern)expand).Collapse();
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            // The menu may already have closed.
        }
    }

    private static AutomationElement? FindUsagePanel(AutomationElement root)
    {
        var panel = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, UsagePanelId));
        return panel?.Current.IsOffscreen == false ? panel : null;
    }

    private static AutomationElement? FindUsageMenuItem(AutomationElement root) =>
        root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>().FirstOrDefault(item =>
                !item.Current.IsOffscreen
                && Regex.IsMatch(item.Current.Name, @"^.+\s+\d+(?:\.\d+)?% used$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    private static void RestoreUsageNavigation(AutomationElement root, bool openedSettings, string? previousTab)
    {
        if (!openedSettings && previousTab is null)
            return;
        try
        {
            var settings = Find(root, SettingsDialogName);
            if (settings is null)
                return;

            // Close only a settings dialog opened by this call, or restore the user's previous tab.
            var restore = openedSettings
                ? Find(settings, "Close dialog", ControlType.Button)
                : FindUsagePanel(root) is null ? null : Find(settings, previousTab!, ControlType.Button);
            if (restore?.Current.IsEnabled == true && !restore.Current.IsOffscreen
                && restore.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            {
                ((InvokePattern)invoke).Invoke();
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            // The user may have closed or changed the settings view while the operation ran.
        }
    }

    private static GrokBotUsage? ReadUsagePanel(AutomationElement? panel)
    {
        if (panel is null)
            return null;

        string[] text = panel.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>().Select(element => element.Current.Name.Trim()).ToArray();
        var progress = panel.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ProgressBar))
            .Cast<AutomationElement>().FirstOrDefault(element =>
                element.Current.Name.StartsWith("Weekly usage:", StringComparison.OrdinalIgnoreCase));
        var weeklyPercent = ReadWeeklyPercentage(progress, text);
        var plan = ReadLabeledValue(text, "Current plan");
        const string resetsInPrefix = "Resets in ";
        string? resetsIn = text.FirstOrDefault(line =>
            line.StartsWith(resetsInPrefix, StringComparison.OrdinalIgnoreCase))?[resetsInPrefix.Length..].Trim();
        var resetText = text.FirstOrDefault(line => line.StartsWith("Usage resets on ", StringComparison.OrdinalIgnoreCase));
        if (weeklyPercent is null && plan is null && resetsIn is null && resetText is null)
            return null;

        string? resetDate = null;
        if (resetText is not null)
        {
            string value = Regex.Replace(resetText["Usage resets on ".Length..],
                @"\.\s+Upgrade\b.*$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            resetDate = value.Trim().TrimEnd('.');
        }

        const string periodPrefix = "of your weekly limit";
        var detail = text.FirstOrDefault(line => line.StartsWith(periodPrefix, StringComparison.OrdinalIgnoreCase));
        var period = detail?[periodPrefix.Length..].Trim().TrimStart('·').Trim();

        string? weeklyLimit = ReadLabeledValue(text, "Weekly usage limit")
            ?? ReadLabeledValue(text, "Weekly limit");
        if (weeklyLimit is not null && !Regex.IsMatch(weeklyLimit,
            @"^\s*(?:[$€£]\s*)?\d[\d,.]*(?:\s+(?:tokens|credits|messages|requests|USD|EUR|GBP))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            weeklyLimit = null;
        }

        var monthlyLimit = Find(panel, "On-demand monthly limit", ControlType.ComboBox);
        string? monthlyValue = null;
        if (monthlyLimit?.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern) == true)
            monthlyValue = ((ValuePattern)valuePattern).Current.Value;
        if (string.IsNullOrWhiteSpace(monthlyValue) && monthlyLimit is not null)
            monthlyValue = monthlyLimit.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))?.Current.Name;

        var tokenUsage = new GrokBotTokenUsage(
            ReadTokenCount(text, "Input tokens"),
            ReadTokenCount(text, "Output tokens"),
            ReadTokenCount(text, "Cached input tokens"),
            ReadTokenCount(text, "Cache write input tokens"));

        return new GrokBotUsage(plan, weeklyPercent, weeklyLimit,
            string.IsNullOrWhiteSpace(monthlyValue) ? null : monthlyValue.Trim(), resetDate, resetsIn,
            string.IsNullOrWhiteSpace(period) ? null : period, ReadExactReset(resetDate),
            tokenUsage == new GrokBotTokenUsage(null, null, null, null) ? null : tokenUsage);
    }

    private static double? ReadWeeklyPercentage(AutomationElement? bar, string[] text)
    {
        if (bar?.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rangePattern) == true)
        {
            var range = ((RangeValuePattern)rangePattern).Current;
            if (range.Minimum == 0 && range.Maximum == 100 && double.IsFinite(range.Value)
                && range.Value is >= 0 and <= 100)
            {
                return range.Value;
            }
        }

        string? label = bar?.Current.Name;
        if (label is not null)
        {
            var number = MatchPercent(label);
            if (number is not null)
                return number;
        }

        int index = Array.FindIndex(text, line => line.Equals("Grok Bot usage", StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < text.Length ? MatchPercent(text[index + 1]) : null;
    }

    private static double? MatchPercent(string label)
    {
        var match = Regex.Match(label, @"^(?:Weekly usage:\s*)?(?<value>\d+(?:\.\d+)?)%(?:\s+used)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && double.TryParse(match.Groups["value"].Value, NumberStyles.AllowDecimalPoint,
            AppCulture, out double value) ? value : null;
    }

    private static string? ReadLabeledValue(string[] labels, string label)
    {
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < labels.Length; index++)
        {
            string text = labels[index];
            if (text.StartsWith(label + ":", StringComparison.OrdinalIgnoreCase))
            {
                string value = text[(label.Length + 1)..].Trim();
                if (value.Length != 0)
                    values.Add(value);
                else if (index + 1 < labels.Length && labels[index + 1].Length != 0)
                    values.Add(labels[index + 1]);
            }
            else if (text.Equals(label, StringComparison.OrdinalIgnoreCase)
                && index + 1 < labels.Length && labels[index + 1].Length != 0)
            {
                values.Add(labels[index + 1]);
            }
        }

        return values.Count == 1 ? values.Single() : null;
    }

    private static long? ReadTokenCount(string[] text, string label)
    {
        string? value = ReadLabeledValue(text, label);
        return value is not null && Regex.IsMatch(value, @"^(?:\d+|\d{1,3}(?:,\d{3})+)$")
            && long.TryParse(value, NumberStyles.AllowThousands, AppCulture, out long result)
            ? result : null;
    }

    private static DateTimeOffset? ReadExactReset(string? text)
    {
        if (text is null || !Regex.IsMatch(text, @"\b\d{4}\b")
            || !Regex.IsMatch(text, @"\b\d{1,2}:\d{2}\b")
            || !Regex.IsMatch(text, @"(?:Z|UTC|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase))
        {
            return null;
        }

        string normalized = Regex.Replace(text, @"\bUTC$", "+00:00", RegexOptions.IgnoreCase);
        return DateTimeOffset.TryParse(normalized, AppCulture, DateTimeStyles.AllowWhiteSpaces, out var reset)
            ? reset : null;
    }
}
