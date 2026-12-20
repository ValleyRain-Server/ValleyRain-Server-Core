#pragma warning disable SYSLIB0050

using System;

namespace ValleyRain
{
    /// <summary>
    /// Daily maintenance restart: warns players at fixed milestones and then requests a restart.
    /// Runs on the simulation thread; without a watchdog the process simply stops.
    /// </summary>
    internal static class MaintenanceScheduler
    {
        private static DateTime _nextRestart = DateTime.MinValue;
        private static string _configuredTime = "";
        private static int _lastWarnMinute = -1;
        private static bool _restarting;

        public static string NextRestartLocal =>
            _nextRestart == DateTime.MinValue ? "" : _nextRestart.ToString("yyyy-MM-dd HH:mm");

        public static void Tick()
        {
            ServerConfig.MaintenanceSection config = ServerConfig.Current.Maintenance;
            string text = (config.DailyRestartTime ?? "").Trim();

            if (!config.Enabled || !TryParseTime(text, out int hour, out int minute))
            {
                _nextRestart = DateTime.MinValue;
                _configuredTime = "";
                _lastWarnMinute = -1;
                return;
            }

            DateTime now = DateTime.Now;
            bool timeChanged = !string.Equals(_configuredTime, text, StringComparison.Ordinal);
            if (timeChanged || _nextRestart == DateTime.MinValue)
            {
                _configuredTime = text;
                _lastWarnMinute = -1;
                _nextRestart = NextOccurrence(now, hour, minute);
            }

            // Check the scheduled time before rolling the schedule forward; the old order
            // replaced _nextRestart with tomorrow and made the restart branch unreachable.
            if (_nextRestart <= now)
            {
                if (!_restarting)
                {
                    _restarting = true;
                    Log.Info("Maintenance", "到达定时维护时间，正在重启服务器。");
                    ServerChat.Broadcast("服务器即将重启进行维护，请稍后重新加入。");
                    Program.RequestRestart("定时维护");
                }
                _nextRestart = NextOccurrence(now, hour, minute);
                _lastWarnMinute = -1;
                return;
            }

            double minutesLeft = (_nextRestart - now).TotalMinutes;

            int warnMinutes = Math.Clamp(config.WarnMinutes, 0, 1440);
            if (warnMinutes <= 0 || minutesLeft > warnMinutes)
                return;

            int minutes = (int)Math.Ceiling(minutesLeft);
            if (minutes == _lastWarnMinute)
                return;

            bool milestone = minutes == warnMinutes || minutes == 5 || minutes == 3 || minutes == 1;
            if (!milestone)
                return;

            _lastWarnMinute = minutes;
            Log.Info("Maintenance", $"距定时维护重启还有 {minutes} 分钟。");
            ServerChat.Broadcast($"服务器将在 {minutes} 分钟后重启维护。");
        }

        private static DateTime NextOccurrence(DateTime now, int hour, int minute)
        {
            DateTime today = now.Date.AddHours(hour).AddMinutes(minute);
            return today > now ? today : today.AddDays(1);
        }

        private static bool TryParseTime(string text, out int hour, out int minute)
        {
            hour = 0;
            minute = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string value = text.Trim();
            if (value.Contains(':'))
            {
                string[] parts = value.Split(':');
                return parts.Length == 2 &&
                       int.TryParse(parts[0], out hour) &&
                       int.TryParse(parts[1], out minute) &&
                       hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
            }

            if (value.Length == 3)
                value = "0" + value;
            if (value.Length != 4)
                return false;

            return int.TryParse(value[..2], out hour) &&
                   int.TryParse(value[2..], out minute) &&
                   hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
        }
    }
}
