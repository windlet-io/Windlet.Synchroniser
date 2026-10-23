using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

/// <summary>
/// What a person waits for is their COMMAND's handling to end (the owner, 2026-10-08, Synion.Docs#83): its steps are the events it raised,
/// in order; a long step is told again while the checks read it still going; and how long the rest is likely to take is read from how long
/// the same command took before, in the nearest shape. Pure: the service loads and stores the documents, this decides.
/// </summary>
public static class Handlings
{
    public const string Running = "running", Completed = "completed", Failed = "failed";
    /// <summary>The finished runs kept per command and drawer, newest last.</summary>
    public const int RunsKept = 50;
    /// <summary>The runs an estimate reads at most: the newest of the nearest shape.</summary>
    public const int RunsRead = 20;

    public static HandlingFacts Begin(string command, DateTime startedAt) => new() { Command = command, Status = Running, StartedAt = startedAt };

    /// <summary>
    /// A step: the event that told it, when, the panel it is about, and the key runs are compared by. Told twice (a replayed fold) it is kept
    /// once. A step is newer than any "still" reading, which it clears.
    /// </summary>
    public static bool Step(HandlingFacts h, string eventName, DateTime at, int? index = null, string? key = null)
    {
        if (h.Steps.Any(s => s.Event == eventName && s.Index == index)) return false;
        h.Steps.Add(new HandlingStep { Event = eventName, At = at, Index = index, Key = key ?? eventName });
        h.Still = null;
        return true;
    }

    /// <summary>
    /// A check read the command still going (StillWaitingForGpu, StudioStillSettingUp, StillDrawing): the latest reading, until the next
    /// step. False when it is no news: the handling is over, or the reading is older than the one kept or than the last step.
    /// </summary>
    public static bool Still(HandlingFacts h, string eventName, DateTime at)
    {
        if (h.Status != Running || h.Still is { } seen && seen.At > at || h.Steps.Count > 0 && h.Steps[^1].At > at) return false;
        h.Still = new HandlingStill { Event = eventName, At = at };
        return true;
    }

    /// <summary>The ending event: the last step, the outcome, and no estimate any more.</summary>
    public static void End(HandlingFacts h, string eventName, DateTime at, string status)
    {
        Step(h, eventName, at);
        Close(h, at, status);
    }

    /// <summary>The outcome when the last step was already told (a voice take ends with its last scene's own event): no step added.</summary>
    public static void Close(HandlingFacts h, DateTime at, string status)
    {
        h.Status = status; h.EndedAt = at; h.Still = null; h.Estimate = null;
    }

    /// <summary>A finished handling as a run the next estimates read: its shape, its size, how long it took and when each step came.</summary>
    public static HandlingRun RunOf(HandlingFacts h, string shape, int size) => new()
    {
        StartedAt = h.StartedAt, Shape = shape, Size = size, Seconds = Seconds((h.EndedAt ?? h.StartedAt) - h.StartedAt),
        Steps = h.Steps.Select(s => new HandlingRunStep { Key = s.Key ?? s.Event, At = Seconds(s.At - h.StartedAt) }).ToList()
    };

    /// <summary>
    /// A run kept, the oldest let go past <see cref="RunsKept"/>. A run already kept is not kept again: every start of the Synchroniser
    /// replays the events from the first onto the documents it already holds, and each completed handling ends a second time.
    /// </summary>
    public static void Keep(List<HandlingRun> history, HandlingRun run)
    {
        if (run.StartedAt is { } started && history.Any(r => r.StartedAt == started && r.Shape == run.Shape && r.Size == run.Size && r.Seconds == run.Seconds)) return;
        history.Add(run);
        if (history.Count > RunsKept) history.RemoveRange(0, history.Count - RunsKept);
    }

    /// <summary>The runs an estimate reads: the same shape as this one when there are any, the nearest size among them, newest first, at most <see cref="RunsRead"/>.</summary>
    public static IReadOnlyList<HandlingRun> Nearest(IReadOnlyList<HandlingRun> history, string shape, int size)
    {
        var pool = history.Where(r => r.Shape == shape).ToList();
        if (pool.Count == 0) pool = [.. history];
        if (pool.Count == 0) return [];
        var nearest = pool.Min(r => Math.Abs(r.Size - size));
        return pool.Where(r => Math.Abs(r.Size - size) == nearest).Reverse().Take(RunsRead).ToList();
    }

    /// <summary>
    /// How long the rest is likely to take, at the latest fact. The runs that reached the same step and stayed in it at least as long as this
    /// one has are the ones it is still like, and the rest is the middle of what was left of them: a cold start's wait soon leaves only the
    /// cold starts to compare with. Past every one of them it is taking longer than usual, and no number is made up. A step no run reached
    /// compares the whole times. No runs, or the handling over: no estimate.
    /// </summary>
    public static HandlingEstimate? Estimate(HandlingFacts h, IReadOnlyList<HandlingRun> runs, DateTime at)
    {
        if (h.Status != Running || runs.Count == 0) return null;
        var elapsed = Math.Max(0, Seconds(at - h.StartedAt));
        var typical = Median(runs.Select(r => r.Seconds));
        var upTo = runs.Max(r => r.Seconds);
        var last = h.Steps.LastOrDefault();
        var key = last?.Key ?? last?.Event;
        var inStep = last is null ? elapsed : Math.Max(0, Seconds(at - last.At));
        var having = runs.Select(r => (Run: r, I: key is null ? -1 : r.Steps.FindIndex(s => s.Key == key))).Where(x => x.I >= 0).ToList();
        int? remaining;
        if (having.Count == 0)
            remaining = elapsed <= upTo ? Math.Max(0, typical - elapsed) : null;
        else
        {
            var like = new List<int>();
            foreach (var (run, i) in having)
            {
                var reached = run.Steps[i].At;
                var next = i + 1 < run.Steps.Count ? run.Steps[i + 1].At : run.Seconds;
                if (next - reached >= inStep) like.Add(Math.Max(0, run.Seconds - reached - inStep));
            }
            remaining = like.Count > 0 ? Median(like) : null;
        }
        return new HandlingEstimate { At = at, Runs = runs.Count, TypicalSeconds = typical, UpToSeconds = upTo, RemainingSeconds = remaining, Longer = remaining is null };
    }

    private static int Seconds(TimeSpan t) => (int)Math.Round(t.TotalSeconds);

    private static int Median(IEnumerable<int> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        return v.Length == 0 ? 0 : v.Length % 2 == 1 ? v[v.Length / 2] : (int)Math.Round((v[v.Length / 2 - 1] + v[v.Length / 2]) / 2.0);
    }
}
