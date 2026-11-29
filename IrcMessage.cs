using System;
using System.Collections.Generic;
using System.Text;

namespace chat
{
	public readonly struct IrcMessage
	{
		public const int MaxWireBytes = 512;

		public string Prefix { get; }
		public string Command { get; }
		public string[] Parameters { get; }

		public IrcMessage(string prefix, string command, string[] parameters)
		{
			this.Prefix = prefix;
			this.Command = command ?? string.Empty;
			this.Parameters = parameters ?? Array.Empty<string>();
		}

		public string GetParam(int index)
		{
			return index >= 0 && index < Parameters.Length ? Parameters[index] : null;
		}

		public static bool TryParse(string rawLine, out IrcMessage message)
		{
			message = default;
			if (string.IsNullOrEmpty(rawLine))
			{
				return false;
			}

			string line = rawLine.TrimEnd('\r', '\n');
			if (line.Length == 0)
			{
				return false;
			}

			int pos = 0;
			int len = line.Length;
			string prefix = null;

			// Optional IRCv3 message tags (@tag=val ...) - skip cleanly if client sends any
			if (pos < len && line[pos] == '@')
			{
				int spaceAfterTags = line.IndexOf(' ', pos);
				if (spaceAfterTags < 0)
				{
					return false;
				}
				pos = spaceAfterTags + 1;
				while (pos < len && line[pos] == ' ')
				{
					pos++;
				}
			}

			// Optional :prefix
			if (pos < len && line[pos] == ':')
			{
				int spaceAfterPrefix = line.IndexOf(' ', pos);
				if (spaceAfterPrefix < 0)
				{
					return false;
				}
				prefix = line.Substring(pos + 1, spaceAfterPrefix - pos - 1);
				pos = spaceAfterPrefix + 1;
				while (pos < len && line[pos] == ' ')
				{
					pos++;
				}
			}

			if (pos >= len)
			{
				return false;
			}

			// Command
			int spaceAfterCmd = line.IndexOf(' ', pos);
			string command;
			if (spaceAfterCmd < 0)
			{
				command = line.Substring(pos).ToUpperInvariant();
				message = new IrcMessage(prefix, command, Array.Empty<string>());
				return command.Length > 0;
			}

			command = line.Substring(pos, spaceAfterCmd - pos).ToUpperInvariant();
			pos = spaceAfterCmd + 1;

			List<string> parameters = new List<string>();
			while (pos < len)
			{
				while (pos < len && line[pos] == ' ')
				{
					pos++;
				}

				if (pos >= len)
				{
					break;
				}

				if (line[pos] == ':')
				{
					parameters.Add(line.Substring(pos + 1));
					break;
				}

				int nextSpace = line.IndexOf(' ', pos);
				if (nextSpace < 0)
				{
					parameters.Add(line.Substring(pos));
					break;
				}

				parameters.Add(line.Substring(pos, nextSpace - pos));
				pos = nextSpace + 1;
			}

			message = new IrcMessage(prefix, command, parameters.ToArray());
			return command.Length > 0;
		}

		public static string Format(string prefix, string command, params string[] parameters)
		{
			return FormatInternal(prefix, command, parameters, trailing: null, hasTrailing: false);
		}

		public static string FormatWithTrailing(string prefix, string command, string trailing, params string[] middleParameters)
		{
			return FormatInternal(prefix, command, middleParameters, trailing ?? string.Empty, hasTrailing: true);
		}

		public static string PrependServerTimeTag(string formattedLine, DateTime utcNow)
		{
			if (string.IsNullOrEmpty(formattedLine))
			{
				return formattedLine;
			}

			return "@time=" + utcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") + " " + formattedLine;
		}

		private static string FormatInternal(string prefix, string command, string[] middleParameters, string trailing, bool hasTrailing)
		{
			StringBuilder sb = new StringBuilder(128);
			if (!string.IsNullOrEmpty(prefix))
			{
				sb.Append(':');
				sb.Append(SanitizeToken(prefix));
				sb.Append(' ');
			}

			sb.Append(SanitizeToken(command));

			if (middleParameters != null)
			{
				for (int i = 0; i < middleParameters.Length; i++)
				{
					string token = SanitizeToken(middleParameters[i]);
					if (token.Length == 0)
					{
						continue;
					}
					sb.Append(' ');
					sb.Append(token);
				}
			}

			if (hasTrailing)
			{
				sb.Append(" :");
				string cleanTrailing = SanitizeTrailing(trailing);
				int headerBytes = Encoding.UTF8.GetByteCount(sb.ToString());
				int maxTrailingBytes = MaxWireBytes - 2 - headerBytes;
				if (maxTrailingBytes > 0)
				{
					sb.Append(TruncateUtf8(cleanTrailing, maxTrailingBytes));
				}
			}
			else
			{
				string head = sb.ToString();
				if (Encoding.UTF8.GetByteCount(head) > MaxWireBytes - 2)
				{
					sb.Clear();
					sb.Append(TruncateUtf8(head, MaxWireBytes - 2));
				}
			}

			sb.Append("\r\n");
			return sb.ToString();
		}

		private static string SanitizeToken(string value)
		{
			if (string.IsNullOrEmpty(value))
			{
				return string.Empty;
			}

			StringBuilder sb = new StringBuilder(value.Length);
			foreach (char c in value)
			{
				if (c != '\r' && c != '\n' && c != '\0' && c != ' ')
				{
					sb.Append(c);
				}
			}
			return sb.ToString();
		}

		private static string SanitizeTrailing(string value)
		{
			if (string.IsNullOrEmpty(value))
			{
				return string.Empty;
			}

			StringBuilder sb = new StringBuilder(value.Length);
			foreach (char c in value)
			{
				if (c != '\r' && c != '\n' && c != '\0')
				{
					sb.Append(c);
				}
			}
			return sb.ToString();
		}

		private static string TruncateUtf8(string value, int maxBytes)
		{
			if (string.IsNullOrEmpty(value) || maxBytes <= 0)
			{
				return string.Empty;
			}

			if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
			{
				return value;
			}

			int byteCount = 0;
			StringBuilder sb = new StringBuilder(value.Length);
			foreach (Rune rune in value.EnumerateRunes())
			{
				int runeBytes = rune.Utf8SequenceLength;
				if (byteCount + runeBytes > maxBytes)
				{
					break;
				}
				sb.Append(rune);
				byteCount += runeBytes;
			}
			return sb.ToString();
		}
	}

