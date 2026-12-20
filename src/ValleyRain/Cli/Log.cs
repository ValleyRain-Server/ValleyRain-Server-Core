using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ValleyRain.Cli
{
    /// <summary>Severity of a log entry, from most to least verbose.</summary>
    public enum LogLevel
    {
        Trace = 0,
        Debug = 1,
        Info = 2,
        Warn = 3,
        Error = 4,
        Fatal = 5,
        Off = 6
    }

    /// <summary>One rendered entry, published for the TUI's log panel.</summary>
    public sealed class LogEntryEventArgs : EventArgs
    {
        public LogEntryEventArgs(LogLevel level, string category, DateTime timestamp, string text)
        {
            Level = level;
            Category = category;
            Timestamp = timestamp;
            Text = text;
        }

        public LogLevel Level { get; }
        public string Category { get; }
        public DateTime Timestamp { get; }

        /// <summary>Fully rendered entry (ANSI colours, possibly multi-line).</summary>
        public string Text { get; }
    }

    /// <summary>One structured entry kept in the in-memory ring buffer (served by <c>/api/logs</c>).</summary>
    public sealed class LogRecord
    {
        public LogRecord(long id, DateTime timestamp, LogLevel level, string category, string message)
        {
            Id = id;
            Timestamp = timestamp;
            Level = level;
            Category = category;
            Message = message;
        }

        public long Id { get; }
        public DateTime Timestamp { get; }
        public LogLevel Level { get; }
        public string Category { get; }
        public string Message { get; }
    }

    /// <summary>One on-disk daily log file.</summary>
    public sealed class LogFileInfo
    {
        public string Name { get; init; } = "";
        public long SizeBytes { get; init; }
        public DateTime ModifiedLocal { get; init; }
    }

    /// <summary>
    /// Structured, coloured, level-filtered console logger.
    ///
    /// Layout of one entry:
    /// <code>
    /// 21:45:01.123  INFO   Config      Loaded configuration from E:\...\config.json
    /// </code>
    /// Continuation lines (multi-line messages, exception stack traces) are indented to the
    /// message column so the timestamp / level / category gutter stays clean.
    /// </summary>
    public static class Log
    {
        private const int CategoryWidth = 10;
        private static readonly int GutterWidth = "HH:mm:ss.fff".Length + 2 + 5 + 2 + CategoryWidth + 1;

        private static readonly string[] CategoryPalette =
        {
            Style.Cyan, Style.Magenta, Style.Blue, Style.BrightCyan,
            Style.BrightMagenta, Style.BrightBlue, Style.Green, Style.BrightGreen
        };

        /// <summary>Entries below this level are discarded.</summary>
        public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;

        /// <summary>True once the level was fixed by a command-line flag or environment variable.</summary>
        public static bool LevelLockedByOverride { get; private set; }

        // ---------------------------------------------------------------- ring buffer / file sink

        private const int MaxRecords = 2000;
        private static readonly object RecordSync = new();
        private static readonly List<LogRecord> _records = new(MaxRecords + 16);
        private static long _nextRecordId = 1;

        private static readonly object FileSync = new();
        private static StreamWriter? _fileWriter;
        private static bool _fileEnabled;
        private static string _fileDirectory = "";
        private static int _fileKeepDays = 7;
        private static DateTime _fileDay;

        /// <summary>Path of the log file currently being written, or empty when file logging is off.</summary>
        public static string CurrentLogFile { get; private set; } = "";

        public static bool FileLoggingEnabled
        {
            get { lock (FileSync) return _fileEnabled; }
        }

        public static bool IsEnabled(LogLevel level) => level >= MinimumLevel && level != LogLevel.Off;

        /// <summary>
        /// Raised for every entry accepted by the filter. The TUI subscribes; plain console
        /// mode ignores it and renders through <see cref="Terminal"/> as before.
        /// </summary>
        public static event Action<LogEntryEventArgs>? EntryWritten;

        public static void Trace(string category, string message) => Write(LogLevel.Trace, category, message);
        public static void Debug(string category, string message) => Write(LogLevel.Debug, category, message);
        public static void Info(string category, string message) => Write(LogLevel.Info, category, message);
        public static void Warn(string category, string message, Exception? exception = null) => Write(LogLevel.Warn, category, message, exception);
        public static void Error(string category, string message, Exception? exception = null) => Write(LogLevel.Error, category, message, exception);
        public static void Fatal(string category, string message, Exception? exception = null) => Write(LogLevel.Fatal, category, message, exception);

        /// <summary>Writes one entry if <paramref name="level"/> passes the filter.</summary>
        public static void Write(LogLevel level, string category, string message, Exception? exception = null)
        {
            if (!IsEnabled(level))
                return;

            DateTime now = DateTime.Now;
            string timestamp = now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var sb = new StringBuilder(128);
            sb.Append(Style.Paint(timestamp, Style.Gray)).Append("  ");
            sb.Append(LevelBadge(level)).Append("  ");
            sb.Append(Style.Paint(category.PadRight(CategoryWidth), CategoryColor(category))).Append(' ');

            string body = exception == null ? message : $"{message}: {exception.Message}";
            string[] lines = body.Replace("\r\n", "\n").Split('\n');
            string indent = new string(' ', GutterWidth);
            string plainBody = BuildPlainBody(body, exception, indent);
            AppendRecord(level, category, now, plainBody);
            AppendToFile(now, level, category, plainBody);

            sb.Append(PaintMessage(level, lines[0]));
            for (int i = 1; i < lines.Length; i++)
                sb.Append('\n').Append(indent).Append(PaintMessage(level, lines[i]));

            if (exception != null)
            {
                string type = exception.GetType().FullName ?? exception.GetType().Name;
                sb.Append('\n').Append(indent).Append(Style.Paint(type, Style.Gray));
                if (!string.IsNullOrEmpty(exception.StackTrace))
                {
                    foreach (string frame in exception.StackTrace.Replace("\r\n", "\n").Split('\n'))
                        sb.Append('\n').Append(indent).Append(Style.Paint(frame.TrimEnd(), Style.Gray));
                }
                for (Exception? inner = exception.InnerException; inner != null; inner = inner.InnerException)
                {
                    sb.Append('\n').Append(indent)
                      .Append(Style.Paint($"---> {inner.GetType().Name}: {inner.Message}", Style.Gray));
                }
            }

            string text = sb.ToString();
            if (Terminal.Sink != null)
            {
                EntryWritten?.Invoke(new LogEntryEventArgs(level, category, now, text));
                return;
            }

            Terminal.WriteLine(text);
        }

        private static string BuildPlainBody(string body, Exception? exception, string indent)
        {
            var sb = new StringBuilder(body.Length + 128);
            string[] lines = body.Replace("\r\n", "\n").Split('\n');
            sb.Append(lines[0]);
            for (int i = 1; i < lines.Length; i++)
                sb.Append('\n').Append(indent).Append(lines[i]);

            if (exception != null)
            {
                string type = exception.GetType().FullName ?? exception.GetType().Name;
                sb.Append('\n').Append(indent).Append(type);
                if (!string.IsNullOrEmpty(exception.StackTrace))
                {
                    foreach (string frame in exception.StackTrace.Replace("\r\n", "\n").Split('\n'))
                        sb.Append('\n').Append(indent).Append(frame.TrimEnd());
                }
                for (Exception? inner = exception.InnerException; inner != null; inner = inner.InnerException)
                    sb.Append('\n').Append(indent).Append($"---> {inner.GetType().Name}: {inner.Message}");
            }

            return sb.ToString();
        }

        private static void AppendRecord(LogLevel level, string category, DateTime timestamp, string message)
        {
            lock (RecordSync)
            {
                _records.Add(new LogRecord(_nextRecordId++, timestamp, level, category, message));
                if (_records.Count > MaxRecords)
                    _records.RemoveRange(0, _records.Count - MaxRecords);
            }
        }

        // ---------------------------------------------------------------- log file

        /// <summary>
        /// Enables or reconfigures the daily log file. Safe to call at startup and again once
        /// <c>config.json</c> has been loaded.
        /// </summary>
        public static void ConfigureFile(bool enabled, string? directory, int keepDays)
        {
            lock (FileSync)
            {
                try { _fileWriter?.Dispose(); } catch { }
                _fileWriter = null;
                _fileEnabled = enabled;
                _fileKeepDays = Math.Clamp(keepDays <= 0 ? 7 : keepDays, 1, 3650);
                _fileDirectory = ResolveLogDirectory(directory);
                CurrentLogFile = "";
                if (!enabled)
                    return;

                try
                {
                    Directory.CreateDirectory(_fileDirectory);
                }
                catch
                {
                    _fileEnabled = false;
                }
            }
        }

        private static string ResolveLogDirectory(string? directory)
        {
            string dir = string.IsNullOrWhiteSpace(directory) ? "logs" : directory.Trim();
            return Path.IsPathRooted(dir) ? Path.GetFullPath(dir) : InstanceContext.Resolve(dir);
        }

        private static void AppendToFile(DateTime now, LogLevel level, string category, string body)
        {
            lock (FileSync)
            {
                if (!_fileEnabled)
                    return;

                try
                {
                    if (_fileWriter == null || _fileDay != now.Date)
                        OpenFileLocked(now.Date);

                    _fileWriter!.Write(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    _fileWriter.Write("  ");
                    _fileWriter.Write(LevelText(level).PadRight(5));
                    _fileWriter.Write(' ');
                    _fileWriter.Write(category.PadRight(CategoryWidth));
                    _fileWriter.Write(' ');
                    _fileWriter.Write(body);
                    _fileWriter.Write(Environment.NewLine);
                }
                catch
                {
                    // Never let a broken log destination take the server down.
                    _fileEnabled = false;
                    try { _fileWriter?.Dispose(); } catch { }
                    _fileWriter = null;
                }
            }
        }

        private static void OpenFileLocked(DateTime day)
        {
            try { _fileWriter?.Dispose(); } catch { }
            _fileWriter = null;

            Directory.CreateDirectory(_fileDirectory);
            string path = Path.Combine(_fileDirectory, $"server-{day:yyyyMMdd}.log");
            _fileWriter = new StreamWriter(
                new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false))
            {
                AutoFlush = true
            };
            _fileDay = day;
            CurrentLogFile = path;

            PruneOldFilesLocked(day);
        }

        private static void PruneOldFilesLocked(DateTime today)
        {
            try
            {
                DateTime cutoff = today.AddDays(-_fileKeepDays);
                foreach (string file in Directory.GetFiles(_fileDirectory, "server-*.log"))
                {
                    if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(CurrentLogFile), StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                            File.Delete(file);
                    }
                    catch
                    {
                        // A file still held open by another process is skipped.
                    }
                }
            }
            catch
            {
            }
        }

        private static string LevelText(LogLevel level) => level switch
        {
            LogLevel.Trace => "TRACE",
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO",
            LogLevel.Warn => "WARN",
            LogLevel.Error => "ERROR",
            LogLevel.Fatal => "FATAL",
            _ => level.ToString().ToUpperInvariant()
        };

        // ---------------------------------------------------------------- log file history

        public static string LogDirectory
        {
            get { lock (FileSync) return _fileDirectory; }
        }

        public static List<LogFileInfo> ListLogFiles()
        {
            var result = new List<LogFileInfo>();
            try
            {
                string dir = LogDirectory;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return result;

                foreach (FileInfo file in new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    result.Add(new LogFileInfo
                    {
                        Name = file.Name,
                        SizeBytes = file.Length,
                        ModifiedLocal = file.LastWriteTime
                    });
                }
            }
            catch
            {
            }

            return result;
        }

        /// <summary>Resolves a log file name inside the configured log directory, or null.</summary>
        public static string? ResolveLogFile(string name)
        {
            string dir = LogDirectory;
            if (string.IsNullOrWhiteSpace(dir))
                return null;

            string safe = Path.GetFileName((name ?? "").Trim());
            if (safe.Length == 0 || !safe.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                return null;

            string full = Path.Combine(dir, safe);
            return File.Exists(full) ? full : null;
        }

        /// <summary>Reads the tail of a log file (at most <paramref name="maxBytes"/>).</summary>
        public static (string Content, bool Truncated) ReadLogFileTail(string path, int maxBytes = 512 * 1024)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                bool truncated = stream.Length > maxBytes;
                if (truncated)
                    stream.Seek(-maxBytes, SeekOrigin.End);

                using var reader = new StreamReader(stream, Encoding.UTF8);
                string content = reader.ReadToEnd();

                if (truncated)
                {
                    int newline = content.IndexOf('\n');
                    if (newline >= 0 && newline + 1 < content.Length)
                        content = content[(newline + 1)..];
                }

                return (content, truncated);
            }
            catch (Exception ex)
            {
                return ($"读取日志失败：{ex.Message}", false);
            }
        }

        // ---------------------------------------------------------------- queries / crash dump

        public static long LastRecordId
        {
            get { lock (RecordSync) return _nextRecordId - 1; }
        }

        /// <summary>
        /// Returns buffered records newer than <paramref name="sinceId"/>. When <paramref name="sinceId"/>
        /// is zero the most recent <paramref name="limit"/> entries are returned instead.
        /// </summary>
        public static LogRecord[] Recent(long sinceId, int limit, LogLevel minimumLevel, string? category)
        {
            if (limit <= 0)
                limit = 300;
            limit = Math.Min(limit, MaxRecords);

            var result = new List<LogRecord>();
            lock (RecordSync)
            {
                if (sinceId <= 0)
                {
                    int start = Math.Max(0, _records.Count - limit);
                    for (int i = start; i < _records.Count; i++)
                    {
                        if (Matches(_records[i], minimumLevel, category))
                            result.Add(_records[i]);
                    }
                }
                else
                {
                    foreach (LogRecord record in _records)
                    {
                        if (record.Id > sinceId && Matches(record, minimumLevel, category))
                            result.Add(record);
                    }
                    if (result.Count > limit)
                        result.RemoveRange(0, result.Count - limit);
                }
            }

            return result.ToArray();
        }

        private static bool Matches(LogRecord record, LogLevel minimumLevel, string? category)
        {
            if (record.Level < minimumLevel)
                return false;
            if (string.IsNullOrWhiteSpace(category))
                return true;
            return record.Category.Contains(category.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Writes a crash report (recent entries + exception) next to the daily logs.</summary>
        public static string? WriteCrashDump(string reason, Exception? exception)
        {
            try
            {
                string dir;
                lock (FileSync)
                    dir = string.IsNullOrWhiteSpace(_fileDirectory) ? ResolveLogDirectory(null) : _fileDirectory;

                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                var sb = new StringBuilder();
                sb.AppendLine("ValleyRain crash report");
                sb.Append("Reason: ").AppendLine(reason);
                sb.Append("Time: ").AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.Append("Version: ").AppendLine(Banner.Version);
                sb.AppendLine();
                sb.AppendLine("--- last log entries ---");

                foreach (LogRecord record in Recent(0, 500, LogLevel.Trace, null))
                {
                    sb.Append(record.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                      .Append("  ")
                      .Append(LevelText(record.Level).PadRight(5))
                      .Append(' ')
                      .Append(record.Category.PadRight(CategoryWidth))
                      .Append(' ')
                      .Append(record.Message)
                      .AppendLine();
                }

                if (exception != null)
                {
                    sb.AppendLine();
                    sb.AppendLine("--- exception ---");
                    sb.AppendLine(exception.ToString());
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                return path;
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- level configuration

        /// <summary>
        /// Applies <c>--log-level &lt;level&gt;</c>, <c>--verbose</c>/<c>-v</c>, <c>--quiet</c>/<c>-q</c>,
        /// or <c>VALLEY_LOG_LEVEL</c>. Any of these wins over <c>config.json</c>.
        /// </summary>
        public static void ConfigureFromArgs(string[] args)
        {
            string? requested = Environment.GetEnvironmentVariable("VALLEY_LOG_LEVEL");

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.Equals("--log-level", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    requested = args[i + 1];
                else if (a.StartsWith("--log-level=", StringComparison.OrdinalIgnoreCase))
                    requested = a["--log-level=".Length..];
                else if (a.Equals("--verbose", StringComparison.OrdinalIgnoreCase) || a == "-v")
                    requested = "debug";
                else if (a.Equals("--quiet", StringComparison.OrdinalIgnoreCase) || a == "-q")
                    requested = "warn";
            }

            if (string.IsNullOrWhiteSpace(requested))
                return;

            if (TryParseLevel(requested, out LogLevel level))
            {
                MinimumLevel = level;
                LevelLockedByOverride = true;
            }
            else
            {
                Warn("Log", $"Unknown log level '{requested}'; expected trace, debug, info, warn, error, fatal or off.");
            }
        }

        /// <summary>Applies the level from <c>config.json</c> unless an override already fixed it.</summary>
        public static void ConfigureFromConfig(string? configured)
        {
            if (LevelLockedByOverride || string.IsNullOrWhiteSpace(configured))
                return;

            if (TryParseLevel(configured, out LogLevel level))
                MinimumLevel = level;
            else
                Warn("Config", $"Logging.MinimumLevel '{configured}' is not a valid level; keeping {MinimumLevel}.");
        }

        public static bool TryParseLevel(string? text, out LogLevel level)
        {
            switch ((text ?? "").Trim().ToLowerInvariant())
            {
                case "trace": case "verbose": case "all": level = LogLevel.Trace; return true;
                case "debug": level = LogLevel.Debug; return true;
                case "info": case "information": level = LogLevel.Info; return true;
                case "warn": case "warning": level = LogLevel.Warn; return true;
                case "error": level = LogLevel.Error; return true;
                case "fatal": case "critical": level = LogLevel.Fatal; return true;
                case "off": case "none": level = LogLevel.Off; return true;
                default: level = LogLevel.Info; return false;
            }
        }

        // ---------------------------------------------------------------- rendering

        private static string LevelBadge(LogLevel level) => level switch
        {
            LogLevel.Trace => Style.Paint("TRACE", Style.Gray),
            LogLevel.Debug => Style.Paint("DEBUG", Style.Blue),
            LogLevel.Info => Style.Paint("INFO ", Style.Bold, Style.Green),
            LogLevel.Warn => Style.Paint("WARN ", Style.Bold, Style.Yellow),
            LogLevel.Error => Style.Paint("ERROR", Style.Bold, Style.Red),
            LogLevel.Fatal => Style.Paint("FATAL", Style.Bold, Style.BrightWhite, Style.OnRed),
            _ => level.ToString().ToUpperInvariant().PadRight(5)
        };

        private static string PaintMessage(LogLevel level, string text) => level switch
        {
            LogLevel.Trace => Style.Paint(text, Style.Gray),
            LogLevel.Debug => Style.Paint(text, Style.Gray),
            LogLevel.Warn => Style.Paint(text, Style.Yellow),
            LogLevel.Error => Style.Paint(text, Style.BrightRed),
            LogLevel.Fatal => Style.Paint(text, Style.Bold, Style.BrightRed),
            _ => text
        };

        /// <summary>Stable per-category colour (FNV-1a hash, so it never changes between runs).</summary>
        private static string CategoryColor(string category)
        {
            uint hash = 2166136261;
            foreach (char c in category)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return CategoryPalette[hash % (uint)CategoryPalette.Length];
        }
    }
}
