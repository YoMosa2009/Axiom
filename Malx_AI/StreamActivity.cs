using System;
using System.Threading;

namespace Malx_AI
{
    /// <summary>
    /// Lets a caller see that a streamed reply is still moving (answer text, reasoning or
    /// tool-call arguments), without threading a callback through every transport overload.
    /// </summary>
    /// <remarks>
    /// Agent turns used a fixed 3-minute deadline. A Hybrid Local model at Ultra effort thinks
    /// for minutes and writes whole files at ~30 tok/s, so healthy turns were killed mid-write
    /// (owner logs, 2026-11-23: three runs stopped at exactly 180 s). The agent now stops a turn
    /// only after a long silence, which needs to know when the stream last moved.
    /// </remarks>
    internal static class StreamActivity
    {
        private static readonly AsyncLocal<Action?> Listener = new();

        /// <summary>Calls <paramref name="onActivity"/> for every streamed chunk until disposed.</summary>
        public static IDisposable Use(Action onActivity)
        {
            Action? previous = Listener.Value;
            Listener.Value = onActivity;
            return new Restore(previous);
        }

        /// <summary>Called by the transport whenever a chunk arrives.</summary>
        public static void Ping()
        {
            try { Listener.Value?.Invoke(); }
            catch { /* a listener failure must never break the stream */ }
        }

        private sealed class Restore(Action? previous) : IDisposable
        {
            public void Dispose() => Listener.Value = previous;
        }
    }

    /// <summary>
    /// Lets a caller watch a streamed reply's reasoning as it arrives, so a model that thinks for
    /// minutes shows its thinking live instead of a bare "Thinking 280s" (owner run, 2026-12-16:
    /// a 5-minute thinking turn looked stalled and was stopped).
    /// </summary>
    /// <summary>
    /// How long one write_file or append_file call may keep streaming before the transport stops it
    /// and returns what arrived, so its complete lines can be kept (see <see cref="Agent.PartialFileWrite"/>).
    /// A limit in time, not size: a fast model writing a large file is never stopped, only one that
    /// would otherwise spend minutes on a single call and then lose it all. Set per agent turn.
    /// </summary>
    internal static class WriteTimeCap
    {
        private static readonly AsyncLocal<TimeSpan> Cap = new();

        public static TimeSpan Current => Cap.Value;

        public static IDisposable Use(TimeSpan limit)
        {
            TimeSpan previous = Cap.Value;
            Cap.Value = limit;
            return new Restore(previous);
        }

        public static bool Exceeded(string toolName, TimeSpan writing)
            => Cap.Value > TimeSpan.Zero
               && writing > Cap.Value
               && (string.Equals(toolName, "write_file", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(toolName, "append_file", StringComparison.OrdinalIgnoreCase));

        private sealed class Restore(TimeSpan previous) : IDisposable
        {
            public void Dispose() => Cap.Value = previous;
        }
    }

    internal static class ReasoningStream
    {
        private static readonly AsyncLocal<Action<string>?> Listener = new();

        public static IDisposable Use(Action<string> onReasoning)
        {
            Action<string>? previous = Listener.Value;
            Listener.Value = onReasoning;
            return new Restore(previous);
        }

        /// <summary>Called by the transport with each new piece of reasoning.</summary>
        public static void Report(string delta)
        {
            if (string.IsNullOrEmpty(delta))
                return;
            try { Listener.Value?.Invoke(delta); }
            catch { /* a listener failure must never break the stream */ }
        }

        private sealed class Restore(Action<string>? previous) : IDisposable
        {
            public void Dispose() => Listener.Value = previous;
        }
    }

    /// <summary>
    /// How long an agent turn may run. A turn is stopped when the model has been silent for
    /// <see cref="Idle"/> (nothing streamed, which on servers that hide thinking or send a tool
    /// call only when complete also covers the wait for the first chunk), or after
    /// <see cref="Total"/> regardless. Both grow with effort: a higher effort asks the model to
    /// think longer, so it must be allowed to.
    /// </summary>
    internal readonly record struct AgentTurnLimits(TimeSpan Idle, TimeSpan Total)
    {
        public static AgentTurnLimits For(EffortLevel effort, bool selfHosted)
        {
            // Self-hosted servers (llama.cpp / Ollama behind a proxy) may not stream reasoning or
            // tool arguments at all, so a long silent stretch is normal there. 8 minutes matches
            // the transport's own first-content deadline for custom-endpoint tool calls.
            TimeSpan idle = selfHosted ? TimeSpan.FromMinutes(8) : TimeSpan.FromMinutes(4);
            TimeSpan total = effort switch
            {
                EffortLevel.Light => TimeSpan.FromMinutes(10),
                EffortLevel.Medium => TimeSpan.FromMinutes(12),
                EffortLevel.High => TimeSpan.FromMinutes(15),
                EffortLevel.ExtraHigh => TimeSpan.FromMinutes(20),
                _ => TimeSpan.FromMinutes(25)
            };
            // How much a turn may think before acting. Some self-hosted models think regardless of
            // the thinking switch; one spent 7.5 minutes (28,000 characters) designing a wind-tunnel
            // simulator at Medium, hit the output limit with no tool call, and started over (owner
            // run, 2026-12-17). Past this budget the turn is stopped and the model is told to act.
            int thinkingChars = effort switch
            {
                EffortLevel.Light => 6_000,
                EffortLevel.Medium => 12_000,
                EffortLevel.High => 20_000,
                EffortLevel.ExtraHigh => 30_000,
                _ => 0
            };
            // The same budget in time, for slow servers: 12,000 characters took over three minutes
            // on a self-hosted model, all of it before the first action of every task.
            TimeSpan thinkingTime = effort switch
            {
                EffortLevel.Light => TimeSpan.FromSeconds(45),
                EffortLevel.Medium => TimeSpan.FromSeconds(90),
                EffortLevel.High => TimeSpan.FromMinutes(3),
                EffortLevel.ExtraHigh => TimeSpan.FromMinutes(5),
                _ => TimeSpan.Zero
            };
            // How long one file write may stream. Kept well inside the turn's total, which would
            // otherwise cancel the write and lose all of it.
            TimeSpan writeTime = effort switch
            {
                EffortLevel.Light => TimeSpan.FromMinutes(2),
                EffortLevel.Medium => TimeSpan.FromMinutes(3),
                EffortLevel.High => TimeSpan.FromMinutes(4),
                _ => TimeSpan.FromMinutes(5)
            };
            if (writeTime > total - TimeSpan.FromMinutes(1))
                writeTime = total - TimeSpan.FromMinutes(1);
            return new AgentTurnLimits(idle, total) { ThinkingChars = thinkingChars, ThinkingTime = thinkingTime, WriteTime = writeTime };
        }

        /// <summary>How long one write_file/append_file call may stream before its complete lines are kept and it is stopped; zero for no limit.</summary>
        public TimeSpan WriteTime { get; init; }

        /// <summary>How long a turn may stream reasoning before it must act; zero for no limit.</summary>
        public TimeSpan ThinkingTime { get; init; }

        /// <summary>Characters of reasoning a turn may stream before it must act; 0 for no limit.</summary>
        public int ThinkingChars { get; init; }

        /// <summary>Plain wording for the run card and the chat when a turn is stopped.</summary>
        public static string Describe(TimeSpan span)
            => span.TotalMinutes >= 1 ? $"{(int)Math.Round(span.TotalMinutes)} minutes" : $"{(int)span.TotalSeconds} seconds";
    }
}
