// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AutoGAD
{
    internal static class VisualSteps
    {
        public const int Limit = 48;
        public const int InspectMs = 95;
        public const int EditMs = 145;
        public const string Guidance =
            "Visual editing is ON. Work quickly, one object at a time. Use query_entities with handle for a known object, " +
            "or a narrow filter for discovery (use next_offset to continue). Draw one entity or modify one handle per call. " +
            "For object colors use modify with action properties. Only change a layer if the user requests it. " +
            "Avoid batches, bulk commands and scripts. Keep the same agent_name. No extra pauses.";

        public static string SizeError(int count) => count <= Limit ? null :
            $"Error: visual editing accepts up to {Limit} objects per request. No changes made. Use smaller sequential requests.";

        // A step has finished (including its commit and lock disposal) before the next
        // delay. Only the host dispatcher may call the CAD delegate. Keep ownership of
        // the outer MCP call until the last step has actually finished.
        public static async Task Run(int count, int delay, Action<Action> post, Func<bool> current,
            Func<int, Task> step, CancellationToken stop, Func<Task, bool> overlapFrame = null)
        {
            for (int i = 0; i < count; i++)
            {
                var index = i;
                var item = new McpDispatch(async () =>
                {
                    stop.ThrowIfCancellationRequested();
                    if (!current()) throw new InvalidOperationException("The drawing or visual editing setting changed.");
                    await step(index);
                    return "";
                });
                using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var deadline = expiry.Token.Register(() => item.CancelBeforeStart("Visual step expired before dispatch."));
                using var shutdown = stop.Register(() => item.CancelBeforeStart("MCP server stopped."));
                post(item.TryStart);
                await item.Completion.ConfigureAwait(false);
                // Multi-object requests keep their full pacing and queue ownership.
                // A stop after the final commit must still report the completed edit.
                var frame = Task.Delay(delay, i + 1 == count ? CancellationToken.None : stop);
                if (count == 1 && overlapFrame?.Invoke(frame) == true) return;
                await frame.ConfigureAwait(false);
            }
        }
    }
}
