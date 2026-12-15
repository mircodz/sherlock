using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Sherlock.Core.Collection;

public enum RunMode
{
    None,
    Sample,
    Profile,
    Correlate,
}

public enum ProfilerLogLevel
{
    Trace,
    Info,
    Warning,
    Error,
    Off,
}

/// <summary>A CLI-side timed snapshot trigger parsed from <c>--snapshot-on</c> (e.g. <c>+10s</c> or <c>every:30s</c>).</summary>
public sealed record TimerTrigger(string Spec, TimeSpan Interval, bool Repeat);

public sealed record RunOptions
{
    public required IReadOnlyList<string> Command { get; init; }
    public RunMode Mode { get; init; } = RunMode.None;
    public bool CollectChildren { get; init; }
    public IReadOnlyList<string> IncludeProcesses { get; init; } = [];
    public string? SnapshotOn { get; init; }
    public string? OutputDirectory { get; init; }
    public string? ProfilerPath { get; init; }
    public ProfilerLogLevel ProfilerLogLevel { get; init; } = ProfilerLogLevel.Warning;

    public bool IsSampling => Mode == RunMode.Sample;
    public bool Correlate => Mode == RunMode.Correlate;
    public bool HasProcessFilter => IncludeProcesses.Count > 0;
    public bool HasProfilerTriggers => ProfilerTriggers.Count > 0;
    public bool NeedsProfiler =>
        Mode is RunMode.Profile or RunMode.Correlate ||
        CollectChildren ||
        HasProcessFilter ||
        HasProfilerTriggers ||
        ProfilerPath is not null;

    public IReadOnlyList<TimerTrigger> TimerTriggers => ParseTriggers(SnapshotOn, validate: false).Timers;
    public IReadOnlyList<string> ProfilerTriggers => ParseTriggers(SnapshotOn, validate: false).Profiler;
    public string? ProfilerSnapshotOn => ProfilerTriggers.Count == 0 ? null : string.Join(';', ProfilerTriggers);

    public bool SnapshotOnExit =>
        ProfilerTriggers.Any(value => value.Equals("exit", StringComparison.OrdinalIgnoreCase));

    public void Validate()
    {
        if (Command is null || Command.Count == 0 || string.IsNullOrWhiteSpace(Command[0]))
        {
            throw new ArgumentException("Run command cannot be empty.", nameof(Command));
        }
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentException("Run mode must be none, sample, profile, or correlate.", nameof(Mode));
        }
        if (!Enum.IsDefined(ProfilerLogLevel))
        {
            throw new ArgumentException("Profiler log level must be trace, info, warning, error, or off.", nameof(ProfilerLogLevel));
        }
        ArgumentNullException.ThrowIfNull(IncludeProcesses);
        foreach (string pattern in IncludeProcesses)
        {
            if (string.IsNullOrWhiteSpace(pattern) ||
                pattern.Any(c => c < ' ' || c == '\x7f' || c is '/' or '\\'))
            {
                throw new ArgumentException("--include-process requires a nonempty filename glob without paths or control characters.", nameof(IncludeProcesses));
            }
        }

        (_, List<string> profilerTriggers) = ParseTriggers(SnapshotOn, validate: true);
        if (Mode == RunMode.Sample)
        {
            if (profilerTriggers.Count > 0)
            {
                throw new ArgumentException(
                    $"Event triggers ({string.Join(", ", profilerTriggers)}) require --mode profile or --mode correlate; use timer triggers (+10s, every:30s) with --mode sample.",
                    nameof(SnapshotOn));
            }
            if (HasProcessFilter)
            {
                throw new ArgumentException("--include-process requires --mode profile or --mode correlate.", nameof(IncludeProcesses));
            }
            if (CollectChildren)
            {
                throw new ArgumentException("--children requires --mode profile or --mode correlate.", nameof(CollectChildren));
            }
        }
    }

    /// <summary>Parses a human duration like <c>500ms</c>, <c>10s</c>, <c>2m</c>, or <c>1h</c>.</summary>
    public static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        double scaleSeconds;
        ReadOnlySpan<char> number;
        if (span.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            scaleSeconds = 0.001;
            number = span[..^2];
        }
        else if (span.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            scaleSeconds = 1;
            number = span[..^1];
        }
        else if (span.EndsWith("m", StringComparison.OrdinalIgnoreCase))
        {
            scaleSeconds = 60;
            number = span[..^1];
        }
        else if (span.EndsWith("h", StringComparison.OrdinalIgnoreCase))
        {
            scaleSeconds = 3600;
            number = span[..^1];
        }
        else
        {
            return false;
        }

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) || value <= 0)
        {
            return false;
        }
        double seconds = value * scaleSeconds;
        if (seconds > TimeSpan.MaxValue.TotalSeconds)
        {
            return false;
        }
        duration = TimeSpan.FromSeconds(seconds);
        return duration > TimeSpan.Zero;
    }

    private static (List<TimerTrigger> Timers, List<string> Profiler) ParseTriggers(string? snapshotOn, bool validate)
    {
        var timers = new List<TimerTrigger>();
        var profiler = new List<string>();
        if (string.IsNullOrWhiteSpace(snapshotOn))
        {
            return (timers, profiler);
        }

        foreach (string token in snapshotOn.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.StartsWith('+'))
            {
                if (TryParseDuration(token[1..], out TimeSpan delay))
                {
                    timers.Add(new TimerTrigger(token, delay, Repeat: false));
                }
                else if (validate)
                {
                    throw new ArgumentException($"Invalid timer trigger '{token}'. Use a positive duration like +10s, +500ms, or +2m.", nameof(SnapshotOn));
                }
            }
            else if (token.StartsWith("every:", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseDuration(token["every:".Length..], out TimeSpan interval))
                {
                    timers.Add(new TimerTrigger(token, interval, Repeat: true));
                }
                else if (validate)
                {
                    throw new ArgumentException($"Invalid repeating timer trigger '{token}'. Use a positive duration like every:30s or every:2m.", nameof(SnapshotOn));
                }
            }
            else
            {
                profiler.Add(token);
            }
        }

        return (timers, profiler);
    }
}