	public static class IrcFormatting
	{
		public const string VirtualHost = "nccchat";

		public static string FormatHostmask(IChatClient client)
		{
			if (client == null)
			{
				return "unknown!slot0@" + VirtualHost;
			}

			return FormatHostmask(client.Username, client.SlotNumber);
		}

		public static string FormatHostmask(string username, int slotNumber)
		{
			string nick = string.IsNullOrWhiteSpace(username) ? "unknown" : username;
			return string.Format("{0}!slot{1}@{2}", nick, slotNumber, VirtualHost);
		}

		public static string ToIrcChannelName(string channelName)
		{
			if (string.IsNullOrWhiteSpace(channelName) ||
			    string.Equals(channelName.Trim(), "Lobby", StringComparison.OrdinalIgnoreCase))
			{
				return "#Lobby";
			}

			StringBuilder sb = new StringBuilder(channelName.Length + 1);
			sb.Append('#');
			foreach (char c in channelName.Trim())
			{
				if (c == ' ')
				{
					sb.Append('_');
				}
				else if (c > 32 && c < 127 && c != ',' && c != '\x07')
				{
					sb.Append(c);
				}
			}

			return sb.Length > 1 ? sb.ToString() : "#Lobby";
		}

		public static bool IsValidIrcChannelName(string channel)
		{
			if (string.IsNullOrEmpty(channel) || channel.Length < 2 || channel.Length > 31 || channel[0] != '#')
			{
				return false;
			}

			for (int i = 1; i < channel.Length; i++)
			{
				char c = channel[i];
				if (c <= 32 || c >= 127 || c == ',' || c == '\x07')
				{
					return false;
				}
			}

			return true;
		}

		public static bool IsValidIrcNick(string nick)
		{
			if (string.IsNullOrEmpty(nick) || nick.Length < 3 || nick.Length > 20)
			{
				return false;
			}

			if (Server.IsReservedUsername(nick))
			{
				return false;
			}

			char first = nick[0];
			if (first == '#' || first == '&' || first == ':' || first == '-' || first == '@')
			{
				return false;
			}

			foreach (char c in nick)
			{
				if (c <= 32 || c >= 127)
				{
					return false;
				}

				if (c == ',' || c == '*' || c == '?' || c == '!' || c == '@' || c == '.' || c == '#' || c == '&' || c == ':')
				{
					return false;
				}
			}

			return true;
		}

