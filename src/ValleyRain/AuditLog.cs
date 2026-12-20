#pragma warning disable SYSLIB0050

using System;
using System.IO;
using System.Text;

namespace ValleyRain
{
    /// <summary>Append-only audit trail for mutating dashboard requests.</summary>
    internal static class AuditLog
    {
        private static readonly object Sync = new();

        public static void Write(string actor, string action, string detail)
        {
            if (!ServerConfig.Current.Logging.Audit)
                return;

            try
            {
                string directory = Log.LogDirectory;
                if (string.IsNullOrWhiteSpace(directory))
                    directory = InstanceContext.Resolve("logs");

                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"audit-{DateTime.Now:yyyyMMdd}.log");
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {actor}  {action}  {Sanitize(detail)}{Environment.NewLine}";

                lock (Sync)
                {
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch
            {
            }
        }

        private static string Sanitize(string text) =>
            (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
