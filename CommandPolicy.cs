// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Text.RegularExpressions;

namespace AutoGAD
{
    internal static class CommandPolicy
    {
        public static string Problem(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return "No command was supplied.";
            if (command.Length > 4096) return "The command exceeds 4096 characters. Split the operation into smaller structured tool calls.";
            if (command.Contains('(') || command.Contains(')') || command.Contains('\u001b') || command.Contains('\u0003'))
                return "AutoLISP expressions and control characters cannot be interrupted safely. Use structured tools or run a reviewed script manually.";
            // Check every token, including later lines, to prevent a script launcher being hidden after another command.
            if (Regex.IsMatch(command, @"(?i)(?:^|\s)['_.-]*(?:SCRIPT|SCRIPTCALL|VLIDE|VLISP|APPLOAD|NETLOAD|VBARUN|VBAIDE|ARX|SHELL|START|LISP|FIND|DWGPROPS|DIALOG)(?=\s|$)"))
                return "Script launchers and modal commands are not supported by run_command. Use a structured tool or run the command manually.";
            return null;
        }
    }
}