		public static bool TryParseCtcpAction(string text, out string actionBody)
		{
			actionBody = null;
			if (string.IsNullOrEmpty(text) || text[0] != '\x01')
			{
				return false;
			}

			string inner = text.EndsWith("\x01", StringComparison.Ordinal) && text.Length >= 2
				? text.Substring(1, text.Length - 2)
				: text.Substring(1);

			if (inner.StartsWith("ACTION ", StringComparison.OrdinalIgnoreCase))
			{
				actionBody = inner.Substring(7).Trim();
				return actionBody.Length > 0;
			}

			return false;
		}

		public static bool IsCtcpMessage(string text)
		{
			return !string.IsNullOrEmpty(text) && text[0] == '\x01';
		}

		// Strips ANSI escape sequences and control characters before sending terminal text to IRC
		public static string StripAnsiForIrc(string text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return string.Empty;
			}

			StringBuilder sb = new StringBuilder(text.Length);
			int i = 0;
			while (i < text.Length)
			{
				char c = text[i];
				if (c == '\x1b')
				{
					i++;
					if (i < text.Length && text[i] == '[')
					{
						i++;
						while (i < text.Length && text[i] >= 0x20 && text[i] <= 0x3F)
						{
							i++;
						}
						if (i < text.Length && text[i] >= 0x40 && text[i] <= 0x7E)
						{
							i++;
						}
					}
					else if (i < text.Length && text[i] == 'O')
					{
						i = Math.Min(i + 2, text.Length);
					}
					else if (i < text.Length && text[i] == ']')
					{
						i++;
						while (i < text.Length && text[i] != '\x07' && text[i] != '\x1b')
						{
							i++;
						}
						if (i < text.Length)
						{
							i++;
						}
					}
					continue;
				}

				if (c >= 32 && c != 127)
				{
					sb.Append(c);
				}

				i++;
			}

			return sb.ToString();
		}

		// Strips mIRC color/formatting control codes and restricts to printable ASCII for Telnet/SSH
		public static string StripIrcFormattingForTerminal(string text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return string.Empty;
			}

			StringBuilder sb = new StringBuilder(text.Length);
			int i = 0;
			while (i < text.Length)
			{
				char c = text[i];

				// mIRC color code: \x03[fg[,bg]] where fg and bg are 1-2 digits
				if (c == '\x03')
				{
					i++;
					int digits = 0;
					while (i < text.Length && digits < 2 && text[i] >= '0' && text[i] <= '9')
					{
						i++;
						digits++;
					}
					if (digits > 0 && i < text.Length && text[i] == ',')
					{
						int commaPos = i;
						i++;
						int bgDigits = 0;
						while (i < text.Length && bgDigits < 2 && text[i] >= '0' && text[i] <= '9')
						{
							i++;
							bgDigits++;
						}
						if (bgDigits == 0)
						{
							// Trailing comma was literal text, not a background color
							i = commaPos;
						}
					}
					continue;
				}

				// mIRC hex color code: \x04RRGGBB[,RRGGBB]
				if (c == '\x04')
				{
					i++;
					int hex = 0;
					while (i < text.Length && hex < 6 && IsHexDigit(text[i]))
					{
						i++;
						hex++;
					}
					if (hex == 6 && i < text.Length && text[i] == ',')
					{
						int commaPos = i;
						i++;
						int bgHex = 0;
						while (i < text.Length && bgHex < 6 && IsHexDigit(text[i]))
						{
							i++;
							bgHex++;
						}
						if (bgHex != 6)
						{
							i = commaPos;
						}
					}
					continue;
				}

				// Other mIRC formatting bytes: bold(0x02), italic(0x1D), underline(0x1F),
				// reverse(0x16), reset(0x0F), monospace(0x11), strikethrough(0x1E)
				if (c == '\x02' || c == '\x0F' || c == '\x11' || c == '\x16' || c == '\x1D' || c == '\x1E' || c == '\x1F')
				{
					i++;
					continue;
				}

				if ((c >= 32 && c < 127) || c > 127)
				{
					sb.Append(c);
				}

				i++;
			}

			return sb.ToString();
		}

		private static bool IsHexDigit(char c)
		{
			return (c >= '0' && c <= '9') ||
			       (c >= 'a' && c <= 'f') ||
			       (c >= 'A' && c <= 'F');
		}
	}
}
