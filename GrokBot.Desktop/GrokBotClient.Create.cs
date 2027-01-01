using System.Windows.Automation;

namespace GrokBot.Desktop;

public sealed partial class GrokBotClient
{
    private const string CreateDialogName = "Create new Bot";
    private static readonly string[] Shapes =
        ["blob", "cloud", "square", "sparkle", "clover", "heart", "flower", "teardrop", "tablet", "wedge", "house",
            "star", "hex", "snowflake"];
    private static readonly string[] Colors =
        ["Black", "Brown", "Red", "Orange", "Yellow", "Lemon", "Green", "Cyan", "Blue", "Violet", "Magenta", "Gray"];

    /// <summary>Creates a new bot through the desktop app's New Bot dialog.</summary>
    public Task<string> CreateBotAsync(
        string name,
        string? shape = null,
        string? color = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\0') || name.Contains('\n') || name.Contains('\r'))
            throw new ArgumentException("The bot name cannot contain null characters or line breaks.", nameof(name));
        shape = MatchOption(shape, Shapes, "shape");
        color = MatchOption(color, Colors, "color");

        TimeSpan duration = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        return RunAsync(operation => CreateBot(name.Trim(), shape, color, operation), duration, cancellationToken);
    }

    private static string? MatchOption(string? value, string[] options, string kind)
    {
        if (value is null)
            return null;
        return options.FirstOrDefault(option => string.Equals(option, value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"Unknown {kind} '{value}'. Choose one of: {string.Join(", ", options)}.", kind);
    }

    private static string CreateBot(string name, string? shape, string? color, Operation operation)
    {
        var window = FindWindow();
        var root = window.Root;
        if (FindBots(root, operation).Any(bot => string.Equals(bot.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new GrokBotException($"Grok Bot already has a bot named '{name}'.");

        var newBot = operation.Until(() => Find(root, "New Bot", ControlType.Button));
        operation.Check();
        Invoke(newBot, "open the New Bot dialog");
        try
        {
            var dialog = operation.Until(() => FindCreateDialog(root));
            var nameField = operation.Until(() => Find(dialog, "Bot name", ControlType.Edit));
            SetBotName(window.Handle, nameField, name, operation);
            if (shape is not null)
                SelectCharacter(dialog, "Character shape", shape + " character shape", operation);
            if (color is not null)
                SelectCharacter(dialog, "Character color", color + " character color", operation);

            var create = operation.Until(() =>
            {
                var button = Find(dialog, "Create", ControlType.Button);
                return button?.Current.IsEnabled == true ? button : null;
            });
            operation.Check();
            operation.Submitted = true;
            Invoke(create, "create the bot");
            operation.Until(() => HasBot(root, name) ? name : null);
            return name;
        }
        catch
        {
            CloseCreateDialog(root);
            throw;
        }
    }

    private static bool HasBot(AutomationElement root, string name) =>
        BotNames(root).Any(bot => string.Equals(bot, name, StringComparison.OrdinalIgnoreCase));

    private static AutomationElement? FindCreateDialog(AutomationElement root) =>
        Find(root, CreateDialogName, ControlType.Window)
        ?? AutomationElement.RootElement.FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.NameProperty, CreateDialogName));

    private static void SetBotName(nint window, AutomationElement field, string name, Operation operation)
    {
        if (field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
            && !((ValuePattern)pattern).Current.IsReadOnly)
        {
            ((ValuePattern)pattern).SetValue(name);
        }
        else
        {
            nint previousWindow = DesktopInput.GetForegroundWindowHandle();
            try
            {
                DesktopInput.Focus(window, field);
                operation.Until(() => field.Current.HasKeyboardFocus ? field : null);
                DesktopInput.Type(window, field, name, operation.Check);
            }
            finally
            {
                DesktopInput.RestoreForeground(previousWindow, window);
            }
        }

        if (field.TryGetCurrentPattern(ValuePattern.Pattern, out _))
            operation.Until(() => Canonical(ComposerValue(field)) == Canonical(name) ? name : null);
    }

    private static void SelectCharacter(
        AutomationElement dialog,
        string group,
        string option,
        Operation operation)
    {
        var container = operation.Until(() => Find(dialog, group, ControlType.Group));
        var button = operation.Until(() => Find(container, option, ControlType.Button));
        operation.Check();
        if (button.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            ((SelectionItemPattern)selection).Select();
        else
            Invoke(button, "select " + option);
    }

    private static void CloseCreateDialog(AutomationElement root)
    {
        try
        {
            var dialog = FindCreateDialog(root);
            var close = Find(dialog, "Cancel", ControlType.Button) ?? Find(dialog, "Close dialog", ControlType.Button);
            if (close?.Current.IsEnabled == true && close.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                ((InvokePattern)invoke).Invoke();
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or GrokBotException)
        {
            // The dialog may already have closed.
        }
    }
}
