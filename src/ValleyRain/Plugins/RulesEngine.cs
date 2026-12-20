#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using StardewValley;

namespace ValleyRain
{
    /// <summary>
    /// Lightweight file-driven rule engine. Every <c>rules/*.json</c> file may contain one
    /// rule, an array of rules, or <c>{ "rules": [...] }</c>. Rules subscribe to
    /// <see cref="ServerEvents"/> and run condition-gated actions, so server behaviour can be
    /// extended without compiling a plugin.
    /// </summary>
    internal static class RulesEngine
    {
        private sealed class Rule
        {
            public string Name = "";
            public string Event = "";
            public bool Enabled = true;
            public bool Once;
            public bool Fired;
            public JsonObject? Conditions;
            public List<JsonObject> Actions = new();
            public string File = "";
        }

        private sealed class RuleContext
        {
            public string Event = "";
            public string PlayerName = "";
            public long PlayerId;
            public string Location = "";
            public string Message = "";
            public string FromLocation = "";
        }

        private static readonly List<Rule> Rules = new();
        private static bool _hooked;
        private static int _loadErrors;

        public static string DirectoryPath => InstanceContext.Resolve("rules");
        public static int Count => Rules.Count;
        public static int LoadErrors => _loadErrors;

        // ------------------------------------------------------------------ lifecycle

        public static void Initialize()
        {
            HookEvents();
            Reload();
        }

        /// <summary>Re-reads every rule file. Returns a one-line operator summary.</summary>
        public static string Reload()
        {
            HookEvents();
            Rules.Clear();
            _loadErrors = 0;

            if (!Directory.Exists(DirectoryPath))
            {
                return $"规则目录不存在：{DirectoryPath}（创建 *.json 后执行 rules reload）";
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                return $"无法读取规则目录：{ex.Message}";
            }

            foreach (string file in files)
            {
                try
                {
                    JsonNode? root = JsonNode.Parse(
                        File.ReadAllText(file),
                        nodeOptions: null,
                        documentOptions: new JsonDocumentOptions
                        {
                            CommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true
                        });

                    JsonArray entries = root switch
                    {
                        JsonArray array => array,
                        JsonObject obj when obj["rules"] is JsonArray nested => nested,
                        JsonObject obj => new JsonArray(obj.DeepClone()),
                        _ => new JsonArray()
                    };

                    int index = 0;
                    foreach (JsonNode? node in entries)
                    {
                        index++;
                        if (node is not JsonObject obj)
                        {
                            _loadErrors++;
                            Log.Warn("Rules", $"{Path.GetFileName(file)} 第 {index} 条不是 JSON 对象，已跳过。");
                            continue;
                        }

                        string? name = Text(obj["name"]);
                        string? eventName = Text(obj["event"]);
                        if (string.IsNullOrWhiteSpace(eventName))
                        {
                            _loadErrors++;
                            Log.Warn("Rules", $"{Path.GetFileName(file)} 第 {index} 条缺少 event，已跳过。");
                            continue;
                        }

                        var rule = new Rule
                        {
                            Name = string.IsNullOrWhiteSpace(name)
                                ? $"{Path.GetFileNameWithoutExtension(file)}#{index}"
                                : name!.Trim(),
                            Event = eventName!.Trim(),
                            Enabled = Bool(obj["enabled"]) ?? true,
                            Once = Bool(obj["once"]) ?? false,
                            Conditions = obj["conditions"] as JsonObject,
                            File = Path.GetFileName(file)
                        };

                        if (obj["actions"] is JsonArray actions)
                        {
                            foreach (JsonNode? action in actions)
                            {
                                if (action is JsonObject actionObject)
                                    rule.Actions.Add(actionObject);
                                else
                                    Log.Warn("Rules", $"规则 '{rule.Name}' 的某个动作不是 JSON 对象，已跳过。");
                            }
                        }

                        if (rule.Actions.Count == 0)
                        {
                            _loadErrors++;
                            Log.Warn("Rules", $"规则 '{rule.Name}' 没有 actions，已跳过。");
                            continue;
                        }

                        Rules.Add(rule);
                    }
                }
                catch (Exception ex)
                {
                    _loadErrors++;
                    Log.Warn("Rules", $"读取 {Path.GetFileName(file)} 失败：{ex.Message}");
                }
            }

            Log.Info("Rules", $"Loaded {Rules.Count} rule(s) from {DirectoryPath}" +
                (_loadErrors > 0 ? $"（{_loadErrors} 个错误）" : ""));
            return $"已加载 {Rules.Count} 条规则" + (_loadErrors > 0 ? $"，{_loadErrors} 个错误（见日志）" : "") + "。";
        }

