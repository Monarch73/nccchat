using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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
		private const double FloodDisconnectDebtThreshold = -5.0;
		private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(30);
		private static readonly TimeSpan TlsHandshakeTimeout = TimeSpan.FromSeconds(15);
		private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue - 1);

		private readonly TcpClient tcpClient;
		private readonly Server chatServer;
		private readonly IrcSettings settings;
		private readonly DateTime serverCreatedAtUtc;
		private readonly X509Certificate2 tlsCertificate;
		private readonly Action onHandshakeFinished;
		private readonly string remoteIp;
		private readonly object stateLock = new object();
		private readonly object writeLock = new object();

		private Stream stream;
		private Timer registrationTimer;
		private Timer pingTimer;
		private Timer idleTimer;

		private string pendingNick;
		private string pendingPassword;
		private bool userReceived = false;
		private bool capNegotiating = false;
		private volatile bool capEchoMessage = false;
		private volatile bool capServerTime = false;
		private bool inIrcChannel = false;

		private double floodTokens;
		private long lastFloodRefillTimestamp;
		private bool floodWarningSent = false;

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
		public bool IsSecureConnection => this.tlsCertificate != null;

		public IrcClient(
			TcpClient tcpClient,
			Server chatServer,
			int slotNumber,
			IrcSettings settings,
			DateTime serverCreatedAtUtc,
			X509Certificate2 tlsCertificate = null,
			Action onHandshakeFinished = null)
		{
			this.tcpClient = tcpClient ?? throw new ArgumentNullException(nameof(tcpClient));
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.SlotNumber = slotNumber;
			this.settings = settings ?? new IrcSettings();
			this.serverCreatedAtUtc = serverCreatedAtUtc;
			this.tlsCertificate = tlsCertificate;
			this.onHandshakeFinished = onHandshakeFinished;
			this.Prefs = new UserPrefs();

			long now = Stopwatch.GetTimestamp();
			this.lastInboundTimestamp = now;
			this.lastUserActivityTimestamp = now;
			this.lastFloodRefillTimestamp = now;
			this.floodTokens = this.settings.FloodBurst;

			try
			{
				if (tcpClient.Client?.RemoteEndPoint is IPEndPoint endPoint)
				{
					this.remoteIp = NetworkHelper.NormalizeIp(endPoint.Address);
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
			_ = RunAsync();
		}

		private async Task RunAsync()
		{
			try
			{
				Stream activeStream = this.tcpClient.GetStream();

				if (this.tlsCertificate != null)
				{
					SslStream sslStream = new SslStream(activeStream, leaveInnerStreamOpen: false);
					try
					{
						using CancellationTokenSource handshakeCts = new CancellationTokenSource(TlsHandshakeTimeout);
						SslServerAuthenticationOptions tlsOptions = new SslServerAuthenticationOptions
						{
							ServerCertificate = this.tlsCertificate,
							ClientCertificateRequired = false,
							EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
							CertificateRevocationCheckMode = X509RevocationMode.NoCheck
						};

						await sslStream.AuthenticateAsServerAsync(tlsOptions, handshakeCts.Token).ConfigureAwait(false);
						activeStream = sslStream;
					}
					catch (Exception ex)
					{
						try { sslStream.Dispose(); } catch { }
						Console.WriteLine("IRC TLS handshake failed for {0}: {1}", this.remoteIp ?? "unknown", ex.Message);
						UnexpectedClose("TLS handshake failed", sendErrorLine: false);
						return;
					}
				}

				lock (writeLock)
				{
					if (Volatile.Read(ref disconnected) != 0)
					{
						try { activeStream.Dispose(); } catch { }
						return;
					}
					this.stream = activeStream;
				}

				lock (stateLock)
				{
					if (Volatile.Read(ref disconnected) == 0 && !this.IsActive)
					{
						this.registrationTimer = new Timer(OnRegistrationTimeout, null, RegistrationTimeout, Timeout.InfiniteTimeSpan);
					}
				}

				await ReadLoopAsync(activeStream).ConfigureAwait(false);
			}
			catch
			{
				UnexpectedClose("Connection error", sendErrorLine: false);
			}
		}

		private async Task ReadLoopAsync(Stream activeStream)
		{
			byte[] readBuf = new byte[ReadBufferSize];
			byte[] lineBuf = new byte[MaxInboundLineBytes];
			int lineLen = 0;
			bool discardingOverlongLine = false;

			try
			{
				while (Volatile.Read(ref disconnected) == 0)
				{
					int bytesRead = await activeStream.ReadAsync(readBuf, 0, readBuf.Length).ConfigureAwait(false);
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

			if (!CheckFloodLimit())
			{
				return;
			}

			Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());

			switch (msg.Command)
			{
				case "JOIN":
					this.chatServer.EnqueueAction(() => HandleJoin(msg));
					break;

				case "PART":
					this.chatServer.EnqueueAction(() => HandlePart(msg));
					break;

				case "PRIVMSG":
					this.chatServer.EnqueueAction(() => HandlePrivMsgOrNotice(msg, isNotice: false));
					break;

				case "NOTICE":
					this.chatServer.EnqueueAction(() => HandlePrivMsgOrNotice(msg, isNotice: true));
					break;

				case "NAMES":
					this.chatServer.EnqueueAction(() => HandleNames(msg));
					break;

				case "LIST":
					this.chatServer.EnqueueAction(HandleList);
					break;

				case "WHO":
					this.chatServer.EnqueueAction(() => HandleWho(msg));
					break;

				case "WHOIS":
					this.chatServer.EnqueueAction(() => HandleWhois(msg));
					break;

				case "TOPIC":
					this.chatServer.EnqueueAction(() => HandleTopic(msg));
					break;

				case "MODE":
					this.chatServer.EnqueueAction(() => HandleMode(msg));
					break;

				case "KICK":
					this.chatServer.EnqueueAction(() => HandleKick(msg));
					break;

				case "INVITE":
					this.chatServer.EnqueueAction(() => HandleInvite(msg));
					break;

				case "KILL":
					this.chatServer.EnqueueAction(() => HandleKill(msg));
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

		private bool CheckFloodLimit()
		{
			if (this.settings.FloodLinesPerSecond <= 0)
			{
				return true;
			}

			bool disconnectFlood = false;
			bool sendWarning = false;
			bool allowCommand = true;

			lock (stateLock)
			{
				long now = Stopwatch.GetTimestamp();
				double elapsedSeconds = Stopwatch.GetElapsedTime(this.lastFloodRefillTimestamp, now).TotalSeconds;
				this.lastFloodRefillTimestamp = now;

				this.floodTokens = Math.Min(
					this.settings.FloodBurst,
					this.floodTokens + elapsedSeconds * this.settings.FloodLinesPerSecond);

				this.floodTokens -= 1.0;

				if (this.floodTokens < FloodDisconnectDebtThreshold)
				{
					disconnectFlood = true;
					allowCommand = false;
				}
				else if (this.floodTokens < 0.0)
				{
					allowCommand = false;
					if (!this.floodWarningSent)
					{
						this.floodWarningSent = true;
						sendWarning = true;
					}
				}
				else if (this.floodTokens >= 1.0)
				{
					this.floodWarningSent = false;
				}
			}

			if (disconnectFlood)
			{
				Console.WriteLine("IRC client {0} ({1}) disconnected for excess flood.",
					this.remoteIp ?? "unknown", this.Username ?? "unregistered");
				UnexpectedClose("Excess Flood", sendErrorLine: true);
				return false;
			}

			if (sendWarning)
			{
				SendNoticeFromServer("You are sending commands too fast; please slow down.");
			}

			return allowCommand;
		}

		private void HandleCap(IrcMessage msg)
		{
			const string SupportedCaps = "echo-message server-time";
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
					SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "CAP", SupportedCaps, target, "LS"), includeServerTime: false);
					break;

				case "LIST":
					List<string> activeCaps = new List<string>(2);
					if (this.capEchoMessage) activeCaps.Add("echo-message");
					if (this.capServerTime) activeCaps.Add("server-time");
					SendLine(IrcMessage.FormatWithTrailing(this.settings.ServerName, "CAP", string.Join(" ", activeCaps), target, "LIST"), includeServerTime: false);
					break;

				case "REQ":
				{
					string rawReq = msg.GetParam(1)?.Trim() ?? string.Empty;
					string[] tokens = rawReq.Split(' ', StringSplitOptions.RemoveEmptyEntries);
					bool allValid = tokens.Length > 0;
					bool nextEcho = this.capEchoMessage;
					bool nextTime = this.capServerTime;

					foreach (string token in tokens)
					{
						bool removing = token.StartsWith("-", StringComparison.Ordinal);
						string capName = removing ? token.Substring(1) : token;
						if (string.Equals(capName, "echo-message", StringComparison.OrdinalIgnoreCase))
						{
							nextEcho = !removing;
						}
						else if (string.Equals(capName, "server-time", StringComparison.OrdinalIgnoreCase))
						{
							nextTime = !removing;
						}
						else
						{
							allValid = false;
							break;
						}
					}

					lock (stateLock)
					{
						if (!this.IsActive)
						{
							this.capNegotiating = true;
						}
						if (allValid)
						{
							this.capEchoMessage = nextEcho;
							this.capServerTime = nextTime;
						}
					}

					SendLine(IrcMessage.FormatWithTrailing(
						this.settings.ServerName,
						"CAP",
						rawReq,
						target,
						allValid ? "ACK" : "NAK"), includeServerTime: false);
					break;
				}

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

				if (!CheckFloodLimit())
				{
					return;
				}

				this.chatServer.EnqueueAction(() =>
				{
					if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
					{
						return;
					}

					if (this.Role != UserRole.Guest)
					{
						SendNoticeFromServer("Registered/logged-in users cannot change nicknames after authentication.");
						return;
					}

					if (string.Equals(requested, this.Username, StringComparison.OrdinalIgnoreCase))
					{
						return;
					}

					if (!Server.TryRenameClient(this, requested, out string oldNick))
					{
						SendNumeric(433, requested, "Nickname is already in use");
						return;
					}

					Server.BroadcastUserRenamed(this, oldNick, requested);
				});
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
			string passToVerify;
			lock (stateLock)
			{
				regTimerToDispose = this.registrationTimer;
				this.registrationTimer = null;
				passToVerify = this.pendingPassword;
				this.pendingPassword = null;
				this.inIrcChannel = this.settings.AutoJoinLobby;
				Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());
				StartActiveTimersLocked();
			}

			try { regTimerToDispose?.Dispose(); } catch { }
			try { this.onHandshakeFinished?.Invoke(); } catch { }

			SendWelcomeBurst();

			if (this.settings.AutoJoinLobby)
			{
				SendJoinChannelBurst(0, "Lobby", hasPassword: false);
			}

			Server.BroadcastUserJoinedChat(this);

			if (!string.IsNullOrEmpty(passToVerify))
			{
				if (!AccountService.TryLogin(
					this,
					passToVerify,
					out _,
					out string loginError,
					onSuccessBeforeBroadcast: assignedRole =>
					{
						SendServiceNotice("NickServ", "Password accepted - logged in as " + assignedRole.ToString().ToUpperInvariant() + ".");
					}))
				{
					SendServiceNotice("NickServ", string.Format("PASS login failed ({0}). Connected as GUEST; use /msg NickServ REGISTER <pw> or IDENTIFY <pw>.", loginError));
				}
			}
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
			string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.5.0.0";

			SendLine(IrcMessage.FormatWithTrailing(server, "375", "- " + server + " Message of the day -", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-           Conversation - utility", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-             ******************", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-             * C * H * A * T *", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-             ******************", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", string.Format("-               V1.5 build:{0}", version), nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", string.Format("-   Connected via IRC as ({0}) {1}.", this.SlotNumber, this.Username), nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-   You share #Lobby, custom channels, and whispers with Telnet & SSH users.", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-   NickServ commands (/msg NickServ <cmd>):", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     REGISTER <password>  - Register your nickname (min. 3 chars; 1st user = Admin)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     IDENTIFY <password>  - Log in to your registered account (or use server PASS)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     STATUS               - Show your slot number, role, and current channel", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     HELP                 - Show NickServ help", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-   ChatServ commands (/msg ChatServ <cmd>):", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     USERS                - List online users, slots, channels, and flags", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     ADMIN <username>     - Grant Admin permissions to a user (Admin only)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     DROP <nick|slot>     - Disconnect a user from the server (Admin only)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     HELP                 - Show ChatServ help", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-   IRC Channel commands:", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     /join #Room [pw]     - Create or switch to a channel (registered users)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     /part #Room          - Leave custom channel and return to #Lobby", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     /mode #Room +k <pw>  - Set channel password (-k to remove, +o <nick> for OP)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     /invite <nick> #Room - Invite a user (includes password if protected)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "372", "-     /kick #Room <nick>   - Drop a user back to #Lobby (Channel OP only)", nick));
			SendLine(IrcMessage.FormatWithTrailing(server, "376", "End of /MOTD command.", nick));
		}

		private void SendJoinChannelBurst(int channelNumber, string channelName, bool hasPassword = false)
		{
			string ircChan = IrcFormatting.ToIrcChannelName(channelName);
			SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "JOIN", ircChan));
			SendTopicReply(channelNumber, channelName, hasPassword);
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
			if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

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

			// Single-channel model: take first requested channel and optional key
			string requestedChan = rawTargets.Split(',')[0].Trim();
			string suppliedKey = msg.GetParam(1)?.Split(',')[0]?.Trim() ?? string.Empty;

			if (!IrcFormatting.IsValidIrcChannelName(requestedChan))
			{
				SendNumeric(476, requestedChan, "Bad Channel Mask");
				return;
			}

			string bareName = requestedChan.Substring(1);
			if (string.Equals(bareName, "Lobby", StringComparison.OrdinalIgnoreCase))
			{
				if (this.Prefs.GetChannelNumber() == 0)
				{
					bool alreadyInLobby;
					lock (stateLock)
					{
						alreadyInLobby = this.inIrcChannel;
						this.inIrcChannel = true;
					}

					if (alreadyInLobby)
					{
						SendNamesForChannel(0, "Lobby");
					}
					else
					{
						SendJoinChannelBurst(0, "Lobby", hasPassword: false);
					}
					return;
				}

				if (!Server.TrySwitchChannel(
					this,
					0,
					"",
					out string lobbyName,
					out int oldNo,
					out string oldName,
					out string err,
					out ChannelOpPromotion? promotedOp))
				{
					SendNoticeFromServer(err.Trim());
					return;
				}

				bool wasInOldChan;
				lock (stateLock)
				{
					wasInOldChan = this.inIrcChannel;
					this.inIrcChannel = true;
				}

				if (wasInOldChan)
				{
					SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "PART", IrcFormatting.ToIrcChannelName(oldName)));
				}
				SendJoinChannelBurst(0, lobbyName, hasPassword: false);
				Server.BroadcastUserSwitchedChannel(this, oldNo, oldName, 0, lobbyName);
				Server.NotifyPromotedOp(promotedOp);
				return;
			}

			// Custom channels require a registered account (matching Telnet/SSH .c and .cr rules)
			if (this.Role == UserRole.Guest)
			{
				SendNumeric(481, "Please login or register first (/msg NickServ IDENTIFY <pw> or REGISTER <pw>).");
				return;
			}

			// Existing channel -> switch into it
			if (Server.TryFindChannelByName(bareName, out int existingChNo, out string canonicalName) && existingChNo > 0)
			{
				if (this.Prefs.GetChannelNumber() == existingChNo)
				{
					bool alreadyJoined;
					lock (stateLock)
					{
						alreadyJoined = this.inIrcChannel;
						this.inIrcChannel = true;
					}

					if (alreadyJoined)
					{
						SendNamesForChannel(existingChNo, canonicalName);
					}
					else
					{
						SendJoinChannelBurst(existingChNo, canonicalName, hasPassword: IsChannelProtected(existingChNo));
					}
					return;
				}

				if (!Server.TrySwitchChannel(
					this,
					existingChNo,
					suppliedKey,
					out string targetName,
					out int oldNo,
					out string oldName,
					out string switchError,
					out ChannelOpPromotion? promotedOp))
				{
					string ircCanonical = IrcFormatting.ToIrcChannelName(canonicalName);
					if (switchError != null && switchError.IndexOf("Password", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						SendNumeric(475, ircCanonical, "Cannot join channel (+k) - bad key");
					}
					else
					{
						SendNumeric(403, ircCanonical, (switchError ?? "Cannot join channel").Trim());
					}
					return;
				}

				bool wasInOldChan;
				lock (stateLock)
				{
					wasInOldChan = this.inIrcChannel;
					this.inIrcChannel = true;
				}

				if (wasInOldChan)
				{
					SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "PART", IrcFormatting.ToIrcChannelName(oldName)));
				}
				SendJoinChannelBurst(existingChNo, targetName, hasPassword: IsChannelProtected(existingChNo));
				Server.BroadcastUserSwitchedChannel(this, oldNo, oldName, existingChNo, targetName);
				Server.NotifyPromotedOp(promotedOp);
				return;
			}

			// Non-existent channel -> create a new channel
			if (!Server.TryCreateChannel(
				this,
				bareName,
				out int newChNo,
				out int prevNo,
				out string prevName,
				out bool noFreeSlot,
				out bool nameExists,
				out ChannelOpPromotion? promotedOldOp))
			{
				if (noFreeSlot)
				{
					SendNumeric(471, requestedChan, "No free channel slots available");
				}
				else if (nameExists)
				{
					SendNumeric(403, requestedChan, "Channel name already exists");
				}
				return;
			}

			bool wasInPrevChan;
			lock (stateLock)
			{
				wasInPrevChan = this.inIrcChannel;
				this.inIrcChannel = true;
			}

			string newIrcChan = IrcFormatting.ToIrcChannelName(bareName);
			if (wasInPrevChan)
			{
				SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "PART", IrcFormatting.ToIrcChannelName(prevName)));
			}
			SendJoinChannelBurst(newChNo, bareName, hasPassword: false);
			SendLine(IrcMessage.Format(this.settings.ServerName, "MODE", newIrcChan, "+o", this.Username));
			Server.BroadcastChannelCreated(this, prevNo, prevName, newChNo, bareName);
			Server.NotifyPromotedOp(promotedOldOp);
		}

		private void HandlePart(IrcMessage msg)
		{
			if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			string rawTargets = msg.GetParam(0);
			if (string.IsNullOrWhiteSpace(rawTargets))
			{
				SendNumeric(461, "PART", "Not enough parameters");
				return;
			}

			string requestedChan = rawTargets.Split(',')[0].Trim();
			int currentChNo = this.Prefs.GetChannelNumber();
			string currentChName = this.Prefs.GetChannelName();
			string currentIrcChan = IrcFormatting.ToIrcChannelName(currentChName);

			bool isOnRequested;
			lock (stateLock)
			{
				isOnRequested = this.inIrcChannel &&
				                string.Equals(requestedChan, currentIrcChan, StringComparison.OrdinalIgnoreCase);
			}

			if (!isOnRequested)
			{
				SendNumeric(442, requestedChan, "You're not on that channel");
				return;
			}

			string partReason = msg.GetParam(1);

			// Leaving a custom channel returns the user to #Lobby (matching nccchat's single-channel model)
			if (currentChNo != 0)
			{
				if (!Server.TrySwitchChannel(
					this,
					0,
					"",
					out string lobbyName,
					out int oldNo,
					out string oldName,
					out string err,
					out ChannelOpPromotion? promotedOp))
				{
					SendNoticeFromServer((err ?? "Unable to leave channel").Trim());
					return;
				}

				if (string.IsNullOrEmpty(partReason))
				{
					SendLine(IrcMessage.Format(IrcFormatting.FormatHostmask(this), "PART", currentIrcChan));
				}
				else
				{
					SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(this), "PART", partReason, currentIrcChan));
				}

				lock (stateLock)
				{
					this.inIrcChannel = true;
				}

				SendJoinChannelBurst(0, lobbyName, hasPassword: false);
				Server.BroadcastUserSwitchedChannel(this, oldNo, oldName, 0, lobbyName);
				Server.NotifyPromotedOp(promotedOp);
				return;
			}

			// Leaving #Lobby detaches the IRC window until re-JOIN or QUIT
			lock (stateLock)
			{
				this.inIrcChannel = false;
			}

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
						Server.BroadcastChannelMessage(this, chNo, chName, "", cleanAction, isAction: true);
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
					Server.BroadcastChannelMessage(this, chNo, chName, this.Prefs.GetSayText(), cleanMessage, isAction: false);
				}
				return;
			}

			// Virtual services (NickServ / ChatServ)
			if (string.Equals(target, "NickServ", StringComparison.OrdinalIgnoreCase))
			{
				if (!isNotice)
				{
					HandleNickServ(text);
				}
				return;
			}

			if (string.Equals(target, "ChatServ", StringComparison.OrdinalIgnoreCase))
			{
				if (!isNotice)
				{
					HandleChatServ(text);
				}
				return;
			}

			// Direct private message / whisper to a user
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
				Server.SendWhisper(this, targetClient, this.Prefs.GetWhisperText(), whisperText);
			}
		}

		private void HandleNickServ(string rawCommand)
		{
			string trimmed = (rawCommand ?? string.Empty).Trim();
			if (trimmed.Length == 0)
			{
				SendNickServHelp();
				return;
			}

			int spaceIdx = trimmed.IndexOf(' ');
			string cmd = (spaceIdx < 0 ? trimmed : trimmed.Substring(0, spaceIdx)).ToUpperInvariant();
			string arg = spaceIdx < 0 ? string.Empty : trimmed.Substring(spaceIdx + 1).Trim();

			switch (cmd)
			{
				case "IDENTIFY":
				case "LOGIN":
					if (!AccountService.TryLogin(
						this,
						arg,
						out _,
						out string loginError,
						onSuccessBeforeBroadcast: assignedRole =>
						{
							SendServiceNotice("NickServ", "Logged in as " + assignedRole.ToString().ToUpperInvariant() + ".");
						}))
					{
						SendServiceNotice("NickServ", loginError);
					}
					break;

				case "REGISTER":
					if (!AccountService.TryRegister(
						this,
						arg,
						out _,
						out string regError,
						onSuccessBeforeBroadcast: grantedAdmin =>
						{
							if (grantedAdmin)
							{
								SendServiceNotice("NickServ", "User created. Granting ADMIN permissions (first registered user).");
							}
							else
							{
								SendServiceNotice("NickServ", "User created. Granting USER permissions.");
							}
						}))
					{
						SendServiceNotice("NickServ", regError);
					}
					break;

				case "STATUS":
				case "INFO":
					SendServiceNotice("NickServ", string.Format(
						"Nick: {0} | Slot: {1} | Role: {2} | Channel: ({3}) {4}{5}",
						this.Username,
						this.SlotNumber,
						this.Role.ToString().ToUpperInvariant(),
						this.Prefs.GetChannelNumber(),
						this.Prefs.GetChannelName(),
						this.Prefs.IsChannelOP() ? " [OP]" : ""));
					break;

				default:
					SendNickServHelp();
					break;
			}
		}

		private void SendNickServHelp()
		{
			SendServiceNotice("NickServ", "NickServ commands:");
			SendServiceNotice("NickServ", "  IDENTIFY <password>  - Log in to your registered account");
			SendServiceNotice("NickServ", "  REGISTER <password>  - Register your current nickname (min. 3 chars)");
			SendServiceNotice("NickServ", "  STATUS               - Show your slot, role, and current channel");
		}

		private void HandleChatServ(string rawCommand)
		{
			string trimmed = (rawCommand ?? string.Empty).Trim();
			if (trimmed.Length == 0)
			{
				SendChatServHelp();
				return;
			}

			int spaceIdx = trimmed.IndexOf(' ');
			string cmd = (spaceIdx < 0 ? trimmed : trimmed.Substring(0, spaceIdx)).ToUpperInvariant();
			string arg = spaceIdx < 0 ? string.Empty : trimmed.Substring(spaceIdx + 1).Trim();

			switch (cmd)
			{
				case "USERS":
				case "WHO":
				case "LIST":
					List<IChatClient> clients = Server.GetClientSnapshot();
					clients.Sort((a, b) => a.SlotNumber.CompareTo(b.SlotNumber));
					SendServiceNotice("ChatServ", "Online users (Slot | Nick | Channel | Flags):");
					foreach (IChatClient client in clients)
					{
						if (!client.IsActive)
						{
							continue;
						}
						string flags = client.Role.ToString().ToUpperInvariant().Substring(0, 1) + client.Prefs.GetUserFlags().Trim();
						SendServiceNotice("ChatServ", string.Format(
							"  ({0}) {1} | ({2}) {3} | {4}",
							client.SlotNumber,
							client.Username,
							client.Prefs.GetChannelNumber(),
							client.Prefs.GetChannelName(),
							flags));
					}
					break;

				case "ADMIN":
					if (!AccountService.TryGrantAdmin(
						this,
						arg,
						out _,
						out _,
						out string adminError,
						onSuccessBeforeBroadcast: (userId, username) =>
						{
							SendServiceNotice("ChatServ", string.Format("Admin permission granted to user {0} ({1}).", userId, username));
						}))
					{
						SendServiceNotice("ChatServ", adminError);
					}
					break;

				case "DROP":
					if (this.Role != UserRole.Admin)
					{
						SendServiceNotice("ChatServ", "ERROR: Admin permissions required.");
						return;
					}
					if (string.IsNullOrEmpty(arg))
					{
						SendServiceNotice("ChatServ", "Usage: DROP <nick|slot>");
						return;
					}
					IChatClient target = int.TryParse(arg, out int slot) && slot > 0
						? Server.GetClientById(slot)
						: Server.GetClientByName(arg);
					if (!AccountService.TryDropUser(this, target, out string dropError))
					{
						SendServiceNotice("ChatServ", dropError);
					}
					break;

				default:
					SendChatServHelp();
					break;
			}
		}

		private void SendChatServHelp()
		{
			SendServiceNotice("ChatServ", "ChatServ commands:");
			SendServiceNotice("ChatServ", "  USERS                - List online users, slots, channels, and flags");
			if (this.Role == UserRole.Admin)
			{
				SendServiceNotice("ChatServ", "  ADMIN <username>     - Grant Admin permissions to a registered user");
				SendServiceNotice("ChatServ", "  DROP <nick|slot>     - Disconnect a user from the chat server");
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

			if (target is IrcClient ircTarget && ircTarget.IsSecureConnection)
			{
				SendNumeric(671, target.Username, "is using a secure connection");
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

			if (this.Prefs.GetChannelNumber() != chNo)
			{
				SendNumeric(442, ircChan, "You're not on that channel");
				return;
			}

			if (!this.Prefs.IsChannelOP())
			{
				SendNumeric(482, ircChan, "You're not channel operator");
				return;
			}

			bool adding = true;
			int paramIndex = 2;
			foreach (char c in modeArg)
			{
				if (c == '+')
				{
					adding = true;
					continue;
				}
				if (c == '-')
				{
					adding = false;
					continue;
				}

				switch (c)
				{
					case 'k':
						if (adding)
						{
							string key = msg.GetParam(paramIndex++)?.Trim();
							if (string.IsNullOrEmpty(key))
							{
								SendNumeric(461, "MODE", "Not enough parameters");
								return;
							}
							if (!Server.TrySetChannelPassword(this, key, out int pwChNo, out string pwChName, out string pwErr))
							{
								SendNoticeFromServer((pwErr ?? "Failed to set password").Trim());
								return;
							}
							Server.BroadcastChannelPasswordChanged(this, pwChNo, pwChName, isProtected: true);
							SendServiceNotice("NickServ", string.Format("Channel {0} password set to '{1}'.", ircChan, key));
						}
						else
						{
							// Optional dummy key arg consumed per RFC 2812
							if (paramIndex < msg.Parameters.Length)
							{
								paramIndex++;
							}
							if (!Server.TrySetChannelPassword(this, "", out int pwChNo, out string pwChName, out string pwErr))
							{
								SendNoticeFromServer((pwErr ?? "Failed to remove password").Trim());
								return;
							}
							Server.BroadcastChannelPasswordChanged(this, pwChNo, pwChName, isProtected: false);
							SendServiceNotice("NickServ", string.Format("Channel {0} password protection removed.", ircChan));
						}
						break;

					case 'o':
						if (!adding)
						{
							SendNoticeFromServer("To transfer channel operator rights, use MODE " + ircChan + " +o <nick>.");
							if (paramIndex < msg.Parameters.Length)
							{
								paramIndex++;
							}
							break;
						}

						string targetNick = msg.GetParam(paramIndex++)?.Trim();
						if (string.IsNullOrEmpty(targetNick))
						{
							SendNumeric(461, "MODE", "Not enough parameters");
							return;
						}

						IChatClient opTarget = Server.GetClientByName(targetNick);
						if (opTarget == null || !opTarget.IsActive || opTarget.Prefs.GetChannelNumber() != chNo)
						{
							SendNumeric(441, targetNick, ircChan, "They aren't on that channel");
							return;
						}

						if (ReferenceEquals(opTarget, this))
						{
							SendNoticeFromServer("You already own this channel.");
							break;
						}

						if (!Server.TryChangeChannelOp(
							this,
							opTarget.SlotNumber,
							out IChatClient newOp,
							out int opChNo,
							out string opChName,
							out string opChPw,
							out string opErr))
						{
							SendNoticeFromServer((opErr ?? "Failed to transfer operator status").Trim());
							return;
						}

						Server.BroadcastChannelOpChanged(this, newOp, opChNo, opChName, opChPw, previousOpLeft: false);
						break;

					default:
						SendNumeric(472, c.ToString(), "is unknown mode char to me");
						break;
				}
			}
		}

		private void HandleKick(IrcMessage msg)
		{
			if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			string rawChan = msg.GetParam(0)?.Trim();
			string targetNick = msg.GetParam(1)?.Trim();
			if (string.IsNullOrEmpty(rawChan) || string.IsNullOrEmpty(targetNick))
			{
				SendNumeric(461, "KICK", "Not enough parameters");
				return;
			}

			string bareName = rawChan.StartsWith("#", StringComparison.Ordinal) ? rawChan.Substring(1) : rawChan;
			if (!Server.TryFindChannelByName(bareName, out int chNo, out string canonicalName))
			{
				SendNumeric(403, rawChan, "No such channel");
				return;
			}

			string ircChan = IrcFormatting.ToIrcChannelName(canonicalName);
			if (this.Prefs.GetChannelNumber() != chNo)
			{
				SendNumeric(442, ircChan, "You're not on that channel");
				return;
			}

			if (!this.Prefs.IsChannelOP())
			{
				SendNumeric(482, ircChan, "You're not channel operator");
				return;
			}

			IChatClient target = Server.GetClientByName(targetNick);
			if (target == null || !target.IsActive || target.Prefs.GetChannelNumber() != chNo)
			{
				SendNumeric(441, targetNick, ircChan, "They aren't on that channel");
				return;
			}

			if (!Server.TryDropUserFromChannel(
				this,
				target.SlotNumber,
				out IChatClient dropped,
				out int oldChNo,
				out string oldChName,
				out string err,
				out ChannelOpPromotion? promotedOp))
			{
				SendNoticeFromServer((err ?? "Unable to drop user from channel").Trim());
				return;
			}

			Server.BroadcastUserDroppedFromChannel(this, dropped, oldChNo, oldChName);
			Server.NotifyPromotedOp(promotedOp);
		}

		private void HandleInvite(IrcMessage msg)
		{
			if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			string targetNick = msg.GetParam(0)?.Trim();
			string rawChan = msg.GetParam(1)?.Trim();
			if (string.IsNullOrEmpty(targetNick) || string.IsNullOrEmpty(rawChan))
			{
				SendNumeric(461, "INVITE", "Not enough parameters");
				return;
			}

			int myChNo = this.Prefs.GetChannelNumber();
			string myChName = this.Prefs.GetChannelName();
			string myIrcChan = IrcFormatting.ToIrcChannelName(myChName);

			if (!string.Equals(rawChan, myIrcChan, StringComparison.OrdinalIgnoreCase))
			{
				SendNumeric(442, rawChan, "You're not on that channel");
				return;
			}

			if (!this.Prefs.IsChannelOP())
			{
				SendNumeric(482, myIrcChan, "You're not channel operator");
				return;
			}

			IChatClient target = Server.GetClientByName(targetNick);
			if (target == null || !target.IsActive)
			{
				SendNumeric(401, targetNick, "No such nick/channel");
				return;
			}

			if (target.Prefs.GetChannelNumber() == myChNo)
			{
				SendNumeric(443, target.Username, myIrcChan, "is already on channel");
				return;
			}

			SendLine(IrcMessage.Format(this.settings.ServerName, "341", this.Username, target.Username, myIrcChan));
			target.OnChannelInvite(this, myChNo, myChName, this.Prefs.GetChannelPassword());
		}

		private void HandleKill(IrcMessage msg)
		{
			if (!this.IsActive || Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			string targetNick = msg.GetParam(0)?.Trim();
			if (string.IsNullOrEmpty(targetNick))
			{
				SendNumeric(461, "KILL", "Not enough parameters");
				return;
			}

			if (this.Role != UserRole.Admin)
			{
				SendNumeric(481, "Permission Denied- You're not an IRC operator");
				return;
			}

			IChatClient target = Server.GetClientByName(targetNick);
			if (target == null || !target.IsActive)
			{
				SendNumeric(401, targetNick, "No such nick/channel");
				return;
			}

			AccountService.TryDropUser(this, target, out _);
		}

		private static bool IsChannelProtected(int channelNumber)
		{
			foreach (ChannelInfo info in Server.GetActiveChannelsSnapshot())
			{
				if (info.Number == channelNumber)
				{
					return info.HasPassword;
				}
			}
			return false;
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
			try { this.onHandshakeFinished?.Invoke(); } catch { }

			Stream streamToClose;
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

		private void SendServiceNotice(string serviceName, string text)
		{
			SendLine(IrcMessage.FormatWithTrailing(serviceName + "!service@" + IrcFormatting.VirtualHost, "NOTICE", text, CurrentNickOrStar()));
		}

		private bool SendLine(string formattedLine, bool includeServerTime = true)
		{
			if (string.IsNullOrEmpty(formattedLine))
			{
				return true;
			}

			string wireLine = formattedLine;
			if (includeServerTime &&
			    this.capServerTime &&
			    !formattedLine.StartsWith("ERROR ", StringComparison.Ordinal) &&
			    !formattedLine.StartsWith("PING ", StringComparison.Ordinal))
			{
				wireLine = IrcMessage.PrependServerTimeTag(formattedLine, DateTime.UtcNow);
			}

			byte[] data = Encoding.UTF8.GetBytes(wireLine);
			lock (writeLock)
			{
				if (this.stream == null)
				{
					return false;
				}

				try
				{
					this.stream.Write(data, 0, data.Length);
					this.stream.Flush();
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
			if (sender == null || !IsJoinedToChannel(channelNumber))
			{
				return;
			}

			if (ReferenceEquals(sender, this) && !this.capEchoMessage)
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
			if (!this.IsActive || !this.capEchoMessage || target == null)
			{
				return;
			}

			string clean = IrcFormatting.StripAnsiForIrc(message);
			if (clean.Length == 0)
			{
				return;
			}

			SendLine(IrcMessage.FormatWithTrailing(IrcFormatting.FormatHostmask(this), "PRIVMSG", clean, target.Username));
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
			if (droppedUser == null || operatorUser == null || !this.IsActive)
			{
				return;
			}

			// Server.TryDropUserFromChannel has already reset droppedUser's channel to 0 (Lobby),
			// so handle droppedUser == this explicitly before checking IsJoinedToChannel(oldChannelNumber).
			if (ReferenceEquals(droppedUser, this))
			{
				bool wasJoined;
				lock (stateLock)
				{
					wasJoined = this.inIrcChannel;
					this.inIrcChannel = true;
				}

				if (wasJoined)
				{
					SendLine(IrcMessage.FormatWithTrailing(
						IrcFormatting.FormatHostmask(operatorUser),
						"KICK",
						"Dropped to Lobby",
						IrcFormatting.ToIrcChannelName(oldChannelName),
						this.Username));
				}

				SendJoinChannelBurst(0, "Lobby", hasPassword: false);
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
			}
			else if (IsJoinedToChannel(0))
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

		public void OnUserRenamed(IChatClient renamedUser, string oldUsername, string newUsername)
		{
			if (!this.IsActive || renamedUser == null)
			{
				return;
			}

			SendLine(IrcMessage.FormatWithTrailing(
				IrcFormatting.FormatHostmask(oldUsername, renamedUser.SlotNumber),
				"NICK",
				newUsername));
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
