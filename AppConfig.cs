using System;
using System.Collections.Generic;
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
		public const int DefaultTlsPort = 0;
		public const string DefaultServerName = "nccchat.local";
		public const bool DefaultAutoJoinLobby = true;
		public const int DefaultPingIntervalSeconds = 60;
		public const int MinPingIntervalSeconds = 5;
		public const int DefaultIdleTimeoutSeconds = 0;
		public const int DefaultFloodBurst = 15;
		public const int DefaultFloodLinesPerSecond = 3;
		public const int DefaultMaxPendingConnections = 32;

		public int Port { get; init; } = DefaultPort;
		public int TlsPort { get; init; } = DefaultTlsPort;
		public string TlsCertPath { get; init; }
		public string TlsKeyPath { get; init; }
		public string TlsCertPassword { get; init; }
		public string ServerName { get; init; } = DefaultServerName;
		public bool AutoJoinLobby { get; init; } = DefaultAutoJoinLobby;
		public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(DefaultPingIntervalSeconds);
		public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultIdleTimeoutSeconds);
		public int FloodBurst { get; init; } = DefaultFloodBurst;
		public int FloodLinesPerSecond { get; init; } = DefaultFloodLinesPerSecond;
		public int MaxPendingConnections { get; init; } = DefaultMaxPendingConnections;
		public bool IsEnabled => Port > 0 || TlsPort > 0;
	}

	public sealed class WebSettings
	{
		public const int DefaultPort = 8080;
		public const bool DefaultEnableHsts = true;
		public const bool DefaultEnforceCanonicalHost = false;
		public const int DefaultPingIntervalSeconds = 30;
		public const int MinPingIntervalSeconds = 5;
		public const int DefaultIdleTimeoutSeconds = 1800;
		public const int DefaultMaxPendingConnections = 32;
		public const int DefaultFloodBurst = 15;
		public const int DefaultFloodLinesPerSecond = 3;

		public int Port { get; init; } = DefaultPort;
		public string Domain { get; init; }
		public string Hostname { get; init; }
		public string PublicHost { get; init; }
		public bool EnableHsts { get; init; } = DefaultEnableHsts;
		public bool EnforceCanonicalHost { get; init; } = DefaultEnforceCanonicalHost;
		public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(DefaultPingIntervalSeconds);
		public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultIdleTimeoutSeconds);
		public int MaxPendingConnections { get; init; } = DefaultMaxPendingConnections;
		public int FloodBurst { get; init; } = DefaultFloodBurst;
		public int FloodLinesPerSecond { get; init; } = DefaultFloodLinesPerSecond;
		public string[] TrustedProxies { get; init; } = Array.Empty<string>();
		public string[] AllowedOrigins { get; init; } = Array.Empty<string>();
		public bool IsEnabled => Port > 0;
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
			int tlsPort = IrcSettings.DefaultTlsPort;
			string tlsCertPath = null;
			string tlsKeyPath = null;
			string tlsCertPassword = null;
			string serverName = IrcSettings.DefaultServerName;
			bool autoJoinLobby = IrcSettings.DefaultAutoJoinLobby;
			int pingIntervalSeconds = IrcSettings.DefaultPingIntervalSeconds;
			int idleTimeoutSeconds = IrcSettings.DefaultIdleTimeoutSeconds;
			int floodBurst = IrcSettings.DefaultFloodBurst;
			int floodLinesPerSecond = IrcSettings.DefaultFloodLinesPerSecond;
			int maxPendingConnections = IrcSettings.DefaultMaxPendingConnections;

			string settingsPath = ResolveAppSettingsPath();
			if (settingsPath != null)
			{
				TryLoadIrcFromJson(
					settingsPath,
					ref port,
					ref tlsPort,
					ref tlsCertPath,
					ref tlsKeyPath,
					ref tlsCertPassword,
					ref serverName,
					ref autoJoinLobby,
					ref pingIntervalSeconds,
					ref idleTimeoutSeconds,
					ref floodBurst,
					ref floodLinesPerSecond,
					ref maxPendingConnections);
			}

			// Port: CLI arg > CHAT_IRC_PORT > Irc__Port > appsettings.json > default (6667)
			port = ResolvePortOverride(cliPortArg, "CHAT_IRC_PORT", "Irc__Port", port, allowZeroToDisable: true);
			tlsPort = ResolvePortOverride(null, "CHAT_IRC_TLS_PORT", "Irc__TlsPort", tlsPort, allowZeroToDisable: true);

			tlsCertPath = ResolveStringEnvOverride("CHAT_IRC_TLS_CERT_PATH", "Irc__TlsCertPath", tlsCertPath);
			tlsKeyPath = ResolveStringEnvOverride("CHAT_IRC_TLS_KEY_PATH", "Irc__TlsKeyPath", tlsKeyPath);
			tlsCertPassword = ResolveStringEnvOverride("CHAT_IRC_TLS_CERT_PASSWORD", "Irc__TlsCertPassword", tlsCertPassword);

			string envServerName = ResolveStringEnvOverride("CHAT_IRC_SERVER_NAME", "Irc__ServerName", null);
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

			floodBurst = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_IRC_FLOOD_BURST",
				fallbackEnvVar: "Irc__FloodBurst",
				currentValue: floodBurst,
				minPositiveValue: 1,
				allowZeroToDisable: false);

			floodLinesPerSecond = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_IRC_FLOOD_RATE",
				fallbackEnvVar: "Irc__FloodLinesPerSecond",
				currentValue: floodLinesPerSecond,
				minPositiveValue: 1,
				allowZeroToDisable: true);

			maxPendingConnections = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_IRC_MAX_PENDING",
				fallbackEnvVar: "Irc__MaxPendingConnections",
				currentValue: maxPendingConnections,
				minPositiveValue: 1,
				allowZeroToDisable: false);

			return new IrcSettings
			{
				Port = port,
				TlsPort = tlsPort,
				TlsCertPath = tlsCertPath,
				TlsKeyPath = tlsKeyPath,
				TlsCertPassword = tlsCertPassword,
				ServerName = serverName,
				AutoJoinLobby = autoJoinLobby,
				PingInterval = pingIntervalSeconds > 0 ? TimeSpan.FromSeconds(pingIntervalSeconds) : TimeSpan.Zero,
				IdleTimeout = idleTimeoutSeconds > 0 ? TimeSpan.FromSeconds(idleTimeoutSeconds) : TimeSpan.Zero,
				FloodBurst = floodBurst,
				FloodLinesPerSecond = floodLinesPerSecond,
				MaxPendingConnections = maxPendingConnections
			};
		}

		public static WebSettings LoadWebSettings(string cliPortArg = null)
		{
			int port = WebSettings.DefaultPort;
			string domain = null;
			string hostname = null;
			string fqdn = null;
			bool enableHsts = WebSettings.DefaultEnableHsts;
			bool enforceCanonicalHost = WebSettings.DefaultEnforceCanonicalHost;
			int pingIntervalSeconds = WebSettings.DefaultPingIntervalSeconds;
			int idleTimeoutSeconds = WebSettings.DefaultIdleTimeoutSeconds;
			int maxPendingConnections = WebSettings.DefaultMaxPendingConnections;
			int floodBurst = WebSettings.DefaultFloodBurst;
			int floodLinesPerSecond = WebSettings.DefaultFloodLinesPerSecond;
			string[] trustedProxies = Array.Empty<string>();
			string[] allowedOrigins = Array.Empty<string>();

			string settingsPath = ResolveAppSettingsPath();
			if (settingsPath != null)
			{
				TryLoadWebFromJson(
					settingsPath,
					ref port,
					ref domain,
					ref hostname,
					ref fqdn,
					ref enableHsts,
					ref enforceCanonicalHost,
					ref pingIntervalSeconds,
					ref idleTimeoutSeconds,
					ref maxPendingConnections,
					ref floodBurst,
					ref floodLinesPerSecond,
					ref trustedProxies,
					ref allowedOrigins);
			}

			port = ResolvePortOverride(cliPortArg, "CHAT_WEB_PORT", "Web__Port", port, allowZeroToDisable: true);

			domain = ResolveStringEnvOverride("CHAT_WEB_DOMAIN", "Web__Domain", domain);
			hostname = ResolveStringEnvOverride("CHAT_WEB_HOSTNAME", "Web__Hostname", hostname);
			fqdn = ResolveStringEnvOverride("CHAT_WEB_FQDN", "Web__Fqdn", fqdn);
			enableHsts = ResolveBoolEnvOverride("CHAT_WEB_HSTS", "Web__EnableHsts", enableHsts);
			enforceCanonicalHost = ResolveBoolEnvOverride("CHAT_WEB_ENFORCE_HOST", "Web__EnforceCanonicalHost", enforceCanonicalHost);

			string sanitizedDomain = NormalizeConfiguredDnsValue(domain, "Web:Domain / CHAT_WEB_DOMAIN", allowApexMarker: false);
			string sanitizedHostname = NormalizeConfiguredDnsValue(hostname, "Web:Hostname / CHAT_WEB_HOSTNAME", allowApexMarker: true);
			string sanitizedFqdn = NormalizeConfiguredDnsValue(fqdn, "Web:Fqdn / CHAT_WEB_FQDN", allowApexMarker: false);
			string publicHost = ComposePublicHost(sanitizedFqdn, sanitizedHostname, sanitizedDomain);

			pingIntervalSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_WEB_PING_INTERVAL",
				fallbackEnvVar: "Web__PingIntervalSeconds",
				currentValue: pingIntervalSeconds,
				minPositiveValue: WebSettings.MinPingIntervalSeconds,
				allowZeroToDisable: true);

			idleTimeoutSeconds = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_WEB_IDLE_TIMEOUT",
				fallbackEnvVar: "Web__IdleTimeoutSeconds",
				currentValue: idleTimeoutSeconds,
				minPositiveValue: 1,
				allowZeroToDisable: true);

			maxPendingConnections = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_WEB_MAX_PENDING",
				fallbackEnvVar: "Web__MaxPendingConnections",
				currentValue: maxPendingConnections,
				minPositiveValue: 1,
				allowZeroToDisable: false);

			floodBurst = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_WEB_FLOOD_BURST",
				fallbackEnvVar: "Web__FloodBurst",
				currentValue: floodBurst,
				minPositiveValue: 1,
				allowZeroToDisable: false);

			floodLinesPerSecond = ResolveSecondsEnvOverride(
				primaryEnvVar: "CHAT_WEB_FLOOD_RATE",
				fallbackEnvVar: "Web__FloodLinesPerSecond",
				currentValue: floodLinesPerSecond,
				minPositiveValue: 1,
				allowZeroToDisable: true);

			string envTrustedProxies = ResolveStringEnvOverride("CHAT_WEB_TRUSTED_PROXIES", "Web__TrustedProxies", null);
			if (envTrustedProxies != null)
			{
				trustedProxies = ParseList(envTrustedProxies);
			}

			string envAllowedOrigins = ResolveStringEnvOverride("CHAT_WEB_ALLOWED_ORIGINS", "Web__AllowedOrigins", null);
			if (envAllowedOrigins != null)
			{
				allowedOrigins = ParseList(envAllowedOrigins);
			}

			return new WebSettings
			{
				Port = port,
				Domain = sanitizedDomain,
				Hostname = sanitizedHostname,
				PublicHost = publicHost,
				EnableHsts = enableHsts,
				EnforceCanonicalHost = enforceCanonicalHost,
				PingInterval = pingIntervalSeconds > 0 ? TimeSpan.FromSeconds(pingIntervalSeconds) : TimeSpan.Zero,
				IdleTimeout = idleTimeoutSeconds > 0 ? TimeSpan.FromSeconds(idleTimeoutSeconds) : TimeSpan.Zero,
				MaxPendingConnections = maxPendingConnections,
				FloodBurst = floodBurst,
				FloodLinesPerSecond = floodLinesPerSecond,
				TrustedProxies = trustedProxies,
				AllowedOrigins = allowedOrigins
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
			ref int tlsPort,
			ref string tlsCertPath,
			ref string tlsKeyPath,
			ref string tlsCertPassword,
			ref string serverName,
			ref bool autoJoinLobby,
			ref int pingIntervalSeconds,
			ref int idleTimeoutSeconds,
			ref int floodBurst,
			ref int floodLinesPerSecond,
			ref int maxPendingConnections)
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

					if (TryReadPort(ircSection, "Irc", "TlsPort", allowZeroToDisable: true, out int parsedTlsPort))
					{
						tlsPort = parsedTlsPort;
					}

					if (TryGetPropertyIgnoreCase(ircSection, "TlsCertPath", out JsonElement certEl) &&
					    certEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrWhiteSpace(certEl.GetString()))
					{
						tlsCertPath = certEl.GetString().Trim();
					}

					if (TryGetPropertyIgnoreCase(ircSection, "TlsKeyPath", out JsonElement keyEl) &&
					    keyEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrWhiteSpace(keyEl.GetString()))
					{
						tlsKeyPath = keyEl.GetString().Trim();
					}

					if (TryGetPropertyIgnoreCase(ircSection, "TlsCertPassword", out JsonElement pwEl) &&
					    pwEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrEmpty(pwEl.GetString()))
					{
						tlsCertPassword = pwEl.GetString();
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

					if (TryReadSeconds(ircSection, "Irc", "FloodBurst", minPositiveValue: 1, allowZeroToDisable: false, out int parsedBurst))
					{
						floodBurst = parsedBurst;
					}

					if (TryReadSeconds(ircSection, "Irc", "FloodLinesPerSecond", minPositiveValue: 1, allowZeroToDisable: true, out int parsedRate))
					{
						floodLinesPerSecond = parsedRate;
					}

					if (TryReadSeconds(ircSection, "Irc", "MaxPendingConnections", minPositiveValue: 1, allowZeroToDisable: false, out int parsedMaxPending))
					{
						maxPendingConnections = parsedMaxPending;
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine("Warning: failed to read {0}: {1}", path, ex.Message);
			}
		}

		private static void TryLoadWebFromJson(
			string path,
			ref int port,
			ref string domain,
			ref string hostname,
			ref string fqdn,
			ref bool enableHsts,
			ref bool enforceCanonicalHost,
			ref int pingIntervalSeconds,
			ref int idleTimeoutSeconds,
			ref int maxPendingConnections,
			ref int floodBurst,
			ref int floodLinesPerSecond,
			ref string[] trustedProxies,
			ref string[] allowedOrigins)
		{
			try
			{
				using JsonDocument doc = ParseJsonFile(path);
				if (doc == null)
				{
					return;
				}

				if (TryGetPropertyIgnoreCase(doc.RootElement, "Web", out JsonElement webSection) &&
				    webSection.ValueKind == JsonValueKind.Object)
				{
					if (TryReadPort(webSection, "Web", "Port", allowZeroToDisable: true, out int parsedPort))
					{
						port = parsedPort;
					}

					if (TryGetPropertyIgnoreCase(webSection, "Domain", out JsonElement domainEl) &&
					    domainEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrWhiteSpace(domainEl.GetString()))
					{
						domain = domainEl.GetString().Trim();
					}

					if (TryGetPropertyIgnoreCase(webSection, "Hostname", out JsonElement hostnameEl) &&
					    hostnameEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrWhiteSpace(hostnameEl.GetString()))
					{
						hostname = hostnameEl.GetString().Trim();
					}

					if (TryGetPropertyIgnoreCase(webSection, "Fqdn", out JsonElement fqdnEl) &&
					    fqdnEl.ValueKind == JsonValueKind.String &&
					    !string.IsNullOrWhiteSpace(fqdnEl.GetString()))
					{
						fqdn = fqdnEl.GetString().Trim();
					}

					if (TryReadBool(webSection, "EnableHsts", out bool parsedHsts))
					{
						enableHsts = parsedHsts;
					}

					if (TryReadBool(webSection, "EnforceCanonicalHost", out bool parsedEnforceHost))
					{
						enforceCanonicalHost = parsedEnforceHost;
					}

					if (TryReadSeconds(webSection, "Web", "PingIntervalSeconds", minPositiveValue: WebSettings.MinPingIntervalSeconds, allowZeroToDisable: true, out int parsedPing))
					{
						pingIntervalSeconds = parsedPing;
					}

					if (TryReadSeconds(webSection, "Web", "IdleTimeoutSeconds", minPositiveValue: 1, allowZeroToDisable: true, out int parsedIdle))
					{
						idleTimeoutSeconds = parsedIdle;
					}

					if (TryReadSeconds(webSection, "Web", "MaxPendingConnections", minPositiveValue: 1, allowZeroToDisable: false, out int parsedMaxPending))
					{
						maxPendingConnections = parsedMaxPending;
					}

					if (TryReadSeconds(webSection, "Web", "FloodBurst", minPositiveValue: 1, allowZeroToDisable: false, out int parsedBurst))
					{
						floodBurst = parsedBurst;
					}

					if (TryReadSeconds(webSection, "Web", "FloodLinesPerSecond", minPositiveValue: 1, allowZeroToDisable: true, out int parsedRate))
					{
						floodLinesPerSecond = parsedRate;
					}

					if (TryReadStringList(webSection, "TrustedProxies", out string[] parsedProxies))
					{
						trustedProxies = parsedProxies;
					}

					if (TryReadStringList(webSection, "AllowedOrigins", out string[] parsedOrigins))
					{
						allowedOrigins = parsedOrigins;
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine("Warning: failed to read {0}: {1}", path, ex.Message);
			}
		}

		private static bool TryReadBool(JsonElement section, string propertyName, out bool result)
		{
			result = false;
			if (!TryGetPropertyIgnoreCase(section, propertyName, out JsonElement element))
			{
				return false;
			}

			if (element.ValueKind == JsonValueKind.True)
			{
				result = true;
				return true;
			}

			if (element.ValueKind == JsonValueKind.False)
			{
				result = false;
				return true;
			}

			if (element.ValueKind == JsonValueKind.String &&
			    TryParseBool(element.GetString(), out bool parsed))
			{
				result = parsed;
				return true;
			}

			return false;
		}

		private static string NormalizeConfiguredDnsValue(string raw, string sourceLabel, bool allowApexMarker)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return null;
			}

			string trimmed = raw.Trim();
			if (allowApexMarker && string.Equals(trimmed, "@", StringComparison.Ordinal))
			{
				return null;
			}

			string sanitized = SanitizeDnsHostname(trimmed);
			if (sanitized == null)
			{
				Console.WriteLine("Warning: invalid DNS hostname '{0}' for {1}; ignoring.", trimmed, sourceLabel);
			}
			return sanitized;
		}

		internal static string ComposePublicHost(string fqdn, string hostname, string domain)
		{
			if (!string.IsNullOrEmpty(fqdn))
			{
				return fqdn;
			}

			if (!string.IsNullOrEmpty(hostname) && !string.IsNullOrEmpty(domain))
			{
				if (string.Equals(hostname, domain, StringComparison.OrdinalIgnoreCase) ||
				    hostname.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
				{
					return hostname;
				}

				string combined = hostname + "." + domain;
				return SanitizeDnsHostname(combined);
			}

			if (!string.IsNullOrEmpty(domain))
			{
				return domain;
			}

			if (!string.IsNullOrEmpty(hostname))
			{
				return hostname;
			}

			return null;
		}

		internal static string SanitizeDnsHostname(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return null;
			}

			string trimmed = raw.Trim().ToLowerInvariant();
			if (trimmed.EndsWith(".", StringComparison.Ordinal))
			{
				trimmed = trimmed.Substring(0, trimmed.Length - 1);
			}

			if (trimmed.Length == 0 || trimmed.Length > 253)
			{
				return null;
			}

			if (trimmed.StartsWith(".", StringComparison.Ordinal) ||
			    trimmed.EndsWith(".", StringComparison.Ordinal) ||
			    trimmed.Contains("..", StringComparison.Ordinal))
			{
				return null;
			}

			string[] labels = trimmed.Split('.');
			foreach (string label in labels)
			{
				if (label.Length == 0 || label.Length > 63)
				{
					return null;
				}

				if (!IsAsciiAlphaNumeric(label[0]) || !IsAsciiAlphaNumeric(label[label.Length - 1]))
				{
					return null;
				}

				foreach (char c in label)
				{
					if (!IsAsciiAlphaNumeric(c) && c != '-')
					{
						return null;
					}
				}
			}

			return trimmed;
		}

		private static bool IsAsciiAlphaNumeric(char c)
		{
			return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
		}

		private static bool TryReadStringList(JsonElement section, string propertyName, out string[] items)
		{
			items = Array.Empty<string>();
			if (!TryGetPropertyIgnoreCase(section, propertyName, out JsonElement element))
			{
				return false;
			}

			if (element.ValueKind == JsonValueKind.String)
			{
				items = ParseList(element.GetString());
				return true;
			}

			if (element.ValueKind == JsonValueKind.Array)
			{
				List<string> list = new List<string>();
				foreach (JsonElement child in element.EnumerateArray())
				{
					if (child.ValueKind == JsonValueKind.String)
					{
						string trimmed = child.GetString()?.Trim();
						if (!string.IsNullOrEmpty(trimmed))
						{
							list.Add(trimmed);
						}
					}
				}
				items = list.ToArray();
				return true;
			}

			return false;
		}

		private static string[] ParseList(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return Array.Empty<string>();
			}

			string[] parts = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
			List<string> list = new List<string>(parts.Length);
			foreach (string part in parts)
			{
				string trimmed = part.Trim();
				if (!string.IsNullOrEmpty(trimmed))
				{
					list.Add(trimmed);
				}
			}
			return list.ToArray();
		}

		private static string ResolveStringEnvOverride(string primaryEnvVar, string fallbackEnvVar, string currentValue)
		{
			string raw = Environment.GetEnvironmentVariable(primaryEnvVar)?.Trim();
			if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(fallbackEnvVar))
			{
				raw = Environment.GetEnvironmentVariable(fallbackEnvVar)?.Trim();
			}
			return string.IsNullOrEmpty(raw) ? currentValue : raw;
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
