using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace chat
{
	enum IAC : byte
	{
		SE = 240,
		SB = 250,
		WILL = 251, // fb
		WONT = 252, // fc
		DO = 253,   // fd
		DONT = 254, // fe
		IAC = 255,
		BINARY = 0,
		ECHO = 1,
		SUPPRESS_GO_AHEAD = 3,
		LINE_MODE = 34, // 22
		LOCAL_ECHO = 45 // 2d
	}

	public class TelnetClient
	{
		public enum ClientStates
		{
			SENDGREETING,
			USERNAME,
			TEXT
		}

		public enum UserStates
		{
			GUEST,
			USER,
			ADMIN
		}

		private enum TelnetParseState
		{
			Data,
			Iac,
			IacOption,
			Subnegotiation,
			SubnegotiationIac
		}

		private const int BUFFERLEN = 4096;
		private const int LINEBUFFERLEN = 255;

		private readonly object ioLock = new object();
		private readonly byte[] inputBuffer = new byte[BUFFERLEN];
		private readonly TcpClient tcpClient;
		private readonly Server sv;
		private readonly StringBuilder lineBuffer = new StringBuilder();
		private readonly string remoteIp;

		private NetworkStream ns;
		private Timer greetingTimer;
		private TelnetParseState telnetParseState = TelnetParseState.Data;
		private int disconnected = 0;

		public string username;
		public bool userShowTimestamp = false;
		public UserPrefs userPrefs;
		public volatile ClientStates clientState;
		public ChatCommands chatCommands;
		public int slotNumber;
		public volatile UserStates userState = UserStates.GUEST;

		public string FormatedUser
		{
			get
			{
				return string.Format("({0}) {1}", this.slotNumber, this.username ?? "<unknown>");
			}
		}

		public bool HasIp(string ip)
		{
			return !string.IsNullOrEmpty(remoteIp) && string.Equals(ip, remoteIp, StringComparison.Ordinal);
		}

		public void Disconnect()
		{
			Interlocked.Exchange(ref disconnected, 1);

			Timer timerToDispose;
			NetworkStream streamToClose;
			lock (ioLock)
			{
				timerToDispose = this.greetingTimer;
				this.greetingTimer = null;
				streamToClose = this.ns;
				this.ns = null;
			}

			try { timerToDispose?.Stop(); } catch { }
			try { timerToDispose?.Dispose(); } catch { }
			try { streamToClose?.Close(); } catch { }
			try { this.tcpClient?.Close(); } catch { }
		}

		public TelnetClient(TcpClient tcpClient, Server sv, int slotNumber)
		{
			this.tcpClient = tcpClient;
			this.sv = sv;
			this.clientState = ClientStates.SENDGREETING;
			this.slotNumber = slotNumber;
			this.chatCommands = new ChatCommands();
			this.userPrefs = new UserPrefs();

			try
			{
				if (tcpClient?.Client?.RemoteEndPoint is IPEndPoint endPoint)
				{
					this.remoteIp = endPoint.Address.ToString();
				}
			}
			catch
			{
				this.remoteIp = null;
			}
		}

		public void Run()
		{
			// Request binary + server echo + linemode negotiation from telnet clients
			byte[] init =
			{
				(byte)IAC.IAC, (byte)IAC.DO, (byte)IAC.BINARY,
				(byte)IAC.IAC, (byte)IAC.WILL, (byte)IAC.ECHO,
				(byte)IAC.IAC, (byte)IAC.DO, (byte)IAC.LINE_MODE
			};

			try
			{
				NetworkStream stream = this.tcpClient.GetStream();
				lock (ioLock)
				{
					if (disconnected != 0)
					{
						return;
					}
					this.ns = stream;
					this.ns.Write(init, 0, init.Length);

					Timer ti = new Timer(2000)
					{
						AutoReset = false
					};
					ti.Elapsed += (_, _) => OnTimerEvent();
					this.greetingTimer = ti;
					ti.Start();
				}

				_ = ReadLoopAsync();
			}
			catch (Exception)
			{
				this.UnexpectedLogout();
			}
		}

		private void OnTimerEvent()
		{
			TransitionToUsername(includeTelnetWarning: true);
		}

		private void TransitionToUsername(bool includeTelnetWarning)
		{
			bool shouldSendWelcome = false;
			Timer timerToDispose = null;

			lock (ioLock)
			{
				if (disconnected == 0 && this.clientState == ClientStates.SENDGREETING)
				{
					this.clientState = ClientStates.USERNAME;
					shouldSendWelcome = true;
					timerToDispose = this.greetingTimer;
					this.greetingTimer = null;
				}
			}

			try { timerToDispose?.Stop(); } catch { }
			try { timerToDispose?.Dispose(); } catch { }

			if (shouldSendWelcome)
			{
				if (includeTelnetWarning)
				{
					SendToUser("Warning: Your telnet did not respond to my configuration requests and may not behave properly.\r\n");
				}
				WelcomeMessage();
			}
		}

		private void WelcomeMessage()
		{
			string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.5.0.0";
			StringBuilder sb = new StringBuilder();
			sb.Append("          Conversation - utility\r\n");
			sb.Append("            ******************\r\n");
			sb.Append("            * C * H * A * T *\r\n");
			sb.Append("            ******************\r\n");
			sb.AppendFormat("              V1.5 build:{0}\r\n", version);
			sb.Append("    Programmed by Niels Huesken in C# using MonoDevelop\r\n");
			sb.Append("    extended by Markus Feilen\r\n");
			sb.Append("    (C) 2012\r\n");
			sb.Append("    Thanx mono-guys\r\n\r\n");
			sb.Append("Please enter your username: ");
			this.SendToUser(sb.ToString());
		}

		private async Task ReadLoopAsync()
		{
			try
			{
				while (disconnected == 0)
				{
					NetworkStream stream;
					lock (ioLock)
					{
						stream = this.ns;
					}

					if (stream == null)
					{
						break;
					}

					int bytesRead = await stream.ReadAsync(inputBuffer, 0, BUFFERLEN).ConfigureAwait(false);
					if (bytesRead < 1)
					{
						break;
					}

					ProcessIncomingBytes(inputBuffer, bytesRead);
				}
			}
			catch (ObjectDisposedException)
			{
				Console.WriteLine("User exited");
			}
			catch (IOException)
			{
				Console.WriteLine("User disconnected");
			}
			catch (Exception ex)
			{
				Console.WriteLine("Client read error: " + ex.Message);
			}
			finally
			{
				this.UnexpectedLogout();
			}
		}

		private void ProcessIncomingBytes(byte[] buffer, int count)
		{
			for (int i = 0; i < count; i++)
			{
				byte b = buffer[i];

				switch (telnetParseState)
				{
					case TelnetParseState.Data:
						if (b == (byte)IAC.IAC)
						{
							if (this.clientState == ClientStates.SENDGREETING)
							{
								TransitionToUsername(includeTelnetWarning: false);
							}
							telnetParseState = TelnetParseState.Iac;
						}
						else
						{
							if (this.clientState == ClientStates.SENDGREETING)
							{
								// Raw TCP client sent data before greeting timer expired
								TransitionToUsername(includeTelnetWarning: false);
							}

							if (this.clientState == ClientStates.TEXT || this.clientState == ClientStates.USERNAME)
							{
								ProcessChar((char)b);
							}
						}
						break;

					case TelnetParseState.Iac:
						if (b == (byte)IAC.IAC)
						{
							// Escaped 0xFF data byte; ignore as non-ASCII
							telnetParseState = TelnetParseState.Data;
						}
						else if (b == (byte)IAC.WILL || b == (byte)IAC.WONT || b == (byte)IAC.DO || b == (byte)IAC.DONT)
						{
							telnetParseState = TelnetParseState.IacOption;
						}
						else if (b == (byte)IAC.SB)
						{
							telnetParseState = TelnetParseState.Subnegotiation;
						}
						else
						{
							// 2-byte Telnet command (NOP, GA, etc.)
							telnetParseState = TelnetParseState.Data;
						}
						break;

					case TelnetParseState.IacOption:
						// Consume option byte
						telnetParseState = TelnetParseState.Data;
						break;

					case TelnetParseState.Subnegotiation:
						if (b == (byte)IAC.IAC)
						{
							telnetParseState = TelnetParseState.SubnegotiationIac;
						}
						break;

					case TelnetParseState.SubnegotiationIac:
						if (b == (byte)IAC.SE)
						{
							telnetParseState = TelnetParseState.Data;
						}
						else if (b == (byte)IAC.IAC)
						{
							telnetParseState = TelnetParseState.Subnegotiation;
						}
						else
						{
							telnetParseState = TelnetParseState.Data;
						}
						break;
				}
			}
		}

		// Process every key stroke
		private void ProcessChar(char chr)
		{
			// <slotNumber>[TAB] replaces the typed user number with "<username>: "
			if (this.clientState == ClientStates.TEXT && chr == 9)
			{
				int targetSlot = -1;
				lock (ioLock)
				{
					if (lineBuffer.Length >= 1 && lineBuffer.Length <= 3 && IsAllDigits(lineBuffer))
					{
						int.TryParse(lineBuffer.ToString(), out targetSlot);
					}
				}

				if (targetSlot > 0 && targetSlot != this.slotNumber)
				{
					TelnetClient telnetClient = Server.GetTelById(targetSlot);
					if (telnetClient != null && telnetClient.clientState == ClientStates.TEXT)
					{
						bool failed = false;
						lock (ioLock)
						{
							failed = !TryWriteBackSpaceLocked();
							lineBuffer.Clear();
							lineBuffer.Append(telnetClient.username + ": ");
							if (!failed)
							{
								failed = !TryWriteLineBufferLocked();
							}
						}

						if (failed)
						{
							this.UnexpectedLogout();
						}
					}
				}
				return;
			}

			if (chr == 10 || chr == 13) // line feed || carriage return
			{
				string submittedLine = null;
				ClientStates stateAtSubmit;
				bool failed = false;

				lock (ioLock)
				{
					stateAtSubmit = this.clientState;
					if (lineBuffer.Length != 0)
					{
						submittedLine = lineBuffer.ToString();
						if (stateAtSubmit == ClientStates.TEXT)
						{
							failed = !TryWriteBackSpaceLocked();
						}
						lineBuffer.Clear();
					}
				}

				if (failed)
				{
					this.UnexpectedLogout();
					return;
				}

				if (submittedLine != null)
				{
					if (stateAtSubmit == ClientStates.USERNAME)
					{
						SetUserName(submittedLine);
					}
					else if (stateAtSubmit == ClientStates.TEXT)
					{
						MessageItem messageItem = new MessageItem
						{
							message = submittedLine,
							client = this
						};
						sv.Add(messageItem);
					}
				}
				return;
			}

			if (chr == 8 || chr == 127) // backspace || DEL
			{
				bool failed = false;
				lock (ioLock)
				{
					if (lineBuffer.Length > 0)
					{
						lineBuffer.Remove(lineBuffer.Length - 1, 1);
						failed = !TryWriteStringLocked("\x08 \x08");
					}
				}

				if (failed)
				{
					this.UnexpectedLogout();
				}
				return;
			}

			if (chr > 31 && chr < 127) // printable ASCII chars
			{
				bool failed = false;
				lock (ioLock)
				{
					if (this.clientState == ClientStates.USERNAME)
					{
						// Username: no spaces, max length 20
						if (chr == 32 || lineBuffer.Length >= 20)
						{
							return;
						}

						lineBuffer.Append(chr);
						failed = !TryWriteCharLocked(chr);
					}
					else if (lineBuffer.Length < LINEBUFFERLEN)
					{
						lineBuffer.Append(chr);
						string tmp = lineBuffer.ToString();
						if (ShouldMaskPasswordChar(tmp))
						{
							failed = !TryWriteCharLocked('*');
						}
						else
						{
							failed = !TryWriteCharLocked(chr);
						}
					}
				}

				if (failed)
				{
					this.UnexpectedLogout();
				}
			}
		}

		private static bool IsAllDigits(StringBuilder sb)
		{
			for (int i = 0; i < sb.Length; i++)
			{
				if (sb[i] < '0' || sb[i] > '9')
				{
					return false;
				}
			}
			return sb.Length > 0;
		}

		private static bool ShouldMaskPasswordChar(string currentBuffer)
		{
			return currentBuffer.Length > 4 &&
			       (currentBuffer.StartsWith(".li ", StringComparison.OrdinalIgnoreCase) ||
			        currentBuffer.StartsWith(".re ", StringComparison.OrdinalIgnoreCase));
		}

		public void BackSpace()
		{
			bool failed;
			lock (ioLock)
			{
				failed = !TryWriteBackSpaceLocked();
			}

			if (failed)
			{
				this.UnexpectedLogout();
			}
		}

		public void LineBufferOut() // writes current input buffer back to client
		{
			bool failed;
			lock (ioLock)
			{
				failed = !TryWriteLineBufferLocked();
			}

			if (failed)
			{
				this.UnexpectedLogout();
			}
		}

		public void SendInterruptMessage(string message)
		{
			bool failed;
			lock (ioLock)
			{
				if (disconnected != 0 || ns == null)
				{
					return;
				}

				failed = !TryWriteBackSpaceLocked()
				      || !TryWriteStringLocked(this.getTimestampString() + message)
				      || !TryWriteLineBufferLocked();
			}

			if (failed)
			{
				this.UnexpectedLogout();
			}
		}

		public void SendInterruptWhisper(string message, bool highlight)
		{
			bool failed;
			string payload = highlight
				? this.userPrefs.GetWhisperHighlightingAnsi() + this.getTimestampString() + message + this.userPrefs.GetDefaultAnsi() + "\r\n"
				: this.getTimestampString() + message + "\r\n";

			lock (ioLock)
			{
				if (disconnected != 0 || ns == null)
				{
					return;
				}

				failed = !TryWriteBackSpaceLocked()
				      || !TryWriteStringLocked(payload)
				      || !TryWriteLineBufferLocked();
			}

			if (failed)
			{
				this.UnexpectedLogout();
			}
		}

		private bool TryWriteBackSpaceLocked()
		{
			for (int cou = 0; cou < lineBuffer.Length; cou++)
			{
				if (!TryWriteStringLocked("\x08 \x08"))
				{
					return false;
				}
			}
			return true;
		}

		private bool TryWriteLineBufferLocked()
		{
			string tmp = lineBuffer.ToString();
			if (tmp.Length == 0)
			{
				return true;
			}

			if (ShouldMaskPasswordChar(tmp))
			{
				string masked = tmp.Substring(0, 4) + new string('*', tmp.Length - 4);
				return TryWriteStringLocked(masked);
			}

			return TryWriteStringLocked(tmp);
		}

		private void SetUserName(string candidate)
		{
			if (candidate.Length < 3 || candidate.Length > 20)
			{
				this.SendToUser("\r\nUsername must be at least 3- and maximum 20 letters\r\n");
				this.SendToUser("Try again: ");
				return;
			}

			if (!Server.TryClaimUsername(this, candidate))
			{
				this.SendToUser("\r\nUsername already exists.\r\n");
				this.SendToUser("Try again: ");
				return;
			}

			this.SendToUser("\r\nYou're all set. Enjoy your conversation.\r\n");
			Server.SendAll(string.Format("+++ ({0}) {1} +++\r\n", this.slotNumber, this.username));
		}

		private void UnexpectedLogout()
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			this.Disconnect();

			bool wasInChat = this.clientState == ClientStates.TEXT;
			if (Server.RemoveMe(this, out TelnetClient promotedOp))
			{
				Console.WriteLine("Socket unexpectedly closed");
				if (wasInChat)
				{
					Server.SendAll(string.Format("--- ({0}) {1} --- (hangup)\r\n", this.slotNumber, this.username));
				}
				Server.NotifyPromotedOp(promotedOp);
			}
		}

		private bool TryWriteCharLocked(char chr)
		{
			if (this.ns == null)
			{
				return false;
			}

			try
			{
				byte[] bytesToSend = Encoding.ASCII.GetBytes(chr.ToString());
				this.ns.WriteByte(bytesToSend[0]);
				return true;
			}
			catch (IOException)
			{
				return false;
			}
			catch (ObjectDisposedException)
			{
				return false;
			}
		}

		private bool TryWriteStringLocked(string message)
		{
			if (this.ns == null)
			{
				return false;
			}

			try
			{
				byte[] bytesToSend = Encoding.ASCII.GetBytes(message);
				this.ns.Write(bytesToSend, 0, bytesToSend.Length);
				return true;
			}
			catch (IOException)
			{
				return false;
			}
			catch (ObjectDisposedException)
			{
				return false;
			}
		}

		public void SendToUser(string message)
		{
			bool failed;
			lock (ioLock)
			{
				if (disconnected != 0 || ns == null)
				{
					return;
				}
				failed = !TryWriteStringLocked(message);
			}

			if (failed)
			{
				this.UnexpectedLogout();
			}
		}

		public void SendLineToUser(string message)
		{
			this.SendToUser(message + "\r\n");
		}

		// sends highlighted text to client with ANSI sequences
		public void SendLineToUserHighlight(string message)
		{
			this.SendToUser(
				this.userPrefs.GetWhisperHighlightingAnsi() +
				this.getTimestampString() +
				message +
				this.userPrefs.GetDefaultAnsi() +
				"\r\n");
		}

		// returns time stamp prefix if necessary
		public string getTimestampString()
		{
			if (!this.userShowTimestamp)
			{
				return "";
			}

			string formattedDate = DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
			return "[" + formattedDate + "] ";
		}
	}
}
