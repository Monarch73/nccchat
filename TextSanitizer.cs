using System;
using System.Text;

namespace chat
{
	public static class TextSanitizer
	{
		public static string StripAnsi(string text)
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

		public static string StripIrcFormatting(string text)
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

		// Clean outbound chat text for browser clients (strips both ANSI escapes and mIRC control codes)
		public static string SanitizeForWebOutput(string text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return string.Empty;
			}

			return StripIrcFormatting(StripAnsi(text));
		}

		// Clean inbound browser text for cross-transport delivery to Telnet, SSH, IRC, and Web
		public static string SanitizeWebInput(string text, int maxLength)
		{
			if (string.IsNullOrEmpty(text) || maxLength <= 0)
			{
				return string.Empty;
			}

			string cleaned = StripIrcFormatting(StripAnsi(text));
			StringBuilder sb = new StringBuilder(Math.Min(cleaned.Length, maxLength));
			foreach (char c in cleaned)
			{
				if (c == '\r' || c == '\n' || c == '\0' || c < 32 || c == 127)
				{
					continue;
				}

				sb.Append(c);
				if (sb.Length >= maxLength)
				{
					break;
				}
			}

			return sb.ToString().Trim();
		}

		private static bool IsHexDigit(char c)
		{
			return (c >= '0' && c <= '9') ||
			       (c >= 'a' && c <= 'f') ||
			       (c >= 'A' && c <= 'F');
		}
	}
}
