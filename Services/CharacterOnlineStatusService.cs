using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DfoGmTool.Services
{
    public sealed class CharacterOnlineStatus
    {
        public bool Known { get; set; }
        public bool Online { get; set; }
        public string SessionId { get; set; }
        public string LogPath { get; set; }
        public string Error { get; set; }
    }

    // 读取 DfoServer 的 server.log 会话登记来判断角色是否在线。
    // DfoServer 选角进入世界时写:
    //   [SessionDirectory] Registered characterId=N session=<guid> displaced=<none|...>
    // 返回选角界面/断开时写:
    //   [SessionDirectory] Unregistered characterId=N session=<guid>
    // 每次服务端启动会重写 server.log 并写入 "=== DfoServer started ... ===" 头, 此时所有会话清空。
    public sealed class CharacterOnlineStatusService
    {
        private const string DirectoryTag = "[SessionDirectory] ";
        private const string RegisteredPrefix = "Registered characterId=";
        private const string UnregisteredPrefix = "Unregistered characterId=";
        private const string ServerStartedMarker = "=== DfoServer started";

        private readonly GmConfig _config;

        public CharacterOnlineStatusService(GmConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public CharacterOnlineStatus GetStatus(int characterId)
        {
            if (characterId <= 0)
            {
                return new CharacterOnlineStatus
                {
                    Known = false,
                    Error = "角色编号无效",
                };
            }

            var logPath = ResolveLogPath();
            if (string.IsNullOrWhiteSpace(logPath))
            {
                return new CharacterOnlineStatus
                {
                    Known = false,
                    Error = "未配置服务端目录，无法定位 server.log",
                };
            }
            if (!File.Exists(logPath))
            {
                return new CharacterOnlineStatus
                {
                    Known = false,
                    LogPath = logPath,
                    Error = "未找到服务端日志 server.log: " + logPath,
                };
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return ReadStatus(logPath, characterId);
                }
                catch (IOException ex) when (attempt < 2)
                {
                    Thread.Sleep(20);
                    _ = ex;
                }
                catch (Exception ex)
                {
                    return new CharacterOnlineStatus
                    {
                        Known = false,
                        LogPath = logPath,
                        Error = "读取服务端日志失败: " + ex.Message,
                    };
                }
            }
        }

        private string ResolveLogPath()
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_config.ServerBinDir))
                candidates.Add(Path.Combine(_config.ServerBinDir, "server.log"));

            var databaseDirectory = Path.GetDirectoryName(_config.DatabasePath);
            if (!string.IsNullOrWhiteSpace(databaseDirectory))
            {
                if (string.Equals(Path.GetFileName(databaseDirectory), "Data", StringComparison.OrdinalIgnoreCase))
                {
                    var serverRoot = Directory.GetParent(databaseDirectory)?.FullName;
                    if (!string.IsNullOrWhiteSpace(serverRoot))
                        candidates.Add(Path.Combine(serverRoot, "server.log"));
                }
                candidates.Add(Path.Combine(databaseDirectory, "server.log"));
            }

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            return candidates.Count > 0 ? candidates[0] : null;
        }

        private static CharacterOnlineStatus ReadStatus(string logPath, int characterId)
        {
            var active = new Dictionary<int, string>();
            var sawServerStart = false;
            using (var stream = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.IndexOf(ServerStartedMarker, StringComparison.Ordinal) >= 0)
                    {
                        active.Clear();
                        sawServerStart = true;
                        continue;
                    }
                    if (!TryParseDirectoryEvent(
                            line,
                            out var registered,
                            out var eventCharacterId,
                            out var session,
                            out var displaced))
                    {
                        continue;
                    }

                    if (registered)
                    {
                        active[eventCharacterId] = session;
                        ApplyDisplaced(active, displaced);
                    }
                    else if (active.TryGetValue(eventCharacterId, out var currentSession)
                        && string.Equals(currentSession, session, StringComparison.OrdinalIgnoreCase))
                    {
                        active.Remove(eventCharacterId);
                    }
                }
            }

            if (!sawServerStart)
            {
                return new CharacterOnlineStatus
                {
                    Known = false,
                    LogPath = logPath,
                    Error = "server.log 缺少 DfoServer 启动标记，无法确认角色在线状态",
                };
            }

            if (active.TryGetValue(characterId, out var activeSession))
            {
                return new CharacterOnlineStatus
                {
                    Known = true,
                    Online = true,
                    SessionId = activeSession,
                    LogPath = logPath,
                };
            }
            return new CharacterOnlineStatus
            {
                Known = true,
                Online = false,
                LogPath = logPath,
            };
        }

        private static void ApplyDisplaced(Dictionary<int, string> active, string displaced)
        {
            if (string.IsNullOrWhiteSpace(displaced)
                || string.Equals(displaced, "none", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (int.TryParse(displaced, NumberStyles.Integer, CultureInfo.InvariantCulture, out var displacedCharacterId))
            {
                active.Remove(displacedCharacterId);
                return;
            }

            var displacedSessions = new List<int>();
            foreach (var pair in active)
            {
                if (string.Equals(pair.Value, displaced, StringComparison.OrdinalIgnoreCase))
                    displacedSessions.Add(pair.Key);
            }
            foreach (var id in displacedSessions)
                active.Remove(id);
        }

        private static bool TryParseDirectoryEvent(
            string line,
            out bool registered,
            out int characterId,
            out string session,
            out string displaced)
        {
            registered = false;
            characterId = 0;
            session = null;
            displaced = null;
            if (string.IsNullOrEmpty(line))
                return false;

            var tagIndex = line.IndexOf(DirectoryTag, StringComparison.Ordinal);
            if (tagIndex < 0)
                return false;
            var rest = line.Substring(tagIndex + DirectoryTag.Length);

            string prefix;
            if (rest.StartsWith(RegisteredPrefix, StringComparison.Ordinal))
            {
                registered = true;
                prefix = RegisteredPrefix;
            }
            else if (rest.StartsWith(UnregisteredPrefix, StringComparison.Ordinal))
            {
                registered = false;
                prefix = UnregisteredPrefix;
            }
            else
            {
                return false;
            }

            var cursor = prefix.Length;
            var idStart = cursor;
            while (cursor < rest.Length && rest[cursor] >= '0' && rest[cursor] <= '9')
                cursor++;
            if (cursor == idStart
                || !int.TryParse(
                    rest.Substring(idStart, cursor - idStart),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out characterId))
            {
                return false;
            }

            session = ReadToken(rest, " session=", cursor);
            if (string.IsNullOrWhiteSpace(session))
                return false;

            displaced = ReadToken(rest, " displaced=", cursor);
            return true;
        }

        private static string ReadToken(string text, string marker, int startIndex)
        {
            var markerIndex = text.IndexOf(marker, startIndex, StringComparison.Ordinal);
            if (markerIndex < 0)
                return null;
            var tokenStart = markerIndex + marker.Length;
            var tokenEnd = tokenStart;
            while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]))
                tokenEnd++;
            return tokenEnd > tokenStart ? text.Substring(tokenStart, tokenEnd - tokenStart) : null;
        }
    }
}
