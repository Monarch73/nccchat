using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace chat
{
	public class WebClient : IChatClient
	{
		private const int MaxInboundMessageBytes = 4096;
		private const int MaxChatMessageLength = 255;
		private const int OutboundQueueCapacity = 256;
		private const int MaxFailedLoginAttempts = 5;
		private const double FloodDisconnectDebtThreshold = -5.0;
		private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(15);
		private static readonly TimeSpan MinPingInterval = TimeSpan.FromSeconds(1);
		private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue - 1);

		private readonly WebSocket webSocket;
		private readonly Server chatServer;
		private readonly WebSettings settings;
		private readonly string remoteIp;
		private readonly Action onHandshakeFinished;
		private readonly Channel<string> outboundQueue;
		private readonly CancellationTokenSource receiveCts = new CancellationTokenSource();
		private readonly CancellationTokenSource sendDrainCts = new CancellationTokenSource();
		private readonly object timerLock = new object();

		private Timer authTimer;
		private Timer idleTimer;
		private long lastUserActivityTimestamp;
		private long lastPingTimestamp;
		private double floodTokens;
		private long lastFloodRefillTimestamp;
		private bool floodWarningSent = false;
		private int failedLoginAttempts = 0;
		private int disconnected = 0;
		private int handshakeReleased = 0;
		private int leaveBroadcasted = 0;

		private volatile ChatClientState clientState = ChatClientState.Authenticating;
		private volatile UserRole userRole = UserRole.Guest;
		private WebSocketCloseStatus pendingCloseStatus = WebSocketCloseStatus.NormalClosure;
		private string pendingCloseDescription = "Disconnected";

		public int SlotNumber { get; }
		public string Username { get; set; }
		public string FormattedUser => string.Format("({0}) {1}", this.SlotNumber, this.Username ?? "<unknown>");
		public ChatClientState State { get => this.clientState; set => this.clientState = value; }
		public UserRole Role { get => this.userRole; set => this.userRole = value; }
		public UserPrefs Prefs { get; }
		public bool IsActive => this.clientState == ChatClientState.Active;

		public WebClient(
			WebSocket webSocket,
			Server chatServer,
			int slotNumber,
			WebSettings settings,
			string remoteIp,
			Action onHandshakeFinished = null)
		{
			this.webSocket = webSocket ?? throw new ArgumentNullException(nameof(webSocket));
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.SlotNumber = slotNumber;
			this.settings = settings ?? new WebSettings();
			this.remoteIp = remoteIp;
			this.onHandshakeFinished = onHandshakeFinished;
			this.Prefs = new UserPrefs();
			long now = Stopwatch.GetTimestamp();
			this.lastUserActivityTimestamp = now;
			this.lastFloodRefillTimestamp = now;
			this.floodTokens = this.settings.FloodBurst;

			this.outboundQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(OutboundQueueCapacity)
			{
				SingleReader = true,
				SingleWriter = false,
				FullMode = BoundedChannelFullMode.DropWrite
			});
		}

		public bool HasIp(string ip)
		{
			return !string.IsNullOrEmpty(this.remoteIp) &&
			       string.Equals(ip, this.remoteIp, StringComparison.Ordinal);
		}

		public async Task RunAsync(CancellationToken hostShutdownToken)
		{
			using CancellationTokenRegistration shutdownReg = hostShutdownToken.Register(() =>
			{
				CloseSession(
					isNormalExit: false,
					leaveReason: "Server shutting down",
					closeStatus: WebCloseCodes.ServerShutdown,
					closeDescription: "Server shutting down",
					broadcastLeave: false);
			});

			lock (timerLock)
			{
				if (Volatile.Read(ref disconnected) == 0 && !this.IsActive)
				{
					this.authTimer = new Timer(OnAuthTimeout, null, AuthTimeout, Timeout.InfiniteTimeSpan);
				}
			}

			Task sendTask = SendLoopAsync();
			try
			{
				await ReceiveLoopAsync().ConfigureAwait(false);
			}
			finally
			{
				CloseSession(
					isNormalExit: false,
					leaveReason: "Connection closed",
					closeStatus: WebSocketCloseStatus.NormalClosure,
					closeDescription: "Connection closed",
					broadcastLeave: true);

				try
				{
					await sendTask.ConfigureAwait(false);
				}
				catch
				{
				}

				await WaitForPeerCloseAckIfNeededAsync().ConfigureAwait(false);

				DisposeTimers();
				ReleaseHandshake();
				try { this.receiveCts.Dispose(); } catch { }
				try { this.sendDrainCts.Dispose(); } catch { }
			}
		}

		private async Task WaitForPeerCloseAckIfNeededAsync()
		{
			if (this.webSocket.State != WebSocketState.CloseSent)
			{
				return;
			}

			try
			{
				using CancellationTokenSource ackCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
				byte[] drainBuf = new byte[256];
				while (this.webSocket.State == WebSocketState.CloseSent)
				{
					WebSocketReceiveResult res = await this.webSocket.ReceiveAsync(
						new ArraySegment<byte>(drainBuf),
						ackCts.Token).ConfigureAwait(false);
					if (res.MessageType == WebSocketMessageType.Close)
					{
						break;
					}
				}
			}
			catch
			{
			}
		}

		public void Disconnect(string reason = null)
		{
			WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure;
			if (!string.IsNullOrEmpty(reason))
			{
				if (reason.StartsWith("dropped by ", StringComparison.OrdinalIgnoreCase))
				{
					status = WebCloseCodes.DroppedByAdmin;
				}
				else if (reason.IndexOf("shutting down", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					status = WebCloseCodes.ServerShutdown;
				}
			}

			CloseSession(
				isNormalExit: false,
				leaveReason: reason ?? "Disconnected",
				closeStatus: status,
				closeDescription: reason ?? "Disconnected",
				broadcastLeave: false);
		}

		private async Task ReceiveLoopAsync()
		{
			byte[] buffer = new byte[MaxInboundMessageBytes];
			using MemoryStream messageBuffer = new MemoryStream(MaxInboundMessageBytes);

			try
			{
				while (Volatile.Read(ref disconnected) == 0 &&
				       this.webSocket.State == WebSocketState.Open)
				{
					messageBuffer.SetLength(0);
					WebSocketReceiveResult result;
					bool exceededLimit = false;

					do
					{
						result = await this.webSocket.ReceiveAsync(
							new ArraySegment<byte>(buffer),
							this.receiveCts.Token).ConfigureAwait(false);

						if (result.MessageType == WebSocketMessageType.Close)
						{
							CloseSession(
								isNormalExit: true,
								leaveReason: "Disconnected",
								closeStatus: WebSocketCloseStatus.NormalClosure,
								closeDescription: "Goodbye",
								broadcastLeave: true);
							return;
						}

						if (result.MessageType != WebSocketMessageType.Text)
						{
							SendProtocolErrorAndClose("Only UTF-8 text WebSocket messages are supported.");
							return;
						}

						if (messageBuffer.Length + result.Count > MaxInboundMessageBytes)
						{
							exceededLimit = true;
						}
						else if (result.Count > 0)
						{
							messageBuffer.Write(buffer, 0, result.Count);
						}
					}
					while (!result.EndOfMessage);

					if (exceededLimit)
					{
						SendProtocolErrorAndClose("Message exceeds maximum allowed size.");
						return;
					}

					if (messageBuffer.Length == 0)
					{
						continue;
					}

					string rawJson = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, (int)messageBuffer.Length);
					HandleInboundJson(rawJson);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (WebSocketException)
			{
			}
			catch (ObjectDisposedException)
			{
			}
		}

		private async Task SendLoopAsync()
		{
			try
			{
				while (await this.outboundQueue.Reader.WaitToReadAsync(this.sendDrainCts.Token).ConfigureAwait(false))
				{
					while (this.outboundQueue.Reader.TryRead(out string json))
					{
						if (this.webSocket.State != WebSocketState.Open)
						{
							return;
						}

						byte[] payload = Encoding.UTF8.GetBytes(json);
						await this.webSocket.SendAsync(
							new ArraySegment<byte>(payload),
							WebSocketMessageType.Text,
							endOfMessage: true,
							cancellationToken: this.sendDrainCts.Token).ConfigureAwait(false);
					}
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (WebSocketException)
			{
				CloseSession(
					isNormalExit: false,
					leaveReason: "Write error",
					closeStatus: WebSocketCloseStatus.EndpointUnavailable,
					closeDescription: "Write error",
					broadcastLeave: true);
			}
			catch (ObjectDisposedException)
			{
			}
			finally
			{
				await TrySendWebSocketCloseAsync().ConfigureAwait(false);
			}
		}

		private async Task TrySendWebSocketCloseAsync()
		{
			try
			{
				if (this.webSocket.State == WebSocketState.Open ||
				    this.webSocket.State == WebSocketState.CloseReceived)
				{
					using CancellationTokenSource closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					string desc = this.pendingCloseDescription ?? "Disconnected";
					if (desc.Length > 100)
					{
						desc = desc.Substring(0, 100);
					}

					await this.webSocket.CloseOutputAsync(
						this.pendingCloseStatus,
						desc,
						closeCts.Token).ConfigureAwait(false);
				}
			}
			catch
			{
			}
		}

		private void HandleInboundJson(string rawJson)
		{
			WebClientMessage msg;
			try
			{
				msg = WebProtocol.DeserializeClientMessage(rawJson);
			}
			catch (JsonException)
			{
				EnqueueJson(new
				{
					type = "error",
					code = "invalid_json",
					message = "Malformed JSON payload.",
					ts = WebProtocol.UtcNowIso()
				});
				return;
			}

			if (msg == null || string.IsNullOrWhiteSpace(msg.Type))
			{
				EnqueueJson(new
				{
					type = "error",
					code = "missing_type",
					message = "Message is missing a valid type.",
					ts = WebProtocol.UtcNowIso()
				});
				return;
			}

			string type = msg.Type.Trim().ToLowerInvariant();
			if (type == "quit")
			{
				string reason = TextSanitizer.SanitizeWebInput(msg.Reason, 120);
				CloseSession(
					isNormalExit: true,
					leaveReason: string.IsNullOrEmpty(reason) ? "Disconnected" : reason,
					closeStatus: WebSocketCloseStatus.NormalClosure,
					closeDescription: "Goodbye",
					broadcastLeave: true);
				return;
			}

			if (type == "ping")
			{
				long now = Stopwatch.GetTimestamp();
				if (this.lastPingTimestamp == 0 || Stopwatch.GetElapsedTime(this.lastPingTimestamp) >= MinPingInterval)
				{
					this.lastPingTimestamp = now;
					EnqueueJson(new
					{
						type = "pong",
						id = msg.Id,
						ts = WebProtocol.UtcNowIso()
					});
				}
				return;
			}

			if (!CheckFloodAllowed())
			{
				return;
			}

			if (type == "auth")
			{
				HandleAuth(msg);
				return;
			}

			if (!this.IsActive)
			{
				EnqueueJson(new
				{
					type = "error",
					code = "not_authenticated",
					message = "You must sign in before sending chat commands.",
					ts = WebProtocol.UtcNowIso()
				});
				return;
			}

			RecordUserActivity();

			switch (type)
			{
				case "say":
					HandleSay(msg);
					break;

				case "whisper":
					HandleWhisper(msg);
					break;

				case "login":
					HandleMidSessionLogin(msg);
					break;

				case "register":
					HandleMidSessionRegister(msg);
					break;

				case "refresh_state":
					HandleRefreshState();
					break;

				case "channel_create":
					HandleChannelCreate(msg);
					break;

				case "channel_join":
					HandleChannelJoin(msg);
					break;

				case "channel_leave":
					HandleChannelJoin(new WebClientMessage { ChannelNumber = 0 });
					break;

				case "channel_password":
					HandleChannelPassword(msg);
					break;

				case "channel_invite":
					HandleChannelInvite(msg);
					break;

				case "channel_kick":
					HandleChannelKick(msg);
					break;

				case "channel_op":
					HandleChannelOp(msg);
					break;

				case "admin_drop":
					HandleAdminDrop(msg);
					break;

				case "admin_grant":
					HandleAdminGrant(msg);
					break;

				case "nick":
					HandleGuestNickRename(msg);
					break;

				case "prefs":
					HandleUpdatePrefs(msg);
					break;

				default:
					EnqueueJson(new
					{
						type = "error",
						code = "unsupported_command",
						message = "Unsupported command: " + TextSanitizer.SanitizeForWebOutput(type),
						ts = WebProtocol.UtcNowIso()
					});
					break;
			}
		}

		private void HandleAuth(WebClientMessage msg)
		{
			if (this.IsActive)
			{
				EnqueueJson(new
				{
					type = "error",
					code = "already_authenticated",
					message = "You are already connected to the chat.",
					ts = WebProtocol.UtcNowIso()
				});
				return;
			}

			string nick = (msg.Nick ?? string.Empty).Trim();
			if (!IrcFormatting.IsValidIrcNick(nick))
			{
				SendAuthError("invalid_nick", "Nickname must be 3 to 20 printable characters with no spaces or special symbols.");
				return;
			}

			string mode = string.IsNullOrWhiteSpace(msg.Mode)
				? "guest"
				: msg.Mode.Trim().ToLowerInvariant();
			if (mode != "guest" && mode != "login" && mode != "register")
			{
				SendAuthError("invalid_mode", "Invalid authentication mode. Choose Guest, Log In, or Register.");
				return;
			}

			string password = (msg.Password ?? string.Empty).Trim();
			if ((mode == "login" || mode == "register") && password.Length < 3)
			{
				SendAuthError("password_too_short", "Password must be at least 3 characters long.");
				return;
			}

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || this.IsActive)
				{
					return;
				}

				if (!Server.TryClaimUsername(this, nick))
				{
					SendAuthError("nick_in_use", "That nickname is already in use. Please choose another.");
					return;
				}

				string authNotice = null;
				if (mode == "login")
				{
					if (!AccountService.TryLogin(this, password, out UserRole assignedRole, out string err))
					{
						RevertUnauthenticatedState();
						if (RecordFailedLoginAttempt())
						{
							return;
						}
						SendAuthError(MapAccountErrorCode(err), FormatFriendlyAccountError(err));
						return;
					}

					Interlocked.Exchange(ref this.failedLoginAttempts, 0);
					authNotice = assignedRole == UserRole.Admin
						? "Logged in with Admin privileges."
						: "Logged in as a registered user.";
				}
				else if (mode == "register")
				{
					if (!AccountService.TryRegister(this, password, out bool grantedAdmin, out string err))
					{
						RevertUnauthenticatedState();
						SendAuthError(MapAccountErrorCode(err), FormatFriendlyAccountError(err));
						return;
					}

					authNotice = grantedAdmin
						? "Account registered. You are the first user and have been granted Admin privileges."
						: "Account registered and logged in.";
				}

				CancelAuthTimer();
				ReleaseHandshake();
				RecordUserActivity();
				StartIdleTimerIfConfigured();

				EnqueueJson(new
				{
					type = "welcome",
					self = WebProtocol.FromClient(this),
					prefs = new
					{
						sayVerb = this.Prefs.GetSayText(),
						whisperVerb = this.Prefs.GetWhisperText()
					},
					channels = WebProtocol.BuildChannelsSnapshot(),
					users = WebProtocol.BuildUsersSnapshot(),
					banner = WebProtocol.ClassicBanner,
					ts = WebProtocol.UtcNowIso()
				});

				if (!string.IsNullOrEmpty(authNotice))
				{
					EnqueueJson(new
					{
						type = "system",
						severity = "info",
						text = authNotice,
						ts = WebProtocol.UtcNowIso()
					});
				}

				Server.BroadcastUserJoinedChat(this);
			});
		}

		private void HandleSay(WebClientMessage msg)
		{
			string cleanText = TextSanitizer.SanitizeWebInput(msg.Text, MaxChatMessageLength);
			if (string.IsNullOrEmpty(cleanText))
			{
				return;
			}

			bool isAction = msg.IsAction == true;
			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				int chNo = this.Prefs.GetChannelNumber();
				string chName = chNo == 0 ? "Lobby" : this.Prefs.GetChannelName();
				Server.BroadcastChannelMessage(
					this,
					chNo,
					chName,
					this.Prefs.GetSayText(),
					cleanText,
					isAction: isAction);
			});
		}

		private void HandleWhisper(WebClientMessage msg)
		{
			string cleanText = TextSanitizer.SanitizeWebInput(msg.Text, MaxChatMessageLength);
			if (string.IsNullOrEmpty(cleanText))
			{
				EnqueueJson(new
				{
					type = "error",
					code = "empty_whisper",
					message = "Whisper message cannot be empty.",
					ts = WebProtocol.UtcNowIso()
				});
				return;
			}

			int? targetSlot = msg.TargetSlot;
			string targetNick = (msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				IChatClient target = null;
				if (targetSlot.HasValue && targetSlot.Value > 0)
				{
					target = Server.GetClientById(targetSlot.Value);
				}
				else if (!string.IsNullOrEmpty(targetNick))
				{
					target = Server.GetClientByName(targetNick);
				}

				if (target == null || !target.IsActive)
				{
					EnqueueJson(new
					{
						type = "error",
						code = "no_such_user",
						message = "No such user is currently online.",
						ts = WebProtocol.UtcNowIso()
					});
					return;
				}

				if (ReferenceEquals(target, this))
				{
					EnqueueJson(new
					{
						type = "error",
						code = "self_whisper",
						message = "You cannot whisper to yourself.",
						ts = WebProtocol.UtcNowIso()
					});
					return;
				}

				Server.SendWhisper(this, target, this.Prefs.GetWhisperText(), cleanText);
			});
		}

		private void HandleMidSessionLogin(WebClientMessage msg)
		{
			string password = (msg.Password ?? string.Empty).Trim();
			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (!AccountService.TryLogin(this, password, out UserRole assignedRole, out string err))
				{
					if (RecordFailedLoginAttempt())
					{
						return;
					}
					EnqueueJson(new
					{
						type = "error",
						code = MapAccountErrorCode(err),
						message = FormatFriendlyAccountError(err),
						ts = WebProtocol.UtcNowIso()
					});
					return;
				}

				Interlocked.Exchange(ref this.failedLoginAttempts, 0);

				string notice = assignedRole == UserRole.Admin
					? "Logged in with Admin privileges."
					: "Logged in as a registered user.";
				EnqueueJson(new
				{
					type = "role_updated",
					role = assignedRole.ToString(),
					message = notice,
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private void HandleMidSessionRegister(WebClientMessage msg)
		{
			string password = (msg.Password ?? string.Empty).Trim();
			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (!AccountService.TryRegister(this, password, out bool grantedAdmin, out string err))
				{
					EnqueueJson(new
					{
						type = "error",
						code = MapAccountErrorCode(err),
						message = FormatFriendlyAccountError(err),
						ts = WebProtocol.UtcNowIso()
					});
					return;
				}

				string notice = grantedAdmin
					? "Account registered. You are the first user and have been granted Admin privileges."
					: "Account registered and logged in.";
				EnqueueJson(new
				{
					type = "role_updated",
					role = this.Role.ToString(),
					message = notice,
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private void HandleRefreshState()
		{
			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				EnqueueJson(new
				{
					type = "state_snapshot",
					self = WebProtocol.FromClient(this),
					prefs = new
					{
						sayVerb = this.Prefs.GetSayText(),
						whisperVerb = this.Prefs.GetWhisperText()
					},
					channels = WebProtocol.BuildChannelsSnapshot(),
					users = WebProtocol.BuildUsersSnapshot(),
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private void HandleChannelCreate(WebClientMessage msg)
		{
			string rawName = (msg.Name ?? msg.ChannelName ?? string.Empty).Trim();
			if (rawName.StartsWith("#", StringComparison.Ordinal))
			{
				rawName = rawName.Substring(1).Trim();
			}

			string cleanName = TextSanitizer.SanitizeWebInput(rawName, 30);
			if (cleanName.Length < 3 || cleanName.Length > 30)
			{
				SendError("invalid_channel_name", "Channel name must be between 3 and 30 characters.");
				return;
			}

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (this.Role == UserRole.Guest)
				{
					SendError("registration_required", "You must log in or register an account before creating channels.");
					return;
				}

				if (!Server.TryCreateChannel(
					this,
					cleanName,
					out int channelNumber,
					out int oldChannelNumber,
					out string oldChannelName,
					out bool noFreeSlot,
					out bool nameExists,
					out ChannelOpPromotion? promotedOp))
				{
					if (nameExists)
					{
						SendError("channel_exists", "A channel with that name already exists.");
					}
					else if (noFreeSlot)
					{
						SendError("channel_limit_reached", "Maximum number of active channels reached.");
					}
					else
					{
						SendError("channel_create_failed", "Could not create channel.");
					}
					return;
				}

				Server.BroadcastChannelCreated(this, oldChannelNumber, oldChannelName, channelNumber, cleanName);
				Server.NotifyPromotedOp(promotedOp);
			});
		}

		private void HandleChannelJoin(WebClientMessage msg)
		{
			int? requestedNumber = msg.ChannelNumber;
			string requestedName = (msg.ChannelName ?? msg.Name ?? string.Empty).Trim();
			if (requestedName.StartsWith("#", StringComparison.Ordinal))
			{
				requestedName = requestedName.Substring(1).Trim();
			}
			string suppliedPassword = msg.Password ?? string.Empty;

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				int targetNumber;
				if (requestedNumber.HasValue)
				{
					if (requestedNumber.Value < 0 || requestedNumber.Value > 255)
					{
						SendError("channel_not_found", "Invalid channel number.");
						return;
					}
					targetNumber = requestedNumber.Value;
				}
				else if (!string.IsNullOrEmpty(requestedName))
				{
					if (!Server.TryFindChannelByName(requestedName, out targetNumber, out _))
					{
						SendError("channel_not_found", "Channel not found: #" + TextSanitizer.SanitizeForWebOutput(requestedName));
						return;
					}
				}
				else
				{
					SendError("invalid_channel", "Specify a channel number or name to join.");
					return;
				}

				if (targetNumber > 0 && this.Role == UserRole.Guest)
				{
					SendError("registration_required", "You must log in or register an account to join custom channels.");
					return;
				}

				if (!Server.TrySwitchChannel(
					this,
					targetNumber,
					suppliedPassword,
					out string targetChannelName,
					out int oldChannelNumber,
					out string oldChannelName,
					out string err,
					out ChannelOpPromotion? promotedOp))
				{
					if (!string.IsNullOrEmpty(err) && err.IndexOf("already on channel", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						EnqueueJson(new
						{
							type = "system",
							severity = "info",
							text = "You are already in that channel.",
							ts = WebProtocol.UtcNowIso()
						});
					}
					else if (!string.IsNullOrEmpty(err) && err.IndexOf("wrong Password", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						EnqueueJson(new
						{
							type = "error",
							code = "wrong_channel_password",
							channelNumber = targetNumber,
							message = "Incorrect channel password.",
							ts = WebProtocol.UtcNowIso()
						});
					}
					else
					{
						SendError("channel_not_found", "Channel not found.");
					}
					return;
				}

				Server.BroadcastUserSwitchedChannel(this, oldChannelNumber, oldChannelName, targetNumber, targetChannelName);
				Server.NotifyPromotedOp(promotedOp);
			});
		}

		private void HandleChannelPassword(WebClientMessage msg)
		{
			string cleanPassword = TextSanitizer.SanitizeWebInput(msg.Password ?? string.Empty, 30);

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (this.Prefs.GetChannelNumber() == 0 || !this.Prefs.IsChannelOP())
				{
					SendError("not_channel_op", "Only the channel operator of a custom channel can change its password.");
					return;
				}

				if (!Server.TrySetChannelPassword(this, cleanPassword, out int chNo, out string chName, out _))
				{
					SendError("not_channel_op", "Only the channel operator can change the channel password.");
					return;
				}

				Server.BroadcastChannelPasswordChanged(this, chNo, chName, isProtected: !string.IsNullOrEmpty(cleanPassword));
			});
		}

		private void HandleChannelInvite(WebClientMessage msg)
		{
			int? targetSlot = msg.TargetSlot;
			string targetNick = (msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				int chNo = this.Prefs.GetChannelNumber();
				if (chNo == 0 || !this.Prefs.IsChannelOP())
				{
					SendError("not_channel_op", "Only the channel operator of a custom channel can invite users.");
					return;
				}

				IChatClient target = ResolveTargetClient(targetSlot, targetNick);
				if (target == null || !target.IsActive)
				{
					SendError("no_such_user", "No such user is currently online.");
					return;
				}

				if (ReferenceEquals(target, this))
				{
					SendError("invalid_target", "You cannot invite yourself.");
					return;
				}

				if (target.Prefs.GetChannelNumber() == chNo)
				{
					SendError("already_in_channel", target.Username + " is already in this channel.");
					return;
				}

				string chName = this.Prefs.GetChannelName();
				string chPassword = this.Prefs.GetChannelPassword();
				target.OnChannelInvite(this, chNo, chName, chPassword);

				EnqueueJson(new
				{
					type = "system",
					severity = "info",
					text = string.Format("Invited ({0}) {1} to #{2}.", target.SlotNumber, target.Username, chName),
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private void HandleChannelKick(WebClientMessage msg)
		{
			int? targetSlot = msg.TargetSlot;
			string targetNick = (msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				IChatClient resolved = ResolveTargetClient(targetSlot, targetNick);
				int slot = resolved?.SlotNumber ?? (targetSlot ?? 0);

				if (!Server.TryDropUserFromChannel(
					this,
					slot,
					out IChatClient target,
					out int oldChNo,
					out string oldChName,
					out string err,
					out ChannelOpPromotion? promotedOp))
				{
					SendError("kick_failed", FormatServerChannelError(err, "Unable to remove user from channel."));
					return;
				}

				Server.BroadcastUserDroppedFromChannel(this, target, oldChNo, oldChName);
				Server.NotifyPromotedOp(promotedOp);
			});
		}

		private void HandleChannelOp(WebClientMessage msg)
		{
			int? targetSlot = msg.TargetSlot;
			string targetNick = (msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				IChatClient resolved = ResolveTargetClient(targetSlot, targetNick);
				int slot = resolved?.SlotNumber ?? (targetSlot ?? 0);

				if (!Server.TryChangeChannelOp(
					this,
					slot,
					out IChatClient target,
					out int chNo,
					out string chName,
					out string chPassword,
					out string err))
				{
					SendError("op_transfer_failed", FormatServerChannelError(err, "Unable to transfer channel operator privileges."));
					return;
				}

				Server.BroadcastChannelOpChanged(this, target, chNo, chName, chPassword, previousOpLeft: false);
			});
		}

		private void HandleAdminDrop(WebClientMessage msg)
		{
			int? targetSlot = msg.TargetSlot;
			string targetNick = (msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (this.Role != UserRole.Admin)
				{
					SendError("admin_required", "Admin privileges are required for this action.");
					return;
				}

				IChatClient target = ResolveTargetClient(targetSlot, targetNick);
				if (target == null || !target.IsActive)
				{
					SendError("no_such_user", "No such user is currently online.");
					return;
				}

				if (ReferenceEquals(target, this))
				{
					SendError("cannot_drop_self", "You cannot drop yourself. Use Disconnect instead.");
					return;
				}

				if (!AccountService.TryDropUser(this, target, out string err))
				{
					SendError("drop_failed", FormatFriendlyAccountError(err));
				}
			});
		}

		private void HandleAdminGrant(WebClientMessage msg)
		{
			string targetUsername = (msg.Username ?? msg.TargetNick ?? string.Empty).Trim();

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (this.Role != UserRole.Admin)
				{
					SendError("admin_required", "Admin privileges are required for this action.");
					return;
				}

				if (!AccountService.TryGrantAdmin(this, targetUsername, out _, out string normalizedUsername, out string err))
				{
					SendError("admin_grant_failed", FormatFriendlyAccountError(err));
					return;
				}

				EnqueueJson(new
				{
					type = "system",
					severity = "info",
					text = "Granted Admin privileges to " + normalizedUsername + ".",
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private void HandleGuestNickRename(WebClientMessage msg)
		{
			string newNick = (msg.Nick ?? string.Empty).Trim();
			if (!IrcFormatting.IsValidIrcNick(newNick))
			{
				SendError("invalid_nick", "Nickname must be 3 to 20 printable characters with no spaces or special symbols.");
				return;
			}

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (this.Role != UserRole.Guest)
				{
					SendError("registered_nick_locked", "Registered users cannot change their nickname.");
					return;
				}

				if (string.Equals(this.Username, newNick, StringComparison.Ordinal))
				{
					return;
				}

				if (!Server.TryRenameClient(this, newNick, out string oldNick))
				{
					SendError("nick_in_use", "That nickname is already in use. Please choose another.");
					return;
				}

				Server.BroadcastUserRenamed(this, oldNick, newNick);
			});
		}

		private void HandleUpdatePrefs(WebClientMessage msg)
		{
			string sayVerb = msg.SayVerb != null ? TextSanitizer.SanitizeWebInput(msg.SayVerb, 20) : null;
			string whisperVerb = msg.WhisperVerb != null ? TextSanitizer.SanitizeWebInput(msg.WhisperVerb, 20) : null;

			this.chatServer.EnqueueAction(() =>
			{
				if (Volatile.Read(ref disconnected) != 0 || !this.IsActive)
				{
					return;
				}

				if (sayVerb != null)
				{
					this.Prefs.SetSayText(string.IsNullOrEmpty(sayVerb) ? "says" : sayVerb);
				}

				if (whisperVerb != null)
				{
					this.Prefs.SetWhisperText(string.IsNullOrEmpty(whisperVerb) ? "whispers" : whisperVerb);
				}

				EnqueueJson(new
				{
					type = "prefs_updated",
					sayVerb = this.Prefs.GetSayText(),
					whisperVerb = this.Prefs.GetWhisperText(),
					ts = WebProtocol.UtcNowIso()
				});

				EnqueueJson(new
				{
					type = "system",
					severity = "info",
					text = string.Format("Updated speech verbs: say = \"{0}\", whisper = \"{1}\".",
						this.Prefs.GetSayText(), this.Prefs.GetWhisperText()),
					ts = WebProtocol.UtcNowIso()
				});
			});
		}

		private static IChatClient ResolveTargetClient(int? targetSlot, string targetNick)
		{
			if (targetSlot.HasValue && targetSlot.Value > 0)
			{
				return Server.GetClientById(targetSlot.Value);
			}

			if (!string.IsNullOrWhiteSpace(targetNick))
			{
				return Server.GetClientByName(targetNick.Trim());
			}

			return null;
		}

		private static string FormatServerChannelError(string err, string fallback)
		{
			if (string.IsNullOrWhiteSpace(err))
			{
				return fallback;
			}

			string cleaned = TextSanitizer.SanitizeForWebOutput(err).Trim('-', ' ');
			return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
		}

		private void SendError(string code, string message)
		{
			EnqueueJson(new
			{
				type = "error",
				code,
				message,
				ts = WebProtocol.UtcNowIso()
			});
		}

		private void RevertUnauthenticatedState()
		{
			this.State = ChatClientState.Authenticating;
			this.Username = null;
			this.Role = UserRole.Guest;
		}

		private void SendAuthError(string code, string message)
		{
			EnqueueJson(new
			{
				type = "auth_error",
				code,
				message,
				ts = WebProtocol.UtcNowIso()
			});
		}

		private void SendProtocolErrorAndClose(string message)
		{
			EnqueueJson(new
			{
				type = "error",
				code = "protocol_error",
				message,
				ts = WebProtocol.UtcNowIso()
			});

			CloseSession(
				isNormalExit: false,
				leaveReason: "Protocol error",
				closeStatus: WebCloseCodes.ProtocolError,
				closeDescription: message,
				broadcastLeave: true);
		}

		private static string MapAccountErrorCode(string err)
		{
			if (string.IsNullOrEmpty(err))
			{
				return "auth_failed";
			}

			if (err.IndexOf("Wrong password", StringComparison.OrdinalIgnoreCase) >= 0) return "wrong_password";
			if (err.IndexOf("Unknown user", StringComparison.OrdinalIgnoreCase) >= 0) return "unknown_user";
			if (err.IndexOf("already registered", StringComparison.OrdinalIgnoreCase) >= 0) return "already_registered";
			if (err.IndexOf("too short", StringComparison.OrdinalIgnoreCase) >= 0) return "password_too_short";
			if (err.IndexOf("already logged in", StringComparison.OrdinalIgnoreCase) >= 0) return "already_logged_in";
			return "auth_failed";
		}

		private static string FormatFriendlyAccountError(string err)
		{
			if (string.IsNullOrEmpty(err))
			{
				return "Authentication failed.";
			}

			if (err.IndexOf("Wrong password", StringComparison.OrdinalIgnoreCase) >= 0) return "Incorrect password. Please try again.";
			if (err.IndexOf("Unknown user", StringComparison.OrdinalIgnoreCase) >= 0) return "Unknown account. Please register first or continue as a guest.";
			if (err.IndexOf("already registered", StringComparison.OrdinalIgnoreCase) >= 0) return "This nickname is already registered. Please log in instead.";
			if (err.IndexOf("too short", StringComparison.OrdinalIgnoreCase) >= 0) return "Password must be at least 3 characters long.";
			if (err.IndexOf("already logged in", StringComparison.OrdinalIgnoreCase) >= 0) return "You are already logged in.";
			return TextSanitizer.SanitizeForWebOutput(err);
		}

		private bool CheckFloodAllowed()
		{
			if (this.settings.FloodLinesPerSecond <= 0)
			{
				return true;
			}

			long now = Stopwatch.GetTimestamp();
			double elapsedSeconds = Stopwatch.GetElapsedTime(this.lastFloodRefillTimestamp, now).TotalSeconds;
			this.lastFloodRefillTimestamp = now;

			if (elapsedSeconds > 0)
			{
				this.floodTokens = Math.Min(
					this.settings.FloodBurst,
					this.floodTokens + (elapsedSeconds * this.settings.FloodLinesPerSecond));
			}

			this.floodTokens -= 1.0;

			if (this.floodTokens >= 0)
			{
				this.floodWarningSent = false;
				return true;
			}

			if (this.floodTokens < FloodDisconnectDebtThreshold)
			{
				Console.WriteLine("Web client {0} ({1}) disconnected for excess flood.",
					this.remoteIp ?? "unknown", this.Username ?? "unauthenticated");
				EnqueueJson(new
				{
					type = "error",
					code = "flood_disconnect",
					message = "Disconnected due to message flood limit.",
					ts = WebProtocol.UtcNowIso()
				});
				CloseSession(
					isNormalExit: false,
					leaveReason: "Excess flood",
					closeStatus: WebCloseCodes.FloodDisconnect,
					closeDescription: "Excess flood",
					broadcastLeave: true);
				return false;
			}

			if (!this.floodWarningSent)
			{
				this.floodWarningSent = true;
				EnqueueJson(new
				{
					type = "system",
					severity = "warn",
					text = "Flood limit exceeded. Please slow down.",
					ts = WebProtocol.UtcNowIso()
				});
			}

			return false;
		}

		private bool RecordFailedLoginAttempt()
		{
			int attempts = Interlocked.Increment(ref this.failedLoginAttempts);
			if (attempts >= MaxFailedLoginAttempts)
			{
				Console.WriteLine("Web client {0} disconnected after {1} failed login attempts.",
					this.remoteIp ?? "unknown", attempts);
				EnqueueJson(new
				{
					type = "error",
					code = "too_many_auth_failures",
					message = "Too many failed login attempts. Disconnecting.",
					ts = WebProtocol.UtcNowIso()
				});
				CloseSession(
					isNormalExit: false,
					leaveReason: "Too many failed login attempts",
					closeStatus: WebCloseCodes.FloodDisconnect,
					closeDescription: "Too many failed login attempts",
					broadcastLeave: true);
				return true;
			}
			return false;
		}

		// --- Timers & Lifecycle ---

		private void RecordUserActivity()
		{
			Interlocked.Exchange(ref this.lastUserActivityTimestamp, Stopwatch.GetTimestamp());
		}

		private void CancelAuthTimer()
		{
			lock (timerLock)
			{
				Timer t = this.authTimer;
				this.authTimer = null;
				try { t?.Dispose(); } catch { }
			}
		}

		private void StartIdleTimerIfConfigured()
		{
			if (this.settings.IdleTimeout <= TimeSpan.Zero)
			{
				return;
			}

			lock (timerLock)
			{
				if (Volatile.Read(ref disconnected) != 0)
				{
					return;
				}

				TimeSpan delay = ClampTimerDelay(this.settings.IdleTimeout);
				this.idleTimer = new Timer(OnIdleTimerTick, null, delay, Timeout.InfiniteTimeSpan);
			}
		}

		private void OnAuthTimeout(object state)
		{
			if (Volatile.Read(ref disconnected) != 0 || this.IsActive)
			{
				return;
			}

			Console.WriteLine("Web client {0} authentication timed out.", this.remoteIp ?? "unknown");
			EnqueueJson(new
			{
				type = "error",
				code = "auth_timeout",
				message = "Authentication timed out. Please try connecting again.",
				ts = WebProtocol.UtcNowIso()
			});

			CloseSession(
				isNormalExit: false,
				leaveReason: "Authentication timed out",
				closeStatus: WebCloseCodes.AuthTimeout,
				closeDescription: "Authentication timed out",
				broadcastLeave: false);
		}

		private void OnIdleTimerTick(object state)
		{
			if (Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			long lastTicks = Interlocked.Read(ref this.lastUserActivityTimestamp);
			TimeSpan elapsed = Stopwatch.GetElapsedTime(lastTicks);
			TimeSpan remaining = this.settings.IdleTimeout - elapsed;

			if (remaining > TimeSpan.FromMilliseconds(250))
			{
				lock (timerLock)
				{
					if (Volatile.Read(ref disconnected) == 0 && this.idleTimer != null)
					{
						try { this.idleTimer.Change(ClampTimerDelay(remaining), Timeout.InfiniteTimeSpan); } catch { }
					}
				}
				return;
			}

			Console.WriteLine("Web client {0} timed out after {1}s of inactivity.",
				this.remoteIp ?? "unknown", (int)this.settings.IdleTimeout.TotalSeconds);
			EnqueueJson(new
			{
				type = "error",
				code = "idle_timeout",
				message = "You have been disconnected due to inactivity.",
				ts = WebProtocol.UtcNowIso()
			});

			CloseSession(
				isNormalExit: false,
				leaveReason: "Idle timeout",
				closeStatus: WebCloseCodes.IdleTimeout,
				closeDescription: "Idle timeout",
				broadcastLeave: true);
		}

		private static TimeSpan ClampTimerDelay(TimeSpan delay)
		{
			if (delay < TimeSpan.FromMilliseconds(250))
			{
				return TimeSpan.FromMilliseconds(250);
			}
			return delay > MaxTimerDelay ? MaxTimerDelay : delay;
		}

		private void DisposeTimers()
		{
			lock (timerLock)
			{
				try { this.authTimer?.Dispose(); } catch { }
				try { this.idleTimer?.Dispose(); } catch { }
				this.authTimer = null;
				this.idleTimer = null;
			}
		}

		private void ReleaseHandshake()
		{
			if (Interlocked.Exchange(ref handshakeReleased, 1) == 0)
			{
				try { this.onHandshakeFinished?.Invoke(); } catch { }
			}
		}

		private void CloseSession(
			bool isNormalExit,
			string leaveReason,
			WebSocketCloseStatus closeStatus,
			string closeDescription,
			bool broadcastLeave)
		{
			bool firstClose = Interlocked.Exchange(ref disconnected, 1) == 0;
			if (!firstClose)
			{
				return;
			}

			this.pendingCloseStatus = closeStatus;
			this.pendingCloseDescription = closeDescription;

			DisposeTimers();
			ReleaseHandshake();

			bool wasActive = this.IsActive && !string.IsNullOrEmpty(this.Username);
			bool removed = Server.RemoveMe(this, out ChannelOpPromotion? promotedOp);

			if (broadcastLeave && wasActive && removed && Interlocked.Exchange(ref leaveBroadcasted, 1) == 0)
			{
				Server.BroadcastUserLeftChat(this, leaveReason, isNormalExit);
			}

			Server.NotifyPromotedOp(promotedOp);

			this.outboundQueue.Writer.TryComplete();
			// Allow SendLoopAsync to flush final error/drop JSON frames and send CloseOutputAsync cleanly
			// before aborting any stalled ReceiveAsync call.
			try { this.sendDrainCts.CancelAfter(TimeSpan.FromSeconds(2)); } catch { }
			try { this.receiveCts.CancelAfter(TimeSpan.FromSeconds(3)); } catch { }
		}

		private void EnqueueJson(object payload)
		{
			if (Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			string json = WebProtocol.Serialize(payload);
			if (!this.outboundQueue.Writer.TryWrite(json))
			{
				// Backpressure protection: disconnect stalled consumer asynchronously
				ThreadPool.QueueUserWorkItem(_ => CloseSession(
					isNormalExit: false,
					leaveReason: "Send queue overflow",
					closeStatus: WebSocketCloseStatus.PolicyViolation,
					closeDescription: "Send queue overflow",
					broadcastLeave: true));
			}
		}

		// --- IChatClient Structured Event Callbacks ---

		public void OnChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false)
		{
			if (!this.IsActive || sender == null)
			{
				return;
			}

			if (this.Prefs.GetChannelNumber() != channelNumber)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "message",
				channelNumber,
				channelName = channelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(channelName),
				sender = WebProtocol.PeerFromClient(sender, includeRole: true),
				verb = TextSanitizer.SanitizeForWebOutput(string.IsNullOrWhiteSpace(verb) ? "says" : verb),
				text = TextSanitizer.SanitizeForWebOutput(message),
				isAction,
				self = ReferenceEquals(sender, this),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnWhisperReceived(IChatClient sender, string verb, string message)
		{
			if (!this.IsActive || sender == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "whisper",
				direction = "in",
				peer = WebProtocol.PeerFromClient(sender),
				verb = TextSanitizer.SanitizeForWebOutput(string.IsNullOrWhiteSpace(verb) ? "whispers" : verb),
				text = TextSanitizer.SanitizeForWebOutput(message),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnWhisperSent(IChatClient target, string message)
		{
			if (!this.IsActive || target == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "whisper",
				direction = "out",
				peer = WebProtocol.PeerFromClient(target),
				verb = TextSanitizer.SanitizeForWebOutput(this.Prefs.GetWhisperText()),
				text = TextSanitizer.SanitizeForWebOutput(message),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserJoinedChat(IChatClient joinedUser)
		{
			if (!this.IsActive || joinedUser == null || ReferenceEquals(joinedUser, this))
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_joined",
				user = WebProtocol.FromClient(joinedUser),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit)
		{
			if (!this.IsActive || leftUser == null || ReferenceEquals(leftUser, this))
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_left",
				slot = leftUser.SlotNumber,
				nick = TextSanitizer.SanitizeForWebOutput(leftUser.Username ?? "<unknown>"),
				reason = TextSanitizer.SanitizeForWebOutput(reason),
				isNormalExit,
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin)
		{
			if (!this.IsActive || droppedUser == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_dropped",
				slot = droppedUser.SlotNumber,
				nick = TextSanitizer.SanitizeForWebOutput(droppedUser.Username ?? "<unknown>"),
				adminSlot = admin?.SlotNumber ?? 0,
				adminNick = TextSanitizer.SanitizeForWebOutput(admin?.Username ?? "Admin"),
				self = ReferenceEquals(droppedUser, this),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnChannelCreated(IChatClient creator, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			if (!this.IsActive || creator == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "channel_created",
				creator = WebProtocol.PeerFromClient(creator),
				oldChannelNumber,
				oldChannelName = oldChannelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(oldChannelName),
				channel = new WebChannelDto
				{
					Number = newChannelNumber,
					Name = TextSanitizer.SanitizeForWebOutput(newChannelName),
					UserCount = 1,
					HasPassword = false
				},
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserSwitchedChannel(IChatClient user, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName)
		{
			if (!this.IsActive || user == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_switched_channel",
				slot = user.SlotNumber,
				nick = TextSanitizer.SanitizeForWebOutput(user.Username ?? "<unknown>"),
				oldChannelNumber,
				oldChannelName = oldChannelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(oldChannelName),
				newChannelNumber,
				newChannelName = newChannelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(newChannelName),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserDroppedFromChannel(IChatClient operatorUser, IChatClient droppedUser, int oldChannelNumber, string oldChannelName)
		{
			if (!this.IsActive || droppedUser == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_kicked",
				@operator = WebProtocol.PeerFromClient(operatorUser),
				target = WebProtocol.PeerFromClient(droppedUser),
				oldChannelNumber,
				oldChannelName = oldChannelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(oldChannelName),
				self = ReferenceEquals(droppedUser, this),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnChannelOpChanged(IChatClient previousOp, IChatClient newOp, int channelNumber, string channelName, string channelPassword, bool previousOpLeft)
		{
			if (!this.IsActive || newOp == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "channel_op_changed",
				previousOpSlot = previousOp?.SlotNumber ?? 0,
				previousOpNick = TextSanitizer.SanitizeForWebOutput(previousOp?.Username ?? string.Empty),
				newOpSlot = newOp.SlotNumber,
				newOpNick = TextSanitizer.SanitizeForWebOutput(newOp.Username ?? "<unknown>"),
				channelNumber,
				channelName = channelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(channelName),
				previousOpLeft,
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnChannelPasswordChanged(IChatClient operatorUser, int channelNumber, string channelName, bool isProtected)
		{
			if (!this.IsActive)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "channel_password_changed",
				operatorNick = TextSanitizer.SanitizeForWebOutput(operatorUser?.Username ?? string.Empty),
				channelNumber,
				channelName = channelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(channelName),
				hasPassword = isProtected,
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnChannelInvite(IChatClient inviter, int channelNumber, string channelName, string channelPassword)
		{
			if (!this.IsActive || inviter == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "channel_invite",
				inviterSlot = inviter.SlotNumber,
				inviterNick = TextSanitizer.SanitizeForWebOutput(inviter.Username ?? "<unknown>"),
				channelNumber,
				channelName = channelNumber == 0 ? "Lobby" : TextSanitizer.SanitizeForWebOutput(channelName),
				password = string.IsNullOrEmpty(channelPassword) ? null : channelPassword,
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserPromotedToAdmin(IChatClient promotedUser)
		{
			if (!this.IsActive || promotedUser == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_promoted",
				slot = promotedUser.SlotNumber,
				nick = TextSanitizer.SanitizeForWebOutput(promotedUser.Username ?? "<unknown>"),
				self = ReferenceEquals(promotedUser, this),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserRoleChanged(IChatClient user)
		{
			if (!this.IsActive || user == null || ReferenceEquals(user, this))
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_role_changed",
				slot = user.SlotNumber,
				nick = TextSanitizer.SanitizeForWebOutput(user.Username ?? "<unknown>"),
				role = user.Role.ToString(),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnUserRenamed(IChatClient renamedUser, string oldUsername, string newUsername)
		{
			if (!this.IsActive || renamedUser == null)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "user_renamed",
				slot = renamedUser.SlotNumber,
				oldNick = TextSanitizer.SanitizeForWebOutput(oldUsername),
				newNick = TextSanitizer.SanitizeForWebOutput(newUsername),
				self = ReferenceEquals(renamedUser, this),
				ts = WebProtocol.UtcNowIso()
			});
		}

		public void OnSystemNotice(string message)
		{
			if (Volatile.Read(ref disconnected) != 0)
			{
				return;
			}

			EnqueueJson(new
			{
				type = "system",
				severity = "info",
				text = TextSanitizer.SanitizeForWebOutput(message),
				ts = WebProtocol.UtcNowIso()
			});
		}
	}
}
