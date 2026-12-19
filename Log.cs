using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Timeular
{
    /// <summary>
    /// Minimal logger: timestamped lines to the console and to Documents\timeular.log.
    /// Everything passes through <see cref="Redact"/> so OAuth secrets never reach the log.
    /// Deliberately free of Windows-only APIs so the Zoho code can be compiled and tested anywhere.
    /// </summary>
    internal static class Log
    {
        private const long MaxLogBytes = 5 * 1024 * 1024;
        private static readonly object sync = new object();
        private static string logFile;

        // Zoho tokens look like "1000.<hex>" or "1000.<hex>.<hex>"
        private static readonly Regex zohoToken = new Regex(@"1000\.[0-9a-fA-F]{8,}(\.[0-9a-fA-F]{8,})?", RegexOptions.Compiled);
        // key/value pairs in JSON, form or query strings: "access_token":"x", refresh_token=x, ...
        private static readonly Regex secretField = new Regex(
            "(\"?(access_token|refresh_token|client_secret|client_id|Zoho-oauthtoken|Authorization)\"?\\s*[:= ]\\s*\"?)([^\"&,\\s}]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Enable the log file in the given directory (normally the user's Documents folder).</summary>
        public static void Init(string directory)
        {
            logFile = Path.Combine(directory, "timeular.log");
        }

        public static void Info(string message) { Write("INFO ", message); }
        public static void Warn(string message) { Write("WARN ", message); }
        public static void Error(string message) { Write("ERROR", message); }
        public static void Error(string message, Exception e)
        {
            Write("ERROR", message + ": " + e.GetType().Name + ": " + e.Message);
        }

        public static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = zohoToken.Replace(text, "1000.***");
            return secretField.Replace(text, "$1***");
        }

        public static string Truncate(string text, int max = 1000)
        {
            if (text == null) return "";
            return text.Length <= max ? text : text.Substring(0, max) + "...(truncated)";
        }

        private static void Write(string level, string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + level + " " + Redact(message);
            lock (sync)
            {
                Console.WriteLine(line);
                if (logFile == null) return;
                try
                {
                    // simple size-based rotation: keep one previous file
                    FileInfo fi = new FileInfo(logFile);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        string old = logFile + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(logFile, old);
                    }
                    File.AppendAllText(logFile, line + Environment.NewLine);
                }
                catch (Exception)
                {
                    // logging must never take the app down
                }
            }
        }
    }
}
