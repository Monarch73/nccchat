using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace chat
{
	public sealed class SshSettings
	{
		public const int DefaultIdleTimeoutSeconds = 1800;
		public const int DefaultKeepaliveIntervalSeconds = 15;
		public const int MinKeepaliveIntervalSeconds = 5;

		public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultIdleTimeoutSeconds);
		public TimeSpan KeepaliveInterval { get; init; } = TimeSpan.FromSeconds(DefaultKeepaliveIntervalSeconds);
	}

	public sealed class IrcSettings
	{
		public const int DefaultPort = 6667;
		public const string DefaultServerName = "nccchat.local";
		public const bool DefaultAutoJoinLobby = true;
		public const int DefaultPingIntervalSeconds = 60;
		public const int MinPingIntervalSeconds = 5;
		public const int DefaultIdleTimeoutSeconds = 0;

		public int Port { get; init; } = DefaultPort;
		public string ServerName { get; init; } = DefaultServerName;
		public bool AutoJoinLobby { get; init; } = DefaultAutoJoinLobby;
		public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(DefaultPingIntervalSeconds);
		public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultIdleTimeoutSeconds);
	}

	public static class AppConfig
	{
		private const string AppSettingsFileName = "appsettings.json";

		public static SshSettings LoadSshSettings()
		{
			int idleTimeoutSeconds = SshSettings.DefaultIdleTimeoutSeconds;
			int keepaliveIntervalSeconds = SshSettings.DefaultKeepaliveIntervalSeconds;

			string settingsPath = ResolveAppSettingsPath();
			if (settingsPath != null)
			{
				TryLoadSshFromJson(settingsPath, ref idleTimeoutSeconds, ref keepaliveIntervalSeconds);
			}

			idleTimeoutSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_SSH_IDLE_TIMEOUT",
				fallbackEnvVar: "Ssh__IdleTimeoutSeconds",
				currentValue: idleTimeoutSeconds,
				minPositiveValue: 1,
				allowZeroToDisable: true);

			keepaliveIntervalSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_SSH_KEEPALIVE_INTERVAL",
				fallbackEnvVar: "Ssh__KeepaliveIntervalSeconds",
				currentValue: keepaliveIntervalSeconds,
				minPositiveValue: SshSettings.MinKeepaliveIntervalSeconds,
				allowZeroToDisable: true);

			return new SshSettings
			{
				IdleTimeout = idleTimeoutSeconds > 0 ? TimeSpan.FromSeconds(idleTimeoutSeconds) : TimeSpan.Zero,
				KeepaliveInterval = keepaliveIntervalSeconds > 0 ? TimeSpan.FromSeconds(keepaliveIntervalSeconds) : TimeSpan.Zero
			};
		}

		public static IrcSettings LoadIrcSettings(string cliPortArg = null)
		{
			int port = IrcSettings.DefaultPort;
			string serverName = IrcSettings.DefaultServerName;
			bool autoJoinLobby = IrcSettings.DefaultAutoJoinLobby;
			int pingIntervalSeconds = IrcSettings.DefaultPingIntervalSeconds;
			int idleTimeoutSeconds = IrcSettings.DefaultIdleTimeoutSeconds;

			string settingsPath = ResolveAppSettingsPath();
			if (settingsPath != null)
			{
				TryLoadIrcFromJson(settingsPath, ref port, ref serverName, ref autoJoinLobby, ref pingIntervalSeconds, ref idleTimeoutSeconds);
			}

			// Port: CLI arg > CHAT_IRC_PORT > Irc__Port > appsettings.json > default (6667)
			port = ResolvePortOverride(cliPortArg, "CHAT_IRC_PORT", "Irc__Port", port, allowZeroToDisable: true);

			string envServerName = Environment.GetEnvironmentVariable("CHAT_IRC_SERVER_NAME")?.Trim();
			if (string.IsNullOrEmpty(envServerName))
			{
				envServerName = Environment.GetEnvironmentVariable("Irc__ServerName")?.Trim();
			}
			if (!string.IsNullOrEmpty(envServerName))
			{
				string sanitized = SanitizeServerName(envServerName);
				if (!string.IsNullOrEmpty(sanitized))
				{
					serverName = sanitized;
				}
			}

			autoJoinLobby = ResolveBoolEnvOverride("CHAT_IRC_AUTO_JOIN_LOBBY", "Irc__AutoJoinLobby", autoJoinLobby);

			pingIntervalSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_IRC_PING_INTERVAL",
				fallbackEnvVar: "Irc__PingIntervalSeconds",
				currentValue: pingIntervalSeconds,
				minPositiveValue: IrcSettings.MinPingIntervalSeconds,
				allowZeroToDisable: true);

			idleTimeoutSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_IRC_IDLE_TIMEOUT",
				fallbackEnvVar: "Irc__IdleTimeoutSeconds",
				currentValue: idleTimeoutSeconds,
				minPositiveValue: 1,
				allowZeroToDisable: true);

			return new IrcSettings
			{
				Port = port,
				ServerName = serverName,
				AutoJoinLobby = autoJoinLobby,
				PingInterval = pingIntervalSeconds > 0 ? TimeSpan.FromSeconds(pingIntervalSeconds) : TimeSpan.Zero,
				IdleTimeout = idleTimeoutSeconds > 0 ? TimeSpan.FromSeconds(idleTimeoutSeconds) : TimeSpan.Zero
			};
		}

		private static string ResolveAppSettingsPath()
		{
			string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), AppSettingsFileName);
			if (File.Exists(cwdPath))
			{
				return cwdPath;
			}

			string baseDirPath = Path.Combine(AppContext.BaseDirectory, AppSettingsFileName);
			if (File.Exists(baseDirPath))
			{
				return baseDirPath;
			}

			return null;
		}

		private static void TryLoadSshFromJson(string path, ref int idleTimeoutSeconds, ref int keepaliveIntervalSeconds)
		{
			try
			{
				using JsonDocument doc = ParseJsonFile(path);
				if (doc == null)
				{
					return;
				}

				if (TryGetPropertyIgnoreCase(doc.RootElement, "Ssh", out JsonElement sshSection) &&
				    sshSection.ValueKind == JsonValueKind.Object)
				{
					if (TryReadSeconds(sshSection, "Ssh", "IdleTimeoutSeconds", minPositiveValue: 1, allowZeroToDisable: true, out int parsedIdle))
					{
						idleTimeoutSeconds = parsedIdle;
					}

					if (TryReadSeconds(sshSection, "Ssh", "KeepaliveIntervalSeconds", minPositiveValue: SshSettings.MinKeepaliveIntervalSeconds, allowZeroToDisable: true, out int parsedKeepalive))
					{
						keepaliveIntervalSeconds = parsedKeepalive;
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine("Warning: failed to read {0}: {1}", path, ex.Message);
			}
		}

		private static void TryLoadIrcFromJson(
			string path,
			ref int port,
			ref string serverName,
			ref bool autoJoinLobby,
			ref int pingIntervalSeconds,
			ref int idleTimeoutSeconds)
		{
			try
			{
				using JsonDocument doc = ParseJsonFile(path);
				if (doc == null)
				{
					return;
				}

				if (TryGetPropertyIgnoreCase(doc.RootElement, "Irc", out JsonElement ircSection) &&
				    ircSection.ValueKind == JsonValueKind.Object)
				{
					if (TryReadPort(ircSection, "Irc", "Port", allowZeroToDisable: true, out int parsedPort))
					{
						port = parsedPort;
					}

					if (TryGetPropertyIgnoreCase(ircSection, "ServerName", out JsonElement nameEl) &&
					    nameEl.ValueKind == JsonValueKind.String)
					{
						string sanitized = SanitizeServerName(nameEl.GetString());
						if (!string.IsNullOrEmpty(sanitized))
						{
							serverName = sanitized;
						}
					}

					if (TryGetPropertyIgnoreCase(ircSection, "AutoJoinLobby", out JsonElement autoJoinEl))
					{
						if (autoJoinEl.ValueKind == JsonValueKind.True)
						{
							autoJoinLobby = true;
						}
						else if (autoJoinEl.ValueKind == JsonValueKind.False)
						{
							autoJoinLobby = false;
						}
						else if (autoJoinEl.ValueKind == JsonValueKind.String &&
						         TryParseBool(autoJoinEl.GetString(), out bool parsedBool))
						{
							autoJoinLobby = parsedBool;
						}
					}

					if (TryReadSeconds(ircSection, "Irc", "PingIntervalSeconds", minPositiveValue: IrcSettings.MinPingIntervalSeconds, allowZeroToDisable: true, out int parsedPing))
					{
						pingIntervalSeconds = parsedPing;
					}

					if (TryReadSeconds(ircSection, "Irc", "IdleTimeoutSeconds", minPositiveValue: 1, allowZeroToDisable: true, out int parsedIdle))
					{
						idleTimeoutSeconds = parsedIdle;
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine("Warning: failed to read {0}: {1}", path, ex.Message);
			}
		}

		private static JsonDocument ParseJsonFile(string path)
		{
			string json = File.ReadAllText(path);
			JsonDocumentOptions options = new JsonDocumentOptions
			{
				CommentHandling = JsonCommentHandling.Skip,
				AllowTrailingCommas = true
			};

			JsonDocument doc = JsonDocument.Parse(json, options);
			if (doc.RootElement.ValueKind != JsonValueKind.Object)
			{
				doc.Dispose();
				return null;
			}
			return doc;
		}

		private static string SanitizeServerName(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return null;
			}

			string trimmed = raw.Trim();
			foreach (char c in trimmed)
			{
				if (c <= 32 || c >= 127 || c == ':')
				{
					return null;
				}
			}
			return trimmed;
		}

		private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
		{
			foreach (JsonProperty prop in obj.EnumerateObject())
			{
				if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					value = prop.Value;
					return true;
				}
			}

			value = default;
			return false;
		}

		private static bool TryReadPort(JsonElement section, string sectionName, string propertyName, bool allowZeroToDisable, out int port)
		{
			port = 0;
			if (!TryGetPropertyIgnoreCase(section, propertyName, out JsonElement element))
			{
				return false;
			}

			if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int num))
			{
				if ((num == 0 && allowZeroToDisable) || (num >= 1 && num <= 65535))
				{
					port = num;
					return true;
				}
				Console.WriteLine("Warning: invalid appsettings value '{0}' for {1}:{2}; ignoring.", num, sectionName, propertyName);
				return false;
			}

			if (element.ValueKind == JsonValueKind.String)
			{
				string raw = element.GetString();
				if (TryParsePortString(raw, allowZeroToDisable, out port))
				{
					return true;
				}
				Console.WriteLine("Warning: invalid appsettings value '{0}' for {1}:{2}; ignoring.", raw, sectionName, propertyName);
				return false;
			}

			return false;
		}

		private static int ResolvePortOverride(string cliArg, string primaryEnvVar, string fallbackEnvVar, int currentValue, bool allowZeroToDisable)
		{
			string sourceName = primaryEnvVar;
			string raw = null;

			if (!string.IsNullOrWhiteSpace(cliArg))
			{
				raw = cliArg.Trim();
				sourceName = "CLI argument";
			}
			else
			{
				raw = Environment.GetEnvironmentVariable(primaryEnvVar)?.Trim();
				if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(fallbackEnvVar))
				{
					sourceName = fallbackEnvVar;
					raw = Environment.GetEnvironmentVariable(fallbackEnvVar)?.Trim();
				}
			}

			if (string.IsNullOrEmpty(raw))
			{
				return currentValue;
			}

			if (TryParsePortString(raw, allowZeroToDisable, out int parsed))
			{
				return parsed;
			}

			Console.WriteLine("Invalid port value '{0}' for {1}, keeping {2}.", raw, sourceName, currentValue);
			return currentValue;
		}

		private static bool TryParsePortString(string raw, bool allowZeroToDisable, out int port)
		{
			port = 0;
			if (string.IsNullOrWhiteSpace(raw))
			{
				return false;
			}

			string trimmed = raw.Trim();
			if (allowZeroToDisable &&
			    (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "disabled", StringComparison.OrdinalIgnoreCase)))
			{
				port = 0;
				return true;
			}

			if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
			    parsed >= 1 && parsed <= 65535)
			{
				port = parsed;
				return true;
			}

			return false;
		}

		private static bool ResolveBoolEnvOverride(string primaryEnvVar, string fallbackEnvVar, bool currentValue)
		{
			string envName = primaryEnvVar;
			string raw = Environment.GetEnvironmentVariable(primaryEnvVar)?.Trim();
			if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(fallbackEnvVar))
			{
				envName = fallbackEnvVar;
				raw = Environment.GetEnvironmentVariable(fallbackEnvVar)?.Trim();
			}

			if (string.IsNullOrEmpty(raw))
			{
				return currentValue;
			}

			if (TryParseBool(raw, out bool parsed))
			{
				return parsed;
			}

			Console.WriteLine("Invalid boolean value '{0}' for {1}, keeping {2}.", raw, envName, currentValue);
			return currentValue;
		}

		private static bool TryParseBool(string raw, out bool result)
		{
			result = false;
			if (string.IsNullOrWhiteSpace(raw))
			{
				return false;
			}

			string trimmed = raw.Trim();
			if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase))
			{
				result = true;
				return true;
			}

			if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "no", StringComparison.OrdinalIgnoreCase) ||
			    string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
			{
				result = false;
				return true;
			}

			return false;
		}

		private static bool TryReadSeconds(
			JsonElement section,
			string sectionName,
			string propertyName,
			int minPositiveValue,
			bool allowZeroToDisable,
			out int seconds)
		{
			seconds = 0;
			if (!TryGetPropertyIgnoreCase(section, propertyName, out JsonElement element))
			{
				return false;
			}

			if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int num))
			{
				if (ValidateSeconds(num, minPositiveValue, allowZeroToDisable, out seconds))
				{
					return true;
				}

				Console.WriteLine("Warning: invalid appsettings value '{0}' for {1}:{2}; ignoring.", num, sectionName, propertyName);
				return false;
			}

			if (element.ValueKind == JsonValueKind.String)
			{
				string raw = element.GetString();
				if (TryParseSecondsString(raw, minPositiveValue, allowZeroToDisable, out seconds))
				{
					return true;
				}

				Console.WriteLine("Warning: invalid appsettings value '{0}' for {1}:{2}; ignoring.", raw, sectionName, propertyName);
				return false;
			}

			Console.WriteLine("Warning: unsupported appsettings value for {0}:{1}; ignoring.", sectionName, propertyName);
			return false;
		}

		private static int ResolveSecondsEnvOverride(
			string primaryEnvVar,
			string fallbackEnvVar,
			int currentValue,
			int minPositiveValue,
			bool allowZeroToDisable)
		{
			string envName = primaryEnvVar;
			string raw = Environment.GetEnvironmentVariable(primaryEnvVar)?.Trim();

			if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(fallbackEnvVar))
			{
				envName = fallbackEnvVar;
				raw = Environment.GetEnvironmentVariable(fallbackEnvVar)?.Trim();
			}

			if (string.IsNullOrEmpty(raw))
			{
				return currentValue;
			}

			if (TryParseSecondsString(raw, minPositiveValue, allowZeroToDisable, out int parsed))
			{
				return parsed;
			}

			Console.WriteLine("Invalid value '{0}' for {1}, keeping {2}s.", raw, envName, currentValue);
			return currentValue;
		}

		private static bool TryParseSecondsString(string raw, int minPositiveValue, bool allowZeroToDisable, out int seconds)
		{
			seconds = 0;
			if (string.IsNullOrWhiteSpace(raw))
			{
				return false;
			}

			string trimmed = raw.Trim();
			if (allowZeroToDisable &&
			    (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "disabled", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(trimmed, "infinite", StringComparison.OrdinalIgnoreCase)))
			{
				seconds = 0;
				return true;
			}

			if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
			{
				return ValidateSeconds(parsed, minPositiveValue, allowZeroToDisable, out seconds);
			}

			return false;
		}

		private static bool ValidateSeconds(int candidate, int minPositiveValue, bool allowZeroToDisable, out int seconds)
		{
			seconds = 0;
			if (candidate == 0 && allowZeroToDisable)
			{
				seconds = 0;
				return true;
			}

			if (candidate >= minPositiveValue)
			{
				seconds = candidate;
				return true;
			}

			return false;
		}
	}
}
