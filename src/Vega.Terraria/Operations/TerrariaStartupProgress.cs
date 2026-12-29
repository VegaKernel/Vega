using static Vega.Contracts.Localization.VegaText;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Terraria.Localization;
using Vega.Contracts.Operations;

namespace Vega.Terraria.Operations;

/// <summary>
/// Observes Terraria's native startup status and arbitrates console ownership
/// once the Terminal UI has initialized successfully.
/// </summary>
public sealed class TerrariaStartupProgress :
    IStartupProgressReader,
    IUnhandledOperationsCommandSink,
    IDisposable
{
    private static readonly Regex PercentagePattern = new(
        @"(?<value>[0-9]+(?:[.,][0-9]+)?)%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IOperationsLogger? logger;

    private StartupProgressSnapshot snapshot = new(
        GetText("Preparing Terraria world"),
        null,
        string.Empty,
        DateTimeOffset.UtcNow);
    private Func<bool>? terminalUiActive;
    private readonly object consoleSync = new();
    private TextWriter? originalOutput;
    private TextWriter? originalError;
    private UiOwnedTextWriter? ownedOutput;
    private UiOwnedTextWriter? ownedError;
    private TextWriter? installedOutput, installedError;
    private Encoding? previousConsoleEncoding;
    private TextWriter? previousEncodedOutput, previousEncodedError;
    private readonly BlockingCollection<string> nativeCommands = new();
    private bool attached;
    private int disposed;

    public TerrariaStartupProgress(IOperationsLogger? logger = null)
    {
        this.logger = logger;
    }

    public void Attach(Func<bool> terminalUiActive)
    {
        ArgumentNullException.ThrowIfNull(terminalUiActive);
        if (attached)
        {
            return;
        }

        this.terminalUiActive = terminalUiActive;
        global::HookEvents.Terraria.Main.set_statusText += OnStatusTextChanged;
        global::HookEvents.Terraria.Main.ReadLineInput += OnReadLineInput;
        global::HookEvents.Terraria.Main.startDedInput += OnDedicatedInputStarting;
        attached = true;
    }

    public StartupProgressSnapshot Read() => Volatile.Read(ref snapshot);

    public event Action? DedicatedInputStarting;

    private void OnDedicatedInputStarting(object? sender, global::HookEvents.Terraria.Main.startDedInputEventArgs args) =>
        DedicatedInputStarting?.Invoke();

    // Zero keeps stdout/stderr interactive while mirroring native lines to the operations log.
    public void ObserveConsole(bool useTerminalEncoding = false)
    {
        lock (consoleSync)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (useTerminalEncoding && ownedOutput is null && OperatingSystem.IsWindows() &&
                !Console.IsOutputRedirected && Console.OutputEncoding.CodePage != Encoding.UTF8.CodePage)
            {
                // The fullscreen renderer positions cells using Unicode widths. A legacy code page
                // substitutes glyphs and leaves the visible controls offset from their mouse targets.
                previousEncodedOutput = Console.Out;
                previousEncodedError = Console.Error;
                var encoding = Console.OutputEncoding;
                try
                {
                    Console.OutputEncoding = new UTF8Encoding(false);
                    previousConsoleEncoding = encoding;
                }
                catch (IOException ex)
                {
                    logger?.Log(OperationsLogLevel.Warning, "terminal-ui", ServerText("Could not select UTF-8 for the Windows console."), ex);
                }
            }
            AcquireConsoleOwnership(0);
        }
    }

    public void AcquireConsoleOwnership(int uiThreadId)
    {
        lock (consoleSync)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (ownedOutput is not null)
            {
                ownedOutput.UiThreadId = uiThreadId;
                ownedError!.UiThreadId = uiThreadId;
                return;
            }

            originalOutput = Console.Out;
            originalError = Console.Error;
            ownedOutput = new UiOwnedTextWriter(
                originalOutput,
                uiThreadId,
                OperationsLogLevel.Information, CaptureNativeOutput);
            ownedError = new UiOwnedTextWriter(
                originalError,
                uiThreadId,
                OperationsLogLevel.Warning, CaptureNativeOutput);
            Console.SetOut(ownedOutput);
            Console.SetError(ownedError);
            installedOutput = Console.Out;
            installedError = Console.Error;
        }
    }

    public void ResumeConsole(bool restartDedicatedInput)
    {
        lock (consoleSync)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            AcquireConsoleOwnership(0);
            if (restartDedicatedInput) nativeCommands.TryAdd(string.Empty);
        }
    }

    private void RestoreConsole()
    {
        UiOwnedTextWriter? output;
        UiOwnedTextWriter? error;
        lock (consoleSync)
        {
            output = ownedOutput;
            error = ownedError;
            if (previousConsoleEncoding is not null)
            {
                try
                {
                    if (Console.OutputEncoding.CodePage == Encoding.UTF8.CodePage) Console.OutputEncoding = previousConsoleEncoding;
                }
                catch (IOException) { /* The console may have been detached during shutdown. */ }
            }
            if (ownedOutput is not null && ReferenceEquals(Console.Out, installedOutput))
            {
                Console.SetOut(previousEncodedOutput ?? originalOutput!);
            }

            if (ownedError is not null && ReferenceEquals(Console.Error, installedError))
            {
                Console.SetError(previousEncodedError ?? originalError!);
            }

            ownedOutput = null;
            ownedError = null;
            originalOutput = null;
            originalError = null;
            installedOutput = installedError = previousEncodedOutput = previousEncodedError = null;
            previousConsoleEncoding = null;
        }

        output?.FlushCaptured();
        error?.FlushCaptured();
    }

    public ValueTask SubmitAsync(
        string commandText,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new ArgumentException(GetText("Command text must not be empty."), nameof(commandText));
        }

        nativeCommands.Add(commandText, cancellationToken);
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        RestoreConsole();
        if (!attached)
        {
            nativeCommands.Dispose();
            return;
        }

        global::HookEvents.Terraria.Main.set_statusText -= OnStatusTextChanged;
        global::HookEvents.Terraria.Main.ReadLineInput -= OnReadLineInput;
        global::HookEvents.Terraria.Main.startDedInput -= OnDedicatedInputStarting;
        DedicatedInputStarting = null;
        terminalUiActive = null;
        attached = false;
        nativeCommands.Dispose();
    }

    private void OnStatusTextChanged(
        object? sender,
        global::HookEvents.Terraria.Main.set_statusTextEventArgs args)
    {
        string rawText = args.value?.Trim() ?? string.Empty;
        Volatile.Write(ref snapshot, new StartupProgressSnapshot(
            ExtractActivity(rawText),
            ParseFraction(rawText),
            rawText,
            DateTimeOffset.UtcNow));
    }

    private static double? ParseFraction(string rawText)
    {
        Match percentage = PercentagePattern.Match(rawText);
        return percentage.Success && double.TryParse(
            percentage.Groups["value"].Value.Replace(',', '.'),
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out double parsed) ? Math.Clamp(parsed / 100d, 0d, 1d) : null;
    }

    private bool IsIntermediateProgress(string line)
    {
        var current = Read();
        if (current.RawText.Length == 0) return false;
        var text = line.AsSpan();
        if (text.StartsWith(": ", StringComparison.Ordinal)) text = text[2..];
        if (text.SequenceEqual(current.RawText)) return current.Fraction is < 1;
        // Saving runs on another thread. The status may have advanced since Main
        // copied the line to oldStatusText immediately before Console.WriteLine.
        string? printed = global::Terraria.Main.oldStatusText;
        return printed is not null && text.SequenceEqual(printed) && ParseFraction(printed) is < 1;
    }

    private void OnReadLineInput(
        object? sender,
        global::HookEvents.Terraria.Main.ReadLineInputEventArgs args)
    {
        if (terminalUiActive?.Invoke() == true)
        {
            // Terraria keeps its normal command parser, but its input thread reads
            // from the TUI queue instead of competing for Console.ReadLine.
            args.ContinueExecution = false;
            args.HookReturnValue = nativeCommands.Take();
        }
    }

    private static string ExtractActivity(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return "Loading Terraria world";
        }

        string[] segments = rawText.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string activity = segments.FirstOrDefault(segment => !PercentagePattern.IsMatch(segment)) ?? rawText;
        activity = PercentagePattern.Replace(activity, string.Empty).Trim(' ', '-', ':');
        return string.IsNullOrWhiteSpace(activity) ? "Loading Terraria world" : activity;
    }

    private void CaptureNativeOutput(OperationsLogLevel level, string line)
    {
        // The TUI can switch screen buffers in the middle of an unfinished native line.
        while (line.StartsWith("\u001b[?1049h", StringComparison.Ordinal) ||
               line.StartsWith("\u001b[?1049l", StringComparison.Ordinal))
            line = line[8..];
        if (string.IsNullOrWhiteSpace(line) || line == ": ") return;
        if (level == OperationsLogLevel.Information)
        {
            // Capture also assembles lines split over several writes.
            if (IsConnectionNotice(line)) return;
            // Plain stdout and the TUI progress reader already show intermediate steps.
            if (line.EndsWith('%') && IsIntermediateProgress(line)) return;
        }
        logger?.Log(level, "terraria-console", line);
    }

    // Netplay emits these before a player has joined, including every health probe.
    // Match the native endpoint and the entire message, never arbitrary chat or kick reasons.
    private static bool IsConnectionNotice(string line)
    {
        if (line.Length < 8 || !(char.IsAsciiDigit(line[0]) || line[0] == '[') || line[^1] is not ('.' or '…'))
            return false;
        return Matches("Net.ClientConnecting", " is connecting...") ||
               Matches("Net.ClientLostConnection", " lost connection...");

        bool Matches(string key, string fallback)
        {
            var format = Language.GetTextValue(key);
            ReadOnlySpan<char> suffix = format.StartsWith("{0}", StringComparison.Ordinal) ? format.AsSpan(3) : fallback;
            if (suffix.IsEmpty || !line.AsSpan().EndsWith(suffix, StringComparison.Ordinal)) return false;
            var address = line.AsSpan(0, line.Length - suffix.Length);
            return address.Contains(':') && IPEndPoint.TryParse(address, out _);
        }
    }

    private sealed class UiOwnedTextWriter(
        TextWriter inner,
        int uiThreadId,
        OperationsLogLevel level,
        Action<OperationsLogLevel, string> capture) : TextWriter
    {
        private const int MaxCapturedLineLength = 8_192;
        private readonly object sync = new();
        private readonly StringBuilder pending = new();
        private bool truncated;
        internal volatile int UiThreadId = uiThreadId;

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            Write(value.ToString());
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Write(new string(buffer, index, count));
        }

        public override void Write(string? value)
        {
            int owner = UiThreadId;
            bool ui = Environment.CurrentManagedThreadId == owner;
            if (owner == 0 || ui) inner.Write(value);
            if (!ui) Capture(value);
        }

        public override void WriteLine(string? value)
        {
            // Filter native WriteLine before forwarding to the plain console as well.
            if (level == OperationsLogLevel.Information && Environment.CurrentManagedThreadId != UiThreadId &&
                value is not null && IsConnectionNotice(value)) return;
            Write(value + NewLine);
        }

        public override void Flush()
        {
            int owner = UiThreadId;
            if (owner == 0 || Environment.CurrentManagedThreadId == owner) inner.Flush();
            if (Environment.CurrentManagedThreadId != owner) FlushCaptured();
        }

        public void FlushCaptured()
        {
            string? line = null;
            lock (sync)
            {
                if (pending.Length > 0)
                {
                    line = CompleteLine();
                    pending.Clear();
                    truncated = false;
                }
            }

            if (line is not null)
            {
                capture(level, line);
            }
        }

        private void Capture(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            List<string>? lines = null;
            lock (sync)
            {
                foreach (char character in value)
                {
                    if (character == '\n')
                    {
                        lines ??= [];
                        lines.Add(CompleteLine());
                        pending.Clear();
                        truncated = false;
                    }
                    else if (character != '\r' && pending.Length < MaxCapturedLineLength)
                    {
                        pending.Append(character);
                    }
                    else if (character != '\r')
                    {
                        truncated = true;
                    }
                }
            }

            if (lines is not null)
            {
                foreach (string line in lines)
                {
                    capture(level, line);
                }
            }
        }

        private string CompleteLine() => truncated
            ? $"{pending} ... [truncated]"
            : pending.ToString();
    }
}
