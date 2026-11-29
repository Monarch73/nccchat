using System;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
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

	public class TelnetClient : IChatClient
	{
		public enum ClientStates
		{
			SENDGREETING,
			USERNAME,
			TEXT
		}

		private enum TelnetParseState
		{
			Data,
			Iac,
			IacOption,
			Subnegotiation,
			SubnegotiationIac
		}

		private enum EscapeParseState
		{
			Normal,
			EscReceived,
			Csi,
			Ss3,
			Osc,
			OscEsc
		}

		private const int LINEBUFFERLEN = 255;

		private readonly object ioLock = new object();
		private readonly IClientTransport transport;
		private readonly Server sv;
		private readonly StringBuilder lineBuffer = new StringBuilder();
		private readonly string preselectedUsername;

		private Timer greetingTimer;
		private TelnetParseState telnetParseState = TelnetParseState.Data;
		private EscapeParseState escapeParseState = EscapeParseState.Normal;
		private int disconnected = 0;

		public string username;
		public bool userShowTimestamp = false;
		public UserPrefs userPrefs;
		public volatile ClientStates clientState;
		public ChatCommands chatCommands;
		public int slotNumber;
		public volatile UserRole userState = UserRole.Guest;

		public int SlotNumber => this.slotNumber;
		public string Username { get => this.username; set => this.username = value; }
		public string FormattedUser => this.FormatedUser;
		public UserPrefs Prefs => this.userPrefs;
		public bool IsActive => this.clientState == ClientStates.TEXT;

		public ChatClientState State
		{
			get => this.clientState switch
			{
				ClientStates.SENDGREETING => ChatClientState.Connecting,
				ClientStates.USERNAME => ChatClientState.Authenticating,
				_ => ChatClientState.Active
			};
			set => this.clientState = value switch
			{
				ChatClientState.Connecting => ClientStates.SENDGREETING,
				ChatClientState.Authenticating => ClientStates.USERNAME,
				_ => ClientStates.TEXT
			};
		}

		public UserRole Role
		{
			get => this.userState;
			set => this.userState = value;
		}

		public string FormatedUser
		{
			get
			{
				return string.Format("({0}) {1}", this.slotNumber, this.username ?? "<unknown>");
			}
		}

		public bool HasIp(string ip)
		{
			string remoteIp = this.transport?.RemoteIp;
			return !string.IsNullOrEmpty(remoteIp) && string.Equals(ip, remoteIp, StringComparison.Ordinal);
		}

		public void Disconnect(string reason = null)
		{
			Interlocked.Exchange(ref disconnected, 1);

			Timer timerToDispose;
			lock (ioLock)
			{
				timerToDispose = this.greetingTimer;
				this.greetingTimer = null;
			}

			try { timerToDispose?.Stop(); } catch { }
			try { timerToDispose?.Dispose(); } catch { }
			try { this.transport?.Close(); } catch { }
		}

		public TelnetClient(TcpClient tcpClient, Server sv, int slotNumber)
			: this(new TelnetTransport(tcpClient), sv, slotNumber, preselectedUsername: null)
		{
		}

		public TelnetClient(IClientTransport transport, Server sv, int slotNumber, string preselectedUsername = null)
		{
			this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
			this.sv = sv ?? throw new ArgumentNullException(nameof(sv));
			this.clientState = transport.RequiresTelnetNegotiation ? ClientStates.SENDGREETING : ClientStates.USERNAME;
			this.slotNumber = slotNumber;
			this.preselectedUsername = preselectedUsername;
			this.chatCommands = new ChatCommands();
			this.userPrefs = new UserPrefs();
		}

		public void Run()
		{
			try
			{
				if (this.transport.RequiresTelnetNegotiation)
				{
					lock (ioLock)
					{
						if (Volatile.Read(ref disconnected) != 0)
						{
							return;
						}

						Timer ti = new Timer(2000)
						{
							AutoReset = false
						};
						ti.Elapsed += (_, _) => OnTimerEvent();
						this.greetingTimer = ti;
						ti.Start();
					}

					this.transport.Start(ProcessIncomingBytes, UnexpectedLogout);
				}
				else
				{
					// SSH and other pre-negotiated raw PTY transports:
					// send banner & claim preselected username before delivering buffered keystrokes
					SendWelcomeAndHandlePreselectedUsername();
					this.transport.Start(ProcessIncomingBytes, UnexpectedLogout);
				}
			}
			catch (Exception)
			{
				this.UnexpectedLogout();
			}
		}

		private void SendWelcomeAndHandlePreselectedUsername()
		{
			if (!string.IsNullOrWhiteSpace(this.preselectedUsername))
			{
				string candidate = this.preselectedUsername.Trim();
				SendWelcomeBanner(promptForUsername: false);

				if (IsValidUsername(candidate))
				{
					if (Server.TryClaimUsername(this, candidate))
					{
						this.SendToUser(string.Format("Welcome, {0}! You're all set. Enjoy your conversation.\r\n", this.username));
						Server.BroadcastUserJoinedChat(this);
						return;
					}

					this.SendToUser(string.Format("Username '{0}' already exists.\r\n", candidate));
				}
				else
				{
					this.SendToUser("SSH username must be 3-20 printable ASCII characters without spaces.\r\n");
				}

				this.SendToUser("Please enter your username: ");
			}
			else
			{
				SendWelcomeBanner(promptForUsername: true);
			}
		}

		private static bool IsValidUsername(string candidate)
		{
			if (string.IsNullOrEmpty(candidate) || candidate.Length < 3 || candidate.Length > 20)
			{
				return false;
			}

			foreach (char c in candidate)
			{
				if (c <= 32 || c >= 127)
				{
					return false;
				}
			}

			return true;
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
				if (Volatile.Read(ref disconnected) == 0 && this.clientState == ClientStates.SENDGREETING)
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
				SendWelcomeBanner(promptForUsername: true);
			}
		}

		private void SendWelcomeBanner(bool promptForUsername)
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
			if (promptForUsername)
			{
				sb.Append("Please enter your username: ");
			}
			this.SendToUser(sb.ToString());
		}

		private void ProcessIncomingBytes(byte[] buffer, int count)
		{
			if (!this.transport.RequiresTelnetNegotiation)
			{
				for (int i = 0; i < count; i++)
				{
					if (Volatile.Read(ref disconnected) != 0)
					{
						break;
					}
					ProcessChar((char)buffer[i]);
				}
				return;
			}

			for (int i = 0; i < count; i++)
			{
				if (Volatile.Read(ref disconnected) != 0)
				{
					break;
				}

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

		// Filters multi-byte ANSI CSI (\x1b[...), SS3 (\x1bO...), and OSC (\x1b]...) sequences
		// (e.g. arrow keys \x1b[A, Home/End, Delete \x1b[3~, F1-F12) so they never leak into input.
		private bool FilterAnsiEscapeSequence(char chr)
		{
			switch (escapeParseState)
			{
				case EscapeParseState.Normal:
					if (chr == '\x1b')
					{
						escapeParseState = EscapeParseState.EscReceived;
						return true;
					}
					return false;

				case EscapeParseState.EscReceived:
					if (chr == '[')
					{
						escapeParseState = EscapeParseState.Csi;
						return true;
					}
					if (chr == 'O')
					{
						escapeParseState = EscapeParseState.Ss3;
						return true;
					}
					if (chr == ']')
					{
						escapeParseState = EscapeParseState.Osc;
						return true;
					}
					if (chr == '\x1b')
					{
						// Repeated ESC: stay in EscReceived
						return true;
					}
					// Bare ESC followed by a regular character: exit escape state and process chr normally
					escapeParseState = EscapeParseState.Normal;
					return false;

				case EscapeParseState.Csi:
					// Parameter bytes (0x30-0x3F) and intermediate bytes (0x20-0x2F)
					if (chr >= 0x20 && chr <= 0x3F)
					{
						return true;
					}
					// Final byte (0x40-0x7E) terminates CSI sequence
					if (chr >= 0x40 && chr <= 0x7E)
					{
						escapeParseState = EscapeParseState.Normal;
						return true;
					}
					// Control/unexpected byte interrupts CSI: reset and allow normal handling
					escapeParseState = EscapeParseState.Normal;
					return false;

				case EscapeParseState.Ss3:
					// SS3 sequences have a single final byte (e.g. \x1bOP .. \x1bOS, \x1bOA .. \x1bOD)
					escapeParseState = EscapeParseState.Normal;
					return true;

				case EscapeParseState.Osc:
					if (chr == '\x07') // BEL terminates OSC
					{
						escapeParseState = EscapeParseState.Normal;
						return true;
					}
					if (chr == '\x1b')
					{
						escapeParseState = EscapeParseState.OscEsc;
						return true;
					}
					return true;

				case EscapeParseState.OscEsc:
					escapeParseState = EscapeParseState.Normal;
					return true;

				default:
					escapeParseState = EscapeParseState.Normal;
					return false;
			}
		}

		// Process every key stroke
		private void ProcessChar(char chr)
		{
			if (FilterAnsiEscapeSequence(chr))
			{
				return;
			}

			// Handle Ctrl+C (0x03) or Ctrl+D (0x04 on empty line) for clean exit in raw SSH/Telnet sessions
			if (chr == 3 || (chr == 4 && IsLineBufferEmpty()))
			{
				GracefulExit();
				return;
			}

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
					IChatClient targetClient = Server.GetClientById(targetSlot);
					if (targetClient != null && targetClient.IsActive)
					{
						bool failed = false;
						lock (ioLock)
						{
							failed = !TryWriteBackSpaceLocked();
							lineBuffer.Clear();
							lineBuffer.Append(targetClient.Username + ": ");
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

		private bool IsLineBufferEmpty()
		{
			lock (ioLock)
			{
				return lineBuffer.Length == 0;
			}
		}

		private void GracefulExit()
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			bool wasInChat = this.clientState == ClientStates.TEXT;
			if (wasInChat)
			{
				lock (ioLock)
				{
					TryWriteStringLocked("\r\nGood Bye\r\n");
				}
			}

			Server.RemoveMe(this, out ChannelOpPromotion? promotedOp);
			this.Disconnect("normal exit");

			if (wasInChat)
			{
				Server.BroadcastUserLeftChat(this, "normal exit", isNormalExit: true);
			}
			Server.NotifyPromotedOp(promotedOp);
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
				if (Volatile.Read(ref disconnected) != 0)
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
				if (Volatile.Read(ref disconnected) != 0)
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
			Server.BroadcastUserJoinedChat(this);
		}

		private void UnexpectedLogout()
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			this.Disconnect("hangup");

			bool wasInChat = this.clientState == ClientStates.TEXT;
			if (Server.RemoveMe(this, out ChannelOpPromotion? promotedOp))
			{
				Console.WriteLine("Socket unexpectedly closed");
				if (wasInChat)
				{
					Server.BroadcastUserLeftChat(this, "hangup", isNormalExit: false);
				}
				Server.NotifyPromotedOp(promotedOp);
			}
		}

		private bool TryWriteCharLocked(char chr)
		{
			byte[] bytesToSend = Encoding.ASCII.GetBytes(chr.ToString());
			return this.transport.TryWriteByte(bytesToSend[0]);
		}

		private bool TryWriteStringLocked(string message)
		{
			byte[] bytesToSend = Encoding.ASCII.GetBytes(message);
			return this.transport.TryWrite(bytesToSend, 0, bytesToSend.Length);
		}

		public void SendToUser(string message)
		{
			bool failed;
			lock (ioLock)
			{
				if (Volatile.Read(ref disconnected) != 0)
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

		// IChatClient event callbacks (retro terminal formatting)

		public void OnChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false)
		{
			if (isAction)
			{
				this.SendInterruptMessage(string.Format("* ({0}) {1} {2}\r\n", sender.SlotNumber, sender.Username, message));
				return;
			}

			this.SendInterruptMessage(string.Format("({0}) {1} {2}: {3}\r\n", sender.SlotNumber, sender.Username, verb, message));
		}

		public void OnWhisperReceived(IChatClient sender, string verb, string message)
		{
			string formatted = string.Format("({0}) {1} {2}: {3}", sender.SlotNumber, sender.Username, verb, message);
			this.SendInterruptWhisper(formatted, this.userPrefs.IsWhisperHighlighting());
		}

		public void OnWhisperSent(IChatClient target, string message)
		{
			string formatted = string.Format("Whisper to ({0}) {1}: {2}", target.SlotNumber, target.Username, message);
			if (this.userPrefs.IsWhisperHighlighting())
			{
				this.SendLineToUserHighlight(formatted);
			}
			else
			{
				this.SendLineToUser(this.getTimestampString() + formatted);
			}
		}

		public void OnUserJoinedChat(IChatClient joinedUser)
		{
			this.SendInterruptMessage(string.Format("+++ ({0}) {1} +++\r\n", joinedUser.SlotNumber, joinedUser.Username));
		}

		public void OnUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit)
		{
			string label = isNormalExit
				? "normal exit"
				: (string.IsNullOrEmpty(reason) ? "hangup" : reason);
			this.SendInterruptMessage(string.Format("--- ({0}) {1} --- ({2})\r\n", leftUser.SlotNumber, leftUser.Username, label));
		}

		public void OnUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin)
		{
			string message = string.Format("--- {0} --- (dropped by {1})\r\n", droppedUser.FormattedUser, admin.FormattedUser);
			if (ReferenceEquals(droppedUser, this))
			{
				this.SendToUser(message);
			}
			else
			{
				this.SendInterruptMessage(message);
			}
		}

		public void OnChannelCreated(IChatClient creator, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			this.SendInterruptMessage(string.Format("User {0} creates channel `({1}) {2}`\r\n", creator.FormattedUser, newChannelNumber, newChannelName));
		}

		public void OnUserSwitchedChannel(IChatClient user, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			this.SendInterruptMessage(string.Format(">>>> User '{0}' moved to channel '({1}) {2}' >>>>\r\n",
				user.Username.ToUpperInvariant(), newChannelNumber, newChannelName));
		}

		public void OnUserDroppedFromChannel(IChatClient operatorUser, IChatClient droppedUser, int oldChannelNumber, string oldChannelName)
		{
			this.SendInterruptMessage(string.Format("--- User ({0}) {1} dropped down to channel LOBBY ---\r\n",
				droppedUser.SlotNumber, droppedUser.Username.ToUpperInvariant()));
			if (ReferenceEquals(droppedUser, this))
			{
				this.SendInterruptMessage("--- You were kindly asked to return to LOBBY ---\r\n");
			}
		}

		public void OnChannelOpChanged(IChatClient previousOp, IChatClient newOp, int channelNumber, string channelName, string channelPassword, bool previousOpLeft)
		{
			if (!ReferenceEquals(newOp, this))
			{
				return;
			}

			if (previousOpLeft)
			{
				this.SendInterruptMessage("--- Previous channel operator left. You are the channel operator now! ---\r\n");
				return;
			}

			StringBuilder targetMsg = new StringBuilder();
			targetMsg.Append("--- You are the channel operator now! ---\r\n");
			if (!string.IsNullOrEmpty(channelPassword))
			{
				targetMsg.AppendFormat("Channel is protected with password '{0}'\r\n", channelPassword);
			}
			this.SendInterruptMessage(targetMsg.ToString());
		}

		public void OnChannelPasswordChanged(IChatClient operatorUser, int channelNumber, string channelName, bool isProtected)
		{
			// Terminal clients do not broadcast channel password changes to other members
		}

		public void OnChannelInvite(IChatClient inviter, int channelNumber, string channelName, string channelPassword)
		{
			StringBuilder inviteMsg = new StringBuilder();
			inviteMsg.AppendFormat(
				"User ({0}) {1} invites you to channel `({2}) {3}`\r\n",
				inviter.SlotNumber,
				inviter.Username.ToUpperInvariant(),
				channelNumber,
				channelName);

			if (!string.IsNullOrEmpty(channelPassword))
			{
				inviteMsg.AppendFormat("Channel is protected with password '{0}'\r\n", channelPassword);
			}

			this.SendInterruptMessage(inviteMsg.ToString());
		}

		public void OnUserPromotedToAdmin(IChatClient promotedUser)
		{
			this.SendInterruptMessage(string.Format("({0}) {1} >>> ADMIN\r\n", promotedUser.SlotNumber, promotedUser.Username));
		}

		public void OnUserRenamed(IChatClient renamedUser, string oldUsername, string newUsername)
		{
			this.SendInterruptMessage(string.Format("--- ({0}) {1} is now known as {2} ---\r\n", renamedUser.SlotNumber, oldUsername, newUsername));
		}

		public void OnSystemNotice(string message)
		{
			if (string.IsNullOrEmpty(message))
			{
				return;
			}

			this.SendInterruptMessage(message.EndsWith("\n", StringComparison.Ordinal) ? message : message + "\r\n");
		}
	}
}