        public static IReadOnlyList<string> Describe()
        {
            var lines = new List<string>();
            if (Rules.Count == 0)
            {
                lines.Add($"没有规则。把 *.json 放到 {DirectoryPath} 后执行 rules reload。");
                return lines;
            }

            foreach (Rule rule in Rules)
            {
                int conditions = rule.Conditions?.Count ?? 0;
                lines.Add($"  {(rule.Enabled ? "[启用]" : "[禁用]")} {rule.Name}｜{rule.Event}｜" +
                          $"条件 {conditions}｜动作 {rule.Actions.Count}" +
                          (rule.Once ? "｜仅一次" : "") + $"｜{rule.File}");
            }
            return lines;
        }

        /// <summary>Runs a rule on demand (conditions still apply). Returns an operator summary.</summary>
        public static string Run(string name)
        {
            Rule? rule = Rules.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            if (rule == null)
                return $"找不到规则 '{name}'。";

            var context = new RuleContext { Event = rule.Event };
            if (!Evaluate(rule, context, out string? conditionError))
                return $"规则 '{rule.Name}' 条件不满足：{conditionError}";

            int executed = Execute(rule, context);
            return $"已执行规则 '{rule.Name}'（{executed} 个动作{(conditionError == null ? "" : "，" + conditionError)}）。";
        }

        // ------------------------------------------------------------------ events

