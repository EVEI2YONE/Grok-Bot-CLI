using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace GrokBot.Desktop;

public sealed record GrokBotReply(string Bot, string Text);

public sealed class GrokBotException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

/// <summary>Operates the installed Grok Bot app in the current interactive Windows session.</summary>
public sealed partial class GrokBotClient
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReplyStability = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ListStability = TimeSpan.FromSeconds(1);
    private const string MutexName = @"Local\GrokBot.Desktop.Conversation";
    private const string TranscriptName = "Conversation transcript";

    public Task<IReadOnlyList<string>> ListBotsAsync(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<string>>(
            operation => FindBots(FindWindow().Root, operation).Select(bot => bot.Name).ToArray(),
            DefaultTimeout,
            cancellationToken);

    public Task<GrokBotReply> AskAsync(
        string prompt,
        string bot = "Local",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(bot);
        if (prompt.Contains('\0'))
            throw new ArgumentException("The prompt cannot contain a null character.", nameof(prompt));

        TimeSpan duration = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        string normalizedPrompt = prompt.ReplaceLineEndings("\n").TrimEnd();
        return RunAsync(operation => Ask(normalizedPrompt, bot.Trim(), operation), duration, cancellationToken);
    }

    /// <summary>Checks that the desktop app exposes the controls the bridge relies on.</summary>
    public Task<IReadOnlyList<string>> CheckAsync(CancellationToken cancellationToken = default) =>
        RunAsync(Check, DefaultTimeout, cancellationToken);

    private static IReadOnlyList<string> Check(Operation operation)
    {
        var root = FindWindow().Root;
        var bots = BotItems(root).Select(item => BotName(item.Current.Name)).ToArray();
        var results = new List<string> { "OK: Grok Bot window" };
        void Report(string control, bool found, string detail = "") =>
            results.Add($"{(found ? "OK" : "Missing")}: {control}{detail}");

        Report("Bot list", bots.Length > 0, bots.Length > 0 ? $" ({bots.Length} bots)" : "");
        Report("Conversation heading", IsActive(root, "") is not null);
        Report("Conversation transcript", Find(root, TranscriptName) is not null);
        Report("Prompt composer", Find(root, "Prompt", ControlType.Edit) is not null);
        Report("Send button", Find(root, "Send message", ControlType.Button) is not null
            || root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Any(button => HasClass(button, "sand-prompt-send")),
            " (may be hidden while the composer is empty)");
        return results;
    }

    private static Task<T> RunAsync<T>(
        Func<Operation, T> run,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var operation = new Operation(timeout, cancellationToken);
        return Task.Run(() =>
        {
            using var mutex = new Mutex(false, MutexName);
            bool acquired = false;
            try
            {
                while (!acquired)
                {
                    try { acquired = mutex.WaitOne(operation.NextWait()); }
                    catch (AbandonedMutexException) { acquired = true; }
                }

                operation.Check();
                return run(operation);
            }
            catch (Exception error) when (error is ElementNotAvailableException or COMException
                or ElementNotEnabledException)
            {
                throw new GrokBotException(operation.Submitted
                    ? "The Grok Bot interface changed after submission. Check the conversation before retrying."
                    : "The Grok Bot interface became unavailable.", error);
            }
            finally
            {
                if (acquired)
                    mutex.ReleaseMutex();
            }
        }, cancellationToken);
    }

    private static GrokBotReply Ask(string prompt, string requestedBot, Operation operation)
    {
        var window = FindWindow();
        var root = window.Root;
        var bots = FindBots(root, operation);
        var matches = bots.Where(candidate =>
            string.Equals(candidate.Name, requestedBot, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.AccessibleName, requestedBot, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1)
            throw new GrokBotException(matches.Length == 0
                ? $"Grok Bot has no bot named '{requestedBot}'."
                : $"More than one Grok Bot matches '{requestedBot}'.");

        var bot = matches[0];
        var existingComposer = Find(root, "Prompt", ControlType.Edit);
        if (existingComposer is not null)
            RequireEmpty(existingComposer);
        RequireIdle(root);
        bool switched = IsActive(root, bot.Name) != true;
        if (switched)
            Invoke(bot.Button, "select the bot");

        var composer = operation.Until(() => IsActive(root, bot.Name) == true
            ? Find(root, "Prompt", ControlType.Edit)
            : null);
        RequireEmpty(composer);
        RequireIdle(root);

        var transcript = Find(root, TranscriptName);
        if (transcript?.TryGetCurrentPattern(ScrollPattern.Pattern, out var scroll) == true)
        {
            var pattern = (ScrollPattern)scroll;
            if (pattern.Current.VerticallyScrollable && pattern.Current.VerticalScrollPercent < 100)
            {
                pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
                operation.Pause();
            }
        }

        if (switched)
            WaitForTranscript(root, bot.Name, operation);
        var baseline = ReadTranscript(root).Select(message => message.Id).ToHashSet();
        operation.Check();
        nint previousWindow = DesktopInput.GetForegroundWindowHandle();
        try
        {
            DesktopInput.Focus(window.Handle, composer);
            operation.Until(() => composer.Current.HasKeyboardFocus ? composer : null);
            RequireEmpty(composer);
            DesktopInput.Type(window.Handle, composer, prompt, operation.Check);

            var send = operation.Until(() =>
            {
                if (IsActive(root, bot.Name) == false)
                    throw new GrokBotException("The selected bot changed while writing the prompt.");
                var current = Find(root, "Prompt", ControlType.Edit);
                if (current is null || Canonical(ComposerValue(current)) != Canonical(prompt))
                    return null;
                var button = Find(root, "Send message", ControlType.Button);
                return button?.Current.IsEnabled == true ? button : null;
            });

            operation.Check();
            RequireIdle(root);
            operation.Submitted = true;
            Invoke(send, "send the message");
            return WaitForReply(root, bot.Name, prompt, baseline, operation);
        }
        catch (Exception error) when (!operation.Submitted)
        {
            if (!ClearBridgeDraft(composer, prompt))
                throw new GrokBotException(
                    $"{error.Message} A partial draft from the bridge may remain in the Grok Bot composer.", error);
            throw;
        }
        finally
        {
            DesktopInput.RestoreForeground(previousWindow, window.Handle);
        }
    }

    // Clears text the bridge typed if it failed before sending. Returns false if a draft may remain.
    private static bool ClearBridgeDraft(AutomationElement composer, string prompt)
    {
        try
        {
            string value = Canonical(ComposerValue(composer));
            if (value.Length == 0)
                return true;
            if (!Canonical(prompt).StartsWith(value, StringComparison.Ordinal))
                return true;
            if (!composer.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                || ((ValuePattern)pattern).Current.IsReadOnly)
                return false;
            ((ValuePattern)pattern).SetValue("");
            return string.IsNullOrWhiteSpace(ComposerValue(composer));
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException
            or COMException or GrokBotException)
        {
            return false;
        }
    }

    private static GrokBotReply WaitForReply(
        AutomationElement root,
        string bot,
        string prompt,
        HashSet<string> baseline,
        Operation operation)
    {
        string? sentId = null;
        List<Message> knownReplies = [];
        string? stableReply = null;
        var stable = Stopwatch.StartNew();
        string expected = Canonical(prompt);
        while (true)
        {
            operation.Check();
            try
            {
                if (IsActive(root, bot) == false)
                    throw new GrokBotException(
                        "The selected bot changed after submission. Check the conversation before retrying.");

                var messages = ReadTranscript(root);
                var newUserMessages = messages.Where(message => message.Author == "You"
                    && !baseline.Contains(message.Id)).ToArray();
                if (newUserMessages.Length > 1 ||
                    (newUserMessages.Length == 1 && Canonical(newUserMessages[0].Body) != expected))
                {
                    throw new GrokBotException(
                        "The transcript changed after submission. Check the conversation before retrying.");
                }

                sentId ??= newUserMessages.SingleOrDefault()?.Id;
                int sentIndex = messages.FindIndex(message => message.Id == sentId);
                var replies = CollectReplies(messages, sentIndex, sentId, bot, baseline, knownReplies);
                if (replies.Count > 0)
                    knownReplies = replies;
                string? reply = replies.Count == 0
                    ? null
                    : string.Join("\n\n", replies.Select(message => message.Body));
                if (FindReplyError(messages, sentIndex, sentId, baseline) is string failure)
                    throw new GrokBotException(
                        $"Grok Bot reported an error after submission: {failure}. Check the conversation before retrying.");
                var composer = Find(root, "Prompt", ControlType.Edit);
                if (reply is null || IsGenerating(root, bot) || composer is null
                    || !string.IsNullOrWhiteSpace(ComposerValue(composer)))
                {
                    stableReply = null;
                    stable.Restart();
                }
                else if (reply != stableReply)
                {
                    stableReply = reply;
                    stable.Restart();
                }
                else if (stable.Elapsed >= ReplyStability)
                {
                    return new GrokBotReply(bot, reply);
                }
            }
            catch (ElementNotAvailableException)
            {
                stableReply = null;
                stable.Restart();
            }

            operation.Pause();
        }
    }

    private static (nint Handle, AutomationElement Root) FindWindow()
    {
        var processes = Process.GetProcessesByName("Grok Bot");
        try
        {
            var handles = processes.Where(process => process.MainWindowTitle == "Grok Bot")
                .Select(process => process.MainWindowHandle).Where(handle => handle != 0).ToArray();
            return handles.Length switch
            {
                1 => (handles[0], AutomationElement.FromHandle(handles[0])),
                0 => throw new GrokBotException("Open the Grok Bot desktop app in this Windows session."),
                _ => throw new GrokBotException("More than one Grok Bot window is open.")
            };
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static Bot[] FindBots(AutomationElement root, Operation operation)
    {
        Bot[]? previous = null;
        var unchanged = Stopwatch.StartNew();
        return operation.Until(() =>
        {
            var bots = BotItems(root)
                .Where(button => !string.IsNullOrWhiteSpace(button.Current.Name))
                .Select(button => new Bot(BotName(button.Current.Name), button.Current.Name, button)).ToArray();
            if (bots.Length == 0)
                return null;

            // Wait until the list stops changing so a partially loaded sidebar is not used.
            if (previous is null || !previous.Select(bot => bot.AccessibleName).SequenceEqual(
                bots.Select(bot => bot.AccessibleName)))
            {
                previous = bots;
                unchanged.Restart();
                return null;
            }

            return unchanged.Elapsed >= ListStability ? bots : null;
        });
    }

    // Returns null while the conversation heading is missing, for example while a conversation loads.
    private static bool? IsActive(AutomationElement root, string bot)
    {
        var heading = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "sand-conversation-heading"))
            ?? root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group))
                .Cast<AutomationElement>().FirstOrDefault(element => HasClass(element, "sand-chat-header"));
        return string.IsNullOrWhiteSpace(heading?.Current.Name) ? null : heading.Current.Name == bot;
    }

    private static void WaitForTranscript(AutomationElement root, string bot, Operation operation)
    {
        string? previous = null;
        var unchanged = Stopwatch.StartNew();
        operation.Until(() =>
        {
            var transcript = Find(root, TranscriptName);
            if (IsActive(root, bot) != true || transcript is null || Find(root, "Prompt", ControlType.Edit) is null)
            {
                previous = null;
                return null;
            }

            string signature = string.Join("\n", ReadTranscript(root).Select(message => message.Id));
            if (signature != previous)
            {
                previous = signature;
                unchanged.Restart();
                return null;
            }

            return unchanged.Elapsed >= ListStability ? transcript : null;
        });
    }

    private static List<Message> CollectReplies(
        List<Message> messages,
        int sentIndex,
        string? sentId,
        string bot,
        HashSet<string> baseline,
        List<Message> knownReplies)
    {
        bool IsReply(Message message) => message.Author == bot && !baseline.Contains(message.Id)
            && !string.IsNullOrWhiteSpace(message.Body);

        if (sentIndex >= 0)
            return messages.Skip(sentIndex + 1).Where(IsReply).ToList();
        if (sentId is null || knownReplies.Count == 0)
            return [];

        // The sent prompt scrolled out of the virtualized transcript; continue from the replies already seen.
        var knownIds = knownReplies.Select(message => message.Id).ToHashSet();
        int first = messages.FindIndex(message => knownIds.Contains(message.Id));
        return first < 0
            ? knownReplies
            : messages.Skip(first).Where(message => knownIds.Contains(message.Id) || IsReply(message)).ToList();
    }

    private static string? FindReplyError(List<Message> messages, int sentIndex, string? sentId, HashSet<string> baseline)
    {
        if (sentId is null)
            return null;
        var candidates = sentIndex >= 0
            ? messages.Skip(sentIndex + 1)
            : messages.Where(message => !baseline.Contains(message.Id));
        return candidates.Where(message => !baseline.Contains(message.Id) && message.Author != "You")
            .Select(message => message.Body)
            .FirstOrDefault(body => body.Length <= 300 && Regex.IsMatch(body,
                @"\b(something went wrong|an error occurred|(failed|unable) to (generate|respond|send|load)"
                + @"|response failed|couldn['’]t generate|could not generate|try again later)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static List<Message> ReadTranscript(AutomationElement root)
    {
        var transcript = Find(root, TranscriptName);
        var result = new List<Message>();
        if (transcript is null)
            return result;
        var groups = transcript.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group));
        var authors = BotNames(root).Append("You").Distinct().OrderByDescending(name => name.Length).ToArray();
        var rows = groups.Cast<AutomationElement>().ToArray();
        bool wrapped = rows.Any(row => HasClass(row, "sand-virtual-transcript__row"));
        foreach (AutomationElement row in rows)
        {
            AutomationElement? article;
            if (wrapped && HasClass(row, "sand-virtual-transcript__row"))
            {
                article = row.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group))
                    .Cast<AutomationElement>().FirstOrDefault(element => HasClass(element, "sand-message"));
            }
            else
            {
                // Newer app versions expose each message directly, without a row wrapper.
                article = !wrapped && HasClass(row, "sand-message") ? row : null;
            }

            if (article is null)
                continue;
            var author = article.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))?.Current.Name;
            if (string.IsNullOrWhiteSpace(author) || !article.Current.Name.StartsWith(author, StringComparison.Ordinal))
                author = authors.FirstOrDefault(name => article.Current.Name.StartsWith(name + " ", StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(author) || !article.Current.Name.StartsWith(author, StringComparison.Ordinal))
                continue;
            string text = article.Current.Name[author.Length..].Trim();
            result.Add(new Message(string.Join(".", row.GetRuntimeId()), author, text));
        }

        return result;
    }

    private static bool HasClass(AutomationElement element, string cssClass) =>
        element.Current.ClassName.Split(' ').Contains(cssClass, StringComparer.Ordinal);

    private static AutomationElement? Find(AutomationElement? root, string name, ControlType? type = null)
    {
        Condition condition = new PropertyCondition(AutomationElement.NameProperty, name);
        if (type is not null)
            condition = new AndCondition(condition,
                new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        return root?.FindFirst(TreeScope.Descendants, condition);
    }

    private static string ComposerValue(AutomationElement composer)
    {
        if (composer.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
            return ((ValuePattern)pattern).Current.Value;
        throw new GrokBotException("Windows accessibility could not read the Grok Bot composer.");
    }

    private static void RequireEmpty(AutomationElement composer)
    {
        if (!string.IsNullOrWhiteSpace(ComposerValue(composer)))
            throw new GrokBotException("The Grok Bot composer already contains a draft. Clear it before using the bridge.");
    }

    private static bool IsGenerating(AutomationElement root, string? bot = null) =>
        Find(root, "Stop generating", ControlType.Button) is not null
        || Find(root, "Stop response", ControlType.Button) is not null
        || Find(root, "Stop", ControlType.Button) is not null
        || Find(root, "Cancel response", ControlType.Button) is not null
        || BotItems(root).Any(item => item.Current.Name.Split(", ").Skip(1).Contains("Working", StringComparer.Ordinal)
            && (bot is null || string.Equals(BotName(item.Current.Name), bot, StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<AutomationElement> BotItems(AutomationElement root) =>
        Find(Find(root, "Bots"), "Bot list")?.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
            .Cast<AutomationElement>().Where(button => HasClass(button, "sand-agent-item")) ?? [];

    private static IEnumerable<string> BotNames(AutomationElement root) =>
        BotItems(root).Select(item => BotName(item.Current.Name)).Where(name => !string.IsNullOrWhiteSpace(name));

    // Sidebar items append status text, for example "Local, Unread activity, Working" or "Pip, Main Bot".
    private static string BotName(string name)
    {
        string[] suffixes = [", Main Bot", ", Unread activity", ", Working"];
        for (bool stripped = true; stripped;)
        {
            stripped = false;
            foreach (string suffix in suffixes)
            {
                if (name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    name = name[..^suffix.Length];
                    stripped = true;
                }
            }
        }

        return name;
    }

    private static void RequireIdle(AutomationElement root)
    {
        if (IsGenerating(root))
            throw new GrokBotException("Wait for Grok Bot to finish its current reply.");
    }

    private static void Invoke(AutomationElement button, string action)
    {
        if (!button.Current.IsEnabled || !button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            throw new GrokBotException($"The app did not expose an enabled control to {action}.");
        ((InvokePattern)pattern).Invoke();
    }

    private static string Canonical(string value) => Regex.Replace(value.Trim(), @"\s+", " ");

    private sealed record Bot(string Name, string AccessibleName, AutomationElement Button);
    private sealed record Message(string Id, string Author, string Body);

    private sealed class Operation(TimeSpan timeout, CancellationToken cancellationToken)
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        public bool Submitted { get; set; }

        public void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (clock.Elapsed >= timeout)
                throw new TimeoutException(Submitted
                    ? "Timed out after submission. Check the Grok Bot conversation before retrying."
                    : "Timed out waiting for the Grok Bot desktop app.");
        }

        public TimeSpan NextWait()
        {
            Check();
            return TimeSpan.FromMilliseconds(Math.Clamp((timeout - clock.Elapsed).TotalMilliseconds, 0, 200));
        }

        public void Pause()
        {
            cancellationToken.WaitHandle.WaitOne(NextWait());
            Check();
        }

        public T Until<T>(Func<T?> read) where T : class
        {
            while (true)
            {
                Check();
                T? value = null;
                try { value = read(); }
                catch (ElementNotAvailableException) { }
                if (value is not null)
                    return value;
                Pause();
            }
        }
    }
}
