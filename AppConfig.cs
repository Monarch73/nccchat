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
				TryLoadFromJson(settingsPath, ref idleTimeoutSeconds, ref keepaliveIntervalSeconds);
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

		private static void TryLoadFromJson(string path, ref int idleTimeoutSeconds, ref int keepaliveIntervalSeconds)
		{
			try
			{
				string json = File.ReadAllText(path);
				JsonDocumentOptions options = new JsonDocumentOptions
				{
					CommentHandling = JsonCommentHandling.Skip,
					AllowTrailingCommas = true
				};

				using JsonDocument doc = JsonDocument.Parse(json, options);
				if (doc.RootElement.ValueKind != JsonValueKind.Object)
				{
					return;
				}

				if (TryGetPropertyIgnoreCase(doc.RootElement, "Ssh", out JsonElement sshSection) &&
				    sshSection.ValueKind == JsonValueKind.Object)
				{
					if (TryReadSeconds(sshSection, "IdleTimeoutSeconds", minPositiveValue: 1, allowZeroToDisable: true, out int parsedIdle))
					{
						idleTimeoutSeconds = parsedIdle;
					}

					if (TryReadSeconds(sshSection, "KeepaliveIntervalSeconds", minPositiveValue: SshSettings.MinKeepaliveIntervalSeconds, allowZeroToDisable: true, out int parsedKeepalive))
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

		private static bool TryReadSeconds(
			JsonElement section,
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

				Console.WriteLine("Warning: invalid appsettings value '{0}' for Ssh:{1}; ignoring.", num, propertyName);
				return false;
			}

			if (element.ValueKind == JsonValueKind.String)
			{
				string raw = element.GetString();
				if (TryParseSecondsString(raw, minPositiveValue, allowZeroToDisable, out seconds))
				{
					return true;
				}

				Console.WriteLine("Warning: invalid appsettings value '{0}' for Ssh:{1}; ignoring.", raw, propertyName);
				return false;
			}

			Console.WriteLine("Warning: unsupported appsettings value for Ssh:{0}; ignoring.", propertyName);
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
