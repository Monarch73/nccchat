using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace chat
{
	public static class WebCloseCodes
	{
		public const WebSocketCloseStatus DuplicateIp = (WebSocketCloseStatus)4001;
		public const WebSocketCloseStatus ServerFull = (WebSocketCloseStatus)4002;
		public const WebSocketCloseStatus TooManyPending = (WebSocketCloseStatus)4003;
		public const WebSocketCloseStatus AuthTimeout = (WebSocketCloseStatus)4004;
		public const WebSocketCloseStatus IdleTimeout = (WebSocketCloseStatus)4005;
		public const WebSocketCloseStatus FloodDisconnect = (WebSocketCloseStatus)4006;
		public const WebSocketCloseStatus DroppedByAdmin = (WebSocketCloseStatus)4007;
		public const WebSocketCloseStatus ProtocolError = (WebSocketCloseStatus)4008;
		public const WebSocketCloseStatus ServerShutdown = (WebSocketCloseStatus)4009;
	}

	public sealed class WebClientMessage
	{
		public string Type { get; set; }
		public string Nick { get; set; }
		public string Mode { get; set; }
		public string Password { get; set; }
		public string Text { get; set; }
		public bool? IsAction { get; set; }
		public int? TargetSlot { get; set; }
		public string TargetNick { get; set; }
		public int? ChannelNumber { get; set; }
		public string ChannelName { get; set; }
		public string Name { get; set; }
		public string Username { get; set; }
		public string SayVerb { get; set; }
		public string WhisperVerb { get; set; }
		public string Reason { get; set; }
		public JsonElement? Id { get; set; }
	}

	public sealed class WebUserDto
	{
		public int Slot { get; init; }
		public string Nick { get; init; }
		public string Role { get; init; }
		public int ChannelNumber { get; init; }
		public string ChannelName { get; init; }
		public bool IsChannelOp { get; init; }
	}

	public sealed class WebPeerDto
	{
		public int Slot { get; init; }
		public string Nick { get; init; }
		public string Role { get; init; }
		public bool? IsChannelOp { get; init; }
	}

	public sealed class WebChannelDto
	{
		public int Number { get; init; }
		public string Name { get; init; }
		public int UserCount { get; init; }
		public bool HasPassword { get; init; }
	}

	public sealed class WebTransportPortsDto
	{
		public int TelnetPort { get; init; }
		public int SshPort { get; init; }
		public int IrcPort { get; init; }
		public int IrcTlsPort { get; init; }
	}

	public static class WebProtocol
	{
		public const string ClassicBanner =
			"          Conversation - utility\n" +
			"            ******************\n" +
			"            * C * H * A * T *\n" +
			"            ******************";

		public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			PropertyNameCaseInsensitive = true,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
		};

		public static string UtcNowIso()
		{
			return DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
		}

		public static string Serialize(object payload)
		{
			return JsonSerializer.Serialize(payload, JsonOptions);
		}

		public static WebClientMessage DeserializeClientMessage(string json)
		{
			return JsonSerializer.Deserialize<WebClientMessage>(json, JsonOptions);
		}

		public static WebUserDto FromClient(IChatClient client)
		{
			if (client == null)
			{
				return null;
			}

			int chNo = client.Prefs?.GetChannelNumber() ?? 0;
			string chName = chNo == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(client.Prefs?.GetChannelName() ?? "Lobby");
			return new WebUserDto
			{
				Slot = client.SlotNumber,
				Nick = TextSanitizer.SanitizeForWebOutput(client.Username ?? "<unknown>"),
				Role = client.Role.ToString(),
				ChannelNumber = chNo,
				ChannelName = chName,
				IsChannelOp = chNo > 0 && (client.Prefs?.IsChannelOP() ?? false)
			};
		}

		public static WebPeerDto PeerFromClient(IChatClient client, bool includeRole = false)
		{
			if (client == null)
			{
				return null;
			}

			int chNo = client.Prefs?.GetChannelNumber() ?? 0;
			return new WebPeerDto
			{
				Slot = client.SlotNumber,
				Nick = TextSanitizer.SanitizeForWebOutput(client.Username ?? "<unknown>"),
				Role = includeRole ? client.Role.ToString() : null,
				IsChannelOp = includeRole ? (chNo > 0 && (client.Prefs?.IsChannelOP() ?? false)) : null
			};
		}

		public static WebChannelDto FromChannel(ChannelInfo info)
		{
			return new WebChannelDto
			{
				Number = info.Number,
				Name = info.Number == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(info.Name ?? string.Empty),
				UserCount = info.UserCount,
				HasPassword = info.HasPassword
			};
		}

		public static List<WebUserDto> BuildUsersSnapshot()
		{
			List<IChatClient> clients = Server.GetClientSnapshot();
			List<WebUserDto> result = new List<WebUserDto>(clients.Count);
			foreach (IChatClient client in clients)
			{
				if (client != null && client.IsActive)
				{
					result.Add(FromClient(client));
				}
			}

			result.Sort((a, b) => a.Slot.CompareTo(b.Slot));
			return result;
		}

		public static List<WebChannelDto> BuildChannelsSnapshot()
		{
			List<ChannelInfo> channels = Server.GetActiveChannelsSnapshot();
			List<WebChannelDto> result = new List<WebChannelDto>(channels.Count);
			foreach (ChannelInfo channel in channels)
			{
				result.Add(FromChannel(channel));
			}
			return result;
		}
	}
}
