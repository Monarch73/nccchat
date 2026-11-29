using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace chat
{
	public class IrcClient : IChatClient
	{
		private const int MaxInboundLineBytes = 1024;
		private const int ReadBufferSize = 4096;
		private const int MaxMissedPings = 3;
		private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(30);
		private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue - 1);

		private readonly TcpClient tcpClient;
		private readonly Server chatServer;
		private readonly IrcSettings settings;
		private readonly DateTime serverCreatedAtUtc;
		private readonly string remoteIp;
		private readonly object stateLock = new object();
		private readonly object writeLock = new object();

		private NetworkStream stream;
		private Timer registrationTimer;
		private Timer pingTimer;
		private Timer idleTimer;

		private string pendingNick;
		private string pendingPassword;
		private bool userReceived = false;
		private bool capNegotiating = false;
		private bool inIrcChannel = false;

		private long lastInboundTimestamp;
		private long lastUserActivityTimestamp;
		private bool awaitingPong = false;
		private int missedPings = 0;
		private int disconnected = 0;

		private volatile ChatClientState clientState = ChatClientState.Authenticating;
		private volatile UserRole userRole = UserRole.Guest;

		public int SlotNumber { get; }
		public string Username { get; set; }
		public string FormattedUser => string.Format("({0}) {1}", this.SlotNumber, this.Username ?? "<unknown>");
		public ChatClientState State { get => this.clientState; set => this.clientState = value; }
		public UserRole Role { get => this.userRole; set => this.userRole = value; }
		public UserPrefs Prefs { get; }
		public bool IsActive => this.clientState == ChatClientState.Active;

		public IrcClient(
			TcpClient tcpClient,
			Server chatServer,
			int slotNumber,
			IrcSettings settings,
			DateTime serverCreatedAtUtc)
		{
			this.tcpClient = tcpClient ?? throw new ArgumentNullException(nameof(tcpClient));
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.SlotNumber = slotNumber;
			this.settings = settings ?? new IrcSettings();
			this.serverCreatedAtUtc = serverCreatedAtUtc;
			this.Prefs = new UserPrefs();

			long now = Stopwatch.GetTimestamp();
			this.lastInboundTimestamp = now;
			this.lastUserActivityTimestamp = now;

			try
			{
				if (tcpClient.Client?.RemoteEndPoint is IPEndPoint endPoint)
				{
					this.remoteIp = endPoint.Address.ToString();
				}
			}
			catch
			{
				this.remoteIp = null;
			}
		}

		public bool HasIp(string ip)
		{
			return !string.IsNullOrEmpty(this.remoteIp) &&
			       string.Equals(ip, this.remoteIp, StringComparison.Ordinal);
		}

		public void Run()
		{
			try
			{
				NetworkStream ns = this.tcpClient.GetStream();
				lock (writeLock)
				{
					if (Volatile.Read(ref disconnected) != 0)
					{
						return;
					}
					this.stream = ns;
				}

				lock (stateLock)
				{
					if (Volatile.Read(ref disconnected) == 0 && !this.IsActive)
					{
						this.registrationTimer = new Timer(OnRegistrationTimeout, null, RegistrationTimeout, Timeout.InfiniteTimeSpan);
					}
				}

				_ = ReadLoopAsync(ns);
			}
			catch
			{
				UnexpectedClose("Connection error", sendErrorLine: false);
			}
		}

		private async Task ReadLoopAsync(NetworkStream ns)
		{
			byte[] readBuf = new byte[ReadBufferSize];
			byte[] lineBuf = new byte[MaxInboundLineBytes];
			int lineLen = 0;
			bool discardingOverlongLine = false;

			try
			{
				while (Volatile.Read(ref disconnected) == 0)
				{
					int bytesRead = await ns.ReadAsync(readBuf, 0, readBuf.Length).ConfigureAwait(false);
					if (bytesRead <= 0)
					{
						break;
					}

					Volatile.Write(ref lastInboundTimestamp, Stopwatch.GetTimestamp());

					for (int i = 0; i < bytesRead; i++)
					{
						if (Volatile.Read(ref disconnected) != 0)
						{
							break;
						}

						byte b = readBuf[i];
						if (b == (byte)'\n')
						{
							if (!discardingOverlongLine && lineLen > 0)
							{
								int effectiveLen = (lineLen > 0 && lineBuf[lineLen - 1] == (byte)'\r')
									? lineLen - 1
									: lineLen;
								if (effectiveLen > 0)
								{
									string rawLine = Encoding.UTF8.GetString(lineBuf, 0, effectiveLen);
									HandleRawLine(rawLine);
								}
							}

							lineLen = 0;
							discardingOverlongLine = false;
						}
						else if (!discardingOverlongLine)
						{
							if (lineLen < MaxInboundLineBytes)
							{
								lineBuf[lineLen++] = b;
							}
							else
							{
								discardingOverlongLine = true;
							}
						}
					}
				}
			}
			catch (ObjectDisposedException)
			{
			}
			catch (IOException)
			{
			}
			catch (Exception ex)
			{
				Console.WriteLine("IRC client read error: " + ex.Message);
			}
			finally
			{
				UnexpectedClose("hangup", sendErrorLine: false);
			}
		}

		private void HandleRawLine(string rawLine)
		{
			if (!IrcMessage.TryParse(rawLine, out IrcMessage msg))
			{
				return;
			}

			switch (msg.Command)
			{
				case "CAP":
					HandleCap(msg);
					return;

				case "PASS":
					HandlePass(msg);
					return;

				case "NICK":
					HandleNick(msg);
					return;

				case "USER":
					HandleUser(msg);
					return;

				case "PING":
					HandlePing(msg);
					return;

				case "PONG":
					HandlePong();
					return;

				case "QUIT":
					HandleQuit(msg.GetParam(0));
					return;
			}

			if (!this.IsActive)
			{
				SendNumeric(451, msg.Command, "You have not registered");
				return;
			}

			Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());

			switch (msg.Command)
			{
				case "JOIN":
					HandleJoin(msg);
					break;

				case "PART":
					HandlePart(msg);
					break;

				case "PRIVMSG":
					HandlePrivMsgOrNotice(msg, isNotice: false);
					break;

				case "NOTICE":
					HandlePrivMsgOrNotice(msg, isNotice: true);
					break;

				case "NAMES":
					HandleNames(msg);
					break;

				case "LIST":
					HandleList();
					break;

				case "WHO":
					HandleWho(msg);
					break;

				case "WHOIS":
					HandleWhois(msg);
					break;

				case "TOPIC":
					HandleTopic(msg);
					break;

				case "MODE":
					HandleMode(msg);
					break;

				case "ISON":
					HandleIson(msg);
					break;

				case "USERHOST":
					HandleUserhost(msg);
					break;

				case "MOTD":
					SendMotd();
					break;

				case "LUSERS":
					SendLusers();
					break;

				default:
					SendNumeric(421, msg.Command, "Unknown command");
					break;
			}
		}

		private void HandleCap(IrcMessage msg)
		{
			string sub = (msg.GetParam(0) ?? string.Empty).ToUpperInvariant();
			string target = CurrentNickOrStar();

			switch (sub)
			{
				case "LS":
					lock (stateLock)
					{
						if (!this.IsActive)
						{
							this.capNegotiating = true;
						}
					}
					SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "CAP", "", target, "LS"));
					break;

				case "LIST":
					SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "CAP", "", target, "LIST"));
					break;

				case "REQ":
					lock (stateLock)
					{
						if (!this.IsActive)
						{
							this.capNegotiating = true;
						}
					}
					SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "CAP", msg.GetParam(1) ?? string.Empty, target, "NAK"));
					break;

				case "END":
					bool shouldComplete = false;
					lock (stateLock)
					{
						if (this.capNegotiating)
						{
							this.capNegotiating = false;
							shouldComplete = !this.IsActive;
						}
					}
					if (shouldComplete)
					{
						TryCompleteRegistration();
					}
					break;
			}
		}

		private void HandlePass(IrcMessage msg)
		{
			if (this.IsActive)
			{
				SendNumeric(462, "You may not reregister");
				return;
			}

			string pw = msg.GetParam(0);
			if (string.IsNullOrEmpty(pw))
			{
				SendNumeric(461, "PASS", "Not enough parameters");
				return;
			}

			lock (stateLock)
			{
				this.pendingPassword = pw;
			}
		}

		private void HandleNick(IrcMessage msg)
		{
			string requested = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(requested))
			{
				SendNumeric(431, "No nickname given");
				return;
			}

			if (!IrcFormatting.IsValidIrcNick(requested))
			{
				SendNumeric(432, requested, "Erroneous nickname");
				return;
			}

			if (this.IsActive)
			{
				if (string.Equals(requested, this.Username, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
				SendNoticeFromServer("Nickname changes after registration are not supported on nccchat.");
				return;
			}

			if (Server.GetClientByName(requested) != null)
			{
				SendNumeric(433, requested, "Nickname is already in use");
				return;
			}

			lock (stateLock)
			{
				this.pendingNick = requested;
			}

			TryCompleteRegistration();
		}

		private void HandleUser(IrcMessage msg)
		{
			if (this.IsActive)
			{
				SendNumeric(462, "You may not reregister");
				return;
			}

			if (msg.Parameters.Length < 4)
			{
				SendNumeric(461, "USER", "Not enough parameters");
				return;
			}

			lock (stateLock)
			{
				this.userReceived = true;
			}

			TryCompleteRegistration();
		}

		private void TryCompleteRegistration()
		{
			string nickToClaim;
			lock (stateLock)
			{
				if (this.IsActive || this.capNegotiating || !this.userReceived || string.IsNullOrEmpty(this.pendingNick))
				{
					return;
				}
				nickToClaim = this.pendingNick;
			}

			if (!Server.TryClaimUsername(this, nickToClaim))
			{
				lock (stateLock)
				{
					this.pendingNick = null;
				}
				SendNumeric(433, nickToClaim, "Nickname is already in use");
				return;
			}

			Timer regTimerToDispose;
			lock (stateLock)
			{
				regTimerToDispose = this.registrationTimer;
				this.registrationTimer = null;
				this.pendingPassword = null; // Phase 3 will wire PASS into AccountService/UserDB
				this.inIrcChannel = this.settings.AutoJoinLobby;
				Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());
				StartActiveTimersLocked();
			}

			try { regTimerToDispose?.Dispose(); } catch { }

			SendWelcomeBurst();

			if (this.settings.AutoJoinLobby)
			{
				SendJoinChannelBurst(0, "Lobby");
			}

			Server.BroadcastUserJoinedChat(this);
		}

		private void SendWelcomeBurst()
		{
			string nick = this.Username;
			string hostmask = IrcFormatting.FormatHostmask(this);
			string server = this.settings.ServerName;

			SendLine(IrcMessage.FormatWithTrailing(server, "001", "Welcome to the NCC Retro Chat Network " + hostmask, nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "002", "Your host is " + server + ", running nccchat V1.5", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "003", "This server was created " + this.serverCreatedAtUtc.ToString("R"), nick));
			SendLine(IrcMessage.Format(server, "004", nick, server, "nccchat-1.5", "o", "ok"));
			SendLine(IrcMessage.FormatWithTrailing(
				server,
				"005",
				"are supported by this server",
				nick,
				"CHANTYPES=#",
				"PREFIX=(o)@",
				"CHANMODES=,k,,",
				"CHANNELLEN=31",
				"NICKLEN=20",
				"CASEMAPPING=ascii",
				"NETWORK=nccchat"));

			SendLusers();
			SendMotd();
		}

		private void SendLusers()
		{
			List<IChatClient> allClients = Server.GetClientSnapshot();
			int activeUsers = 0;
			int admins = 0;
			foreach (IChatClient client in allClients)
			{
				if (client.IsActive)
				{
					activeUsers++;
					if (client.Role == UserRole.Admin)
					{
						admins++;
					}
				}
			}

			List<ChannelInfo> channels = Server.GetActiveChannelsSnapshot();
			SendNumeric(251, string.Format("There are {0} users on 1 server", activeUsers));
			if (admins > 0)
			{
				SendNumeric(252, admins.ToString(), "operator(s) online");
			}
			SendNumeric(254, channels.Count.ToString(), "channels formed");
			SendNumeric(255, string.Format("I have {0} clients and 1 servers", activeUsers));
		}

		private void SendMotd()
		{
			string nick = this.Username;
			string server = this.settings.ServerName;
			SendLine(IrcMessage.FormatWithTrailing(server, "375", "- " + server + " Message of the day -", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-           Conversation - utility (* C * H * A * T *)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", string.Format("-   Connected via IRC as ({0}) {1}.", this.SlotNumber, this.Username), nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-   You share #Lobby and whispers with Telnet & SSH users.", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "376", "End of /MOTD command.", nick));
		}

		private void SendJoinChannelBurst(int channelNumber, string channelName)
		{
			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "JOIN", ircChan));
			SendTopicReply(channelNumber, channelName, hasPassword: false);
			SendNamesForChannel(channelNumber, channelName);
		}

		private void SendTopicReply(int channelNumber, string channelName, bool hasPassword)
		{
			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			string topic = string.Format("Channel ({0}) {1}{2}", channelNumber, channelName, hasPassword ? " [protected]" : "");
			SendNumeric(332, ircChan, topic);
		}

		private void SendNamesForChannel(int channelNumber, string channelName)
		{
			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			List<IChatClient> members = Server.GetChannelMembersSnapshot(channelNumber);
			string nick = this.Username;
			string server = this.settings.ServerName;
			string prefixHeader = string.Format(":{0} 353 {1} = {2} :", server, nick, ircChan);
			int maxNamesBytes = IrcMessage.MaxWireBytes - 2 - Encoding.UTF8.GetByteCount(prefixHeader);

			StringBuilder chunk = new StringBuilder(256);
			int chunkBytes = 0;

			foreach (IChatClient member in members)
			{
				string entry = (member.Prefs.IsChannelOP() ? "@" : "") + member.Username;
				int entryBytes = Encoding.UTF8.GetByteCount(entry);
				int sepBytes = chunk.Length > 0 ? 1 : 0;

				if (chunk.Length > 0 && chunkBytes + sepBytes + entryBytes > maxNamesBytes)
				{
					SendLine(IrcMessage.FormatWithTrailing(server, "353", chunk.ToString(), nick, "=", ircChan));
					chunk.Clear();
					chunkBytes = 0;
					sepBytes = 0;
				}

				if (sepBytes > 0)
				{
					chunk.Append(' ');
				}
				chunk.Append(entry);
				chunkBytes += sepBytes + entryBytes;
			}

			if (chunk.Length > 0)
			{
				SendLine(IrcMessage.FormatWithTrailing(server, "353", chunk.ToString(), nick, "=", ircChan));
			}

			SendNumeric(366, ircChan, "End of /NAMES list.");
		}

		private void HandleJoin(IrcMessage msg)
		{
			string rawTargets = msg.GetParam(0);
			if (string.IsNullOrWhiteSpace(rawTargets))
			{
				SendNumeric(461, "JOIN", "Not enough parameters");
				return;
			}

			if (string.Equals(rawTargets.Trim(), "0", StringComparison.Ordinal))
			{
				HandlePart(new IrcMessage(null, "PART", new[] { IrcFormatting.ToIrcChannelName(this.Prefs.GetChannelName()) }));
				return;
			}

			// Single-channel model: take first requested channel
			string requestedChan = rawTargets.Split(',')[0].Trim();
			if (requestedChan.Length < 2 || requestedChan[0] != '#')
			{
				SendNumeric(403, requestedChan, "No such channel");
				return;
			}

			string bareName = requestedChan.Substring(1);
			if (string.Equals(bareName, "Lobby", StringComparison.OrdinalIgnoreCase))
			{
				bool alreadyInLobby;
				lock (stateLock)
				{
					alreadyInLobby = this.inIrcChannel && this.Prefs.GetChannelNumber() == 0;
					this.inIrcChannel = true;
				}

				if (alreadyInLobby)
				{
					SendNamesForChannel(0, "Lobby");
				}
				else
				{
					SendJoinChannelBurst(0, "Lobby");
				}
				return;
			}

			// Custom channels will be implemented in Phase 3
			SendNumeric(403, requestedChan, "Only #Lobby is available right now (custom channels coming in Phase 3)");
		}

		private void HandlePart(IrcMessage msg)
		{
			string rawTargets = msg.GetParam(0);
			if (string.IsNullOrWhiteSpace(rawTargets))
			{
				SendNumeric(461, "PART", "Not enough parameters");
				return;
			}

			string requestedChan = rawTargets.Split(',')[0].Trim();
			string currentIrcChan = IrcFormatting.ToIrcChannelName(this.Prefs.GetChannelName());

			bool wasInChannel;
			lock (stateLock)
			{
				wasInChannel = this.inIrcChannel &&
				               string.Equals(requestedChan, currentIrcChan, StringComparison.OrdinalIgnoreCase);
				if (wasInChannel)
				{
					this.inIrcChannel = false;
				}
			}

			if (!wasInChannel)
			{
				SendNumeric(442, requestedChan, "You're not on that channel");
				return;
			}

			string partReason = msg.GetParam(1);
			if (string.IsNullOrEmpty(partReason))
			{
				SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "PART", currentIrcChan));
			}
			else
			{
				SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(this), "PART", partReason, currentIrcChan));
			}
		}

		private void HandlePrivMsgOrNotice(IrcMessage msg, bool isNotice)
		{
			string target = msg.GetParam(0)?.Trim();
			string text = msg.GetParam(1);

			if (string.IsNullOrEmpty(target))
			{
				if (!isNotice)
				{
					SendNumeric(411, "No recipient given (" + msg.Command + ")");
				}
				return;
			}

			if (string.IsNullOrEmpty(text))
			{
				if (!isNotice)
				{
					SendNumeric(412, "No text to send");
				}
				return;
			}

			// Handle channel message
			if (target[0] == '#')
			{
				int chNo = this.Prefs.GetChannelNumber();
				string chName = this.Prefs.GetChannelName();
				string currentIrcChan = IrcFormatting.ToIrcChannelName(chName);

				bool joined;
				lock (stateLock)
				{
					joined = this.inIrcChannel;
				}

				if (!joined || !string.Equals(target, currentIrcChan, StringComparison.OrdinalIgnoreCase))
				{
					if (!isNotice)
					{
						SendNumeric(404, target, "Cannot send to channel");
					}
					return;
				}

				if (IrcFormatting.TryParseCtcpAction(text, out string actionBody))
				{
					string cleanAction = IrcFormatting.StripIrcFormattingForTerminal(actionBody).Trim();
					if (cleanAction.Length > 0)
					{
						this.chatServer.EnqueueAction(() =>
							Server.BroadcastChannelMessage(this, chNo, chName, "", cleanAction, isAction: true));
					}
					return;
				}

				if (IrcFormatting.IsCtcpMessage(text))
				{
					return;
				}

				string cleanMessage = IrcFormatting.StripIrcFormattingForTerminal(text);
				if (cleanMessage.Length > 0)
				{
					string verb = this.Prefs.GetSayText();
					this.chatServer.EnqueueAction(() =>
						Server.BroadcastChannelMessage(this, chNo, chName, verb, cleanMessage, isAction: false));
				}
				return;
			}

			// Direct private message / whisper to a user
			if (Server.IsReservedUsername(target))
			{
				if (!isNotice)
				{
					SendLine(IrcMessage.FormatWithTrailing(
						target + "!service@" + IrcFormatting.VirtualHost,
						"NOTICE",
						"Service commands (REGISTER/IDENTIFY/USERS) are coming in Phase 3.",
						this.Username));
				}
				return;
			}

			IChatClient targetClient = Server.GetClientByName(target);
			if (targetClient == null || !targetClient.IsActive)
			{
				if (!isNotice)
				{
					SendNumeric(401, target, "No such nick/channel");
				}
				return;
			}

			if (ReferenceEquals(targetClient, this))
			{
				if (!isNotice)
				{
					SendNoticeFromServer("Cannot whisper in your own ear.");
				}
				return;
			}

			string whisperText;
			if (IrcFormatting.TryParseCtcpAction(text, out string directAction))
			{
				whisperText = "* " + IrcFormatting.StripIrcFormattingForTerminal(directAction).Trim();
			}
			else if (IrcFormatting.IsCtcpMessage(text))
			{
				return;
			}
			else
			{
				whisperText = IrcFormatting.StripIrcFormattingForTerminal(text);
			}

			if (whisperText.Length > 0)
			{
				string verb = this.Prefs.GetWhisperText();
				this.chatServer.EnqueueAction(() =>
					Server.SendWhisper(this, targetClient, verb, whisperText));
			}
		}

		private void HandleNames(IrcMessage msg)
		{
			string target = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(target))
			{
				List<ChannelInfo> channels = Server.GetActiveChannelsSnapshot();
				foreach (ChannelInfo ch in channels)
				{
					SendNamesForChannel(ch.Number, ch.Name);
				}
				return;
			}

			string requested = target.Split(',')[0].Trim();
			string bareName = requested.StartsWith("#", StringComparison.Ordinal) ? requested.Substring(1) : requested;
			if (Server.TryFindChannelByName(bareName, out int chNo, out string canonicalName))
			{
				SendNamesForChannel(chNo, canonicalName);
			}
			else
			{
				SendNumeric(366, requested, "End of /NAMES list.");
			}
		}

		private void HandleList()
		{
			SendNumeric(321, "Channel", "Users  Name");
			List<ChannelInfo> channels = Server.GetActiveChannelsSnapshot();
			foreach (ChannelInfo ch in channels)
			{
				string ircChan = IrcFormatting.ToIrcChannelName(ch.Name);
				string desc = ch.Number == 0
					? "Lobby"
					: string.Format("{0}Channel ({1}) {2}", ch.HasPassword ? "[+k] " : "", ch.Number, ch.Name);
				SendNumeric(322, ircChan, ch.UserCount.ToString(), desc);
			}
			SendNumeric(323, "End of /LIST");
		}

		private void HandleWho(IrcMessage msg)
		{
			string mask = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(mask))
			{
				mask = "*";
			}

			if (mask[0] == '#')
			{
				string bareName = mask.Substring(1);
				if (Server.TryFindChannelByName(bareName, out int chNo, out string canonicalName))
				{
					string ircChan = IrcFormatting.ToIrcChannelName(canonicalName);
					List<IChatClient> members = Server.GetChannelMembersSnapshot(chNo);
					foreach (IChatClient member in members)
					{
						SendWhoEntry(ircChan, member);
					}
				}
			}
			else if (mask == "*")
			{
				List<IChatClient> all = Server.GetClientSnapshot();
				all.Sort((a, b) => a.SlotNumber.CompareTo(b.SlotNumber));
				foreach (IChatClient member in all)
				{
					if (member.IsActive)
					{
						SendWhoEntry(IrcFormatting.ToIrcChannelName(member.Prefs.GetChannelName()), member);
					}
				}
			}
			else
			{
				IChatClient target = Server.GetClientByName(mask);
				if (target != null && target.IsActive)
				{
					SendWhoEntry(IrcFormatting.ToIrcChannelName(target.Prefs.GetChannelName()), target);
				}
			}

			SendNumeric(315, mask, "End of /WHO list.");
		}

		private void SendWhoEntry(string ircChan, IChatClient member)
		{
			StringBuilder flags = new StringBuilder(3);
			flags.Append('H');
			if (member.Role == UserRole.Admin)
			{
				flags.Append('*');
			}
			if (member.Prefs.IsChannelOP())
			{
				flags.Append('@');
			}

			SendLine(IrcMessage.FormatWithTrailing(
				this.settings.ServerName,
				"352",
				"0 " + member.Username,
				this.Username,
				ircChan,
				"slot" + member.SlotNumber,
				IrcFormatting.VirtualHost,
				this.settings.ServerName,
				member.Username,
				flags.ToString()));
		}

		private void HandleWhois(IrcMessage msg)
		{
			string targetNick = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(targetNick))
			{
				SendNumeric(431, "No nickname given");
				return;
			}

			IChatClient target = Server.GetClientByName(targetNick);
			if (target == null || !target.IsActive)
			{
				SendNumeric(401, targetNick, "No such nick/channel");
				SendNumeric(318, targetNick, "End of /WHOIS list.");
				return;
			}

			string roleText = target.Role.ToString().ToUpperInvariant();
			SendLine(IrcMessage.FormatWithTrailing(
				this.settings.ServerName,
				"311",
				string.Format("{0} ({1}, slot {2})", target.Username, roleText, target.SlotNumber),
				this.Username,
				target.Username,
				"slot" + target.SlotNumber,
				IrcFormatting.VirtualHost,
				"*"));
			SendNumeric(312, target.Username, this.settings.ServerName, "NCC Retro Chat Server");

			if (target.Role == UserRole.Admin)
			{
				SendNumeric(313, target.Username, "is an IRC operator (Chat Admin)");
			}

			string chanEntry = (target.Prefs.IsChannelOP() ? "@" : "") + IrcFormatting.ToIrcChannelName(target.Prefs.GetChannelName());
			SendNumeric(319, target.Username, chanEntry);
			SendNumeric(318, target.Username, "End of /WHOIS list.");
		}

		private void HandleTopic(IrcMessage msg)
		{
			string rawChan = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(rawChan))
			{
				SendNumeric(461, "TOPIC", "Not enough parameters");
				return;
			}

			string bareName = rawChan.StartsWith("#", StringComparison.Ordinal) ? rawChan.Substring(1) : rawChan;
			if (!Server.TryFindChannelByName(bareName, out int chNo, out string canonicalName))
			{
				SendNumeric(403, rawChan, "No such channel");
				return;
			}

			if (msg.Parameters.Length >= 2)
			{
				SendNumeric(482, IrcFormatting.ToIrcChannelName(canonicalName), "Topics are read-only on nccchat");
				return;
			}

			bool hasPw = false;
			foreach (ChannelInfo info in Server.GetActiveChannelsSnapshot())
			{
				if (info.Number == chNo)
				{
					hasPw = info.HasPassword;
					break;
				}
			}

			SendTopicReply(chNo, canonicalName, hasPw);
		}

		private void HandleMode(IrcMessage msg)
		{
			string target = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(target))
			{
				SendNumeric(461, "MODE", "Not enough parameters");
				return;
			}

			// Own user mode query / set (AdiIRC often sends "MODE <nick> +i" on connect)
			if (string.Equals(target, this.Username, StringComparison.OrdinalIgnoreCase))
			{
				string userModes = this.Role == UserRole.Admin ? "+o" : "+";
				SendLine(IrcMessage.Format(this.settings.ServerName, "221", this.Username, userModes));
				return;
			}

			if (target[0] != '#')
			{
				SendNumeric(401, target, "No such nick/channel");
				return;
			}

			string bareName = target.Substring(1);
			if (!Server.TryFindChannelByName(bareName, out int chNo, out string canonicalName))
			{
				SendNumeric(403, target, "No such channel");
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(canonicalName);
			string modeArg = msg.GetParam(1)?.Trim();

			if (string.IsNullOrEmpty(modeArg))
			{
				bool hasPw = false;
				foreach (ChannelInfo info in Server.GetActiveChannelsSnapshot())
				{
					if (info.Number == chNo)
					{
						hasPw = info.HasPassword;
						break;
					}
				}
				SendLine(IrcMessage.Format(this.settings.ServerName, "324", this.Username, ircChan, hasPw ? "+k" : "+"));
				return;
			}

			// Ban list query sent automatically by AdiIRC/mIRC on channel join
			if (string.Equals(modeArg, "b", StringComparison.Ordinal) ||
			    string.Equals(modeArg, "+b", StringComparison.Ordinal))
			{
				SendNumeric(368, ircChan, "End of Channel Ban List");
				return;
			}

			SendNumeric(482, ircChan, "Channel mode changes are coming in Phase 3");
		}

		private void HandleIson(IrcMessage msg)
		{
			if (msg.Parameters.Length == 0)
			{
				SendNumeric(461, "ISON", "Not enough parameters");
				return;
			}

			List<string> online = new List<string>();
			foreach (string param in msg.Parameters)
			{
				foreach (string nick in param.Split(' ', StringSplitOptions.RemoveEmptyEntries))
				{
					IChatClient client = Server.GetClientByName(nick);
					if (client != null && client.IsActive)
					{
						online.Add(client.Username);
					}
				}
			}

			SendNumeric(303, string.Join(" ", online));
		}

		private void HandleUserhost(IrcMessage msg)
		{
			if (msg.Parameters.Length == 0)
			{
				SendNumeric(461, "USERHOST", "Not enough parameters");
				return;
			}

			List<string> entries = new List<string>();
			int count = 0;
			foreach (string param in msg.Parameters)
			{
				foreach (string nick in param.Split(' ', StringSplitOptions.RemoveEmptyEntries))
				{
					if (count >= 5)
					{
						break;
					}
					count++;

					IChatClient client = Server.GetClientByName(nick);
					if (client != null && client.IsActive)
					{
						string adminStar = client.Role == UserRole.Admin ? "*" : "";
						entries.Add(string.Format("{0}{1}=+slot{2}@{3}", client.Username, adminStar, client.SlotNumber, IrcFormatting.VirtualHost));
					}
				}
			}

			SendNumeric(302, string.Join(" ", entries));
		}

		private void HandlePing(IrcMessage msg)
		{
			string token = msg.GetParam(0);
			if (string.IsNullOrEmpty(token))
			{
				token = this.settings.ServerName;
			}
			SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "PONG", token, this.settings.ServerName));
		}

		private void HandlePong()
		{
			lock (stateLock)
			{
				this.awaitingPong = false;
				this.missedPings = 0;
			}
		}

		private void HandleQuit(string quitMessage)
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			string reasonText = string.IsNullOrWhiteSpace(quitMessage) ? "Client Quit" : quitMessage.Trim();
			SendLine(IrcMessage.FormatWithTrailing(null, "ERROR",
				string.Format("Closing Link: {0} (Quit: {1})", CurrentNickOrStar(), reasonText)));

			bool wasActive = this.IsActive;
			Server.RemoveMe(this, out ChannelOpPromotion? promotedOp);
			CloseResources();

			if (wasActive)
			{
				Server.BroadcastUserLeftChat(this, "normal exit", isNormalExit: true);
			}
			Server.NotifyPromotedOp(promotedOp);
		}

		private void StartActiveTimersLocked()
		{
			if (this.settings.PingInterval > TimeSpan.Zero && this.pingTimer == null)
			{
				TimeSpan period = ClampTimerDelay(this.settings.PingInterval);
				this.pingTimer = new Timer(OnPingTick, null, period, period);
			}

			if (this.settings.IdleTimeout > TimeSpan.Zero && this.idleTimer == null)
			{
				TimeSpan due = ClampTimerDelay(this.settings.IdleTimeout);
				this.idleTimer = new Timer(OnIdleTimeoutCheck, null, due, Timeout.InfiniteTimeSpan);
			}
		}

		private void OnRegistrationTimeout(object state)
		{
			if (this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			Console.WriteLine("IRC client {0} registration timed out.", this.remoteIp ?? "unknown");
			UnexpectedClose("Registration timeout", sendErrorLine: true);
		}

		private void OnPingTick(object state)
		{
			if (Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			bool shouldDisconnect = false;
			lock (stateLock)
			{
				if (Volatile.Read(ref disconnected) != 0)
				{
					return;
				}

				if (this.awaitingPong)
				{
					this.missedPings++;
					if (this.missedPings >= MaxMissedPings)
					{
						shouldDisconnect = true;
					}
				}
				else
				{
					TimeSpan sinceInbound = Stopwatch.GetElapsedTime(Volatile.Read(ref lastInboundTimestamp));
					if (sinceInbound < this.settings.PingInterval)
					{
						return;
					}
					this.awaitingPong = true;
				}
			}

			if (shouldDisconnect)
			{
				Console.WriteLine("IRC client {0} ping timeout; disconnecting.", this.remoteIp ?? "unknown");
				UnexpectedClose("Ping timeout", sendErrorLine: true);
				return;
			}

			if (!SendLine(IrcMessage.FormatWithTrailing(null, "PING", this.settings.ServerName)))
			{
				UnexpectedClose("hangup", sendErrorLine: false);
			}
		}

		private void OnIdleTimeoutCheck(object state)
		{
			if (Volatile.Read(ref disconnected) != 0 || this.settings.IdleTimeout <= TimeSpan.Zero)
			{
				return;
			}

			TimeSpan elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref lastUserActivityTimestamp));
			if (elapsed < this.settings.IdleTimeout)
			{
				TimeSpan remaining = this.settings.IdleTimeout - elapsed;
				if (remaining < TimeSpan.FromMilliseconds(50))
				{
					remaining = TimeSpan.FromMilliseconds(50);
				}

				lock (stateLock)
				{
					if (Volatile.Read(ref disconnected) == 0 && this.idleTimer != null)
					{
						try { this.idleTimer.Change(ClampTimerDelay(remaining), Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
					}
				}
				return;
			}

			Console.WriteLine("IRC client {0} idle for {1}s; disconnecting.",
				this.remoteIp ?? "unknown", (int)this.settings.IdleTimeout.TotalSeconds);
			UnexpectedClose("Idle timeout", sendErrorLine: true);
		}

		public void Disconnect(string reason = null)
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			if (!string.IsNullOrEmpty(reason))
			{
				SendLine(IrcMessage.FormatWithTrailing(null, "ERROR", "Closing Link: " + reason));
			}

			CloseResources();
		}

		private void UnexpectedClose(string reason, bool sendErrorLine)
		{
			if (Interlocked.Exchange(ref disconnected, 1) != 0)
			{
				return;
			}

			if (sendErrorLine)
			{
				SendLine(IrcMessage.FormatWithTrailing(null, "ERROR", "Closing Link: " + reason));
			}

			bool wasActive = this.IsActive;
			bool removed = Server.RemoveMe(this, out ChannelOpPromotion? promotedOp);
			CloseResources();

			if (removed && wasActive)
			{
				Console.WriteLine("IRC socket closed ({0})", reason);
				Server.BroadcastUserLeftChat(this, reason, isNormalExit: false);
				Server.NotifyPromotedOp(promotedOp);
			}
		}

		private void CloseResources()
		{
			Timer regTimer;
			Timer pTimer;
			Timer iTimer;
			lock (stateLock)
			{
				regTimer = this.registrationTimer;
				this.registrationTimer = null;
				pTimer = this.pingTimer;
				this.pingTimer = null;
				iTimer = this.idleTimer;
				this.idleTimer = null;
			}

			try { regTimer?.Dispose(); } catch { }
			try { pTimer?.Dispose(); } catch { }
			try { iTimer?.Dispose(); } catch { }

			NetworkStream streamToClose;
			lock (writeLock)
			{
				streamToClose = this.stream;
				this.stream = null;
			}

			try { streamToClose?.Close(); } catch { }
			try { this.tcpClient?.Close(); } catch { }
		}

		private string CurrentNickOrStar()
		{
			if (!string.IsNullOrEmpty(this.Username))
			{
				return this.Username;
			}

			lock (stateLock)
			{
				return !string.IsNullOrEmpty(this.pendingNick) ? this.pendingNick : "*";
			}
		}

		private void SendNumeric(int code, string trailing)
		{
			SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, code.ToString("D3"), trailing, CurrentNickOrStar()));
		}

		private void SendNumeric(int code, string param1, string trailing)
		{
			SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, code.ToString("D3"), trailing, CurrentNickOrStar(), param1));
		}

		private void SendNumeric(int code, string param1, string param2, string trailing)
		{
			SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, code.ToString("D3"), trailing, CurrentNickOrStar(), param1, param2));
		}

		private void SendNoticeFromServer(string text)
		{
			SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "NOTICE", text, CurrentNickOrStar()));
		}

		private bool SendLine(string formattedLine)
		{
			if (string.IsNullOrEmpty(formattedLine))
			{
				return true;
			}

			byte[] data = Encoding.UTF8.GetBytes(formattedLine);
			lock (writeLock)
			{
				if (this.stream == null)
				{
					return false;
				}

				try
				{
					this.stream.Write(data, 0, data.Length);
					return true;
				}
				catch
				{
					return false;
				}
			}
		}

		private static TimeSpan ClampTimerDelay(TimeSpan delay)
		{
			return delay > MaxTimerDelay ? MaxTimerDelay : delay;
		}

		private bool IsJoinedToChannel(int channelNumber)
		{
			lock (stateLock)
			{
				return this.IsActive && this.inIrcChannel && this.Prefs.GetChannelNumber() == channelNumber;
			}
		}

		// IChatClient structured event callbacks

		public void OnChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false)
		{
			if (sender == null || ReferenceEquals(sender, this) || !IsJoinedToChannel(channelNumber))
			{
				return;
			}

			string clean = IrcFormatting.StripAnsiForIrc(message);
			if (clean.Length == 0)
			{
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			string payload;
			if (isAction)
			{
				payload = "\u0001ACTION " + clean + "\u0001";
			}
			else if (!string.IsNullOrEmpty(verb) && !string.Equals(verb, "says", StringComparison.OrdinalIgnoreCase))
			{
				payload = "\u0001ACTION " + IrcFormatting.StripAnsiForIrc(verb) + ": " + clean + "\u0001";
			}
			else
			{
				payload = clean;
			}

			SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(sender), "PRIVMSG", payload, ircChan));
		}

		public void OnWhisperReceived(IChatClient sender, string verb, string message)
		{
			if (!this.IsActive || sender == null)
			{
				return;
			}

			string clean = IrcFormatting.StripAnsiForIrc(message);
			if (clean.Length == 0)
			{
				return;
			}

			SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(sender), "PRIVMSG", clean, this.Username));
		}

		public void OnWhisperSent(IChatClient target, string message)
		{
			// IRC clients display sent private messages locally; do not echo back
		}

		public void OnUserJoinedChat(IChatClient joinedUser)
		{
			if (joinedUser == null || ReferenceEquals(joinedUser, this) || !IsJoinedToChannel(0))
			{
				return;
			}

			SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(joinedUser), "JOIN", "#Lobby"));
		}

		public void OnUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit)
		{
			if (!this.IsActive || leftUser == null || ReferenceEquals(leftUser, this))
			{
				return;
			}

			string quitReason = isNormalExit
				? "Normal exit"
				: (string.IsNullOrEmpty(reason) ? "Connection closed" : reason);
			SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(leftUser), "QUIT", quitReason));
		}

		public void OnUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin)
		{
			if (droppedUser == null || admin == null)
			{
				return;
			}

			if (ReferenceEquals(droppedUser, this))
			{
				SendLine(IrcMessage.FormatWithTrailing(null, "ERROR", "Closing Link: Dropped by " + admin.Username));
				return;
			}

			if (this.IsActive)
			{
				SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(droppedUser), "QUIT", "Dropped by " + admin.Username));
			}
		}

		public void OnChannelCreated(IChatClient creator, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			if (creator == null || ReferenceEquals(creator, this) || !IsJoinedToChannel(oldChannelNumber))
			{
				return;
			}

			SendLine(IrcMessage.FormatWithTrailing(
				IrcFormatting.FormatHostmask(creator),
				"PART",
				"Created " + IrcFormatting.ToIrcChannelName(newChannelName),
				IrcFormatting.ToIrcChannelName(oldChannelName)));
		}

		public void OnUserSwitchedChannel(IChatClient user, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			if (user == null || ReferenceEquals(user, this))
			{
				return;
			}

			if (IsJoinedToChannel(oldChannelNumber))
			{
				SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(user), "PART", IrcFormatting.ToIrcChannelName(oldChannelName)));
			}
			else if (IsJoinedToChannel(newChannelNumber))
			{
				SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(user), "JOIN", IrcFormatting.ToIrcChannelName(newChannelName)));
			}
		}

		public void OnUserDroppedFromChannel(IChatClient operatorUser, IChatClient droppedUser, int oldChannelNumber, string oldChannelName)
		{
			if (droppedUser == null || operatorUser == null)
			{
				return;
			}

			if (IsJoinedToChannel(oldChannelNumber))
			{
				SendLine(IrcMessage.FormatWithTrailing(
					IrcFormatting.FormatHostmask(operatorUser),
					"KICK",
					"Dropped to Lobby",
					IrcFormatting.ToIrcChannelName(oldChannelName),
					droppedUser.Username));

				if (ReferenceEquals(droppedUser, this))
				{
					SendJoinChannelBurst(0, "Lobby");
				}
			}
			else if (!ReferenceEquals(droppedUser, this) && IsJoinedToChannel(0))
			{
				SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(droppedUser), "JOIN", "#Lobby"));
			}
		}

		public void OnChannelOpChanged(IChatClient previousOp, IChatClient newOp, int channelNumber, string channelName, string channelPassword, bool previousOpLeft)
		{
			if (newOp == null || !IsJoinedToChannel(channelNumber))
			{
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			if (previousOp != null && !previousOpLeft)
			{
				SendLine(IrcMessage.Format(this.settings.ServerName, "MODE", ircChan, "-o", previousOp.Username));
			}
			SendLine(IrcMessage.Format(this.settings.ServerName, "MODE", ircChan, "+o", newOp.Username));

			if (ReferenceEquals(newOp, this) && !string.IsNullOrEmpty(channelPassword))
			{
				SendLine(IrcMessage.FormatWithTrailing(
					"NickServ!service@" + IrcFormatting.VirtualHost,
					"NOTICE",
					string.Format("Channel {0} is protected with password '{1}'", ircChan, channelPassword),
					this.Username));
			}
		}

		public void OnChannelPasswordChanged(IChatClient operatorUser, int channelNumber, string channelName, bool isProtected)
		{
			if (operatorUser == null || !IsJoinedToChannel(channelNumber))
			{
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(operatorUser), "MODE", ircChan, isProtected ? "+k" : "-k", "*"));
		}

		public void OnChannelInvite(IChatClient inviter, int channelNumber, string channelName, string channelPassword)
		{
			if (!this.IsActive || inviter == null)
			{
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(inviter), "INVITE", this.Username, ircChan));
			if (!string.IsNullOrEmpty(channelPassword))
			{
				SendLine(IrcMessage.FormatWithTrailing(
					"NickServ!service@" + IrcFormatting.VirtualHost,
					"NOTICE",
					string.Format("Channel {0} is protected with password '{1}'", ircChan, channelPassword),
					this.Username));
			}
		}

		public void OnUserPromotedToAdmin(IChatClient promotedUser)
		{
			if (!this.IsActive || promotedUser == null)
			{
				return;
			}

			SendLine(IrcMessage.FormatWithTrailing(
				"ChatServ!service@" + IrcFormatting.VirtualHost,
				"NOTICE",
				string.Format("({0}) {1} is now an Admin", promotedUser.SlotNumber, promotedUser.Username),
				this.Username));
		}

		public void OnSystemNotice(string message)
		{
			if (!this.IsActive || string.IsNullOrEmpty(message))
			{
				return;
			}

			string clean = IrcFormatting.StripAnsiForIrc(message).Trim();
			if (clean.Length > 0)
			{
				SendNoticeFromServer(clean);
			}
		}
	}
}
