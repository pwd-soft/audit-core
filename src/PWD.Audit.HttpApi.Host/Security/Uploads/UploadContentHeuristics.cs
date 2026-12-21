using System;
using System.Text.RegularExpressions;

namespace PWD.Audit.Security.Uploads
{
    /// <summary>
    /// Best-effort server-side content heuristics for text formats. This is a
    /// defense-in-depth layer on top of format validation and ClamAV; it is
    /// intentionally conservative and can reject unusual legitimate files.
    /// </summary>
    public static class UploadContentHeuristics
    {
        private static readonly Regex UnicodeEscapeRegex = new Regex(
            @"\\u([0-9a-fA-F]{4})",
            RegexOptions.Compiled);

        private static readonly Regex BlockCommentRegex = new Regex(
            @"/\*.*?\*/",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex WhitespaceRegex = new Regex(
            @"\s+",
            RegexOptions.Compiled);

        // Markers are matched against lower-case text with comments removed,
        // Unicode escapes decoded, and whitespace collapsed.
        private static readonly string[] SuspiciousMarkers =
        {
            "<%@",
            "runat=\"server\"",
            "runat='server'",
            "aspnet_isapi.dll",
            "system.diagnostics.process",
            "processstartinfo",
            "process.startinfo",
            "cmd.exe",
            "powershell.exe",
            "request.binaryread",
            "assembly.load",
            "reflection.assembly",
            "getmethod(\"load\"",
            "createinstance(",
            "response.write(",
            "request[\"cmd\"]",
            "system.security.cryptography.rijndaelmanaged",
            "eval($_",
            "base64_decode(",
            "shell_exec(",
            "passthru("
        };

        public static bool ContainsSuspiciousServerSideContent(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            var normalized = UnicodeEscapeRegex.Replace(
                content,
                match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
            normalized = BlockCommentRegex.Replace(normalized, string.Empty);
            var compact = WhitespaceRegex.Replace(normalized, string.Empty).ToLowerInvariant();

            foreach (var marker in SuspiciousMarkers)
            {
                if (compact.IndexOf(marker, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