        private static void HookEvents()
        {
            if (_hooked)
                return;
            _hooked = true;

            ServerEvents.PlayerJoining += args => Handle("PlayerJoining", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId
            });
            ServerEvents.PlayerJoined += args => Handle("PlayerJoined", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId
            });
            ServerEvents.PlayerLeft += args => Handle("PlayerLeft", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId
            });
            ServerEvents.ChatMessage += args => Handle("ChatMessage", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId,
                Message = args.Message
            });
            ServerEvents.DayStarted += args => Handle("DayStarted", new RuleContext());
            ServerEvents.DayEnding += args => Handle("DayEnding", new RuleContext());
            ServerEvents.Saving += args => Handle("Saving", new RuleContext());
            ServerEvents.Saved += args => Handle("Saved", new RuleContext());
            ServerEvents.TimeChanged += args => Handle("TimeChanged", new RuleContext());
            ServerEvents.CommandExecuting += args => Handle("CommandExecuting", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId,
                Message = args.RawLine
            });
            ServerEvents.CommandExecuted += args => Handle("CommandExecuted", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId,
                Message = args.RawLine
            });
            ServerEvents.FestivalStarted += args => Handle("FestivalStarted", new RuleContext
            {
                Location = args.Location
            });
            ServerEvents.PlayerLocationChanged += args => Handle("PlayerLocationChanged", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId,
                FromLocation = args.FromLocation,
                Location = args.ToLocation
            });
            ServerEvents.PlayerWarped += args => Handle("PlayerWarped", new RuleContext
            {
                PlayerName = args.PlayerName,
                PlayerId = args.PlayerId,
                FromLocation = args.FromLocation,
                Location = args.ToLocation
            });
            ServerEvents.MoneyChanged += args => Handle("MoneyChanged", new RuleContext());
            ServerEvents.ServerStarted += args => Handle("ServerStarted", new RuleContext());
            ServerEvents.ServerStopping += args => Handle("ServerStopping", new RuleContext());
        }

        private static void Handle(string eventName, RuleContext context)
        {
            if (Rules.Count == 0)
                return;

            context.Event = eventName;
            foreach (Rule rule in Rules.ToArray())
            {
                if (!rule.Enabled || !EventMatches(rule.Event, eventName))
                    continue;
                if (rule.Once && rule.Fired)
                    continue;

                try
                {
                    if (!Evaluate(rule, context, out _))
                        continue;

                    if (rule.Once)
                        rule.Fired = true;
                    int executed = Execute(rule, context);
                    Log.Debug("Rules", $"{rule.Name}: {executed} action(s) on {eventName}.");
                }
                catch (Exception ex)
                {
                    Log.Warn("Rules", $"规则 '{rule.Name}' 执行失败：{ex.Message}");
                }
            }
        }

        private static bool EventMatches(string configured, string actual)
        {
            string left = (configured ?? "").Trim().Replace(" ", "").Replace("-", "").Replace("_", "");
            string right = (actual ?? "").Trim().Replace(" ", "").Replace("-", "").Replace("_", "");
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ conditions

        private static bool Evaluate(Rule rule, RuleContext context, out string? reason)
        {
            reason = null;
            JsonObject? conditions = rule.Conditions;
            if (conditions == null || conditions.Count == 0)
                return true;

            foreach (KeyValuePair<string, JsonNode?> pair in conditions)
            {
                string key = pair.Key.Trim().ToLowerInvariant().Replace("_", "-");
                string? raw = Text(pair.Value);
                if (raw == null)
                    continue;

                bool ok = key switch
                {
                    "player" => Glob(context.PlayerName, raw),
                    "location" => Glob(ResolveLocation(context), raw),
                    "from-location" => Glob(context.FromLocation, raw),
                    "weather" => Glob(CurrentWeather(), raw),
                    "season" => Glob(Game1.currentSeason, raw),
                    "day" => Number(Game1.dayOfMonth, raw),
                    "year" => Number(Game1.year, raw),
                    "time" => Number(Game1.timeOfDay, raw),
                    "online" => Number(OnlineCount(), raw),
                    "money" => Number(Game1.player?.team?.money.Value ?? 0, raw),
                    "festival" => BoolValue(raw) == HeadlessEventCoordinator.IsFestivalDay,
                    "permission" => PermissionMatches(context, raw),
                    "message" => Glob(context.Message, raw),
                    "chance" => Roll(raw),
                    _ => true
                };

                if (!ok)
                {
                    reason = $"{key}={raw} 不满足";
                    return false;
                }
            }
            return true;
        }

        private static string ResolveLocation(RuleContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.Location))
                return context.Location;

            Farmer? farmer = ResolveFarmer(context.PlayerName, context.PlayerId);
            return farmer?.currentLocation?.NameOrUniqueName ?? "";
        }

        private static string CurrentWeather()
        {
            if (Game1.isLightning)
                return Game1.weather_lightning;
            if (Game1.isRaining)
                return Game1.weather_rain;
            if (Game1.isSnowing)
                return Game1.weather_snow;
            if (Game1.isDebrisWeather)
                return Game1.weather_debris;
            return Game1.weather_sunny;
        }

        private static int OnlineCount()
        {
            // Match the welcome/server-info wording: only real farmhands count, not the
            // invisible headless host.
            int count = 0;
            foreach (Farmer farmer in Game1.otherFarmers.Values)
            {
                if (farmer != null)
                    count++;
            }
            return count;
        }

        private static bool PermissionMatches(RuleContext context, string raw)
        {
            string wanted = raw.Trim().ToLowerInvariant();
            bool isOp = OpStore.IsOp(context.PlayerName, context.PlayerId);
            if (string.IsNullOrWhiteSpace(context.PlayerName) && context.PlayerId == 0)
                return wanted is "any" or "*" or "console";
            return wanted switch
            {
                "operator" or "op" or "admin" => isOp,
                "player" => !isOp,
                "any" or "*" => true,
                _ => isOp
            };
        }

        private static bool Roll(string raw)
        {
            if (!double.TryParse(raw.Trim().TrimEnd('%'), out double value))
                return false;
            if (raw.Contains('%'))
                value /= 100.0;
            if (value > 1.0)
                value /= 100.0;
            return Game1.random.NextDouble() < value;
        }

        private static bool Glob(string value, string pattern)
        {
            value ??= "";
            pattern = (pattern ?? "").Trim();
            if (pattern.Length == 0 || pattern == "*")
                return true;
            if (pattern.StartsWith("!") || pattern.StartsWith("not:", StringComparison.OrdinalIgnoreCase))
            {
                string inner = pattern.StartsWith("!") ? pattern[1..] : pattern[4..];
                return !Glob(value, inner);
            }

            var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
                .Replace("\\*", ".*")
                .Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(
                value, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static bool Number(int value, string expression)
        {
            foreach (string rawPart in expression.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string part = rawPart;
                if (part.Contains('-') && !part.StartsWith("-"))
                {
                    string[] bounds = part.Split('-', 2, StringSplitOptions.TrimEntries);
                    if (bounds.Length == 2 &&
                        int.TryParse(bounds[0], out int low) &&
                        int.TryParse(bounds[1], out int high) &&
                        value >= Math.Min(low, high) && value <= Math.Max(low, high))
                    {
                        return true;
                    }
                    continue;
                }

                if (part.StartsWith(">=") && int.TryParse(part[2..], out int ge) && value >= ge)
                    return true;
                if (part.StartsWith("<=") && int.TryParse(part[2..], out int le) && value <= le)
                    return true;
                if (part.StartsWith(">") && int.TryParse(part[1..], out int gt) && value > gt)
                    return true;
                if (part.StartsWith("<") && int.TryParse(part[1..], out int lt) && value < lt)
                    return true;
                if (part.StartsWith("!=") && int.TryParse(part[2..], out int notEqual) && value != notEqual)
                    return true;
                if (part.StartsWith("=") && int.TryParse(part[1..], out int equal) && value == equal)
                    return true;
                if (int.TryParse(part, out int exact) && value == exact)
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ actions

        private static int Execute(Rule rule, RuleContext context)
        {
            int executed = 0;
            foreach (JsonObject action in rule.Actions)
            {
                string type = (Text(action["type"]) ?? "").Trim().ToLowerInvariant();
                try
                {
                    if (ExecuteAction(type, action, context))
                        executed++;
                }
                catch (Exception ex)
                {
                    Log.Warn("Rules", $"规则 '{rule.Name}' 的动作 '{type}' 失败：{ex.Message}");
                }
            }
            return executed;
        }

        private static bool ExecuteAction(string type, JsonObject action, RuleContext context)
        {
            string text = Expand(Text(action["text"]) ?? "", context);
            string target = Expand(Text(action["player"]) ?? "", context);

            switch (type)
            {
                case "message":
                case "say":
                {
                    if (text.Length == 0)
                        return false;
                    if (!string.IsNullOrWhiteSpace(target) && ResolveFarmer(target, 0) is Farmer named)
                    {
                        ServerChat.SendTo(named.UniqueMultiplayerID, text);
                        return true;
                    }
                    if (context.PlayerId != 0)
                    {
                        ServerChat.SendTo(context.PlayerId, text);
                        return true;
                    }
                    return false;
                }

                case "broadcast":
                case "announce":
                    if (text.Length == 0)
                        return false;
                    ServerChat.Broadcast(text);
                    return true;

                case "give":
                {
                    Farmer? farmer = ResolveFarmer(target, context.PlayerId);
                    if (farmer == null)
                    {
                        Log.Warn("Rules", "give 动作找不到目标玩家。");
                        return false;
                    }

                    string itemId = Text(action["item"]) ?? Text(action["id"]) ?? "";
                    if (itemId.Length == 0)
                        return false;
                    int count = Int(action["count"]) ?? 1;
                    int quality = Int(action["quality"]) ?? 0;
                    string? error = PluginGameActions.GiveItem(farmer, itemId, count, quality);
                    if (error != null)
                        Log.Warn("Rules", error);
                    return error == null;
                }

                case "kick":
                {
                    Farmer? farmer = ResolveFarmer(target, context.PlayerId);
                    if (farmer == null || Program.ActiveServer == null)
                        return false;
                    Program.ActiveServer.kick(farmer.UniqueMultiplayerID);
                    if (text.Length > 0)
                        ServerChat.SendTo(farmer.UniqueMultiplayerID, text);
                    Log.Info("Rules", $"Kicked {farmer.Name}: {text}");
                    return true;
                }

                case "command":
                case "run":
                {
                    string command = Expand(Text(action["command"]) ?? text, context).Trim();
                    if (command.Length == 0)
                        return false;
                    var output = new StringCommandOutput();
                    Program.ExecuteCommand(command, CommandSource.Console, "Rules", 0, output);
                    string result = output.ToString();
                    if (result.Length > 0)
                        Log.Info("Rules", $"命令 '{command}'：{result.Trim()}");
                    return true;
                }

                case "weather":
                {
                    string weather = Expand(Text(action["value"]) ?? text, context);
                    if (weather.Length == 0)
                        return false;
                    new PluginWorldService(new PluginAccess("Rules", new[] { PluginPermissions.All }))
                        .WeatherForTomorrow = weather;
                    return true;
                }

                case "time":
                {
                    int? value = Int(action["value"]) ?? (int.TryParse(text, out int parsed) ? parsed : null);
                    if (value == null)
                        return false;
                    Game1.timeOfDay = Math.Clamp(value.Value, 600, 2600);
                    Game1.netWorldState.Value.UpdateFromGame1();
                    GameInternals.Multiplayer.UpdateLate(forceSync: true);
                    return true;
                }

                case "money":
                {
                    int? value = Int(action["value"]) ?? (int.TryParse(text, out int parsed) ? parsed : null);
                    if (value == null)
                        return false;
                    Game1.player.team.money.Value = Math.Max(0, value.Value);
                    GameInternals.Multiplayer.UpdateLate(forceSync: true);
                    return true;
                }

                case "save":
                    return SaveManager.WriteWorldSave();

                case "log":
                {
                    string message = text.Length > 0 ? text : $"规则动作（{context.Event}）";
                    Log.Info("Rules", message);
                    return true;
                }

                case "mail":
                {
                    string mailId = Expand(Text(action["id"]) ?? Text(action["mail"]) ?? text, context).Trim();
                    if (mailId.Length == 0)
                        return false;

                    Farmer? farmer = string.IsNullOrWhiteSpace(target)
                        ? null
                        : ResolveFarmer(target, context.PlayerId);
                    if (farmer != null)
                    {
                        farmer.mailReceived.Add(mailId);
                        GameInternals.Multiplayer.UpdateLate(forceSync: true);
                    }
                    else
                    {
                        Game1.addMail(mailId, noLetter: false, sendToEveryone: true);
                    }
                    return true;
                }

                default:
                    Log.Warn("Rules", $"未知规则动作 '{type}'，已跳过。");
                    return false;
            }
        }

        // ------------------------------------------------------------------ helpers

        private static Farmer? ResolveFarmer(string? nameOrId, long fallbackId)
        {
            string text = (nameOrId ?? "").Trim();
            if (text.Length == 0 && fallbackId != 0)
                return Game1.GetPlayer(fallbackId) ??
                       (Game1.player.UniqueMultiplayerID == fallbackId ? Game1.player : null);

            if (text.Length == 0)
                return null;
            if (long.TryParse(text, out long id))
                return Game1.GetPlayer(id) ??
                       (Game1.player.UniqueMultiplayerID == id ? Game1.player : null);

            foreach (Farmer farmer in Game1.otherFarmers.Values)
            {
                if (farmer != null && string.Equals(farmer.Name, text, StringComparison.OrdinalIgnoreCase))
                    return farmer;
            }
            return string.Equals(Game1.player?.Name, text, StringComparison.OrdinalIgnoreCase)
                ? Game1.player
                : null;
        }

        private static string Expand(string template, RuleContext context)
        {
            if (string.IsNullOrEmpty(template) || template.IndexOf('{') < 0)
                return template ?? "";

            Farmer? farmer = ResolveFarmer(context.PlayerName, context.PlayerId);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["player"] = context.PlayerName,
                ["playerId"] = context.PlayerId.ToString(),
                ["location"] = ResolveLocation(context),
                ["from"] = context.FromLocation,
                ["message"] = context.Message,
                ["event"] = context.Event,
                ["time"] = Game1.timeOfDay.ToString(),
                ["year"] = Game1.year.ToString(),
                ["season"] = Game1.currentSeason,
                ["day"] = Game1.dayOfMonth.ToString(),
                ["weather"] = CurrentWeather(),
                ["online"] = OnlineCount().ToString(),
                ["money"] = (Game1.player?.team?.money.Value ?? 0).ToString(),
                ["farm"] = Game1.getFarm()?.NameOrUniqueName ?? ""
            };

            foreach (KeyValuePair<string, string> pair in values)
                template = template.Replace("{" + pair.Key + "}", pair.Value);
            return template;
        }

        private static string? Text(JsonNode? node)
        {
            if (node == null)
                return null;
            if (node is JsonValue value)
            {
                if (value.TryGetValue<string>(out string? text))
                    return text;
                return value.ToJsonString().Trim('"');
            }
            return node.ToJsonString();
        }

        private static bool? Bool(JsonNode? node)
        {
            string? text = Text(node);
            if (text == null)
                return null;
            return bool.TryParse(text, out bool result) ? result : null;
        }

        private static bool BoolValue(string raw) =>
            bool.TryParse(raw, out bool result)
                ? result
                : raw is "1" or "yes" or "on";

        private static int? Int(JsonNode? node)
        {
            string? text = Text(node);
            return int.TryParse(text, out int value) ? value : null;
        }
    }
}
