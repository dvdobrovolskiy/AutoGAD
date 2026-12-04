// SPDX-License-Identifier: AGPL-3.0-or-later
using System;

namespace AutoGAD
{
    internal static class ToolErrors
    {
        public static bool IsFailure(string result) =>
            (result ?? "").StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
            (result ?? "").StartsWith("Command had problems", StringComparison.OrdinalIgnoreCase) ||
            (result ?? "").Contains("; errors:", StringComparison.OrdinalIgnoreCase) ||
            (result ?? "").Contains("\nErrors (", StringComparison.OrdinalIgnoreCase);

        public static string Describe(string tool, string detail) =>
            "**Tool failed: `" + tool + "`.** " +
            "The operation did not complete successfully. Some changes may already have been applied; " +
            "inspect the drawing before retrying and use AutoCAD Undo if needed. " +
            "For a command waiting at a prompt, press Esc twice. Ask for a smaller operation or correct the input described below.\n\n" +
            "**Diagnostic:** AutoGAD " + Config.Version + " · UTC " + DateTime.UtcNow.ToString("u") + "\n\n" +
            "> " + (detail ?? "No diagnostic was returned.").Replace("\r", "").Replace("\n", "\n> ");
    }
}
