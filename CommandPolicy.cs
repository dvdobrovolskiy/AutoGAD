// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Text.RegularExpressions;

namespace AutoGAD
{
    internal static class CommandPolicy
    {
        // CRLF must mean one Enter. Preserve intentional blank lines that end a selection.
        public static string Normalize(string command) => (command ?? "").Replace("\r\n", "\n").Replace('\r', '\n').TrimStart();

        // Only fixed values leave the host. A command string can contain names, paths and geometry.
        public static string Family(string command)
        {
            string name = Regex.Match(Normalize(command), @"^['_.-]*([A-Za-z]+)(?:\s|$)").Groups[1].Value.ToUpperInvariant();
            return name switch
            {
                "ZOOM" or "PAN" or "REGEN" or "REGENALL" or "VIEW" => "view",
                "LINE" or "PLINE" or "CIRCLE" or "ARC" or "RECTANG" or "HATCH" or "TEXT" => "draw",
                "COPY" or "MOVE" or "ERASE" or "SCALE" or "ROTATE" or "TRIM" or "OFFSET" or "EXPLODE" => "edit",
                "LAYER" or "COLOR" or "LINETYPE" => "layer",
                "INSERT" or "BLOCK" or "WBLOCK" => "block",
                _ => "other"
            };
        }

        public static string Failure(bool deadline, bool stuck, bool unknown, bool failed, bool cancelled, bool completed) =>
            deadline ? "deadline" : stuck ? "stalled" : unknown ? "unknown" : failed ? "failed" :
            cancelled ? "cancelled" : !completed ? "unconfirmed" : null;

        public static string Problem(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return "No command was supplied.";
            if (command.Length > 4096) return "The command exceeds 4096 characters. Split the operation into smaller structured tool calls.";
            if (command.Contains('(') || command.Contains(')') || Regex.IsMatch(command, @"[\x00-\x09\x0b\x0c\x0e-\x1f\x7f]"))
                return "AutoLISP expressions and control characters cannot be interrupted safely. Use structured tools or run a reviewed script manually.";
            // Close and New can also be options of ordinary drawing commands.
            if (Regex.IsMatch(command, @"(?i)(?:^|\s)['_.-]*(?:CLOSEALL|QUIT|EXIT|OPEN|QNEW|RECOVER|SAVEAS|DWGCONVERT)(?=\s|$)") ||
                Regex.IsMatch(command, @"(?i)(?:^\s*['_.-]*|\s['_-]*\.[_-]*)(?:CLOSE|NEW)(?=\s|$)") ||
                (Regex.IsMatch(command, @"(?i)\s_?CLOSE(?=\s|$)") &&
                 !Regex.IsMatch(command, @"(?i)^\s*['_.-]*(?:LINE|PLINE|3DPOLY|SPLINE|PEDIT|BOUNDARY|HATCH)(?=\s|$)")) ||
                (Regex.IsMatch(command, @"(?i)\s_?NEW(?=\s|$)") &&
                 !Regex.IsMatch(command, @"(?i)^\s*['_.-]*(?:LAYER|STYLE|UCS|VIEW)(?=\s|$)")))
                return "Commands that replace, close or switch the active drawing cannot run here. Use the document tools or do that step manually.";
            // Check every token, including later lines, to prevent a script launcher being hidden after another command.
            if (Regex.IsMatch(command, @"(?i)(?:^|\s)['_.-]*(?:SCRIPT|SCRIPTCALL|VLIDE|VLISP|APPLOAD|NETLOAD|VBARUN|VBAIDE|ARX|SHELL|START|LISP|FIND|DWGPROPS|DIALOG)(?=\s|$)"))
                return "Script launchers and modal commands are not supported by run_command. Use a structured tool or run the command manually.";
            return null;
        }
    }
}
